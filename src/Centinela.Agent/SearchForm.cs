using System.Diagnostics;
using Centinela.Core.Plans;
using Centinela.Core.Search;

namespace Centinela.Agent;

/// <summary>Buscador tipo Spotlight. Ventana ligera dentro del agente para que abra al instante.</summary>
internal sealed class SearchForm : Form
{
    private static readonly Color Bg = Color.FromArgb(32, 32, 36);
    private static readonly Color Fg = Color.FromArgb(235, 235, 240);
    private static readonly Color Dim = Color.FromArgb(150, 150, 160);

    private readonly TextBox _box;
    private readonly ListView _list;
    private readonly Label _status;
    private readonly Func<string, IReadOnlyList<SearchResult>> _search;

    public SearchForm(Func<string, IReadOnlyList<SearchResult>> search)
    {
        _search = search;
        Text = "Centinela â€” Buscar";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        BackColor = Bg;
        Size = new Size(760, 420);
        Padding = new Padding(10);

        _box = new TextBox
        {
            Dock = DockStyle.Top, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(45, 45, 50), ForeColor = Fg,
            Font = new Font("Segoe UI", 15f), PlaceholderText = "Buscar archivosâ€¦  (ext:pdf  tipo:audio  en:Universidad  #etiqueta)",
        };
        _list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None,
            BorderStyle = BorderStyle.None, BackColor = Bg, ForeColor = Fg, Font = new Font("Segoe UI", 10f), MultiSelect = false,
        };
        _list.Columns.Add("Nombre", 300);
        _list.Columns.Add("Carpeta", 420);
        _status = new Label { Dock = DockStyle.Bottom, Height = 22, ForeColor = Dim, Font = new Font("Segoe UI", 8.5f), TextAlign = ContentAlignment.MiddleLeft };
        Controls.Add(_list);
        Controls.Add(new Panel { Dock = DockStyle.Top, Height = 8, BackColor = Bg });
        Controls.Add(_box);
        Controls.Add(_status);

        _box.TextChanged += (_, _) => RunSearch();
        _list.DoubleClick += (_, _) => OpenSelected(reveal: false);
        Deactivate += (_, _) => Hide();
        KeyDown += OnKey;
    }

    public void ShowCentered()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + area.Height / 5);
        _box.SelectAll();
        Show();
        Activate();
        Native.SetForegroundWindow(Handle);
        _box.Focus();
    }

    private void RunSearch()
    {
        var sw = Stopwatch.StartNew();
        var results = _search(_box.Text);
        var ms = sw.Elapsed.TotalMilliseconds;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in results)
        {
            var folder = Path.GetDirectoryName(r.Path) ?? "";
            var item = new ListViewItem((r.IsDir ? "ðŸ“ " : "") + r.Name) { Tag = r };
            item.SubItems.Add(r.PreviousPath != null ? $"{folder}   (antes: {Path.GetDirectoryName(r.PreviousPath)})" : folder);
            _list.Items.Add(item);
        }
        if (_list.Items.Count > 0) _list.Items[0].Selected = true;
        _list.EndUpdate();
        _status.Text = _box.Text.Length == 0 ? "Enter abre Â· Ctrl+Enter abre la ubicaciÃ³n Â· Esc cierra"
            : $"{results.Count} resultado(s) en {ms:0.0} ms";
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Escape: Hide(); e.Handled = true; break;
            case Keys.Enter: OpenSelected(reveal: e.Control); e.Handled = e.SuppressKeyPress = true; break;
            case Keys.Down: MoveSelection(+1); e.Handled = true; break;
            case Keys.Up: MoveSelection(-1); e.Handled = true; break;
        }
    }

    private void MoveSelection(int delta)
    {
        if (_list.Items.Count == 0) return;
        var i = _list.SelectedIndices.Count > 0 ? _list.SelectedIndices[0] : -1;
        i = Math.Clamp(i + delta, 0, _list.Items.Count - 1);
        _list.Items[i].Selected = true;
        _list.EnsureVisible(i);
    }

    private void OpenSelected(bool reveal)
    {
        if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not SearchResult r) return;
        // Sin armar cadenas de comando: cada argumento va por separado.
        var psi = reveal || r.IsDir
            ? new ProcessStartInfo("explorer.exe") { UseShellExecute = false }
            : new ProcessStartInfo(r.Path) { UseShellExecute = true };
        if (reveal) psi.ArgumentList.Add("/select," + r.Path);
        else if (r.IsDir) psi.ArgumentList.Add(r.Path);
        try { Process.Start(psi)?.Dispose(); Hide(); }
        catch (Exception ex) { _status.Text = "No pude abrirlo: " + ex.Message; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RunSearch();
    }

    public static string FormatSize(long b) => Plan.FormatBytes(b);
}
