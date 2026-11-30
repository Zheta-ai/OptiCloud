using System.Text;
using System.Windows;
using System.Windows.Controls;
using Opticloud.Core.Actions;
using Opticloud.Core.Plans;

namespace Opticloud.UI.Views;

/// <summary>Lista de propuestas con casillas. Nada se aplica sin confirmación explícita.</summary>
public partial class ProposalsPanel : UserControl
{
    private List<ProposalRow> _rows = [];
    private Plan? _plan;
    public event Action<BatchResult>? Applied;

    public ProposalsPanel() => InitializeComponent();

    /// <summary>Las propuestas llegan SIN marcar, salvo que <paramref name="preselectLowRisk"/> marque las de riesgo bajo.</summary>
    public void Show(Plan plan, bool preselectLowRisk = false, bool preselectAll = false)
    {
        _plan = plan;
        _rows = plan.Actions.Select(a => new ProposalRow(a, (preselectAll || (preselectLowRisk && a.Risk == Risk.Bajo)) &&
            a.Kind is ActionKind.Move or ActionKind.Rename or ActionKind.Quarantine or ActionKind.DeleteRegenerable)).ToList();
        List.ItemsSource = _rows;
        Notes.Text = string.Join("\n", plan.Notes);
        Changed(null, null);
    }

    private void Changed(object? s, RoutedEventArgs? e)
    {
        var sel = _rows.Where(r => r.Selected && r.Actionable).ToList();
        Counter.Text = $"{sel.Count} de {_rows.Count(r => r.Actionable)} seleccionadas · {Plan.FormatBytes(sel.Sum(r => r.Action.SizeBytes))}";
        ApplyBtn.IsEnabled = sel.Count > 0;
    }

    private void All(object s, RoutedEventArgs e) { foreach (var r in _rows.Where(r => r.Actionable)) r.Selected = true; Changed(null, null); }
    private void None(object s, RoutedEventArgs e) { foreach (var r in _rows) r.Selected = false; Changed(null, null); }

    private void Preview(object s, RoutedEventArgs e)
    {
        if (_plan == null) return;
        var sel = new Plan(_plan.Title + " (solo seleccionadas)");
        sel.Actions.AddRange(_rows.Where(r => r.Selected).Select(r => r.Action));
        var win = new Window
        {
            Title = "Vista previa (no se ha aplicado nada)", Width = 1000, Height = 640, Owner = Window.GetWindow(this),
            Content = new TextBox { Text = (sel.Actions.Count > 0 ? sel : _plan).RenderBeforeAfter(), IsReadOnly = true, FontFamily = new("Cascadia Mono, Consolas"),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(12) },
        };
        win.ShowDialog();
    }

    private async void Apply(object s, RoutedEventArgs e) => await ApplyAsync();

    /// <summary>Aplica lo marcado tras la confirmación con resumen (también lo usa el botón de un clic).</summary>
    public async Task ApplyAsync()
    {
        var sel = _rows.Where(r => r.Selected && r.Actionable).Select(r => r.Action).ToList();
        if (sel.Count == 0 || _plan == null) return;
        var sb = new StringBuilder();
        foreach (var g in sel.GroupBy(a => a.Kind))
            sb.AppendLine($"• {new ProposalRow(g.First(), false).Kind}: {g.Count()} ({Plan.FormatBytes(g.Sum(a => a.SizeBytes))})");
        var irreversible = sel.Where(a => !a.Reversible).ToList();
        if (irreversible.Count > 0) sb.AppendLine($"\n⚠ {irreversible.Count} NO se pueden deshacer (borrado de temporales/cachés regenerables).");
        sb.AppendLine("\nLo demás queda en Historial con Deshacer. ¿Aplicar?");
        if (MessageBox.Show(Window.GetWindow(this), sb.ToString(), "Confirmar", MessageBoxButton.YesNo,
                irreversible.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        ApplyBtn.IsEnabled = false;
        ApplyBtn.Content = "Aplicando…";
        try
        {
            var title = _plan.Title;
            var result = await Task.Run(() =>
            {
                using var db = Services.OpenDb();
                return Services.Executor(db).Execute(title, sel);
            });
            MessageBox.Show(Window.GetWindow(this),
                $"Hechas: {result.Done} · Omitidas: {result.Skipped} · Fallidas: {result.Failed}\n" +
                $"Liberado ya: {Plan.FormatBytes(result.BytesFreed)} · A cuarentena: {Plan.FormatBytes(result.BytesToQuarantine)}\n\n" +
                string.Join("\n", result.Messages.Take(25)) + (result.Messages.Count > 25 ? "\n…" : ""),
                "Resultado", MessageBoxButton.OK, result.Failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            Applied?.Invoke(result);
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { ApplyBtn.Content = "Aplicar seleccionadas"; Changed(null, null); }
    }
}
