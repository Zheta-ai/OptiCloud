using System.Text.RegularExpressions;
using Opticloud.Core.Config;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;
using Opticloud.Core.Zones;

namespace Opticloud.Core.Rules;

/// <summary>
/// "Ordenar Escritorio" (MODO SIMULACIÓN): accesos directos a Escritorio\Juegos o Escritorio\Apps,
/// fotos a Imágenes, vídeos a Vídeos, carpetas solo de fotos/vídeos completas, y el resto con las reglas de bandeja.
/// </summary>
public sealed class DesktopOrganizer(OrdenConfig cfg, ZoneGuard zones, IInstalledProgramsSource programs,
    IReadOnlyCollection<ReaperUnit> units, Func<bool> reaperRunning, IReadOnlyList<string> gameDirs, Func<string, string?>? shortcutTarget = null)
{
    public const string GamesFolder = "Juegos";
    public const string AppsFolder = "Apps";
    private static readonly Regex GameUrl = new(@"^\s*URL\s*=\s*(steam|com\.epicgames\.launcher|riotclient|uplay|origin2?|battlenet|gog(galaxy)?)://", RegexOptions.IgnoreCase | RegexOptions.Multiline);

    public Plan Simulate(string desktop)
    {
        desktop = PathUtil.Normalize(desktop);
        // Base: las mismas reglas que Descargas (imágenes, vídeos, audios, U, instaladores, zips, copias).
        var plan = new InboxRulesEngine(cfg, zones, programs, units, reaperRunning).Simulate(desktop);
        var result = new Plan("Ordenar Escritorio");
        result.Actions.AddRange(plan.Actions);
        result.Notes.AddRange(plan.Notes);
        var reserved = new HashSet<string>(result.Actions.Where(a => a.Destination != null).Select(a => a.Destination!), StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(desktop)) return result;

        foreach (var e in new DirectoryInfo(desktop).EnumerateFileSystemInfos())
        {
            var path = PathUtil.Normalize(e.FullName);
            if (zones.IsProtected(path, out _) || (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;

            if (e is FileInfo f && f.Extension.ToLowerInvariant() is ".lnk" or ".url")
            {
                if (Path.GetFileNameWithoutExtension(f.Name).Equals("Opticloud", StringComparison.OrdinalIgnoreCase)) continue; // su propio acceso se queda
                var isGame = IsGameShortcut(f);
                var dest = Path.Combine(desktop, isGame ? GamesFolder : AppsFolder, f.Name);
                Add(result, reserved, path, dest, "escritorio.acceso", isGame ? "Acceso directo de un juego" : "Acceso directo de una app", f.Length);
            }
            else if (e is DirectoryInfo d && d.Name is not (GamesFolder or AppsFolder))
            {
                if (units.Any(u => PathUtil.IsUnder(u.Folder, path) || PathUtil.IsUnder(path, u.Folder))) continue; // proyectos REAPER: se manejan aparte
                var files = SafeFiles(d);
                if (files.Count == 0) continue;
                var target = files.All(x => InboxRulesEngine.VideoExt.Contains(x.Extension)) ? cfg.DestinoVideos
                           : files.All(x => InboxRulesEngine.ImageExt.Contains(x.Extension)) ? cfg.DestinoImagenes
                           : null;
                if (target == null) continue;
                Add(result, reserved, path, Path.Combine(PathUtil.Normalize(target), d.Name), "escritorio.carpeta-medios",
                    $"Carpeta con solo {(target == cfg.DestinoVideos ? "vídeos" : "fotos")} ({files.Count})", files.Sum(x => x.Length));
            }
        }
        return result;
    }

    // Nombres conocidos: pesan más que la carpeta (Steam también distribuye apps; muchos juegos no viven en Steam/Epic/Riot).
    private static readonly string[] KnownApps = ["obs studio", "wallpaper engine", "lossless scaling", "crosshair x", "bongo cat", "roblox studio", "discord",
        "visual studio", "thunderstore", "filmora", "moises", "stacher", "veadotube", "crystaldisk", "packet tracer", "reaper", "opticloud"];
    private static readonly string[] KnownGames = ["roblox player", "osu", "bloodborne", "nfs", "need for speed", "minecraft", "amped", "fortnite", "valorant", "league of legends", "teamfight"];

    private static bool NameIn(string name, string[] list)
    {
        var n = PathUtil.Fold(Path.GetFileNameWithoutExtension(name));
        return list.Any(k => Regex.IsMatch(n, $@"(^|[^a-z0-9]){Regex.Escape(k)}([^a-z0-9]|$)"));
    }

    private bool IsGameShortcut(FileInfo f)
    {
        if (NameIn(f.Name, KnownApps)) return false;
        if (NameIn(f.Name, KnownGames)) return true;
        if (f.Extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
        {
            try { return GameUrl.IsMatch(File.ReadAllText(f.FullName)); } catch { return false; }
        }
        var target = (shortcutTarget ?? ReadLnkTarget)(f.FullName);
        return target != null && (gameDirs.Any(g => PathUtil.IsUnder(target, g))
            || Regex.IsMatch(target, @"\\(EA GAMES|Games|Juegos|Ubisoft Game Launcher|GOG Galaxy\\Games)\\", RegexOptions.IgnoreCase));
    }

    private static string? ReadLnkTarget(string lnk)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return null;
            dynamic shell = Activator.CreateInstance(t)!;
            try { return (string)shell.CreateShortcut(lnk).TargetPath; }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
        catch { return null; }
    }

    private static List<FileInfo> SafeFiles(DirectoryInfo d)
    {
        try { return d.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Where(x => !x.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)).ToList(); }
        catch { return []; }
    }

    private void Add(Plan plan, HashSet<string> reserved, string source, string dest, string rule, string reason, long size)
    {
        if (zones.IsReadOnly(dest, out var why)) { plan.Notes.Add($"{Path.GetFileName(source)}: destino protegido ({why})."); return; }
        var final = PathUtil.FindFreeName(dest, reserved);
        reserved.Add(final);
        plan.Actions.Add(new ProposedAction(ActionKind.Move, source, final, rule, reason, Risk.Bajo, true, size));
    }
}
