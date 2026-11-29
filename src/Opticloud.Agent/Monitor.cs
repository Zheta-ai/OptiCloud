using System.Diagnostics;
using Opticloud.Core.Config;
using Opticloud.Core.Data;
using Opticloud.Core.Reaper;
using Opticloud.Core.Rules;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;
using Opticloud.Core.Zones;
using Opticloud.Security;
using Opticloud.Security.Native;

namespace Opticloud.Agent;

/// <summary>Estado que el monitor publica para la bandeja.</summary>
internal sealed record MonitorStatus(QuietState Quiet, int Urgent, int Review, int QuarantineExpired, int InboxPending);

/// <summary>
/// Hilo de vigilancia (prioridad baja). Frecuencias:
///  - cada 5 s: modo silencio, procesos NUEVOS (barato), cambios en la lista de confianza;
///  - cada 60 s: red;           - cada 30 min: persistencia + Defender;
///  - cada 10 min: propuestas pendientes en Descargas/Escritorio;
///  - cada 10 s, solo si estás inactivo ≥ 10 min: CPU/GPU (minero).
/// En modo silencio se pausa todo lo pesado; los procesos nuevos se siguen mirando para poder avisar lo Urgente.
/// </summary>
internal sealed class Monitor : IDisposable
{
    private readonly string _dbPath;
    private readonly Action<string> _log;
    private readonly Action<List<Toast>> _onToasts;
    private readonly Action<MonitorStatus> _onStatus;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _reviewNow;
    private OpticloudConfig _cfg;
    private QuietModeDetector _quiet;

    public Monitor(string dbPath, OpticloudConfig cfg, Action<string> log, Action<List<Toast>> onToasts, Action<MonitorStatus> onStatus)
    {
        _dbPath = dbPath; _cfg = cfg; _log = log; _onToasts = onToasts; _onStatus = onStatus;
        _quiet = new QuietModeDetector(cfg.ModoSilencio);
        _thread = new Thread(Loop) { IsBackground = true, Name = "Opticloud.Monitor", Priority = ThreadPriority.BelowNormal };
    }

    /// <summary>Diagnóstico: paso actual del ciclo y último ciclo completo (para el vigilante del agente).</summary>
    public volatile string Step = "arranque";
    public DateTime LastBeatUtc = DateTime.UtcNow;

    public void Start() => _thread.Start();
    public void ReviewNow() { _reviewNow = true; _wake.Set(); }
    public void UpdateConfig(OpticloudConfig cfg) { _cfg = cfg; _quiet = new QuietModeDetector(cfg.ModoSilencio); }

    private void Loop()
    {
        using var db = new OpticloudDb(_dbPath);
        var engine = new SecurityEngine(db);
        var policy = new NotificationPolicy();
        GpuSampler? gpu = null;
        var now = DateTime.UtcNow;
        DateTime nextNet = now.AddSeconds(30), nextPersist = now.AddMinutes(2), nextInbox = now.AddMinutes(3), nextMiner = now;
        string? trustRev = db.GetMeta("trust_rev");
        var lastQuiet = QuietState.Off;
        int inboxPending = int.TryParse(db.GetMeta("inbox_pending"), out var ip) ? ip : 0;

        while (!_stop)
        {
            try
            {
                now = DateTime.UtcNow;
                var report = new SecurityReport();

                // Lista de confianza cambiada desde la interfaz ("Es mío").
                Step = "confianza"; var rev = db.GetMeta("trust_rev");
                if (rev != trustRev) { trustRev = rev; engine.ReloadTrust(); }

                // Modo silencio + procesos nuevos (comparten la misma foto de procesos).
                Step = "procesos"; var procs = engine.RunProcesses(report, onlyNew: true);
                Step = "modo silencio"; var quiet = _quiet.Evaluate(procs.Select(p => (p.Name, p.Path)), QuietModeDetector.ScreenState(), QuietModeDetector.ForegroundProcessPath());
                if (quiet.Quiet != lastQuiet.Quiet || quiet.Reason != lastQuiet.Reason)
                    _log(quiet.Quiet ? $"Modo silencio: {quiet.Reason}" : "Fin del modo silencio");
                lastQuiet = quiet;

                if (_reviewNow)
                {
                    _reviewNow = false;
                    var sw = Stopwatch.StartNew();
                    WithBackgroundPriority(() => { engine.RunPersistence(report); engine.RunNetwork(report, procs); engine.RunDefender(report); });
                    nextPersist = now.AddMinutes(30); nextNet = now.AddSeconds(60);
                    _log($"Revisión manual en {sw.ElapsedMilliseconds} ms");
                }
                else if (!quiet.Quiet)
                {
                    Step = "red"; if (now >= nextNet) { engine.RunNetwork(report, procs); nextNet = now.AddSeconds(60); }
                    if (now >= nextPersist)
                    {
                        var sw = Stopwatch.StartNew();
                        Step = "persistencia"; WithBackgroundPriority(() => { engine.RunPersistence(report); Step = "defender"; engine.RunDefender(report); });
                        nextPersist = now.AddMinutes(30);
                        _log($"Revisión de persistencia + Defender en {sw.ElapsedMilliseconds} ms");
                    }
                    if (now >= nextInbox)
                    {
                        Step = "bandeja de entrada"; inboxPending = WithBackgroundPriority(() => CountInboxProposals(db));
                        db.SetMeta("inbox_pending", inboxPending.ToString());
                        nextInbox = now.AddMinutes(10);
                    }
                    var idle = Native.IdleTime();
                    if (idle >= TimeSpan.FromMinutes(10))
                    {
                        if (now >= nextMiner)
                        {
                            Step = "minero (CPU/GPU)"; gpu ??= new GpuSampler();
                            report.Alerts.AddRange(engine.SampleResources(idle, gpu, now));
                            nextMiner = now.AddSeconds(10);
                        }
                    }
                    else if (gpu != null) { gpu.Dispose(); gpu = null; } // libera el contador de GPU mientras usas la PC
                }

                Step = "guardar alertas"; var fresh = engine.Persist(report, _cfg.General.ModoAprendizaje);
                if (fresh.Count > 0) _log($"{fresh.Count} alerta(s) nueva(s): {string.Join(" | ", fresh.Select(a => a.Title))}");
                var toasts = policy.Decide(fresh, now, quiet.Quiet);
                if (toasts.Count > 0) _onToasts(toasts);

                Step = "estado"; var (urg, rev2) = engine.Store.OpenCounts();
                var expired = QuarantineExpiredCount(db);
                _onStatus(new MonitorStatus(quiet, urg, rev2, expired, inboxPending));
            }
            catch (Exception ex) { _log("Monitor: " + ex); }
            Step = "espera"; LastBeatUtc = DateTime.UtcNow;
            _wake.Wait(TimeSpan.FromSeconds(5));
            _wake.Reset();
        }
        gpu?.Dispose();
    }

    private int CountInboxProposals(OpticloudDb db)
    {
        var units = ReaperAnalyzer.FindUnits(_cfg.Indice.CarpetasMusica.Concat(_cfg.Orden.BandejasEntrada).Select(PathUtil.Normalize).Where(Directory.Exists),
            _cfg.Orden.BandejasEntrada.Select(PathUtil.Normalize));
        var engine = new InboxRulesEngine(_cfg.Orden, ZoneGuard.CreateDefault(_cfg, AppContext.BaseDirectory), new RegistryInstalledPrograms(), units, ProcessProbe.IsReaperRunning);
        return _cfg.Orden.BandejasEntrada.Sum(i => engine.Simulate(i).Actions.Count(a => a.Kind != Core.Plans.ActionKind.Flag));
    }

    private static int QuarantineExpiredCount(OpticloudDb db)
    {
        try
        {
            using var cmd = db.Command("SELECT count(*) FROM act_journal WHERE kind=2 AND status=1 AND quarantine_until IS NOT NULL AND quarantine_until<=$n");
            cmd.Parameters.AddWithValue("$n", PathUtil.ToUnixMs(DateTime.UtcNow));
            return (int)(long)cmd.ExecuteScalar()!;
        }
        catch { return 0; } // la tabla aún no existe si nunca se ejecutó una acción
    }

    private static T WithBackgroundPriority<T>(Func<T> f)
    {
        Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_BEGIN);
        try { return f(); }
        finally { Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_END); }
    }

    private static void WithBackgroundPriority(Action a) => WithBackgroundPriority(() => { a(); return 0; });

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(10));
    }
}
