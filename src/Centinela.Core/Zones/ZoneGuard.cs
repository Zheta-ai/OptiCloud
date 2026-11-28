using System.Text.Json;
using System.Text.RegularExpressions;
using Centinela.Core.Config;
using Centinela.Core.Util;

namespace Centinela.Core.Zones;

/// <summary>
/// Decide si una ruta está en una zona de solo lectura (analizar y reportar, nunca mover ni borrar)
/// o en una carpeta marcada como "no mover". Siempre resuelve enlaces antes de decidir.
/// </summary>
public sealed class ZoneGuard
{
    private readonly List<(string Root, string Reason)> _readOnly = [];
    private readonly List<string> _noMove = [];

    public ZoneGuard(IEnumerable<(string Root, string Reason)> readOnly, IEnumerable<string> noMove)
    {
        foreach (var (root, reason) in readOnly)
            if (!string.IsNullOrWhiteSpace(root)) _readOnly.Add((PathUtil.Normalize(root), reason));
        foreach (var n in noMove)
            if (!string.IsNullOrWhiteSpace(n)) _noMove.Add(PathUtil.Normalize(n));
    }

    public IReadOnlyList<(string Root, string Reason)> ReadOnlyRoots => _readOnly;

    /// <summary>Zonas por defecto de la PC real + las de la configuración.</summary>
    public static ZoneGuard CreateDefault(CentinelaConfig cfg, string appDir, string? dataDir = null)
    {
        var ro = new List<(string, string)>
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Windows"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Program Files"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Program Files (x86)"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ProgramData"),
            (appDir, "carpeta de Centinela"),
        };
        if (dataDir != null) ro.Add((dataDir, "datos de Centinela"));
        foreach (var g in GameLibraryLocator.FindLibraries()) ro.Add((g, "biblioteca de juegos"));
        foreach (var g in cfg.ModoSilencio.CarpetasJuegos) ro.Add((g, "carpeta de juegos"));
        foreach (var z in cfg.Zonas.SoloLecturaExtra) ro.Add((z, "zona de solo lectura (config)"));
        return new ZoneGuard(ro, cfg.Zonas.NoMover);
    }

    public bool IsReadOnly(string path, out string reason)
    {
        string resolved;
        try { resolved = PathUtil.ResolveLinks(path); }
        catch (Exception ex) { reason = "no pude resolver la ruta: " + ex.Message; return true; }

        foreach (var (root, why) in _readOnly)
        {
            if (PathUtil.IsUnder(resolved, root)) { reason = why; return true; }
        }
        reason = string.Empty;
        return false;
    }

    /// <summary>True si no se debe mover/borrar (solo lectura o "no mover").</summary>
    public bool IsProtected(string path, out string reason)
    {
        if (IsReadOnly(path, out reason)) return true;
        var resolved = PathUtil.ResolveLinks(path);
        foreach (var n in _noMove)
            if (PathUtil.IsUnder(resolved, n)) { reason = "carpeta de programa/partidas guardadas (no mover)"; return true; }
        reason = string.Empty;
        return false;
    }
}

/// <summary>Encuentra bibliotecas de Steam y Epic leyendo sus archivos de configuración (solo lectura).</summary>
public static class GameLibraryLocator
{
    public static IEnumerable<string> FindLibraries()
    {
        var result = new List<string>();
        var steamVdf = @"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf";
        try
        {
            if (File.Exists(steamVdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(steamVdf), "\"path\"\\s+\"([^\"]+)\""))
                    result.Add(Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps"));
        }
        catch { /* sin datos de Steam */ }

        var epicDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
        try
        {
            if (Directory.Exists(epicDir))
                foreach (var item in Directory.EnumerateFiles(epicDir, "*.item"))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(item));
                    if (doc.RootElement.TryGetProperty("InstallLocation", out var loc) && loc.GetString() is { Length: > 0 } s)
                        result.Add(s);
                }
        }
        catch { /* sin datos de Epic */ }
        return result;
    }
}
