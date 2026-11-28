using Opticloud.Core.Plans;
using Opticloud.Core.Util;

namespace Opticloud.Core.Reaper;

/// <summary>
/// Una "unidad" REAPER: carpeta que contiene uno o más .rpp. Se mueve completa o no se toca.
/// Un proyecto "suelto" es un .rpp que está en la raíz de una unidad o en una bandeja de entrada
/// (Descargas, Escritorio...): ahí la carpeta NO es del proyecto, así que solo se protegen sus archivos.
/// </summary>
public sealed class ReaperUnit
{
    public required string Folder { get; init; }
    public required bool IsLoose { get; init; }
    public List<string> RppFiles { get; } = [];
    public List<RppParseResult> Parses { get; } = [];
    public HashSet<string> ReferencedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string Rpp, RppMediaRef Ref)> OutsideRefs { get; } = [];
    public List<(string Rpp, RppMediaRef Ref)> MissingRefs { get; } = [];
    public List<ProposedAction> Candidates { get; } = [];
    public List<string> Warnings { get; } = [];

    public bool IsFragile => IsLoose || OutsideRefs.Count > 0 || MissingRefs.Count > 0;

    /// <summary>
    /// Se puede mover la carpeta completa solo si no es frágil Y todas sus rutas son relativas:
    /// una ruta absoluta que apunta dentro de la propia carpeta se rompe al moverla.
    /// </summary>
    public bool IsMovable => !IsFragile && Parses.Count == RppFiles.Count
                             && Parses.SelectMany(p => p.Media).All(m => !Path.IsPathFullyQualified(m.RawPath.Replace('/', '\\')));

    public string NotMovableReason =>
        IsFragile ? FragileReason
        : Parses.Count != RppFiles.Count ? "algún .rpp no se pudo leer"
        : !IsMovable ? "usa rutas absolutas hacia sus propios audios (se romperían al mover la carpeta); consolídalo con Save project as"
        : "";

    public string FragileReason =>
        !IsFragile ? "" :
        string.Join("; ", new[]
        {
            IsLoose ? "el .rpp está suelto en una carpeta que no es del proyecto" : null,
            OutsideRefs.Count > 0 ? $"{Distinct(OutsideRefs)} archivo(s) fuera de la carpeta del proyecto" : null,
            MissingRefs.Count > 0 ? $"{Distinct(MissingRefs)} archivo(s) que no existen en disco" : null,
        }.Where(s => s != null));

    private static int Distinct(List<(string Rpp, RppMediaRef Ref)> refs) =>
        refs.Select(r => r.Ref.ResolvedPath).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public long OutsideBytes => OutsideRefs.Select(r => r.Ref.ResolvedPath).Distinct(StringComparer.OrdinalIgnoreCase)
        .Sum(p => File.Exists(p) ? new FileInfo(p).Length : 0);
}

public static class ReaperAnalyzer
{
    public static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".wav", ".mp3", ".flac", ".ogg", ".aif", ".aiff", ".m4a", ".wv", ".opus", ".w64", ".caf" };

    public const string Recommendation =
        "En REAPER: File > Save project as… y marca \"Copy all media into project directory\" para consolidarlo.";

    public const string CleanRecommendation =
        "Antes de borrar audios sin usar, prueba en REAPER: File > Clean current project directory…";

    /// <summary>Busca todos los .rpp bajo las raíces y arma las unidades.</summary>
    public static List<ReaperUnit> FindUnits(IEnumerable<string> roots, IEnumerable<string> looseFolders, Func<string, bool>? skipDir = null)
    {
        var loose = new HashSet<string>(looseFolders.Select(PathUtil.Normalize), StringComparer.OrdinalIgnoreCase);
        var rpps = new List<string>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var root in roots.Select(PathUtil.Normalize).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var f in Directory.EnumerateFiles(root, "*.rpp", opts))
            {
                if (!f.EndsWith(".rpp", StringComparison.OrdinalIgnoreCase)) continue; // descarta .rpp-bak
                if (skipDir?.Invoke(f) == true) continue;
                rpps.Add(PathUtil.Normalize(f));
            }
        }
        return BuildUnits(rpps.Distinct(StringComparer.OrdinalIgnoreCase), loose);
    }

    public static List<ReaperUnit> BuildUnits(IEnumerable<string> rppFiles, ISet<string> looseFolders)
    {
        var byFolder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var looseRpps = new List<string>();
        foreach (var rpp in rppFiles)
        {
            var dir = Path.GetDirectoryName(rpp)!;
            if (IsLooseLocation(dir, looseFolders)) { looseRpps.Add(rpp); continue; }
            if (!byFolder.TryGetValue(dir, out var list)) byFolder[dir] = list = [];
            list.Add(rpp);
        }

        // Una carpeta de proyecto dentro de otra carpeta de proyecto pertenece a la exterior.
        var folders = byFolder.Keys.OrderBy(f => f.Length).ToList();
        var top = new List<string>();
        foreach (var f in folders)
            if (!top.Any(t => PathUtil.IsUnder(f, t))) top.Add(f);

        var units = new List<ReaperUnit>();
        foreach (var t in top)
        {
            var u = new ReaperUnit { Folder = t, IsLoose = false };
            foreach (var (folder, list) in byFolder)
                if (PathUtil.IsUnder(folder, t)) u.RppFiles.AddRange(list);
            Analyze(u);
            units.Add(u);
        }
        foreach (var rpp in looseRpps)
        {
            var u = new ReaperUnit { Folder = Path.GetDirectoryName(rpp)!, IsLoose = true };
            u.RppFiles.Add(rpp);
            Analyze(u);
            units.Add(u);
        }

        // Un audio dentro del proyecto A puede usarlo el proyecto B: nunca es "sin usar" si algún .rpp lo referencia.
        var pinned = PinnedFiles(units);
        foreach (var u in units)
        {
            var removed = u.Candidates.RemoveAll(c => c.RuleId == "reaper.unused-audio" && pinned.Contains(PathUtil.Normalize(c.Source)));
            if (removed > 0) u.Warnings.Add($"{removed} audio(s) de esta carpeta los usa otro proyecto: no se proponen.");
        }
        return units;
    }

    private static bool IsLooseLocation(string dir, ISet<string> looseFolders)
    {
        var root = Path.GetPathRoot(dir);
        if (root != null && PathUtil.Normalize(root).Equals(PathUtil.Normalize(dir), StringComparison.OrdinalIgnoreCase)) return true;
        return looseFolders.Contains(PathUtil.Normalize(dir));
    }

    private static void Analyze(ReaperUnit u)
    {
        foreach (var rpp in u.RppFiles)
        {
            RppParseResult parse;
            try { parse = RppParser.Parse(rpp); }
            catch (Exception ex) { u.Warnings.Add($"No pude leer {rpp}: {ex.Message}"); continue; }
            u.Parses.Add(parse);
            u.Warnings.AddRange(parse.Warnings.Select(w => $"{Path.GetFileName(rpp)}: {w}"));
            foreach (var m in parse.Media)
            {
                u.ReferencedFiles.Add(m.ResolvedPath);
                if (!m.Exists) u.MissingRefs.Add((rpp, m));
                else if (u.IsLoose || !PathUtil.IsUnder(m.ResolvedPath, u.Folder)) u.OutsideRefs.Add((rpp, m));
            }
        }
        if (u.IsLoose) return; // la carpeta no es del proyecto: no se proponen limpiezas dentro

        // Si algún .rpp no se pudo leer, no se puede saber qué audios se usan: no se propone borrar audios.
        bool allParsed = u.Parses.Count == u.RppFiles.Count;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in Directory.EnumerateFiles(u.Folder, "*", opts))
        {
            var ext = Path.GetExtension(f);
            var size = SafeLength(f);
            if (ext.Equals(".reapeaks", StringComparison.OrdinalIgnoreCase))
                u.Candidates.Add(new ProposedAction(ActionKind.DeleteRegenerable, f, null, "reaper.peaks",
                    "Archivo de picos: REAPER lo regenera solo al abrir el proyecto", Risk.Bajo, false, size,
                    "La primera vez que abras el proyecto, REAPER tardará unos segundos en redibujar las ondas."));
            else if (ext.Equals(".rpp-bak", StringComparison.OrdinalIgnoreCase))
                u.Candidates.Add(new ProposedAction(ActionKind.Quarantine, f, null, "reaper.backup",
                    "Backup automático de REAPER", Risk.Medio, true, size,
                    "Pierdes la posibilidad de volver a esa versión del proyecto (va a cuarentena primero)."));
            else if (allParsed && AudioExtensions.Contains(ext) && !u.ReferencedFiles.Contains(PathUtil.Normalize(f)))
                u.Candidates.Add(new ProposedAction(ActionKind.Quarantine, f, null, "reaper.unused-audio",
                    $"Ningún .rpp de esta carpeta ({u.RppFiles.Count}) usa este audio. {CleanRecommendation}", Risk.Medio, true, size,
                    "Si era una toma que querías conservar fuera del proyecto, la recuperas de la cuarentena."));
        }
        if (!allParsed) u.Warnings.Add("No se proponen audios sin usar porque algún .rpp no se pudo leer.");
    }

    private static long SafeLength(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }

    /// <summary>Todos los archivos usados por algún proyecto: nunca se mueven sueltos.</summary>
    public static HashSet<string> PinnedFiles(IEnumerable<ReaperUnit> units)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in units)
        {
            set.UnionWith(u.ReferencedFiles);
            set.UnionWith(u.RppFiles);
        }
        return set;
    }

    /// <summary>¿La ruta está dentro de una carpeta de proyecto (no suelta)?</summary>
    public static ReaperUnit? UnitContaining(IEnumerable<ReaperUnit> units, string path) =>
        units.FirstOrDefault(u => !u.IsLoose && PathUtil.IsUnder(path, u.Folder));
}
