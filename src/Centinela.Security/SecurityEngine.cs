using System.Diagnostics;
using Centinela.Core.Data;
using Centinela.Security.Collectors;
using Centinela.Security.Detectors;
using Centinela.Security.Native;

namespace Centinela.Security;

/// <summary>
/// Revisión de seguridad completa (solo lectura). La primera ejecución crea la línea base:
/// lo existente se considera conocido y solo se señala lo que ya es sospechoso por sí mismo.
/// </summary>
public sealed class SecurityEngine
{
    private readonly SecurityStore _store;
    private readonly TrustList _trust;
    private readonly LocationClassifier _loc;
    private readonly Func<string, SignatureInfo> _verify;
    private readonly IReadOnlyList<IPersistenceCollector> _collectors;
    private readonly HashSet<int> _seenPids = [];

    public SecurityEngine(CentinelaDb db, IReadOnlyList<IPersistenceCollector>? collectors = null, Func<string, SignatureInfo>? verify = null, LocationClassifier? loc = null)
    {
        _store = new SecurityStore(db);
        var trust = _store.LoadTrust();
        if (trust.Count == 0) foreach (var e in TrustList.Defaults()) _store.AddTrust(e);
        _trust = new TrustList(_store.LoadTrust());
        _loc = loc ?? new LocationClassifier();
        _verify = verify ?? _store.VerifyCached;
        _collectors = collectors ??
        [
            new RunKeysCollector(), new StartupFolderCollector(), new ScheduledTaskCollector(), new ServicesCollector(false),
            new ServicesCollector(true), new WmiSubscriptionCollector(), new IfeoCollector(), new BrowserExtensionCollector(), new NetConfigCollector(),
        ];
    }

    public SecurityStore Store => _store;
    public TrustList Trust => _trust;

    public SecurityReport RunFullReview(bool includeProcesses = true, bool includeNetwork = true, bool includeDefender = true)
    {
        var report = new SecurityReport();
        var persistence = new PersistenceAnalyzer(_loc, _verify, _trust);

        foreach (var c in _collectors)
        {
            var sw = Stopwatch.StartNew();
            var errors = new List<string>();
            var items = c.Collect(errors);
            var diff = _store.DiffAndUpdate(c.Kind, items);
            report.Alerts.AddRange(persistence.Evaluate(c.Kind, diff, items));
            if (c is NetConfigCollector nc)
                foreach (var (line, blocksSecurity) in NetConfigCollector.SuspiciousHosts(nc.ActiveHostsLines(errors)))
                    report.Alerts.Add(new Alert("net.hosts", AlertLevel.Urgente,
                        blocksSecurity ? "El archivo hosts bloquea un sitio de seguridad" : "El archivo hosts redirige un sitio conocido",
                        $"Entrada: {line}", nc.HostsPath,
                        blocksSecurity ? "Bloquear Windows Update o servicios de seguridad es típico del malware para que no lo detecten."
                                       : "Redirigir un dominio conocido a otra IP permite suplantar el sitio (phishing).",
                        FalsePositive.Baja, "Si no la pusiste tú, bórrala (requiere admin) y analiza el equipo con Defender.", null,
                        $"hosts line={line}", $"net.hosts|{line}".ToLowerInvariant(), nc.HostsPath));
            var denied = errors.Count(e => e.Contains("not allowed", StringComparison.OrdinalIgnoreCase) || e.Contains("denegado", StringComparison.OrdinalIgnoreCase));
            report.Covered.Add($"{c.Label} ({items.Count}{(diff.FirstRun ? ", línea base creada" : "")}{(denied > 0 ? $", {denied} sin permiso de lectura (normal sin admin)" : "")}, {sw.ElapsedMilliseconds} ms)");
            report.Errors.AddRange(errors.Where(e => !(e.Contains("not allowed", StringComparison.OrdinalIgnoreCase) || e.Contains("denegado", StringComparison.OrdinalIgnoreCase)))
                .Take(5).Select(e => $"{c.Label}: {e}"));
        }

        List<ProcInfo>? procs = null;
        if (includeProcesses)
        {
            var sw = Stopwatch.StartNew();
            procs = ProcessSnapshot.Take();
            var fresh = procs.Where(p => _seenPids.Add(p.Pid)).ToList();
            var pa = new ProcessAnalyzer(_loc, _verify, _trust);
            report.Alerts.AddRange(pa.Evaluate(procs, fresh, out var st));
            report.Covered.Add($"procesos ({st.Total}; {st.SignaturesVerified} firmas verificadas; {st.NotAccessible} no accesibles sin admin, {sw.ElapsedMilliseconds} ms)");
        }

        if (includeNetwork)
        {
            var sw = Stopwatch.StartNew();
            procs ??= ProcessSnapshot.Take(withCommandLine: false);
            var pidPath = procs.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First().Path);
            // Procesos de SYSTEM sin ruta visible: si son servicios, la ruta sale del registro de servicios.
            foreach (var (pid, svc) in ServicePids.Map())
                if (pidPath.GetValueOrDefault(pid) == null && svc.ImagePath != null && !svc.ImagePath.EndsWith("svchost.exe", StringComparison.OrdinalIgnoreCase))
                    pidPath[pid] = svc.ImagePath;
            var conns = ConnectionTable.Take();
            var na = new NetworkAnalyzer(_loc, _verify, _trust);
            var listen = NetworkAnalyzer.ListenItems(conns, pidPath);
            var diff = _store.DiffAndUpdate("listen", listen);
            report.Alerts.AddRange(na.EvaluateListeners(diff, listen));
            report.Alerts.AddRange(na.EvaluateOutbound(conns, pidPath));
            report.Covered.Add($"red ({listen.Count} puertos en escucha, {conns.Count(c => c.State == TcpState.Established)} conexiones, {sw.ElapsedMilliseconds} ms)");
        }

        if (includeDefender)
        {
            var errors = new List<string>();
            var status = DefenderMonitor.GetStatus();
            var dets = DefenderMonitor.GetDetections(errors);
            var diff = _store.DiffAndUpdate("defender-detection",
                dets.Select(d => new PersistenceItem("defender-detection", d.ThreatId, d.Resources, null, d.Resources)).ToList());
            report.Alerts.AddRange(DefenderAnalyzer.Evaluate(status, diff, dets));
            report.Covered.Add(status.Available
                ? $"Defender (tiempo real {(status.RealTime ? "ON" : "OFF")}, firmas de {status.SignatureAgeDays} día(s), {dets.Count} detecciones en historial)"
                : "Defender (no disponible: " + status.Error + ")");
            report.Errors.AddRange(errors);
        }

        report.NotCovered.AddRange(
        [
            "procesos de SYSTEM/protegidos (sin admin no veo su ruta ni su línea de comando)",
            "procesos que duran menos que el intervalo de sondeo",
            "intentos fallidos de inicio de sesión y cuentas nuevas (requiere admin, se hará bajo demanda)",
            "Prefetch (requiere admin)",
            "rootkits, firmware y drivers ya cargados en memoria",
            "el contenido de tus archivos (eso lo hace Defender)",
        ]);
        return report;
    }

    /// <summary>Guarda las alertas nuevas (sin duplicar en 24 h) y devuelve solo las que no estaban.</summary>
    public List<Alert> Persist(SecurityReport report, bool learningMode = true) =>
        report.Alerts.Where(a => _store.SaveAlert(a, TimeSpan.FromHours(24), learningMode)).ToList();
}
