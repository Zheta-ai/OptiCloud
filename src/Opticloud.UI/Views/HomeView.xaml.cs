using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Opticloud.Core.Plans;
using Opticloud.Security;

namespace Opticloud.UI.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    public void Refresh()
    {
        if (Services.Db == null) return;
        var h = DateTime.Now.Hour;
        Greeting.Text = (h < 12 ? "Buenos días" : h < 19 ? "Buenas tardes" : "Buenas noches") + $", {Opticloud.Core.Sys.UserName.First()}";

        var store = new SecurityStore(Services.Db);
        var (urg, rev) = store.OpenCounts();
        HeroLine.Text = urg > 0 ? $"Hay {urg} alerta(s) urgente(s) esperándote."
                      : rev > 0 ? $"Todo bajo control: {rev} cosa(s) para revisar cuando puedas."
                      : "Todo en orden. Tu PC está vigilada y nada se mueve sin tu OK.";
        SecDot.Fill = (Brush)Application.Current.Resources[urg > 0 ? "Urgente" : rev > 0 ? "Revisar" : "Ok"];
        SecBig.Text = urg > 0 ? $"{urg} urgente(s)" : rev > 0 ? $"{rev} para revisar" : "Todo en orden";
        SecText.Text = urg + rev == 0
            ? "No encontré nada raro en lo que reviso. Ojo: Opticloud complementa al antivirus, no lo reemplaza."
            : "Abre Seguridad para ver qué es, por qué es raro y qué te recomiendo.";

        try
        {
            var ex = Services.Executor(Services.Db);
            var (freed, pending) = ex.SpaceAccounting();
            var q = ex.Quarantine();
            SpaceBig.Text = Plan.FormatBytes(freed) + " liberados";
            SpaceText.Text = $"En cuarentena: {q.Items} elemento(s), {Plan.FormatBytes(pending)} que se liberarán al vaciarla."
                             + (q.Expired.Count > 0 ? $" {q.Expired.Count} ya cumplieron los {Services.Config.Cuarentena.Dias} días: decide en Espacio." : "");
        }
        catch { SpaceBig.Text = "—"; SpaceText.Text = "Aún no hay acciones."; }

        var pendingInbox = Services.Db.GetMeta("inbox_pending");
        OrderBig.Text = pendingInbox != null ? $"{pendingInbox} archivo(s)" : "—";
        OrderText.Text = pendingInbox != null ? "Propuestas para Descargas y Escritorio (el agente las recalcula cada 10 min)." : "Analiza Descargas en la pestaña Orden.";
    }

    private MainWindow Main => (MainWindow)Window.GetWindow(this);
    private void GoSecurity(object s, RoutedEventArgs e) => Main.GoTo("seguridad");
    private void GoSpace(object s, RoutedEventArgs e) => Main.GoTo("espacio");
    private void GoOrder(object s, RoutedEventArgs e) => Main.GoTo("orden");
}
