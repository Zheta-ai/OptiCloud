using Opticloud.Security.Native;

namespace Opticloud.Security.Detectors;

/// <summary>Puertos escuchando (contra línea base) y conexiones salientes de procesos sin firma.</summary>
public sealed class NetworkAnalyzer(LocationClassifier loc, Func<string, SignatureInfo> verify, TrustList trust)
{
    /// <summary>Convierte los puertos TCP en escucha en elementos de línea base: exe + puerto (los dinámicos se agrupan).</summary>
    public static List<PersistenceItem> ListenItems(IEnumerable<Connection> conns, IReadOnlyDictionary<int, string?> pidPath)
    {
        return conns.Where(c => c.Proto == "TCP" && c.State == TcpState.Listen)
            .Select(c =>
            {
                // Sin ruta visible (proceso protegido) no se usa el PID: cambia en cada arranque y daría "puertos nuevos" falsos.
                var path = pidPath.GetValueOrDefault(c.Pid) ?? (c.Pid == 4 ? "System" : "proceso protegido");
                var exe = path.Contains('\\') ? Path.GetFileName(path) : path;
                var port = c.LocalPort >= 49152 ? "dinámico" : c.LocalPort.ToString();
                var scope = ConnectionTable.IsLoopback(c.Local) ? "solo-local" : "red";
                return new PersistenceItem("listen", $"{exe}|{port}|{scope}", scope, path.Contains('\\') ? path : null,
                    $"{exe} escuchando en {(scope == "red" ? "la red" : "localhost")}, puerto {port}");
            })
            .GroupBy(i => i.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }

    public List<Alert> EvaluateListeners(BaselineDiff diff, IReadOnlyList<PersistenceItem> current)
    {
        var alerts = new List<Alert>();
        IEnumerable<PersistenceItem> items = diff.FirstRun ? current.Where(i => i.Value == "red") : diff.Added;
        foreach (var it in items)
        {
            var sig = it.TargetPath != null && File.Exists(it.TargetPath) ? verify(it.TargetPath) : null;
            var cls = loc.Classify(it.TargetPath);
            var onNetwork = it.Value == "red";
            AlertLevel lvl;
            if (diff.FirstRun)
            {
                // En la línea base solo se señala lo que ya está expuesto a la red y no es de Windows.
                if (cls == LocationClass.Sistema || it.TargetPath == null) continue;
                lvl = sig?.IsValid == true ? AlertLevel.Info : AlertLevel.Revisar;
            }
            // Urgente solo si hay un ejecutable verificable y NO está firmado; si no se pudo identificar, Info (no se inventa gravedad).
            else lvl = !onNetwork || sig == null ? AlertLevel.Info : sig.IsValid ? AlertLevel.Revisar : AlertLevel.Urgente;

            var a = new Alert("net.listen", lvl,
                diff.FirstRun ? $"Expuesto a la red: {it.Display}" : $"Nuevo puerto abierto: {it.Display}",
                it.Display, it.TargetPath ?? it.Key,
                (onNetwork ? "Acepta conexiones desde otras máquinas, no solo desde esta PC. " : "Solo acepta conexiones locales. ")
                + (sig != null ? $"Ejecutable {sig.Describe()}." : "No pude verificar el ejecutable.")
                + (diff.FirstRun ? " Ya estaba al instalar Opticloud." : ""),
                sig?.IsValid == true ? FalsePositive.Media : FalsePositive.Baja,
                onNetwork ? "Si no usas esa función en red (p. ej. control remoto, compartir), desactívala en el programa. El firewall la bloquea si no hay regla de entrada."
                          : "Normalmente no hay que hacer nada.",
                null, $"listen key={it.Key} path={it.TargetPath} sig={sig?.Status}/{sig?.Signer}",
                $"net.listen|{it.Key}".ToLowerInvariant(), it.TargetPath, sig?.Signer);
            // En la primera revisión, lo expuesto a la red se muestra aunque el firmante sea de confianza (recomendación de higiene).
            if (!trust.IsDismissed(a) && (lvl == AlertLevel.Urgente || diff.FirstRun || !trust.IsTrusted(a, TrustScope.Red))) alerts.Add(a);
        }
        return alerts;
    }

    public List<Alert> EvaluateOutbound(IEnumerable<Connection> conns, IReadOnlyDictionary<int, string?> pidPath)
    {
        var alerts = new List<Alert>();
        foreach (var g in conns.Where(c => c.Proto == "TCP" && c.State == TcpState.Established && !ConnectionTable.IsPrivateOrLocal(c.Remote))
                     .GroupBy(c => pidPath.GetValueOrDefault(c.Pid)))
        {
            var path = g.Key;
            if (path == null || !File.Exists(path)) continue;
            var sig = verify(path);
            if (sig.IsValid) continue;
            var cls = loc.Classify(path);
            var remotes = string.Join(", ", g.Select(c => $"{c.Remote}:{c.RemotePort}").Distinct().Take(5));
            var a = new Alert("net.outbound-unsigned", sig.Status == SignatureStatus.Invalid ? AlertLevel.Urgente : AlertLevel.Revisar,
                $"{Path.GetFileName(path)} (sin firma válida) se conecta a internet",
                $"Conexiones a {remotes}", path,
                $"El ejecutable está {sig.Describe()} y corre desde {LocationClassifier.Describe(cls)}. Los programas legítimos que hablan con internet casi siempre están firmados.",
                FalsePositive.Media, "Si es tuyo (un juego indie, una herramienta), márcalo como confiable. Si no, analízalo con Defender.",
                null, $"outbound path={path} remotes={remotes} sig={sig.Status}", $"net.outbound|{path.ToLowerInvariant()}|{DateTime.UtcNow:yyyyMMdd}", path, sig.Signer);
            if (!trust.IsDismissed(a) && !trust.IsTrusted(a, TrustScope.Red)) alerts.Add(a);
        }
        return alerts;
    }
}
