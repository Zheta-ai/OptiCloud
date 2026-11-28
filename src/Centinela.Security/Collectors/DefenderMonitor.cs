using System.Diagnostics;

namespace Centinela.Security.Collectors;

public sealed record DefenderStatus(
    bool Available, bool AntivirusEnabled, bool RealTime, bool Behavior, bool Ioav, bool TamperProtected,
    int SignatureAgeDays, DateTime? SignaturesUpdated, DateTime? LastQuickScan, DateTime? LastFullScan, string AmMode, string? Error);

public sealed record DefenderDetection(string ThreatId, DateTime? When, string Resources, bool ActionSuccess);

/// <summary>Estado de Microsoft Defender vía WMI (root\Microsoft\Windows\Defender), legible sin admin.</summary>
public static class DefenderMonitor
{
    public static DefenderStatus GetStatus()
    {
        try
        {
            dynamic svc = Connect();
            foreach (dynamic s in svc.ExecQuery("SELECT * FROM MSFT_MpComputerStatus"))
            {
                bool B(string n) { try { return (bool)s.Properties_.Item(n).Value; } catch { return false; } }
                int I(string n) { try { return Convert.ToInt32(s.Properties_.Item(n).Value); } catch { return -1; } }
                DateTime? D(string n) { try { return ParseCim(Convert.ToString(s.Properties_.Item(n).Value)); } catch { return null; } }
                string Str(string n) { try { return Convert.ToString(s.Properties_.Item(n).Value) ?? ""; } catch { return ""; } }
                return new DefenderStatus(true, B("AntivirusEnabled"), B("RealTimeProtectionEnabled"), B("BehaviorMonitorEnabled"),
                    B("IoavProtectionEnabled"), B("IsTamperProtected"), I("AntivirusSignatureAge"), D("AntivirusSignatureLastUpdated"),
                    D("QuickScanEndTime"), D("FullScanEndTime"), Str("AMRunningMode"), null);
            }
            return Unavailable("MSFT_MpComputerStatus vacío");
        }
        catch (Exception ex) { return Unavailable(ex.Message); }
    }

    public static List<DefenderDetection> GetDetections(List<string> errors)
    {
        var list = new List<DefenderDetection>();
        try
        {
            dynamic svc = Connect();
            foreach (dynamic d in svc.ExecQuery("SELECT * FROM MSFT_MpThreatDetection"))
            {
                string id = Convert.ToString(d.Properties_.Item("DetectionID").Value) ?? Convert.ToString(d.Properties_.Item("ThreatID").Value) ?? "?";
                DateTime? when = null;
                try { when = ParseCim(Convert.ToString(d.Properties_.Item("InitialDetectionTime").Value)); } catch { }
                string res = "";
                try { if (d.Properties_.Item("Resources").Value is object[] arr) res = string.Join("; ", arr); } catch { }
                bool ok = false;
                try { ok = (bool)d.Properties_.Item("ActionSuccess").Value; } catch { }
                list.Add(new DefenderDetection(id, when, res, ok));
            }
        }
        catch (Exception ex) { errors.Add("Detecciones de Defender: " + ex.Message); }
        return list;
    }

    private static dynamic Connect()
    {
        var t = Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!;
        dynamic locator = Activator.CreateInstance(t)!;
        return locator.ConnectServer(".", @"root\Microsoft\Windows\Defender");
    }

    private static DefenderStatus Unavailable(string err) => new(false, false, false, false, false, false, -1, null, null, null, "", err);

    private static DateTime? ParseCim(string? s)
    {
        // Formato CIM: yyyymmddHHMMSS.mmmmmm+UUU
        if (string.IsNullOrEmpty(s) || s.Length < 14) return null;
        if (!DateTime.TryParseExact(s[..14], "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.AssumeUniversal, out var dt)) return null;
        if (s.Length >= 25 && int.TryParse(s[21..25], out var offsetMin)) dt = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified).AddMinutes(-offsetMin);
        return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
    }

    /// <summary>Ruta de MpCmdRun.exe (la plataforma más reciente o la de Program Files).</summary>
    public static string? FindMpCmdRun()
    {
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows Defender\Platform");
        try
        {
            if (Directory.Exists(platform))
            {
                var latest = Directory.EnumerateDirectories(platform)
                    .Select(d => (d, v: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
                    .Where(x => x.v != null && File.Exists(Path.Combine(x.d, "MpCmdRun.exe")))
                    .OrderByDescending(x => x.v).FirstOrDefault();
                if (latest.d != null) return Path.Combine(latest.d, "MpCmdRun.exe");
            }
        }
        catch { }
        var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Windows Defender\MpCmdRun.exe");
        return File.Exists(pf) ? pf : null;
    }

    /// <summary>
    /// "Analizar con Defender" un archivo o carpeta. La ruta va como argumento separado (sin armar cadenas: sin inyección).
    /// -DisableRemediation: solo informa; si encuentra algo, Defender lo reporta y tú decides.
    /// </summary>
    public static ProcessStartInfo BuildScan(string target, string mpCmdRun)
    {
        var full = Path.GetFullPath(target);
        var psi = new ProcessStartInfo(mpCmdRun) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-Scan", "-ScanType", "3", "-File", full, "-DisableRemediation" }) psi.ArgumentList.Add(a);
        return psi;
    }

    public static (int ExitCode, string Output) Scan(string target, TimeSpan timeout)
    {
        var exe = FindMpCmdRun() ?? throw new FileNotFoundException("No encontré MpCmdRun.exe");
        using var p = Process.Start(BuildScan(target, exe))!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(timeout)) { try { p.Kill(); } catch { } return (-1, "Tiempo agotado"); }
        return (p.ExitCode, outTask.Result.Trim());
    }
}
