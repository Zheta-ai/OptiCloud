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
        Tabs.SelectionChanged += (s, e) =>
        {
            if (e.Source != Tabs) return;
            switch ((Tabs.SelectedItem as TabItem)?.Tag as string)
            {
                case "inicio": Home.Refresh(); break;
                case "seguridad": Security.Refresh(); break;
                case "historial": History.Refresh(); break;
            }
        };
    }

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
