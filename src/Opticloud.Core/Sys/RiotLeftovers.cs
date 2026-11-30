using Opticloud.Core.Util;

namespace Opticloud.Core.Sys;

public sealed record Leftover(string Product, string Path, long Size, bool NeedsAdmin);

/// <summary>
/// Restos de juegos de Riot que su desinstalador deja atrás (carpeta del juego y datos en AppData).
/// ÚNICA excepción a "nunca tocar carpetas de juegos", pedida por Seba: solo Riot, solo si el juego
/// ya no figura como instalado y no está corriendo, y siempre a cuarentena (reversible).
/// </summary>
public static class RiotLeftovers
{
    private sealed record Product(string Name, string[] InstalledNames, string[] Folders, string[] LocalAppData, string[] Processes);

    private static readonly Product[] Products =
    [
        new("VALORANT", ["VALORANT"], ["VALORANT"], ["VALORANT"], ["VALORANT", "VALORANT-Win64-Shipping"]),
        new("League of Legends", ["League of Legends"], ["League of Legends", "LeagueofLegends"], [@"Riot Games\League of Legends"], ["LeagueClient", "League of Legends"]),
    ];

    public static IReadOnlyList<string> DefaultRoots()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return [@"C:\Riot Games", Path.Combine(pf, "Riot Games"), Path.Combine(pf, "Epic Games")];
    }

    public static List<Leftover> Find(IInstalledProgramsSource programs, IReadOnlyList<string>? roots = null, string? localAppData = null, Func<string, bool>? isRunning = null)
    {
        roots ??= DefaultRoots();
        localAppData ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        isRunning ??= ProcessProbe.IsRunning;
        var installed = programs.GetAll().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pfx = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) };
        var result = new List<Leftover>();
        foreach (var p in Products)
        {
            if (p.InstalledNames.Any(installed.Contains)) continue;                 // sigue instalado: no es un resto
            if (p.Processes.Any(x => isRunning(x + ".exe"))) continue;              // está corriendo: no se toca
            var paths = roots.SelectMany(r => p.Folders.Select(f => Path.Combine(r, f)))
                .Concat(p.LocalAppData.Select(d => Path.Combine(localAppData, d)));
            foreach (var path in paths.Select(PathUtil.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
                result.Add(new Leftover(p.Name, path, Actions.SafeFs.SizeOf(path), pfx.Any(x => PathUtil.IsUnder(path, x))));
        }
        return result;
    }

    /// <summary>Se vuelve a comprobar justo antes de mover (el juego pudo reinstalarse entretanto).</summary>
    public static bool IsVerifiedLeftover(string path, IInstalledProgramsSource programs, IReadOnlyList<string>? roots = null, string? localAppData = null, Func<string, bool>? isRunning = null) =>
        Find(programs, roots, localAppData, isRunning).Any(l => !l.NeedsAdmin && PathUtil.Normalize(path).Equals(l.Path, StringComparison.OrdinalIgnoreCase));
}
