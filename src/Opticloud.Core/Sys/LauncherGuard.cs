using System.Diagnostics;

namespace Opticloud.Core.Sys;

/// <summary>
/// Launchers que bloquean su propio desinstalador mientras están abiertos (p. ej. el cliente de Riot).
/// Solo se cierran con la aprobación explícita de Seba y nunca se tocan servicios del sistema
/// (Vanguard, el antitrampas de Riot, no está en la lista).
/// </summary>
public static class LauncherGuard
{
    private sealed record Launcher(string Name, string UninstallerExe, string[] Processes);

    private static readonly Launcher[] Known =
    [
        new("el cliente de Riot", "RiotClientServices.exe",
            ["RiotClientServices", "RiotClientUx", "RiotClientUxRender", "Riot Client", "RiotClientCrashHandler",
             "LeagueClient", "LeagueClientUx", "LeagueClientUxRender", "League of Legends", "VALORANT", "VALORANT-Win64-Shipping"]),
    ];

    /// <summary>Si el desinstalador pertenece a un launcher que está abierto, devuelve su nombre y los procesos que lo bloquean.</summary>
    public static (string Launcher, List<string> Processes)? Blocking(string uninstallCommand)
    {
        foreach (var l in Known)
        {
            if (!uninstallCommand.Contains(l.UninstallerExe, StringComparison.OrdinalIgnoreCase)) continue;
            var running = l.Processes.Where(p => { var ps = Process.GetProcessesByName(p); var any = ps.Length > 0; foreach (var x in ps) x.Dispose(); return any; }).ToList();
            return running.Count > 0 ? (l.Name, running) : null;
        }
        return null;
    }

    /// <summary>Cierra esos procesos: primero amablemente (cerrar ventana) y, si siguen vivos a los 8 s, los termina.</summary>
    public static int Close(IEnumerable<string> processNames)
    {
        var procs = processNames.SelectMany(Process.GetProcessesByName).ToList();
        foreach (var p in procs) { try { p.CloseMainWindow(); } catch { } }
        var deadline = DateTime.UtcNow.AddSeconds(8);
        foreach (var p in procs)
        {
            try
            {
                var left = deadline - DateTime.UtcNow;
                if (!p.HasExited && !p.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero)) p.Kill();
            }
            catch { }
        }
        var closed = procs.Count(p => { try { return p.HasExited; } catch { return true; } });
        foreach (var p in procs) p.Dispose();
        return closed;
    }
}
