using System.Diagnostics;
using Opticloud.Core.Data;
using Opticloud.Security.Collectors;
using Opticloud.Security.Detectors;
using Opticloud.Security.Native;

namespace Opticloud.Security;

/// <summary>
/// Revisiones de seguridad (solo lectura). Se pueden correr completas (botón "Revisar ahora")
/// o por partes con distinta frecuencia (el agente: procesos cada pocos segundos, red cada minuto,
/// persistencia y Defender cada 30 min). La primera vez de cada tipo crea la línea base.
/// </summary>
public sealed class SecurityEngine
{
    private readonly SecurityStore _store;
    private TrustList _trust;
    private readonly LocationClassifier _loc;
    private readonly Func<string, SignatureInfo> _verify;
    private readonly IReadOnlyList<IPersistenceCollector> _collectors;
    private readonly HashSet<int> _seenPids = [];
    private ResourceAbuseDetector? _miner;
    private readonly Dictionary<int, (TimeSpan Cpu, DateTime At)> _cpuPrev = [];

    public SecurityEngine(OpticloudDb db, IReadOnlyList<IPersistenceCollector>? collectors = null, Func<string, SignatureInfo>? verify = null, LocationClassifier? loc = null)
    {
        _store = new SecurityStore(db);
        if (_store.LoadTrust().Count == 0) foreach (var e in TrustList.Defaults()) _store.AddTrust(e);
        _trust = LoadTrust();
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

    /// <summary>Relee la lista de confianza (p. ej. después de "Es mío" en la interfaz).</summary>
    public void ReloadTrust() { _trust = LoadTrust(); _miner = null; }

    /// <summary>Lista guardada + la carpeta de la propia app (firma/ubicación), para no alertarse a sí misma.</summary>
    private TrustList LoadTrust()
    {
        var own = AppContext.BaseDirectory.TrimEnd('\\') + "\\";
        var extra = new[] { TrustScope.Firma, TrustScope.Ubicacion, TrustScope.Red, TrustScope.Recursos }
            .Select(s => new TrustEntry("path", own, s, "Opticloud (carpeta propia)"));
        return new TrustList(_store.LoadTrust().Concat(extra));
    }

    public SecurityReport RunFullReview(bool includeProcesses = true, bool includeNetwork = true, bool includeDefender = true)
    {
        var report = new SecurityReport();
        RunPersistence(report);
        if (includeProcesses) RunProcesses(report, onlyNew: false);
        if (includeNetwork) RunNetwork(report);
        if (includeDefender) RunDefender(report);
        AddNotCovered(report);
        return report;
    }

    public void RunPersistence(SecurityReport report)
    {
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
            var denied = errors.Count(IsDenied);
            report.Covered.Add($"{c.Label} ({items.Count}{(diff.FirstRun ? ", línea base creada" : "")}{(denied > 0 ? $", {denied} sin permiso de lectura (normal sin admin)" : "")}, {sw.ElapsedMilliseconds} ms)");
            report.Errors.AddRange(errors.Where(e => !IsDenied(e)).Take(5).Select(e => $"{c.Label}: {e}"));
        }
    }

    /// <summary>Procesos. Con <paramref name="onlyNew"/> solo evalúa los PID que no había visto (para el sondeo frecuente).</summary>
    public List<ProcInfo> RunProcesses(SecurityReport report, bool onlyNew)
    {
        var sw = Stopwatch.StartNew();
        var procs = ProcessSnapshot.Take();
        var alive = procs.Select(p => p.Pid).ToHashSet();
        _seenPids.IntersectWith(alive); // olvida PIDs muertos (Windows los reutiliza)
        var toCheck = onlyNew ? procs.Where(p => _seenPids.Add(p.Pid)).ToList() : procs.Where(p => { _seenPids.Add(p.Pid); return true; }).ToList();
        if (toCheck.Count > 0)
        {
            var pa = new ProcessAnalyzer(_loc, _verify, _trust);
            report.Alerts.AddRange(pa.Evaluate(procs, toCheck, out var st));
            if (!onlyNew)
                report.Covered.Add($"procesos ({st.Total}; {st.SignaturesVerified} firmas verificadas; {st.NotAccessible} no accesibles sin admin, {sw.ElapsedMilliseconds} ms)");
        }
        return procs;
    }

    public void RunNetwork(SecurityReport report, List<ProcInfo>? procs = null)
    {
        var sw = Stopwatch.StartNew();
        procs ??= ProcessSnapshot.Take(withCommandLine: false);
        var pidPath = procs.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First().Path);
        // Procesos de SYSTEM sin ruta visible: si son servicios, la ruta sale del registro de servicios.
        // svchost: se identifica por los servicios que aloja (el PID cambia en cada arranque).
        foreach (var (pid, svc) in ServicePids.Map())
            if (pidPath.GetValueOrDefault(pid) == null && svc.ImagePath != null)
                pidPath[pid] = svc.ImagePath.EndsWith("svchost.exe", StringComparison.OrdinalIgnoreCase) ? $"servicio:{svc.Names}" : svc.ImagePath;
        var conns = ConnectionTable.Take();
        var na = new NetworkAnalyzer(_loc, _verify, _trust);
        var listen = NetworkAnalyzer.ListenItems(conns, pidPath);
        var diff = _store.DiffAndUpdate("listen", listen);
        report.Alerts.AddRange(na.EvaluateListeners(diff, listen));
        report.Alerts.AddRange(na.EvaluateOutbound(conns, pidPath));
        report.Covered.Add($"red ({listen.Count} puertos en escucha, {conns.Count(c => c.State == TcpState.Established)} conexiones, {sw.ElapsedMilliseconds} ms)");
    }

    public DefenderStatus RunDefender(SecurityReport report)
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
        return status;
    }

    /// <summary>Muestra de CPU/GPU por proceso para el detector de minero. Llamar cada ~10 s solo cuando estás inactivo.</summary>
    public IEnumerable<Alert> SampleResources(TimeSpan userIdle, GpuSampler? gpu, DateTime nowUtc)
    {
        _miner ??= new ResourceAbuseDetector(_trust);
        var procs = ProcessSnapshot.Take(withCommandLine: false);
        var gpuByPid = gpu?.Sample() ?? [];
        var cores = Environment.ProcessorCount;
        var samples = new List<ResourceSample>();
        foreach (var p in procs.Where(p => p.CpuTime != null))
        {
            double cpuPct = 0;
            if (_cpuPrev.TryGetValue(p.Pid, out var prev) && nowUtc > prev.At)
                cpuPct = 100.0 * (p.CpuTime!.Value - prev.Cpu).TotalMilliseconds / ((nowUtc - prev.At).TotalMilliseconds * cores);
            _cpuPrev[p.Pid] = (p.CpuTime!.Value, nowUtc);
            var gpuPct = gpuByPid.GetValueOrDefault(p.Pid);
            if (cpuPct < 5 && gpuPct < 5) continue;
            var sig = p.Path != null ? _verify(p.Path) : null;
            samples.Add(new ResourceSample(p.Pid, p.Name, p.Path, cpuPct, gpuPct, sig?.Signer, sig?.IsValid == true));
        }
        foreach (var dead in _cpuPrev.Keys.Except(procs.Select(p => p.Pid)).ToList()) _cpuPrev.Remove(dead);
        return _miner.Feed(nowUtc, userIdle, samples).ToList();
    }

    public static void AddNotCovered(SecurityReport report) => report.NotCovered.AddRange(
    [
        "procesos de SYSTEM/protegidos (sin admin no veo su ruta ni su línea de comando)",
        "procesos que duran menos que el intervalo de sondeo",
        "intentos fallidos de inicio de sesión y cuentas nuevas (requiere admin, se hará bajo demanda)",
        "Prefetch (requiere admin)",
        "rootkits, firmware y drivers ya cargados en memoria",
        "el contenido de tus archivos (eso lo hace Defender)",
    ]);

    /// <summary>Guarda las alertas nuevas (sin duplicar en 24 h) y devuelve solo las que no estaban.</summary>
    public List<Alert> Persist(SecurityReport report, bool learningMode = true) =>
        report.Alerts.Where(a => _store.SaveAlert(a, TimeSpan.FromHours(24), learningMode)).ToList();

    private static bool IsDenied(string e) => e.Contains("not allowed", StringComparison.OrdinalIgnoreCase) || e.Contains("denegado", StringComparison.OrdinalIgnoreCase);
}
