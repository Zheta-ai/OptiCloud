using System.Runtime.InteropServices;
using Opticloud.Core.Config;
using Opticloud.Core.Util;

namespace Opticloud.Core.Sys;

public sealed record QuietState(bool Quiet, string? Reason)
{
    public static readonly QuietState Off = new(false, null);
}

/// <summary>
/// Modo silencio: REAPER, directo (OBS, TikTok LIVE Studio, veadotube), un juego o cualquier app a pantalla completa.
/// Mientras está activo se pausa todo el trabajo pesado y solo se notifica lo Urgente.
/// </summary>
public sealed class QuietModeDetector(ModoSilencioConfig cfg)
{
    private readonly HashSet<string> _procs = new(cfg.Procesos, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _exceptions = new(cfg.Excepciones, StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _gameDirs = cfg.CarpetasJuegos.Select(PathUtil.Normalize).ToList();

    /// <summary>
    /// Decide con datos ya obtenidos (así se puede probar sin procesos reales).
    /// Los procesos de la lista (REAPER, OBS...) cuentan con solo estar abiertos. Un juego cuenta solo si su ventana
    /// está en primer plano: muchas apps de Steam corren de fondo (Wallpaper Engine, Bongo Cat, Crosshair X...)
    /// y no deben dejar a Opticloud en silencio permanente.
    /// </summary>
    public QuietState Evaluate(IEnumerable<(string Name, string? Path)> processes, UserNotificationState screen, string? foregroundPath = null)
    {
        foreach (var (name, _) in processes)
            if (_procs.Contains(name)) return new(true, Friendly(name));
        if (foregroundPath != null)
        {
            var fgName = Path.GetFileName(foregroundPath);
            if (!_exceptions.Contains(fgName) && _gameDirs.Any(g => PathUtil.IsUnder(foregroundPath, g)))
                return new(true, $"jugando ({Path.GetFileNameWithoutExtension(fgName)})");
        }
        return screen switch
        {
            UserNotificationState.RunningD3DFullScreen => new(true, "juego a pantalla completa"),
            UserNotificationState.Busy => new(true, "app a pantalla completa"),
            UserNotificationState.PresentationMode => new(true, "modo presentación"),
            _ => QuietState.Off,
        };
    }

    private static string Friendly(string exe) => exe.ToLowerInvariant() switch
    {
        "reaper.exe" => "REAPER abierto",
        "obs64.exe" or "obs32.exe" => "OBS abierto (directo/grabación)",
        "tiktok live studio.exe" => "TikTok LIVE Studio abierto",
        _ => Path.GetFileNameWithoutExtension(exe) + " abierto",
    };

    // ---------------- Estado de notificaciones de Windows (pantalla completa) ----------------

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out UserNotificationState state);

    public static UserNotificationState ScreenState() =>
        SHQueryUserNotificationState(out var s) == 0 ? s : UserNotificationState.AcceptsNotifications;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, char[] buf, ref uint size);

    /// <summary>Ruta del ejecutable de la ventana en primer plano (null si no se puede saber).</summary>
    public static string? ForegroundProcessPath()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        var h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var buf = new char[1024];
            uint size = (uint)buf.Length;
            return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, (int)size) : null;
        }
        finally { CloseHandle(h); }
    }
}

public enum UserNotificationState
{
    NotPresent = 1, Busy = 2, RunningD3DFullScreen = 3, PresentationMode = 4, AcceptsNotifications = 5, QuietTime = 6, App = 7,
}
