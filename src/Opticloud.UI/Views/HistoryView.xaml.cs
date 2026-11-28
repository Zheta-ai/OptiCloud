using System.IO;
using System.Windows;
using System.Windows.Controls;
using Opticloud.Core.Actions;
using Opticloud.Core.Plans;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;

namespace Opticloud.UI.Views;

public partial class HistoryView : UserControl
{
    public HistoryView()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    public void Refresh()
    {
        if (Services.Db == null) return;
        var ex = Services.Executor(Services.Db);
        List.ItemsSource = ex.History(500).Select(h => new
        {
            E = h,
            Fecha = h.CreatedUtc.ToLocalTime().ToString("dd/MM HH:mm"),
            Accion = new ProposalRow(new ProposedAction(h.Kind, h.Source, h.Dest, h.RuleId, "", Risk.Bajo, true, 0), false).Kind,
            Nombre = Path.GetFileName(h.Source.TrimEnd('\\')),
            Detalle = h.Error ?? h.Dest ?? h.Reason,
        }).ToList();

        // Cambios del interruptor de inicio (tabla propia).
        _ = new StartupManager(Services.Db, new WindowsStartupRegistry()); // asegura que la tabla exista
        using var cmd = Services.Db.Command("SELECT id, name, new_value, at, undone FROM act_startup ORDER BY id DESC LIMIT 200");
        var rows = new List<object>();
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                rows.Add(new
                {
                    Id = r.GetInt64(0),
                    Name = r.GetString(1),
                    Cambio = StartupManager.IsEnabled((byte[])r.GetValue(2)) ? "habilitado" : "deshabilitado",
                    Fecha = PathUtil.FromUnixMs(r.GetInt64(3)).ToLocalTime().ToString("dd/MM HH:mm"),
                    Deshecho = r.GetInt32(4) == 1 ? "sí" : "",
                });
        StartupList.ItemsSource = rows;
    }

    private JournalEntry? Selected => List.SelectedItem?.GetType().GetProperty("E")!.GetValue(List.SelectedItem) as JournalEntry;

    private void UndoOne(object s, RoutedEventArgs e)
    {
        if (Selected is not { } h) return;
        var r = Services.Executor(Services.Db).Undo(h.Id);
        Status.Text = r.Message;
        Refresh();
    }

    private void UndoBatch(object s, RoutedEventArgs e)
    {
        if (Selected is not { } h) return;
        if (MessageBox.Show(Window.GetWindow(this), $"¿Deshacer todas las acciones del lote {h.BatchId}?", "Deshacer lote", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var res = Services.Executor(Services.Db).UndoBatch(h.BatchId);
        Status.Text = $"{res.Count(r => r.Ok)} deshechas, {res.Count(r => !r.Ok)} no se pudieron: " + string.Join(" | ", res.Where(r => !r.Ok).Select(r => r.Message).Take(3));
        Refresh();
    }

    private void UndoStartup(object s, RoutedEventArgs e)
    {
        if (StartupList.SelectedItem == null) return;
        var id = (long)StartupList.SelectedItem.GetType().GetProperty("Id")!.GetValue(StartupList.SelectedItem)!;
        var (ok, msg) = new StartupManager(Services.Db, new WindowsStartupRegistry()).Undo(id);
        Status.Text = msg;
        Refresh();
    }
}
