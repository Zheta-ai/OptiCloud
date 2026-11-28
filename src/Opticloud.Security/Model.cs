namespace Opticloud.Security;

public enum AlertLevel { Info, Revisar, Urgente }

public enum FalsePositive { Baja, Media, Alta }

public sealed record MitreRef(string Id, string Name);

/// <summary>
/// Una alerta en español claro: qué vio, dónde, por qué es raro, probabilidad de falso positivo y qué hacer.
/// </summary>
public sealed record Alert(
    string DetectorId,
    AlertLevel Level,
    string Title,
    string What,
    string Where,
    string WhyOdd,
    FalsePositive FalsePositive,
    string Recommendation,
    MitreRef? Mitre,
    string TechLine,
    string DedupKey,
    string? SubjectPath = null,
    string? Signer = null)
{
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;

    public string Render(bool learningMode)
    {
        var s = $"[{Level}] {Title}\n  Qué: {What}\n  Dónde: {Where}\n  Por qué es raro: {WhyOdd}\n" +
                $"  Falso positivo: probabilidad {FalsePositive.ToString().ToLowerInvariant()}\n  Recomendación: {Recommendation}";
        if (learningMode)
            s += $"\n  Técnico: {TechLine}" + (Mitre != null ? $"\n  MITRE ATT&CK: {Mitre.Id} — {Mitre.Name}" : "");
        return s;
    }
}

/// <summary>Elemento de persistencia (lo que hace que algo arranque solo).</summary>
public sealed record PersistenceItem(string Kind, string Key, string Value, string? TargetPath, string Display);

/// <summary>Resultado de una revisión completa. Siempre dice qué cubrió y qué no.</summary>
public sealed class SecurityReport
{
    public List<Alert> Alerts { get; } = [];
    public List<string> Covered { get; } = [];
    public List<string> NotCovered { get; } = [];
    public List<string> Errors { get; } = [];

    public bool NothingOdd => !Alerts.Any(a => a.Level >= AlertLevel.Revisar);

    public string Summary() =>
        (NothingOdd ? "No encontré nada raro en lo que reviso." : $"Encontré {Alerts.Count(a => a.Level == AlertLevel.Urgente)} urgente(s) y {Alerts.Count(a => a.Level == AlertLevel.Revisar)} para revisar.")
        + "\nRevisé: " + string.Join("; ", Covered)
        + "\nNo cubro: " + string.Join("; ", NotCovered)
        + "\nOpticloud no reemplaza al antivirus: lo complementa.";
}

/// <summary>Técnicas MITRE ATT&CK usadas, verificadas en attack.mitre.org (ATT&CK v20.1) el 2026-11-28.</summary>
public static class Mitre
{
    public static readonly MitreRef RunKeys = new("T1547.001", "Registry Run Keys / Startup Folder");
    public static readonly MitreRef ScheduledTask = new("T1053.005", "Scheduled Task");
    public static readonly MitreRef WindowsService = new("T1543.003", "Windows Service");
    public static readonly MitreRef WmiSubscription = new("T1546.003", "Windows Management Instrumentation Event Subscription");
    public static readonly MitreRef Ifeo = new("T1546.012", "Image File Execution Options Injection");
    public static readonly MitreRef MatchLegitName = new("T1036.005", "Match Legitimate Resource Name or Location");
    public static readonly MitreRef ComputeHijacking = new("T1496.001", "Compute Hijacking");
    public static readonly MitreRef PowerShell = new("T1059.001", "PowerShell");
    public static readonly MitreRef CommandObfuscation = new("T1027.010", "Command Obfuscation");
    public static readonly MitreRef HiddenWindow = new("T1564.003", "Hidden Window");
    public static readonly MitreRef MaliciousFile = new("T1204.002", "Malicious File");
    public static readonly MitreRef BrowserExtensions = new("T1176.001", "Browser Extensions");
    // Nota: en ATT&CK v20 la antigua T1562.001 redirige a T1685 (táctica "Defense Impairment").
    public static readonly MitreRef DisableTools = new("T1685", "Disable or Modify Tools");
    public static readonly MitreRef LocalAccount = new("T1136.001", "Local Account");
    public static readonly MitreRef BruteForce = new("T1110", "Brute Force");
    public static readonly MitreRef Proxy = new("T1090", "Proxy");
}
