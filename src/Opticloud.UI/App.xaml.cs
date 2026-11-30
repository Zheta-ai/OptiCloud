using System.IO;
using System.Windows;

namespace Opticloud.UI;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _showSignal;

    private static void LogCrash(Exception ex)
    {
        try
        {
            var dir = string.IsNullOrEmpty(Services.DataDir) ? Path.GetTempPath() : Services.DataDir;
            File.AppendAllText(Path.Combine(dir, "ui-error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}\n\n");
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, ev) =>
        {
            LogCrash(ev.Exception);
            MessageBox.Show("Opticloud encontró un error y lo anotó en ui-error.log:\n\n" + ev.Exception.Message, "Opticloud", MessageBoxButton.OK, MessageBoxImage.Error);
            ev.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => { if (ev.ExceptionObject is Exception ex) LogCrash(ex); };
        TaskScheduler.UnobservedTaskException += (_, ev) => { LogCrash(ev.Exception); ev.SetObserved(); };

        string? data = null, config = null, tab = null, screenshots = null;
        var a = e.Args;
        for (int i = 0; i < a.Length; i++)
        {
            switch (a[i])
            {
                case "--data" when i + 1 < a.Length: data = a[++i]; break;
                case "--config" when i + 1 < a.Length: config = a[++i]; break;
                case "--tab" when i + 1 < a.Length: tab = a[++i]; break;
                case "--screenshot" when i + 1 < a.Length: screenshots = a[++i]; break;
            }
        }

        // Una sola ventana: si ya está abierta, se le pide que se muestre y esta instancia sale.
        if (screenshots == null)
        {
            _single = new Mutex(true, @"Local\Opticloud.UI", out var first);
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Opticloud.UI.Show");
            if (!first) { _showSignal.Set(); Shutdown(); return; }
        }

        // Tablas con el fondo de la paleta, heredando el estilo Fluent (en XAML, BasedOn tomaría el tema clásico).
        if (TryFindResource(typeof(System.Windows.Controls.ListView)) is Style fluentList)
        {
            var s = new Style(typeof(System.Windows.Controls.ListView), fluentList);
            s.Setters.Add(new Setter(System.Windows.Controls.Control.BackgroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0x01, 0x00, 0x03))));
            s.Setters.Add(new Setter(System.Windows.Controls.Control.BorderBrushProperty, Resources["CardBorder"]));
            Resources[typeof(System.Windows.Controls.ListView)] = s;
        }

        Services.Init(data, config);

        // Abrir Opticloud desde el acceso directo también arranca el agente de la bandeja si no está corriendo.
        if (screenshots == null && System.Diagnostics.Process.GetProcessesByName("Opticloud.Agent").Length == 0)
        {
            var agent = Path.Combine(AppContext.BaseDirectory, "Opticloud.Agent.exe");
            if (File.Exists(agent)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(agent) { UseShellExecute = false })?.Dispose();
        }
        var w = new MainWindow(tab);
        MainWindow = w;
        w.Show();

        if (_showSignal != null)
        {
            var signal = _showSignal;
            new Thread(() =>
            {
                while (signal.WaitOne())
                    Dispatcher.Invoke(() => { if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal; w.Activate(); });
            }) { IsBackground = true }.Start();
        }

        if (screenshots != null) _ = w.CaptureAllTabsAsync(screenshots);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services.Dispose();
        _single?.Dispose();
        base.OnExit(e);
    }
}
