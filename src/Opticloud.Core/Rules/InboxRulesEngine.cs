using System.IO.Compression;
using System.Text.RegularExpressions;
using Opticloud.Core.Config;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Space;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;
using Opticloud.Core.Zones;

namespace Opticloud.Core.Rules;

/// <summary>
/// Reglas para las bandejas de entrada (Descargas, Escritorio). MODO SIMULACIÓN: solo produce un Plan.
/// Lee metadatos, el índice de los .zip (nombres y tamaños, sin extraer) y hashes para copias "(1)".
/// </summary>
public sealed class InboxRulesEngine
{
    public static readonly HashSet<string> DocExt = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".doc", ".docx", ".ppt", ".pptx", ".xls", ".xlsx", ".odt", ".pbix", ".ipynb" };
    public static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".mov", ".avi" };
    public static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".heic" };
    public static readonly HashSet<string> InstallerExt = new(StringComparer.OrdinalIgnoreCase) { ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle" };
    public static readonly HashSet<string> SkipExt = new(StringComparer.OrdinalIgnoreCase) { ".lnk", ".url", ".ini" };

    private static readonly HashSet<string> InstallerNoise = new(StringComparer.OrdinalIgnoreCase)
        { "setup", "installer", "install", "x64", "x86", "amd64", "arm64", "win", "win64", "win32", "windows", "bit", "full", "offline", "online", "latest", "release", "portable", "user", "stable", "system", "web" };
    private static readonly HashSet<string> KeywordStop = new(StringComparer.OrdinalIgnoreCase)
        { "para", "con", "del", "las", "los", "una", "unos", "sobre", "semestre", "montalvo" };

    private readonly OrdenConfig _cfg;
    private readonly ZoneGuard _zones;
    private readonly IInstalledProgramsSource _programs;
    private readonly IReadOnlyCollection<ReaperUnit> _units;
    private readonly HashSet<string> _pinned;
    private readonly Func<bool> _isReaperRunning;

    public InboxRulesEngine(OrdenConfig cfg, ZoneGuard zones, IInstalledProgramsSource programs,
        IReadOnlyCollection<ReaperUnit> reaperUnits, Func<bool> isReaperRunning)
    {
        _cfg = cfg;
        _zones = zones;
        _programs = programs;
        _units = reaperUnits;
        _pinned = ReaperAnalyzer.PinnedFiles(reaperUnits);
        _isReaperRunning = isReaperRunning;
    }

    public Plan Simulate(string inbox)
    {
        inbox = PathUtil.Normalize(inbox);
        var plan = new Plan($"Bandeja de entrada: {inbox}");
        if (!Directory.Exists(inbox)) { plan.Notes.Add("La carpeta no existe."); return plan; }

        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reaperOpen = _isReaperRunning();
        if (reaperOpen) plan.Notes.Add("REAPER está abierto: no se analizan audios ni proyectos de música.");
        var materias = LoadMaterias();
        int unconfirmedInstallers = 0;

        var entries = new DirectoryInfo(inbox).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true }).ToList();
        var zipHandled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var path = PathUtil.Normalize(e.FullName);
            if (_zones.IsProtected(path, out var why)) { plan.Notes.Add($"{e.Name}: zona protegida ({why})."); continue; }
            if (PathUtil.IsCloudOnly(e.Attributes)) { plan.Notes.Add($"{e.Name}: solo está en la nube; no se toca para no forzar la descarga."); continue; }

            if (e is DirectoryInfo dir)
            {
                var unit = ReaperAnalyzer.UnitContaining(_units, path);
                if (unit != null || _units.Any(u => !u.IsLoose && PathUtil.IsUnder(u.Folder, path)))
                    plan.Actions.Add(new ProposedAction(ActionKind.Flag, path, null, "inbox.reaper-folder",
                        "Contiene un proyecto REAPER: se movería completo, nunca por partes. Revísalo a mano.", Risk.Alto, true, 0));
                continue; // otras carpetas: solo se usan para detectar zips ya extraídos
            }

            var file = (FileInfo)e;
            var ext = file.Extension;
            if (SkipExt.Contains(ext)) continue;

            // 1) Usado por un proyecto REAPER: nunca se mueve suelto.
            if (_pinned.Contains(path))
            {
                var owners = _units.Where(u => u.ReferencedFiles.Contains(path)).SelectMany(u => u.RppFiles).Select(Path.GetFileName).Distinct();
                plan.Actions.Add(new ProposedAction(ActionKind.Flag, path, null, "inbox.reaper-pinned",
                    $"Lo usa el proyecto {string.Join(", ", owners)}. No se mueve. {ReaperAnalyzer.Recommendation}", Risk.Alto, true, file.Length));
                continue;
            }

            // 2) Instalador ya usado.
            if (InstallerExt.Contains(ext))
            {
                var match = MatchInstalled(file.Name);
                if (match != null)
                    plan.Actions.Add(new ProposedAction(ActionKind.Quarantine, path, null, "inbox.installer-used",
                        $"\"{match.Value.Program.Name}\" ya está instalado{(match.Value.SameVersion ? " (misma versión)" : match.Value.Program.Version is { } v ? $" (versión {v})" : "")}",
                        Risk.Bajo, true, file.Length, "Si necesitas reinstalar, tendrías que descargarlo de nuevo."));
                else unconfirmedInstallers++;
                continue;
            }

            // 3) Zip ya extraído al lado.
            if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var z = CheckZipExtracted(file);
                if (z != null)
                {
                    zipHandled.Add(path);
                    plan.Actions.Add(new ProposedAction(ActionKind.Quarantine, path, null, "inbox.zip-extracted",
                        $"Ya está extraído en \"{Path.GetFileName(z.Value.Folder)}\" ({z.Value.Matched}/{z.Value.Total} archivos coinciden en nombre y tamaño)",
                        Risk.Bajo, true, file.Length, "La carpeta extraída se queda."));
                    continue;
                }
            }

            // 4) Copia "nombre (1).ext" idéntica al original.
            var original = FindOriginalOfCopy(file);
            if (original != null)
            {
                plan.Actions.Add(new ProposedAction(ActionKind.Quarantine, path, null, "inbox.copy-duplicate",
                    $"Copia idéntica (mismo hash) de \"{Path.GetFileName(original)}\"", Risk.Bajo, true, file.Length));
                continue;
            }

            // 5) Audio suelto.
            if (ReaperAnalyzer.AudioExtensions.Contains(ext))
            {
                if (reaperOpen) continue;
                AddMove(plan, reserved, path, Expand(_cfg.DestinoAudio), "inbox.audio",
                    "Audio que no usa ningún proyecto REAPER", Risk.Bajo, file.Length);
                continue;
            }

            // 6) Documentos de la U.
            if (DocExt.Contains(ext))
            {
                var (materia, hits) = GuessMateria(file.Name, materias);
                var isDeliverable = Words(file.Name).Any(w => _cfg.PalabrasEntrega.Contains(w, StringComparer.OrdinalIgnoreCase)
                                                              || _cfg.PalabrasEntrega.Any(p => w.StartsWith(p, StringComparison.OrdinalIgnoreCase) && w.Length <= p.Length + 2));
                var semester = Path.Combine(Expand(_cfg.CarpetaUniversidad), _cfg.SemestreActual);
                if (materia != null)
                    AddMove(plan, reserved, path, Path.Combine(semester, materia), "inbox.uni-subject",
                        $"Parece de {materia} (coincide: {string.Join(", ", hits)})", Risk.Medio, file.Length);
                else if (isDeliverable)
                    AddMove(plan, reserved, path, Path.Combine(semester, "_Por clasificar"), "inbox.uni-unknown",
                        "Parece una entrega de la U, pero no sé de qué materia", Risk.Medio, file.Length);
                continue;
            }

            // 7) Vídeos e imágenes.
            if (VideoExt.Contains(ext))
                AddMove(plan, reserved, path, Expand(_cfg.DestinoVideos), "inbox.video", "Vídeo", Risk.Bajo, file.Length);
            else if (ImageExt.Contains(ext))
                AddMove(plan, reserved, path, Expand(_cfg.DestinoImagenes), "inbox.image", "Imagen", Risk.Bajo, file.Length);
        }

        if (unconfirmedInstallers > 0)
            plan.Notes.Add($"{unconfirmedInstallers} instalador(es) sin confirmar que estén instalados: no se propone nada.");
        return plan;
    }

    private void AddMove(Plan plan, HashSet<string> reserved, string source, string destDir, string rule, string reason, Risk risk, long size)
    {
        var dest = Path.Combine(destDir, Path.GetFileName(source));
        if (_zones.IsReadOnly(dest, out var why)) { plan.Notes.Add($"{Path.GetFileName(source)}: el destino está en zona protegida ({why})."); return; }
        var free = PathUtil.FindFreeName(dest, reserved);
        reserved.Add(free);
        var renamed = !free.Equals(dest, StringComparison.OrdinalIgnoreCase);
        var newFolder = !Directory.Exists(destDir);
        plan.Actions.Add(new ProposedAction(ActionKind.Move, source, free, rule,
            reason + (renamed ? " — ya existe uno con ese nombre en el destino, se renombra" : "") + (newFolder ? " — se creará la carpeta" : ""),
            risk, true, size));
    }

    private static string Expand(string p) => PathUtil.Normalize(p);

    // ---------- Instaladores ----------

    public (InstalledProgram Program, bool SameVersion)? MatchInstalled(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var version = Regex.Match(stem, @"\d+(\.\d+)+").Value;
        var tokens = Regex.Matches(PathUtil.Fold(stem), "[a-z]+").Select(m => m.Value)
            .Where(t => t.Length >= 2 && !InstallerNoise.Contains(t)).Distinct().ToList();
        if (tokens.Count == 0 || tokens.Sum(t => t.Length) < 3) return null;

        foreach (var p in _programs.GetAll())
        {
            var norm = Regex.Replace(PathUtil.Fold(p.Name), "[^a-z0-9]", "");
            if (tokens.All(t => norm.Contains(t)))
                return (p, version.Length > 0 && p.Version != null && p.Version.StartsWith(version, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    // ---------- Zips ----------

    private static (string Folder, int Matched, int Total)? CheckZipExtracted(FileInfo zip)
    {
        var dir = zip.DirectoryName!;
        var stem = Path.GetFileNameWithoutExtension(zip.Name);
        var stemNoCopy = Regex.Replace(stem, @"\s\(\d+\)$", "");
        foreach (var name in new[] { stem, stemNoCopy }.Distinct())
        {
            var folder = Path.Combine(dir, name);
            if (!Directory.Exists(folder)) continue;
            try
            {
                using var archive = ZipFile.OpenRead(zip.FullName); // solo el índice central; no se extrae nada
                var files = archive.Entries.Where(en => en.Name.Length > 0).ToList(); // las carpetas tienen Name vacío
                if (files.Count == 0) continue;
                int matched = 0;
                foreach (var en in files)
                {
                    var rel = en.FullName.Replace('/', '\\');
                    var slash = rel.IndexOf('\\');
                    var candidates = slash > 0 ? new[] { Path.Combine(folder, rel), Path.Combine(folder, rel[(slash + 1)..]) } : [Path.Combine(folder, rel)];
                    if (candidates.Any(c => File.Exists(c) && new FileInfo(c).Length == en.Length)) matched++;
                }
                if (matched >= Math.Ceiling(files.Count * 0.95)) return (folder, matched, files.Count);
            }
            catch (InvalidDataException) { }
            catch (IOException) { }
        }
        return null;
    }

    // ---------- Copias "(1)" ----------

    private static string? FindOriginalOfCopy(FileInfo f)
    {
        var m = Regex.Match(Path.GetFileNameWithoutExtension(f.Name), @"^(.*)\s\(\d+\)$");
        if (!m.Success) return null;
        var orig = Path.Combine(f.DirectoryName!, m.Groups[1].Value + f.Extension);
        if (!File.Exists(orig) || new FileInfo(orig).Length != f.Length) return null;
        try { return DuplicateFinder.FullHash(orig) == DuplicateFinder.FullHash(f.FullName) ? orig : null; }
        catch (IOException) { return null; }
    }

    // ---------- Materias ----------

    private Dictionary<string, HashSet<string>> LoadMaterias() => LoadMaterias(_cfg);

    internal static Dictionary<string, HashSet<string>> LoadMaterias(OrdenConfig _cfg)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var semester = Path.Combine(Expand(_cfg.CarpetaUniversidad), _cfg.SemestreActual);
        if (Directory.Exists(semester))
            foreach (var d in Directory.EnumerateDirectories(semester))
            {
                var name = Path.GetFileName(d);
                if (name.StartsWith('_')) continue;
                result[name] = new HashSet<string>(Words(name).Where(w => w.Length >= 4 && !KeywordStop.Contains(w)), StringComparer.OrdinalIgnoreCase);
            }
        foreach (var (materia, words) in _cfg.PalabrasClave)
        {
            if (!result.TryGetValue(materia, out var set)) result[materia] = set = new(StringComparer.OrdinalIgnoreCase);
            foreach (var w in words) set.Add(PathUtil.Fold(w));
        }
        return result;
    }

    internal static (string? Materia, List<string> Hits) GuessMateria(string fileName, Dictionary<string, HashSet<string>> materias)
    {
        var words = Words(Path.GetFileNameWithoutExtension(fileName)).ToList();
        var scored = materias.Select(kv => (kv.Key, Hits: kv.Value.Where(k => words.Any(w => w == k || (k.Length >= 5 && w.StartsWith(k)))).ToList()))
            .Where(x => x.Hits.Count > 0).OrderByDescending(x => x.Hits.Count).ToList();
        if (scored.Count == 0) return (null, []);
        if (scored.Count > 1 && scored[0].Hits.Count == scored[1].Hits.Count) return (null, []); // empate: no adivino
        return (scored[0].Key, scored[0].Hits);
    }

    internal static IEnumerable<string> Words(string s) => Regex.Matches(PathUtil.Fold(s), "[a-z]+").Select(m => m.Value);
}
