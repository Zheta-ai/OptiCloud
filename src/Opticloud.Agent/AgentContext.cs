using System.Diagnostics;
using Opticloud.Core.Config;
using Opticloud.Core.Data;
using Opticloud.Core.Indexing;
using Opticloud.Core.Search;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;
using Opticloud.Security;

namespace Opticloud.Agent;

/// <summary>
/// Agente residente: bandeja con estado, atajo global y buscador, índice con vigilante,
/// monitor de seguridad y notificaciones. La interfaz completa es otro proceso (Opticloud.UI.exe)
/// que se abre al pedirla y se cierra del todo.
/// </summary>
internal sealed class AgentContext : ApplicationContext
{
    private const int HotkeyId = 0xC3A1;
    private readonly NotifyIcon _tray;
    private readonly TrayIcons _icons;
    private readonly HotkeyWindow _hotkeyWindow;
    private readonly OpticloudDb _readDb;
    private readonly SearchService _search;
    private readonly IndexWatcher _watcher;
    private readonly Monitor _monitor;
    private readonly FileSystemWatcher? _configWatcher;
    private readonly SynchronizationContext _ui;
    private readonly string _dataDir, _configPath, _logPath;
    private readonly ToolStripMenuItem _statusItem;
    private OpticloudConfig _cfg;
    private SearchForm? _form;
    private volatile bool _quiet;
    private bool _hotkeyOk;
    private volatile bool _stallReported;
    private readonly System.Threading.Timer _watchdog;
    private string _lastTip = "";
    private string? _balloonTab;

    public AgentContext(string dataDir, string configPath, OpticloudConfig cfg, string? configError, bool selfTest)
    {
        _cfg = cfg;
        _dataDir = dataDir;
        _configPath = configPath;
        Directory.CreateDirectory(dataDir);
        _logPath = Path.Combine(dataDir, "agent.log");
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        var dbPath = Path.Combine(dataDir, "opticloud.db");
        Log($"Arranque: Windows lleva {Environment.TickCount64 / 1000} s encendido; datos en {dataDir}");
        if (configError != null) Log(configError);
        Log("Arranque: abriendo base de datos");

        // Índice: conexión de escritura propia del hilo del vigilante.
        var writeDb = new OpticloudDb(dbPath);
        var indexer = new FileIndexer(writeDb, cfg.Indice.ExcluirNombres);
        var roots = cfg.Indice.CarpetasVigiladas.Select(PathUtil.Normalize).Where(Directory.Exists).ToList();
        _watcher = new IndexWatcher(indexer, roots) { IsRootPaused = IsRootPaused };
        _watcher.Log += Log;

        Log("Arranque: vigilante de archivos listo");
        _readDb = new OpticloudDb(dbPath);
        _search = new SearchService(_readDb);

        // Bandeja.
        _icons = new TrayIcons();
        _tray = new NotifyIcon { Icon = _icons.For(TrayState.Ok), Text = "Opticloud", Visible = true };
        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("Todo en orden") { Enabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Abrir Opticloud", null, (_, _) => OpenUi(null));
        menu.Items.Add($"Buscar ({cfg.Indice.AtajoBusqueda})", null, (_, _) => ShowSearch());
        menu.Items.Add("Revisar seguridad ahora", null, (_, _) => { _monitor!.ReviewNow(); _tray.ShowBalloonTip(3000, "Opticloud", "Revisando… te aviso si encuentro algo.", ToolTipIcon.None); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Salir de Opticloud", null, (_, _) => ExitThread());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => OpenUi(null);
        _tray.BalloonTipClicked += (_, _) => OpenUi(_balloonTab);

        Log("Arranque: bandeja lista");
        // Atajo global.
        _hotkeyWindow = new HotkeyWindow(ShowSearch);
        RegisterHotkey();

        // Monitor de seguridad (hilo propio).
        _monitor = new Monitor(dbPath, cfg, Log, toasts => _ui.Post(_ => ShowToasts(toasts), null), st => _ui.Post(_ => ApplyStatus(st), null));
        _monitor.Start();
        _watchdog = new System.Threading.Timer(Watchdog, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        // Recarga de configuración cuando la interfaz (o tú) guardan config.toml.
        if (Directory.Exists(Path.GetDirectoryName(configPath)))
        {
            _configWatcher = new FileSystemWatcher(Path.GetDirectoryName(configPath)!, Path.GetFileName(configPath)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            _configWatcher.Changed += (_, _) => _ui.Post(_ => ReloadConfig(), null);
            _configWatcher.Created += (_, _) => _ui.Post(_ => ReloadConfig(), null);
            _configWatcher.EnableRaisingEvents = true;
        }

        // Índice inicial / reconciliación en segundo plano y con baja prioridad.
        var bg = new Thread(() =>
        {
            Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_BEGIN);
            var sw = Stopwatch.StartNew();
            foreach (var r in roots)
            {
                if (IsRootPaused(r)) { Log($"Saltado {r}: modo silencio"); continue; }
                try
                {
                    var st = indexer.FullScan(r);
                    Log($"Índice {r}: {st.Entries} entradas en {st.ElapsedMs} ms ({indexer.LastErrors.Count} carpetas ilegibles)");
                }
                catch (Exception ex)
                {
                    // Un error del índice (p. ej. base de datos dañada) no debe tumbar a Opticloud: se recupera al reiniciarlo.
                    Log($"Error indexando {r}: {ex.Message}");
                    if (ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 11 or 26 })
                    {
                        Log("La base de datos está dañada: se reparará automáticamente en el próximo arranque.");
                        _ui.Post(_ => _tray.ShowBalloonTip(8000, "Opticloud", "Detecté daño en mi base de datos. Reinicia Opticloud (bandeja > Salir y ábrelo) para repararla; no se pierde tu historial.", ToolTipIcon.Warning), null);
                        break;
                    }
                }
            }
            Log($"Reconciliación total: {sw.ElapsedMilliseconds} ms, {indexer.Count()} entradas");
            Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_END);
            _watcher.Start();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
        }) { IsBackground = true, Name = "Opticloud.InitialIndex" };
        bg.Start();

        if (selfTest) SelfTest();
    }

    // ---------------- Estado y notificaciones ----------------

    private void ApplyStatus(MonitorStatus st)
    {
        var wasQuiet = _quiet;
        _quiet = st.Quiet.Quiet;
        if (wasQuiet && !_quiet) _watcher.Kick();

        TrayState state;
        string text;
        if (st.Urgent > 0) { state = TrayState.Urgente; text = $"{st.Urgent} alerta(s) urgente(s)"; }
        else if (st.Quiet.Quiet) { state = TrayState.Silencio; text = $"Modo silencio: {st.Quiet.Reason}"; }
        else if (st.Review > 0 || st.QuarantineExpired > 0 || !_hotkeyOk)
        {
            state = TrayState.Revisar;
            var parts = new List<string>();
            if (st.Review > 0) parts.Add($"{st.Review} para revisar");
            if (st.QuarantineExpired > 0) parts.Add($"cuarentena vencida ({st.QuarantineExpired})");
            if (!_hotkeyOk) parts.Add("atajo ocupado");
            text = string.Join(", ", parts);
        }
        else { state = TrayState.Ok; text = "Todo en orden"; }
        if (st.InboxPending > 0) text += $" · {st.InboxPending} archivo(s) por ordenar";

        var tip = "Opticloud — " + text;
        if (tip == _lastTip) return;
        _lastTip = tip;
        _tray.Icon = _icons.For(state);
        _tray.Text = tip.Length > 127 ? tip[..127] : tip;
        _statusItem.Text = text;
    }

    private void ShowToasts(List<Toast> toasts)
    {
        // Windows 11 muestra los globos como notificaciones. Uno a la vez: el último (más importante primero).
        var t = toasts.OrderByDescending(x => x.Level).First();
        _balloonTab = "seguridad";
        _tray.ShowBalloonTip(8000, t.Title, t.Body.Length > 250 ? t.Body[..250] + "…" : t.Body,
            t.Level == AlertLevel.Urgente ? ToolTipIcon.Warning : ToolTipIcon.Info);
        Log($"Notificación: {t.Title}");
    }

    // ---------------- Interfaz completa ----------------

    private void OpenUi(string? tab)
    {
        var exe = FindUiExe();
        if (exe == null) { _tray.ShowBalloonTip(5000, "Opticloud", "No encontré Opticloud.UI.exe junto al agente.", ToolTipIcon.Error); return; }
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        psi.ArgumentList.Add("--data"); psi.ArgumentList.Add(_dataDir);
        psi.ArgumentList.Add("--config"); psi.ArgumentList.Add(_configPath);
        if (tab != null) { psi.ArgumentList.Add("--tab"); psi.ArgumentList.Add(tab); }
        try { Process.Start(psi)?.Dispose(); } catch (Exception ex) { Log("No pude abrir la interfaz: " + ex.Message); }
    }

    private static string? FindUiExe()
    {
        var here = Path.Combine(AppContext.BaseDirectory, "Opticloud.UI.exe");
        if (File.Exists(here)) return here;
        // Desarrollo: bin del proyecto UI al lado.
        var dev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\Opticloud.UI\bin", AppContext.BaseDirectory.Contains(@"\Release\") ? "Release" : "Debug", @"net10.0-windows\Opticloud.UI.exe"));
        return File.Exists(dev) ? dev : null;
    }

    // ---------------- Configuración ----------------

    private void ReloadConfig()
    {
        var r = ConfigLoader.Load(_configPath);
        if (r.Error != null) { Log(r.Error); _tray.ShowBalloonTip(6000, "Opticloud", "config.toml tiene un error; sigo con la configuración anterior. " + r.Error, ToolTipIcon.Warning); return; }
        var hotkeyChanged = r.Config.Indice.AtajoBusqueda != _cfg.Indice.AtajoBusqueda;
        _cfg = r.Config;
        _monitor.UpdateConfig(_cfg);
        if (hotkeyChanged) RegisterHotkey();
        Log("Configuración recargada. (Las carpetas vigiladas nuevas se aplican al reiniciar Opticloud.)");
    }

    private void RegisterHotkey()
    {
        Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
        _hotkeyOk = false;
        if (!TryParseHotkey(_cfg.Indice.AtajoBusqueda, out var mods, out var key))
            Log($"Atajo inválido en config: '{_cfg.Indice.AtajoBusqueda}'. Ejemplo válido: Ctrl+Alt+F");
        else if (!Native.RegisterHotKey(_hotkeyWindow.Handle, HotkeyId, mods | Native.MOD_NOREPEAT, (uint)key))
            Log($"No pude registrar {_cfg.Indice.AtajoBusqueda}: otro programa ya lo usa. Cámbialo en Ajustes.");
        else { _hotkeyOk = true; Log($"Atajo registrado: {_cfg.Indice.AtajoBusqueda}"); }
    }

    /// <summary>"Ctrl+Alt+F", "Win+Shift+Space"... → modificadores + tecla.</summary>
    internal static bool TryParseHotkey(string text, out uint mods, out Keys key)
    {
        mods = 0; key = Keys.None;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        foreach (var p in parts[..^1])
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift" or "mayus": mods |= Native.MOD_SHIFT; break;
                case "win": mods |= Native.MOD_WIN; break;
                default: return false;
            }
        }
        var k = parts[^1].Equals("Espacio", StringComparison.OrdinalIgnoreCase) ? "Space" : parts[^1];
        return mods != 0 && Enum.TryParse(k, ignoreCase: true, out key) && key != Keys.None;
    }

    /// <summary>En modo silencio se pausa todo el índice; con REAPER abierto, además, nada de música aunque no haya silencio.</summary>
    private bool IsRootPaused(string root) =>
        _quiet || (ProcessProbe.IsReaperRunning() && _cfg.Indice.CarpetasMusica.Any(m => PathUtil.IsUnder(root, m) || (PathUtil.IsUnder(m, root) && root.Length > 3)));

    private void ShowSearch()
    {
        _form ??= new SearchForm(q => _search.Search(q, 40));
        _form.ShowCentered();
    }

    private static readonly object LogLock = new();

    private void Log(string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {msg}{Environment.NewLine}";
        lock (LogLock)
        {
            try { File.AppendAllText(_logPath, line); }
            catch (Exception ex)
            {
                // Si el log principal falla, se anota en %TEMP% para poder diagnosticarlo.
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "opticloud-agent-fallback.log"), line.TrimEnd() + $"  (log principal falló: {ex.Message}){Environment.NewLine}"); } catch { }
            }
        }
    }

    /// <summary>Vigilante: si el monitor no completa un ciclo en 3 min, deja constancia del paso en que se trabó.</summary>
    private void Watchdog(object? _)
    {
        var stalled = DateTime.UtcNow - _monitor.LastBeatUtc;
        if (stalled < TimeSpan.FromMinutes(3)) { _stallReported = false; return; }
        if (_stallReported) return;
        _stallReported = true;
        Log($"VIGILANTE: el monitor no completa un ciclo desde hace {stalled.TotalMinutes:0} min (paso: {_monitor.Step}).");
        _ui.Post(_ => { _tray.Icon = _icons.For(TrayState.Revisar); _tray.Text = $"Opticloud — el monitor no responde ({_monitor.Step})"; }, null);
    }

    private void SelfTest()
    {
        var t = new System.Windows.Forms.Timer { Interval = 15000 };
        t.Tick += (_, _) =>
        {
            t.Stop();
            var sw = Stopwatch.StartNew();
            ShowSearch();
            Application.DoEvents();
            Log($"SELFTEST popup visible en {sw.Elapsed.TotalMilliseconds:0.0} ms (primera vez)");
            _form!.Hide();
            sw.Restart();
            ShowSearch();
            Application.DoEvents();
            Log($"SELFTEST popup visible en {sw.Elapsed.TotalMilliseconds:0.0} ms (segunda vez)");
            _form!.Hide();
        };
        t.Start();
    }

    protected override void ExitThreadCore()
    {
        Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
        _watchdog.Dispose();
        _configWatcher?.Dispose();
        _monitor.Dispose();
        _watcher.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _icons.Dispose();
        _form?.Dispose();
        _hotkeyWindow.DestroyHandle();
        _readDb.Dispose();
        base.ExitThreadCore();
    }

    private sealed class HotkeyWindow : NativeWindow
    {
        private readonly Action _onHotkey;
        public HotkeyWindow(Action onHotkey) { _onHotkey = onHotkey; CreateHandle(new CreateParams()); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY) _onHotkey();
            base.WndProc(ref m);
        }
    }
}
