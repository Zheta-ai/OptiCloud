using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Opticloud.Core.Search;

namespace Opticloud.UI.Views;

public partial class SearchView : UserControl
{
    private sealed record Row(SearchResult R)
    {
        public string Name => (R.IsDir ? "📁 " : "") + R.Name;
        public string Folder => Path.GetDirectoryName(R.Path) ?? "";
        public string Mod => R.ModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy");
        public string Prev => R.PreviousPath ?? "";
    }

    public SearchView() => InitializeComponent();

    private void Changed(object s, TextChangedEventArgs e)
    {
        var sw = Stopwatch.StartNew();
        var res = new SearchService(Services.Db).Search(Query.Text, 200);
        Results.ItemsSource = res.Select(r => new Row(r)).ToList();
        if (Query.Text.Length > 0) Status.Text = $"{res.Count} resultado(s) en {sw.Elapsed.TotalMilliseconds:0.0} ms";
    }

    private SearchResult? Selected => (Results.SelectedItem as Row)?.R;

    private void Open(object s, RoutedEventArgs e) { if (Selected is { } r) Services.OpenWithShell(r.Path); }
    private void Reveal(object s, RoutedEventArgs e) { if (Selected is { } r) Services.Reveal(r.Path); }

    private void AddTag(object s, RoutedEventArgs e)
    {
        if (Selected is not { } r || string.IsNullOrWhiteSpace(TagBox.Text)) return;
        new SearchService(Services.Db).AddTag(r.Path, TagBox.Text);
        Status.Text = $"Etiqueta #{TagBox.Text.Trim().TrimStart('#')} agregada a {r.Name}. Búscala con #{TagBox.Text.Trim().TrimStart('#')}.";
    }

    private void RemoveTag(object s, RoutedEventArgs e)
    {
        if (Selected is not { } r || string.IsNullOrWhiteSpace(TagBox.Text)) return;
        new SearchService(Services.Db).RemoveTag(r.Path, TagBox.Text);
        Status.Text = $"Etiqueta quitada de {r.Name}.";
    }

    public void QueryForScreenshot(string q) => Query.Text = q;
}
