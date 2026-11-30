using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Rules;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;

namespace Opticloud.UI.Views;

public partial class OrderView : UserControl
{
    public OrderView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (Inbox.Items.Count > 0) return;
            foreach (var i in Services.Config.Orden.BandejasEntrada) Inbox.Items.Add(PathUtil.Normalize(i));
            Inbox.SelectedIndex = 0;
        };
        Proposals.Applied += _ => Analyze(this, new RoutedEventArgs());
    }

    private void ShowProposals() { Proposals.Visibility = Visibility.Visible; ReaperList.Visibility = Visibility.Collapsed; }

    private async void Analyze(object s, RoutedEventArgs e)
    {
        if (Inbox.SelectedItem is not string inbox) return;
        ShowProposals();
        AnalyzeBtn.IsEnabled = false;
        Status.Text = "Analizando " + inbox + "… (solo lectura)";
        try
        {
            var plan = await Task.Run(() => Simulate(inbox));
            Proposals.Show(plan);
            Status.Text = $"{plan.Actions.Count} propuesta(s) para {inbox}. Nada se ha tocado.";
        }
        catch (Exception ex) { Status.Text = "Error: " + ex.Message; }
        finally { AnalyzeBtn.IsEnabled = true; }
    }

    private static Plan Simulate(string inbox)
    {
        var engine = new InboxRulesEngine(Services.Config.Orden, Services.Zones(), new RegistryInstalledPrograms(), Services.ReaperUnits(), ProcessProbe.IsReaperRunning);
        return engine.Simulate(inbox);
    }

    /// <summary>Recorre Descargas, Escritorio y Documentos y propone llevar la U y certificados a D: y la música a E:.</summary>
    private async void Drives(object s, RoutedEventArgs e)
    {
        ShowProposals();
        DrivesBtn.IsEnabled = false;
        Status.Text = "Reconociendo archivos en " + string.Join(", ", Services.Config.Orden.FuentesOrganizar.Select(PathUtil.Normalize)) + "… (solo lectura)";
        try
        {
            var plan = await Task.Run(() => new DriveOrganizer(Services.Config.Orden, Services.Zones(), Services.ReaperUnits(), ProcessProbe.IsReaperRunning).Simulate());
            Proposals.Show(plan);
            var moves = plan.Actions.Count(a => a.Kind == ActionKind.Move);
            Status.Text = $"{moves} archivo(s) o proyecto(s) para llevar a su disco, {plan.Actions.Count - moves} aviso(s). " +
                          "Entre discos se copia, se verifica y recién entonces se borra el original. Nada se ha tocado.";
        }
        catch (Exception ex) { Status.Text = "Error: " + ex.Message; }
        finally { DrivesBtn.IsEnabled = true; }
    }

    /// <summary>Un clic: analiza el Escritorio, marca todo y pide UNA confirmación con el resumen antes de aplicar.</summary>
    private async void TidyDesktop(object s, RoutedEventArgs e)
    {
        ShowProposals();
        DesktopBtn.IsEnabled = false;
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Status.Text = "Analizando el Escritorio…";
        try
        {
            var cfg = Services.Config;
            var gameDirs = cfg.ModoSilencio.CarpetasJuegos.Select(PathUtil.Normalize)
                .Concat(Opticloud.Core.Zones.GameLibraryLocator.FindLibraries().Select(PathUtil.Normalize)).ToList();
            var plan = await Task.Run(() => new DesktopOrganizer(cfg.Orden, Services.Zones(), new RegistryInstalledPrograms(), Services.ReaperUnits(),
                ProcessProbe.IsReaperRunning, gameDirs).Simulate(desktop));
            if (!plan.Actions.Any(a => a.Kind != ActionKind.Flag)) { Proposals.Show(plan); Status.Text = "El Escritorio ya está ordenado."; return; }
            Proposals.Show(plan, preselectAll: true);
            Status.Text = $"{plan.Actions.Count} cosa(s) para ordenar en el Escritorio. Revisa el resumen y confirma.";
            await Proposals.ApplyAsync(); // muestra la confirmación; si dices que no, no se toca nada
        }
        catch (Exception ex) { Status.Text = "Error: " + ex.Message; }
        finally { DesktopBtn.IsEnabled = true; }
    }

    private async void Dates(object s, RoutedEventArgs e)
    {
        ShowProposals();
        var semester = Path.Combine(PathUtil.Normalize(Services.Config.Orden.CarpetaUniversidad), Services.Config.Orden.SemestreActual);
        Status.Text = "Buscando entregas sin fecha en " + semester + "…";
        var plan = await Task.Run(() => DeliverableNaming.ProposeForFolder(semester, Services.Zones()));
        Proposals.Show(plan);
        Status.Text = $"{plan.Actions.Count} entrega(s) sin fecha al inicio del nombre en {semester}. Renombrar es reversible.";
    }

    private async void Reaper(object s, RoutedEventArgs e)
    {
        if (ProcessProbe.IsReaperRunning()) { Status.Text = "REAPER está abierto: no analizo nada de música hasta que lo cierres."; return; }
        Proposals.Visibility = Visibility.Collapsed;
        ReaperList.Visibility = Visibility.Visible;
        ReaperBtn.IsEnabled = false;
        Status.Text = "Leyendo los .rpp (solo lectura)…";
        try
        {
            var units = await Task.Run(Services.ReaperUnits);
            Brush B(string k) => (Brush)Application.Current.Resources[k];
            ReaperList.ItemsSource = units.OrderByDescending(u => u.IsFragile).ThenBy(u => u.Folder).Select(u => new
            {
                Estado = u.IsFragile ? "FRÁGIL" : u.IsMovable ? "OK" : "FIJO",
                Color = B(u.IsFragile ? "Urgente" : u.IsMovable ? "Ok" : "Revisar"),
                Carpeta = u.Folder,
                Rpps = u.RppFiles.Count,
                Detalle = u.IsFragile
                    ? $"{u.FragileReason}. {ReaperAnalyzer.Recommendation}"
                    : !u.IsMovable ? u.NotMovableReason
                    : $"{u.ReferencedFiles.Count} medios, todo dentro y con rutas relativas. Limpiezas posibles: " +
                      string.Join(", ", u.Candidates.GroupBy(c => c.RuleId).Select(g => $"{g.Count()} {g.Key.Replace("reaper.", "")} ({Plan.FormatBytes(g.Sum(c => c.SizeBytes))})")),
            }).ToList();
            Status.Text = $"{units.Count} proyecto(s): {units.Count(u => u.IsFragile)} frágil(es). Opticloud nunca edita un .rpp ni mueve archivos sueltos de un proyecto.";
        }
        finally { ReaperBtn.IsEnabled = true; }
    }

    /// <summary>Para las capturas de desarrollo.</summary>
    public async Task AnalyzeForScreenshotAsync()
    {
        if (Inbox.Items.Count == 0) foreach (var i in Services.Config.Orden.BandejasEntrada) Inbox.Items.Add(PathUtil.Normalize(i));
        Inbox.SelectedIndex = 0;
        var inbox = (string)Inbox.SelectedItem; // leer el control en el hilo de la interfaz
        var plan = await Task.Run(() => Simulate(inbox));
        Proposals.Show(plan);
        Status.Text = $"{plan.Actions.Count} propuesta(s). Nada se ha tocado.";
    }
}
