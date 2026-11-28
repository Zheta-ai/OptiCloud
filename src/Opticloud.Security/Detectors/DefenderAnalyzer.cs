using Opticloud.Security.Collectors;

namespace Opticloud.Security.Detectors;

public static class DefenderAnalyzer
{
    public static List<Alert> Evaluate(DefenderStatus s, BaselineDiff detectionsDiff, IReadOnlyList<DefenderDetection> detections)
    {
        var a = new List<Alert>();
        if (!s.Available)
        {
            a.Add(Make(AlertLevel.Revisar, "No pude leer el estado de Defender", $"Error: {s.Error}",
                "Puede ser que otro antivirus lo reemplazó o que el servicio no responde.", "Abre Seguridad de Windows y revisa la protección antivirus.", "def.unavailable", null));
            return a;
        }
        if (!s.AntivirusEnabled || !s.RealTime)
            a.Add(Make(AlertLevel.Urgente, "La protección en tiempo real de Defender está APAGADA",
                $"AntivirusEnabled={s.AntivirusEnabled}, RealTimeProtection={s.RealTime}, modo {s.AmMode}",
                "Sin protección en tiempo real, nada analiza los archivos al abrirlos. El malware suele apagarla.",
                "Actívala en Seguridad de Windows > Protección antivirus > Administrar configuración.", "def.realtime-off", Mitre.DisableTools));
        if (!s.Behavior)
            a.Add(Make(AlertLevel.Revisar, "El monitoreo de comportamiento de Defender está apagado", "BehaviorMonitorEnabled=False",
                "Detecta malware por lo que hace, no solo por firmas.", "Revísalo en Seguridad de Windows.", "def.behavior-off", Mitre.DisableTools));
        if (!s.TamperProtected)
            a.Add(Make(AlertLevel.Revisar, "La protección contra alteraciones de Defender está apagada", "IsTamperProtected=False",
                "Sin ella, un programa con permisos de administrador puede apagar Defender sin que te enteres.",
                "Actívala tú en Seguridad de Windows > Protección antivirus > Administrar configuración > Protección contra alteraciones.", "def.tamper-off", Mitre.DisableTools));
        if (s.SignatureAgeDays > 3)
            a.Add(Make(AlertLevel.Revisar, $"Las firmas de Defender tienen {s.SignatureAgeDays} días", $"Última actualización: {s.SignaturesUpdated:yyyy-MM-dd}",
                "Con firmas viejas no reconoce malware reciente.", "Busca actualizaciones en Windows Update o en Seguridad de Windows.", "def.signatures-old", null));

        var newDet = detectionsDiff.FirstRun ? new HashSet<string>() : detectionsDiff.Added.Select(i => i.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in detections.Where(d => newDet.Contains(d.ThreatId)))
            a.Add(Make(AlertLevel.Urgente, "Defender detectó una amenaza nueva", $"{d.Resources} ({d.When:yyyy-MM-dd HH:mm})",
                d.ActionSuccess ? "Defender ya actuó sobre ella." : "Defender NO pudo completar la acción.",
                "Revisa el Historial de protección en Seguridad de Windows.", $"def.detection|{d.ThreatId}", null));
        return a;
    }

    private static Alert Make(AlertLevel l, string title, string what, string why, string rec, string dedup, MitreRef? m) =>
        new("defender", l, title, what, "Microsoft Defender", why, FalsePositive.Baja, rec, m, $"defender {dedup}: {what}", dedup);
}
