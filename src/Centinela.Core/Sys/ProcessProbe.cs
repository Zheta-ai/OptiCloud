using System.Diagnostics;

namespace Centinela.Core.Sys;

/// <summary>Consultas baratas sobre procesos en ejecución (solo lectura).</summary>
public static class ProcessProbe
{
    public static bool IsRunning(string exeName)
    {
        var name = Path.GetFileNameWithoutExtension(exeName);
        var procs = Process.GetProcessesByName(name);
        var any = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return any;
    }

    public static bool IsReaperRunning() => IsRunning("reaper.exe");
}
