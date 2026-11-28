using Opticloud.Security.Native;

namespace Opticloud.Security.Detectors;

public sealed record ProcessStats(int Total, int Checked, int NotAccessible, int SignaturesVerified);

/// <summary>Reglas sobre procesos: imitación de nombres del sistema, PowerShell ofuscado, padre-hijo raro, firma y ubicación.</summary>
public sealed class ProcessAnalyzer(LocationClassifier loc, Func<string, SignatureInfo> verify, TrustList trust)
{
    private static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string Sys32 = Path.Combine(Win, "System32");
    private static readonly string SysWow = Path.Combine(Win, "SysWOW64");

    /// <summary>Nombre de proceso del sistema → carpetas donde es legítimo.</summary>
    public static readonly Dictionary<string, string[]> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["svchost.exe"] = [Sys32, SysWow], ["lsass.exe"] = [Sys32], ["csrss.exe"] = [Sys32], ["winlogon.exe"] = [Sys32],
        ["services.exe"] = [Sys32], ["smss.exe"] = [Sys32], ["wininit.exe"] = [Sys32], ["spoolsv.exe"] = [Sys32],
        ["taskhostw.exe"] = [Sys32], ["dllhost.exe"] = [Sys32, SysWow], ["conhost.exe"] = [Sys32], ["rundll32.exe"] = [Sys32, SysWow],
        ["explorer.exe"] = [Win], ["sihost.exe"] = [Sys32], ["dwm.exe"] = [Sys32], ["ctfmon.exe"] = [Sys32, SysWow],
        ["runtimebroker.exe"] = [Sys32], ["fontdrvhost.exe"] = [Sys32], ["lsaiso.exe"] = [Sys32], ["searchindexer.exe"] = [Sys32],
        ["wmiprvse.exe"] = [Path.Combine(Sys32, "wbem"), Path.Combine(SysWow, "wbem")], ["audiodg.exe"] = [Sys32],
    };

    private static readonly HashSet<string> RiskyParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "winword.exe", "excel.exe", "powerpnt.exe", "outlook.exe", "onenote.exe", "msaccess.exe", "mspub.exe", "wordpad.exe",
        "acrord32.exe", "acrobat.exe", "foxitpdfreader.exe", "sumatrapdf.exe", "brave.exe", "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe",
    };

    private static readonly HashSet<string> ShellChildren = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell.exe", "pwsh.exe", "cmd.exe", "wscript.exe", "cscript.exe", "mshta.exe", "rundll32.exe", "regsvr32.exe",
        "certutil.exe", "bitsadmin.exe", "msbuild.exe", "installutil.exe", "schtasks.exe",
    };

    public List<Alert> Evaluate(IReadOnlyList<ProcInfo> all, IEnumerable<ProcInfo> toCheck, out ProcessStats stats)
    {
        var alerts = new List<Alert>();
        var byPid = all.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First());
        int checkedCount = 0, notAccessible = 0, verified = 0;

        foreach (var p in toCheck)
        {
            if (p.Pid <= 4) continue;
            checkedCount++;
            if (!p.Accessible) notAccessible++;

            // 1) Nombre del sistema fuera de su ruta.
            if (p.Path != null && SystemNames.TryGetValue(p.Name, out var dirs))
            {
                var dir = Path.GetDirectoryName(p.Path) ?? "";
                if (!dirs.Any(d => dir.Equals(d, StringComparison.OrdinalIgnoreCase)))
                    alerts.Add(Make(p, "proc.masquerade", AlertLevel.Urgente, $"{p.Name} corriendo fuera de su carpeta normal",
                        $"Un proceso llamado {p.Name} corre desde {dir}", $"El {p.Name} real solo vive en {string.Join(" o ", dirs)}. Usar el nombre de un proceso del sistema es un disfraz clásico.",
                        FalsePositive.Baja, "No lo cierres a ciegas: analiza el archivo con Defender y abre su ubicación para ver qué es.", Mitre.MatchLegitName));
            }
            else if (p.Path != null && LooksLikeTyposquat(p.Name, out var real) && loc.Classify(p.Path) != LocationClass.Sistema)
                alerts.Add(Make(p, "proc.typosquat", AlertLevel.Revisar, $"{p.Name} se parece mucho a {real}",
                    $"Proceso {p.Name} en {p.Path}", $"El nombre difiere en una letra de {real}, un proceso de Windows.",
                    FalsePositive.Media, "Revisa qué programa es (Abrir ubicación) y analízalo con Defender.", Mitre.MatchLegitName));

            // 2) PowerShell / cmd ofuscado.
            if (p.CommandLine != null && (p.Name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
                                          || (p.Name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) && p.CommandLine.Contains("powershell", StringComparison.OrdinalIgnoreCase))))
            {
                var findings = CommandLineRules.Analyze(p.CommandLine);
                if (findings.Count > 0)
                {
                    var severe = findings.Any(f => f.Severe) || findings.Count >= 2;
                    var origin = Origin(p, byPid);
                    alerts.Add(Make(p, "proc.powershell", severe ? AlertLevel.Urgente : AlertLevel.Revisar,
                        $"PowerShell sospechoso ({string.Join(", ", findings.Select(f => f.Kind))})",
                        string.Join(". ", findings.Select(f => f.Explanation)), $"PID {p.Pid}, lanzado por {ParentName(p, byPid)} (origen: {Path.GetFileName(origin)})",
                        severe ? FalsePositive.Baja : FalsePositive.Media,
                        "Si no lo lanzaste tú ni un programa que conoces, analiza el padre con Defender y no reinicies hasta revisarlo.",
                        findings.First().Mitre,
                        // Patrón, no PID: "Es mío" sobre esta alerta silencia el mismo origen con el mismo tipo de hallazgo, nada más.
                        dedupPattern: $"{origin}|{string.Join(",", findings.Select(f => f.Kind).Distinct().Order())}"));
                }
            }

            // 3) Padre-hijo raro: documento o navegador lanzando una consola.
            var parent = ValidParent(p, byPid);
            if (parent != null && RiskyParents.Contains(parent.Name) && ShellChildren.Contains(p.Name)
                && !(p.CommandLine?.Contains("chrome-extension://", StringComparison.OrdinalIgnoreCase) ?? false)) // mensajería nativa de extensiones
                alerts.Add(Make(p, "proc.parent-child", AlertLevel.Urgente, $"{parent.Name} lanzó {p.Name}",
                    $"{parent.Name} (PID {parent.Pid}) abrió {p.Name}: {Trim(p.CommandLine)}",
                    "Un documento o un navegador casi nunca necesita abrir una consola. Es la forma típica en que un adjunto o una descarga maliciosa se ejecuta.",
                    FalsePositive.Baja, "Cierra el documento o la pestaña que abriste justo antes y analiza ese archivo con Defender.", Mitre.MaliciousFile,
                    dedupPattern: parent.Path ?? parent.Name));

            // 4) Firma y ubicación.
            if (p.Path != null && File.Exists(p.Path))
            {
                var cls = loc.Classify(p.Path);
                var needsCheck = cls != LocationClass.Sistema || SystemNames.ContainsKey(p.Name);
                if (!needsCheck) continue;
                var sig = verify(p.Path);
                verified++;
                var writable = LocationClassifier.IsUserWritable(cls);
                Alert? a = sig.Status switch
                {
                    SignatureStatus.Invalid => Make(p, "proc.signature", AlertLevel.Urgente, $"{p.Name} tiene la firma digital inválida",
                        $"{p.Path}: {sig.Describe()}", "Una firma inválida significa que el archivo se modificó después de que el fabricante lo firmara.",
                        FalsePositive.Baja, "Analízalo con Defender. Si es de un programa tuyo, reinstálalo desde la web oficial.", Mitre.MatchLegitName, sig),
                    SignatureStatus.Unsigned when writable => Make(p, "proc.unsigned-writable", cls is LocationClass.Temp or LocationClass.Descargas ? AlertLevel.Revisar : AlertLevel.Info,
                        $"{p.Name} sin firma corriendo desde {LocationClassifier.Describe(cls)}",
                        $"{p.Path} no tiene firma digital", "Sin firma no se puede saber quién lo hizo, y esa carpeta la puede modificar cualquier programa. Es normal en programas pequeños y plugins gratuitos, pero también en malware.",
                        FalsePositive.Media, "Si es tuyo (plugin, herramienta de la U), márcalo como confiable. Si no te suena, analízalo con Defender.", null, sig),
                    SignatureStatus.Untrusted => Make(p, "proc.signature", AlertLevel.Revisar, $"{p.Name} tiene una firma no confiable",
                        $"{p.Path}: {sig.Describe()}", "El certificado no lleva a una autoridad confiable o está revocado o expirado.",
                        FalsePositive.Media, "Analízalo con Defender y comprueba de dónde lo descargaste.", null, sig),
                    SignatureStatus.Valid when writable && cls is LocationClass.Temp => Make(p, "proc.writable", AlertLevel.Info,
                        $"{p.Name} corre desde Temp", $"{p.Path} ({sig.Describe()})", "Los instaladores lo hacen a menudo; un programa residente, no.",
                        FalsePositive.Alta, "Normalmente no hay que hacer nada.", null, sig),
                    _ => null,
                };
                if (a != null && !trust.IsDismissed(a) && !trust.IsTrusted(a, a.DetectorId == "proc.unsigned-writable" || a.DetectorId == "proc.writable" ? TrustScope.Ubicacion : TrustScope.Firma))
                    alerts.Add(a);
            }
        }
        stats = new ProcessStats(all.Count, checkedCount, notAccessible, verified);
        // Las reglas de comportamiento (1-3) solo se silencian con "Es mío" explícito, nunca por firmante.
        return alerts.Where(a => !trust.IsDismissed(a)).ToList();
    }

    private static ProcInfo? ValidParent(ProcInfo p, Dictionary<int, ProcInfo> byPid)
    {
        if (!byPid.TryGetValue(p.ParentPid, out var parent)) return null;
        // Si el "padre" nació después que el hijo, el PID se reutilizó: no es el padre real.
        if (parent.CreatedUtc != null && p.CreatedUtc != null && parent.CreatedUtc > p.CreatedUtc) return null;
        return parent;
    }

    private static string ParentName(ProcInfo p, Dictionary<int, ProcInfo> byPid) => ValidParent(p, byPid) is { } pp ? $"{pp.Name} (PID {pp.Pid})" : "un proceso que ya terminó";

    public static bool LooksLikeTyposquat(string name, out string real)
    {
        real = "";
        var n = name.ToLowerInvariant();
        foreach (var s in SystemNames.Keys)
        {
            var t = s.ToLowerInvariant();
            if (n == t || Math.Abs(n.Length - t.Length) > 1 || t.Length < 9) continue;
            if (Levenshtein(n, t) == 1) { real = s; return true; }
        }
        return false;
    }

    private static int Levenshtein(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    private static Alert Make(ProcInfo p, string det, AlertLevel lvl, string title, string what, string why, FalsePositive fp, string rec, MitreRef? mitre,
        SignatureInfo? sig = null, string? dedupPattern = null) =>
        new(det, lvl, title, what, p.Path ?? p.Name, why, fp, rec, mitre,
            $"pid={p.Pid} ppid={p.ParentPid} name={p.Name} path={p.Path} cmd={Trim(p.CommandLine, 300)} sig={sig?.Status}/{sig?.Signer}",
            $"{det}|{(p.Path ?? p.Name)}|{dedupPattern}".ToLowerInvariant(),
            p.Path, sig?.Signer);

    /// <summary>
    /// Primer ancestro que no es una consola (cmd/powershell/conhost...): quién originó realmente la cadena.
    /// claude.exe → cmd.exe → powershell.exe tiene origen claude.exe.
    /// </summary>
    private static string Origin(ProcInfo p, Dictionary<int, ProcInfo> byPid)
    {
        var cur = p;
        for (int i = 0; i < 6; i++)
        {
            var parent = ValidParent(cur, byPid);
            if (parent == null) return "desconocido";
            if (!ShellChildren.Contains(parent.Name) && !parent.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase))
                return parent.Path ?? parent.Name;
            cur = parent;
        }
        return "desconocido";
    }

    private static string Trim(string? s, int n = 160) => s == null ? "" : s.Length > n ? s[..n] + "…" : s;
}
