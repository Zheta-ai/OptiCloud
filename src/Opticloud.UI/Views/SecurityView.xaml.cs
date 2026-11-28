using System.Windows;
using System.Windows.Controls;
using Opticloud.Security;
using Opticloud.Security.Collectors;

namespace Opticloud.UI.Views;

public partial class SecurityView : UserControl
{
    public SecurityView()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    public void Refresh()
    {
        if (Services.Db == null) return;
        var store = new SecurityStore(Services.Db);
        var rows = store.ListAlerts(300, includeHandled: ShowHandled.IsChecked == true)
            .OrderByDescending(a => a.Status == "nueva").ThenByDescending(a => a.Level).ThenByDescending(a => a.Id)
            .Select(a => new AlertRow { A = a }).ToList();
        List.ItemsSource = rows;
        var (u, r) = store.OpenCounts();
        if (Summary.Text.Length == 0 || !Summary.Text.StartsWith("Revisé"))
            Summary.Text = u + r == 0 ? "No hay alertas abiertas. \"No encontré nada raro en lo que reviso\" no significa que la PC esté 100 % limpia: lo que no cubro está en el resumen de cada revisión."
                                      : $"{u} urgente(s) y {r} para revisar sin atender.";
    }

    private void Toggle(object s, RoutedEventArgs e) => Refresh();

    private async void Review(object s, RoutedEventArgs e)
    {
        ReviewBtn.IsEnabled = false;
        ReviewBtn.Content = "Revisando…";
        try
        {
            var report = await Task.Run(() =>
            {
                using var db = Services.OpenDb();
                var engine = new SecurityEngine(db);
                var rep = engine.RunFullReview();
                engine.Persist(rep, Services.Config.General.ModoAprendizaje);
                return rep;
            });
            Summary.Text = report.Summary();
        }
        catch (Exception ex) { Summary.Text = "La revisión falló: " + ex.Message; }
        finally { ReviewBtn.IsEnabled = true; ReviewBtn.Content = "Revisar ahora"; Refresh(); }
    }

    private static AlertRow Row(object s) => (AlertRow)((FrameworkElement)s).Tag;

    private void Dismiss(object s, RoutedEventArgs e)
    {
        var r = Row(s);
        if (MessageBox.Show(Window.GetWindow(this), $"¿Ignorar siempre esta alerta?\n\n{r.Title}\n\nSolo se silencia esta alerta concreta. Puedes deshacerlo en Ajustes > Lista de confianza.",
                "Es mío", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        new SecurityStore(Services.Db).DismissForever(r.A);
        Services.BumpTrust();
        Refresh();
    }

    private void MarkReviewed(object s, RoutedEventArgs e)
    {
        new SecurityStore(Services.Db).SetAlertStatus(Row(s).A.Id, "revisada");
        Refresh();
    }

    private async void Scan(object s, RoutedEventArgs e)
    {
        var r = Row(s);
        var btn = (Button)s;
        btn.IsEnabled = false;
        btn.Content = "Analizando…";
        try
        {
            var (code, output) = await Task.Run(() => DefenderMonitor.Scan(r.A.Subject!, TimeSpan.FromMinutes(10)));
            var msg = code switch
            {
                0 => "Defender no encontró amenazas en este archivo.",
                2 => "Defender ENCONTRÓ una amenaza. Abre Seguridad de Windows > Historial de protección para ver qué hizo.",
                _ => $"Defender terminó con código {code}.",
            };
            MessageBox.Show(Window.GetWindow(this), msg + "\n\n" + output, "Analizar con Defender", MessageBoxButton.OK, code == 2 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "Analizar con Defender", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { btn.Content = "Analizar con Defender"; btn.IsEnabled = true; }
    }

    private void Reveal(object s, RoutedEventArgs e) => Services.Reveal(Row(s).A.Subject!);
}
