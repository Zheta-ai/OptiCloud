using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Opticloud.UI;

public partial class MainWindow : Window
{
    public MainWindow(string? tab)
    {
        InitializeComponent();
        if (Services.ConfigError != null)
            Loaded += (_, _) => MessageBox.Show(this, "config.toml tiene un error y se usan los valores por defecto:\n\n" + Services.ConfigError, "Opticloud", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (tab != null) GoTo(tab);
        Loaded += (_, _) => PlayOpenAnimation();
        StateChanged += (_, _) => UpdateMaxState();
        TitleSection.Text = "· " + ((Tabs.SelectedItem as TabItem)?.Header as string ?? "");
        Tabs.SelectionChanged += (s, e) =>
        {
            if (e.Source != Tabs) return;
            TitleSection.Text = "· " + ((Tabs.SelectedItem as TabItem)?.Header as string ?? "");
            switch ((Tabs.SelectedItem as TabItem)?.Tag as string)
            {
                case "inicio": Home.Refresh(); break;
                case "seguridad": Security.Refresh(); break;
                case "historial": History.Refresh(); break;
            }
        };
    }

    /// <summary>Al abrir: fundido + zoom suave de 97 % a 100 % (una sola vez).</summary>
    private void PlayOpenAnimation()
    {
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(420);
        Root.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)));
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, new System.Windows.Media.Animation.DoubleAnimation(0.97, 1, d) { EasingFunction = ease });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(0.97, 1, d) { EasingFunction = ease });
    }

    private void UpdateMaxState()
    {
        var max = WindowState == WindowState.Maximized;
        MaxBtn.Content = max ? "" : ""; // restaurar / maximizar
        MaxBtn.ToolTip = max ? "Restaurar" : "Maximizar";
        // Maximizada sin marco del sistema, Windows recorta unos píxeles en cada borde: se compensa.
        Root.Margin = max ? new Thickness(7) : new Thickness(0);
    }

    private void MinimizeClick(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object s, RoutedEventArgs e) => Close();

    public void GoTo(string tag)
    {
        foreach (TabItem t in Tabs.Items)
            if (string.Equals(t.Tag as string, tag, StringComparison.OrdinalIgnoreCase)) { Tabs.SelectedItem = t; return; }
    }

    /// <summary>Desarrollo: guarda una captura PNG de cada pestaña y cierra.</summary>
    public async Task CaptureAllTabsAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await Task.Delay(800);
        await Order.AnalyzeForScreenshotAsync();
        await Space.AnalyzeForScreenshotAsync();
        Search.QueryForScreenshot("beat");
        foreach (TabItem t in Tabs.Items)
        {
            Tabs.SelectedItem = t;
            await Task.Delay(700);
            UpdateLayout();
            var root = (FrameworkElement)Content;
            var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var ctx = visual.RenderOpen())
            {
                ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                ctx.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            }
            bmp.Render(visual);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(Path.Combine(dir, $"{Tabs.Items.IndexOf(t)}-{t.Tag}.png"));
            enc.Save(fs);
        }
        Close();
    }
}
