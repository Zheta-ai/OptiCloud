using Opticloud.Security.Native;

namespace Opticloud.Security.Detectors;

/// <summary>Convierte cambios de persistencia (contra la línea base) en alertas con explicación.</summary>
public sealed class PersistenceAnalyzer(LocationClassifier loc, Func<string, SignatureInfo> verify, TrustList trust)
{
    private static (MitreRef Mitre, string Que, AlertLevel BaseLevel) Meta(string kind) => kind switch
    {
        "run" => (Mitre.RunKeys, "Un programa nuevo arranca solo al iniciar sesión (clave Run)", AlertLevel.Revisar),
        "startup-folder" => (Mitre.RunKeys, "Hay algo nuevo en la carpeta de Inicio", AlertLevel.Revisar),
        "task" => (Mitre.ScheduledTask, "Hay una tarea programada nueva", AlertLevel.Revisar),
        "service" => (Mitre.WindowsService, "Se instaló un servicio nuevo", AlertLevel.Revisar),
        "driver" => (Mitre.WindowsService, "Se instaló un driver nuevo", AlertLevel.Revisar),
        "wmi" => (Mitre.WmiSubscription, "Apareció una suscripción de eventos WMI", AlertLevel.Urgente),
        "ifeo" => (Mitre.Ifeo, "Un programa se redirige a otro al abrirse (IFEO Debugger)", AlertLevel.Urgente),
        "browser-ext" => (Mitre.BrowserExtensions, "Hay una extensión de navegador nueva", AlertLevel.Revisar),
        "netcfg" => (Mitre.Proxy, "Cambió la configuración de red (hosts, proxy o DNS)", AlertLevel.Revisar),
        _ => (Mitre.RunKeys, "Cambio de persistencia", AlertLevel.Revisar),
    };

    public List<Alert> Evaluate(string kind, BaselineDiff diff, IReadOnlyList<PersistenceItem> current)
    {
        var alerts = new List<Alert>();
        var (mitre, que, baseLevel) = Meta(kind);

        if (diff.FirstRun)
        {
            // Primera vez: lo existente es "conocido". Solo se señala lo que ya es sospechoso por sí mismo.
            foreach (var item in current)
            {
                // Solo interesa lo que vive donde tu usuario puede escribir: verificar los ~800 binarios de Windows no aporta y cuesta minutos.
                if (!LocationClassifier.IsUserWritable(loc.Classify(item.TargetPath))) continue;
                var (sig, cls) = Inspect(item);
                if (sig is { Status: SignatureStatus.Invalid }
                    || (sig is { Status: SignatureStatus.Unsigned or SignatureStatus.Untrusted } && LocationClassifier.IsUserWritable(cls)))
                    Add(alerts, item, kind, AlertLevel.Revisar, mitre,
                        $"Ya estaba al instalar Opticloud, pero apunta a un ejecutable {sig.Describe()} en {LocationClassifier.Describe(cls)}.",
                        sig, cls, "ya-existente");
            }
            return Filter(alerts); // la lista de confianza también aplica a la línea base
        }

        foreach (var item in diff.Added)
        {
            var (sig, cls) = Inspect(item);
            var level = baseLevel;
            var why = $"No estaba en la línea base. Apunta a {item.TargetPath ?? "(sin ejecutable claro)"}";
            if (sig != null) why += $", {sig.Describe()}";
            why += $", en {LocationClassifier.Describe(cls)}.";
            if (kind is "run" or "startup-folder" or "task" or "service")
            {
                if (IsLolBin(item.TargetPath))
                {
                    why += $" Usa {Path.GetFileName(item.TargetPath)}, un programa de Windows que el malware usa a menudo para lanzar código propio.";
                    if (CommandLineRules.LooksMalicious(item.Value)) level = AlertLevel.Urgente;
                }
                if (sig is { Status: SignatureStatus.Invalid }) level = AlertLevel.Urgente;
                else if (sig is { Status: SignatureStatus.Unsigned or SignatureStatus.Untrusted } && LocationClassifier.IsUserWritable(cls)) level = AlertLevel.Urgente;
                else if (kind == "task" && item.Key.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) && cls == LocationClass.Sistema && sig?.IsValid == true)
                    level = AlertLevel.Info; // tareas de Windows que llegan con actualizaciones
            }
            Add(alerts, item, kind, level, mitre, why, sig, cls, "nuevo");
        }
        foreach (var (old, now) in diff.Changed)
        {
            var (sig, cls) = Inspect(now);
            var level = sig is { Status: SignatureStatus.Invalid } || (sig is { Status: SignatureStatus.Unsigned } && LocationClassifier.IsUserWritable(cls))
                ? AlertLevel.Urgente : baseLevel == AlertLevel.Urgente ? AlertLevel.Urgente : AlertLevel.Revisar;
            Add(alerts, now, kind, level, mitre, $"Cambió. Antes: {Trim(old.Value)}. Ahora: {Trim(now.Value)}.", sig, cls, "cambio");
        }
        // Instancias por usuario que quedaron en líneas base viejas (antes del arreglo): salen sin avisar.
        foreach (var gone in diff.Removed.Where(g => !(kind == "service" && System.Text.RegularExpressions.Regex.IsMatch(g.Key, @"_[0-9a-f]{4,6}$"))))
            alerts.Add(new Alert($"persist.{kind}", AlertLevel.Info, $"Se quitó: {gone.Display}", $"Ya no existe {gone.Display}", gone.Key,
                "Desapareció de la lista (desinstalación o limpieza).", FalsePositive.Alta, "Nada que hacer si lo quitaste tú.", mitre,
                $"{kind} eliminado: {gone.Key}", $"persist|{kind}|removed|{gone.Key}", gone.TargetPath));
        return Filter(alerts);
    }

    private List<Alert> Filter(List<Alert> alerts)
    {
        return alerts.Where(a =>
        {
            if (trust.IsDismissed(a)) return false;                                  // "Es mío, ignorar siempre"
            if (a.DetectorId is "persist.wmi" or "persist.ifeo") return true;          // nunca se silencia por firmante
            if (IsLolBin(a.SubjectPath)) return true;                                  // powershell/rundll32/... firmados por Microsoft
            return !trust.IsTrusted(a, TrustScope.Firma);
        }).ToList();
    }

    /// <summary>
    /// Binarios legítimos de Windows que el malware usa para arrancar código propio ("LOLBins").
    /// Están firmados por Microsoft, así que confiar en el firmante no basta.
    /// </summary>
    public static readonly HashSet<string> LolBins = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell.exe", "pwsh.exe", "cmd.exe", "wscript.exe", "cscript.exe", "mshta.exe", "rundll32.exe", "regsvr32.exe",
        "certutil.exe", "bitsadmin.exe", "msiexec.exe", "forfiles.exe", "msbuild.exe", "installutil.exe", "regasm.exe", "regsvcs.exe",
        "conhost.exe", "schtasks.exe", "wmic.exe", "curl.exe", "bash.exe", "wsl.exe", "hh.exe", "cmstp.exe", "odbcconf.exe",
    };

    public static bool IsLolBin(string? path) => path != null && LolBins.Contains(Path.GetFileName(path));

    private (SignatureInfo? Sig, LocationClass Cls) Inspect(PersistenceItem item)
    {
        if (item.TargetPath == null || !File.Exists(item.TargetPath)) return (null, loc.Classify(item.TargetPath));
        return (verify(item.TargetPath), loc.Classify(item.TargetPath));
    }

    private static void Add(List<Alert> alerts, PersistenceItem item, string kind, AlertLevel level, MitreRef mitre, string why, SignatureInfo? sig, LocationClass cls, string what)
    {
        var (_, que, _) = Meta(kind);
        var fp = sig?.IsValid == true && !LocationClassifier.IsUserWritable(cls) ? FalsePositive.Alta
            : sig?.IsValid == true ? FalsePositive.Media : FalsePositive.Baja;
        var rec = level == AlertLevel.Urgente
            ? "Si no instalaste nada hoy, no lo abras: analízalo con Defender y revisa de dónde vino. Desactívalo solo después de confirmarlo."
            : "Si lo instalaste tú (un programa nuevo, una actualización), márcalo como \"Es mío\". Si no te suena, analízalo con Defender.";
        alerts.Add(new Alert($"persist.{kind}", level, $"{que}: {item.Display}", que, item.Key, why, fp, rec, mitre,
            $"{kind} {what}: key={item.Key} value={Trim(item.Value, 200)} target={item.TargetPath} sig={sig?.Status} loc={cls}",
            $"persist|{kind}|{what}|{item.Key}|{item.Value}".ToLowerInvariant(), item.TargetPath, sig?.Signer));
    }

    private static string Trim(string s, int n = 120) => s.Length > n ? s[..n] + "…" : s;
}
