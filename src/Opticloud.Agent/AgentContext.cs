using System.Diagnostics;
using System.Drawing.Drawing2D;
using Opticloud.Core.Config;
using Opticloud.Core.Data;
using Opticloud.Core.Indexing;
using Opticloud.Core.Search;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;

namespace Opticloud.Agent;

/// <summary>
/// Prototipo del agente residente (Fase 2): bandeja, atajo global, buscador e índice con vigilante.
/// Solo LEE metadatos de las carpetas vigiladas; la base de datos va en la carpeta de datos indicada.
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
    private readonly System.Windows.Forms.Timer _quietTimer;
    private readonly OpticloudConfig _cfg;
    private readonly string _logPath;
    private SearchForm? _form;
    private volatile bool _reaperOpen;

    public AgentContext(string dataDir, OpticloudConfig cfg, bool selfTest)
    {
        _cfg = cfg;
        Directory.CreateDirectory(dataDir);
        _logPath = Path.Combine(dataDir, "agent.log");
        var dbPath = Path.Combine(dataDir, "opticloud.db");

        // Conexión de escritura: solo la usa el hilo del indexador/vigilante.
        var writeDb = new OpticloudDb(dbPath);
        var indexer = new FileIndexer(writeDb, cfg.Indice.ExcluirNombres);
        var roots = cfg.Indice.CarpetasVigiladas.Select(PathUtil.Normalize).Where(Directory.Exists).ToList();
        _watcher = new IndexWatcher(indexer, roots) { IsRootPaused = IsMusicPaused };
        _watcher.Log += Log;

        // Conexión de lectura (WAL permite leer mientras otro hilo escribe).
        _readDb = new OpticloudDb(dbPath);
        _search = new SearchService(_readDb);

        _icons = new TrayIcons();
        _tray = new NotifyIcon { Icon = _icons.For(TrayState.Ok), Text = "Opticloud — todo en orden", Visible = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Buscar (" + cfg.Indice.AtajoBusqueda + ")", null, (_, _) => ShowSearch());
        menu.Items.Add("Salir", null, (_, _) => ExitThread());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowSearch();

        _hotkeyWindow = new HotkeyWindow(ShowSearch);
        if (!TryParseHotkey(cfg.Indice.AtajoBusqueda, out var mods, out var key))
            Log($"Atajo inválido en config: '{cfg.Indice.AtajoBusqueda}'. Ejemplo válido: Ctrl+Alt+F");
        else if (!Native.RegisterHotKey(_hotkeyWindow.Handle, HotkeyId, mods | Native.MOD_NOREPEAT, (uint)key))
        {
            Log($"No pude registrar {cfg.Indice.AtajoBusqueda}: otro programa ya lo usa. Cámbialo en config.toml (indice.atajo_busqueda).");
            SetTray(TrayState.Revisar, $"Opticloud — atajo {cfg.Indice.AtajoBusqueda} ocupado");
        }
        else Log($"Atajo registrado: {cfg.Indice.AtajoBusqueda}");

        // Modo silencio mínimo para el prototipo: REAPER abierto pausa las carpetas de música.
        _quietTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _quietTimer.Tick += (_, _) => CheckQuiet();
        _quietTimer.Start();
        CheckQuiet();

        // Reconciliación inicial en un hilo de baja prioridad (CPU y E/S en modo segundo plano).
        var bg = new Thread(() =>
        {
            Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_BEGIN);
            var sw = Stopwatch.StartNew();
            foreach (var r in roots)
            {
                if (IsMusicPaused(r)) { Log($"Saltado {r}: REAPER abierto"); continue; }
                var st = indexer.FullScan(r);
                Log($"Índice {r}: {st.Entries} entradas en {st.ElapsedMs} ms ({indexer.LastErrors.Count} carpetas ilegibles)");
            }
            Log($"Reconciliación total: {sw.ElapsedMilliseconds} ms, {indexer.Count()} entradas");
            Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_END);
            _watcher.Start();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
        }) { IsBackground = true, Name = "Opticloud.InitialIndex" };
        bg.Start();

        if (selfTest)
        {
            var t = new System.Windows.Forms.Timer { Interval = 15000 };
            t.Tick += (_, _) =>
            {
                t.Stop();
                var sw = Stopwatch.StartNew();
                ShowSearch();
                Application.DoEvents();
                Log($"SELFTEST popup visible en {sw.Elapsed.TotalMilliseconds:0.0} ms (primera vez, incluye crear la ventana)");
                _form!.Hide();
                sw.Restart();
                ShowSearch();
                Application.DoEvents();
                Log($"SELFTEST popup visible en {sw.Elapsed.TotalMilliseconds:0.0} ms (segunda vez)");
                _form!.Hide();
            };
            t.Start();
        }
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

    private bool IsMusicPaused(string root) => _reaperOpen && _cfg.Indice.CarpetasMusica.Any(m => PathUtil.IsUnder(root, m) || PathUtil.IsUnder(m, root) && root.Length > 3);

    private void CheckQuiet()
    {
        var was = _reaperOpen;
        _reaperOpen = ProcessProbe.IsReaperRunning();
        if (was != _reaperOpen)
        {
            Log(_reaperOpen ? "REAPER abierto: pauso música." : "REAPER cerrado: reanudo.");
            SetTray(_reaperOpen ? TrayState.Silencio : TrayState.Ok, _reaperOpen ? "Opticloud — modo silencio (REAPER)" : "Opticloud — todo en orden");
            if (!_reaperOpen) _watcher.Kick();
        }
    }

    private void ShowSearch()
    {
        _form ??= new SearchForm(q => _search.Search(q, 40));
        _form.ShowCentered();
    }

    private void Log(string msg)
    {
        try { File.AppendAllText(_logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}"); } catch { }
    }

    private void SetTray(TrayState state, string text)
    {
        _tray.Icon = _icons.For(state);
        _tray.Text = text.Length > 63 ? text[..63] : text; // límite de Windows para el tooltip
    }

    protected override void ExitThreadCore()
    {
        _icons.Dispose();
        Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
        _quietTimer.Dispose();
        _watcher.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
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
