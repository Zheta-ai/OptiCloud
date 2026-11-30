using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Opticloud.Core.Actions;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Space;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;

namespace Opticloud.UI.Views;

public partial class SpaceView : UserControl
{
    private CancellationTokenSource? _dupCts;

    public SpaceView()
    {
        InitializeComponent();
        Loaded += (_, _) => { RefreshAccounting(); LoadStartup(); LoadQuarantine(); };
        Cleanup.Applied += _ => { RefreshAccounting(); LoadQuarantine(); };
        Dups.Applied += _ => { RefreshAccounting(); LoadQuarantine(); };
    }

    private void RefreshAccounting()
    {
        try
        {
            var (freed, pending) = Services.Executor(Services.Db).SpaceAccounting();
            Accounting.Text = $"Espacio ya liberado: {Plan.FormatBytes(freed)} · Se liberará al vaciar la cuarentena: {Plan.FormatBytes(pending)}" +
                              (Services.Config.Cuarentena.UsarPapelera ? " · (modo Papelera de Windows)" : "");
        }
        catch (Exception ex) { Accounting.Text = ex.Message; }
    }

    // ---------------- Regenerables y grandes ----------------

    private async void Analyze(object s, RoutedEventArgs e)
    {
        AnalyzeBtn.IsEnabled = false;
        AnalyzeStatus.Text = "Midiendo (puede tardar ~30 s: Temp tiene cientos de miles de archivos)…";
        try
        {
            var plan = await Task.Run(BuildCleanupPlan);
            Cleanup.Show(plan);
            AnalyzeStatus.Text = $"Regenerable: {Plan.FormatBytes(plan.TotalBytes(ActionKind.DeleteRegenerable))} · Grandes/viejos: {Plan.FormatBytes(plan.TotalBytes(ActionKind.Quarantine))}. Nada se ha tocado.";
        }
        catch (Exception ex) { AnalyzeStatus.Text = "Error: " + ex.Message; }
        finally { AnalyzeBtn.IsEnabled = true; }
    }

    private static Plan BuildCleanupPlan()
    {
        var cfg = Services.Config;
        var plan = CleanupCatalog.Analyze(CleanupLocations.ForCurrentUser(), cfg.Espacio.DiasTemp, cfg.Espacio.DiasVolcados, IsGameRunning);
        using var db = Services.OpenDb();
        var reliable = db.GetMeta("atime_reliable");
        if (reliable == null)
        {
            reliable = LastAccessProbe.Run(Path.Combine(Services.DataDir, "probe")).Reliable ? "1" : "0";
            db.SetMeta("atime_reliable", reliable);
        }
        var zones = Services.Zones();
        var units = Services.ReaperUnits();
        var pinned = ReaperAnalyzer.PinnedFiles(units);
        var large = LargeOldFinder.Find(db, cfg.Espacio.GrandeMb * 1024L * 1024, cfg.Espacio.GrandeViejoMb * 1024L * 1024, cfg.Espacio.DiasSinUso, reliable == "1",
            p => zones.IsProtected(p, out _) || pinned.Contains(p) || ReaperAnalyzer.UnitContaining(units, p) != null);
        plan.Actions.AddRange(large.Actions);
        plan.Notes.AddRange(large.Notes);
        return plan;
    }

    /// <summary>
    /// ¿Hay un juego abierto (aunque sea en segundo plano)? Para no proponer borrar cachés de shaders en uso.
    /// Aquí sí cuenta cualquier proceso de las carpetas de juegos (salvo apps de fondo conocidas).
    /// </summary>
    private static bool IsGameRunning()
    {
        var cfg = Services.Config.ModoSilencio;
        var dirs = cfg.CarpetasJuegos.Select(PathUtil.Normalize).ToList();
        var exceptions = new HashSet<string>(cfg.Excepciones, StringComparer.OrdinalIgnoreCase) { "winrtutil64.exe", "winrtutil32.exe" };
        return Opticloud.Security.Native.ProcessSnapshot.Take(withCommandLine: false)
            .Any(p => p.Path != null && !exceptions.Contains(p.Name) && !p.Path.Contains(@"\wallpaper_engine\", StringComparison.OrdinalIgnoreCase)
                      && dirs.Any(d => PathUtil.IsUnder(p.Path, d)));
    }

    // ---------------- Duplicados ----------------

    private async void Duplicates(object s, RoutedEventArgs e)
    {
        _dupCts = new CancellationTokenSource();
        DupBtn.IsEnabled = false; DupCancel.IsEnabled = true;
        DupStatus.Text = "Buscando duplicados (tamaño → hash parcial → hash completo)…";
        var sw = Stopwatch.StartNew();
        try
        {
            var ct = _dupCts.Token;
            var (plan, hashed) = await Task.Run(() => FindDuplicates(ct), ct);
            Dups.Show(plan);
            DupStatus.Text = $"{plan.Actions.Count} copia(s) sobrantes, {Plan.FormatBytes(plan.TotalBytes())}. {hashed} archivos con hash completo, {sw.Elapsed.TotalSeconds:0} s.";
        }
        catch (OperationCanceledException) { DupStatus.Text = "Cancelado."; }
        catch (Exception ex) { DupStatus.Text = "Error: " + ex.Message; }
        finally { DupBtn.IsEnabled = true; DupCancel.IsEnabled = false; }
    }

    private void CancelDup(object s, RoutedEventArgs e) => _dupCts?.Cancel();

    private static (Plan, int) FindDuplicates(CancellationToken ct)
    {
        var cfg = Services.Config;
        var zones = Services.Zones();
        var units = Services.ReaperUnits();
        var pinned = ReaperAnalyzer.PinnedFiles(units);
        var personal = cfg.Indice.CarpetasVigiladas.Select(PathUtil.Normalize).ToList();
        using var db = Services.OpenDb();
        var files = new List<(string, long)>();
        using (var cmd = db.Command("SELECT path, size FROM files WHERE is_dir=0 AND size >= $m"))
        {
            cmd.Parameters.AddWithValue("$m", cfg.Espacio.DuplicadosTamanoMinimoKb * 1024L);
            using var r = cmd.ExecuteReader();
            while (r.Read()) files.Add((r.GetString(0), r.GetInt64(1)));
        }
        var finder = new DuplicateFinder(cfg.Espacio.DuplicadosTamanoMinimoKb * 1024L,
            p => !personal.Any(r => PathUtil.IsUnder(p, r)) || zones.IsProtected(p, out _) || pinned.Contains(p) || ReaperAnalyzer.UnitContaining(units, p) != null,
            cfg.Orden.BandejasEntrada.Select(PathUtil.Normalize));
        var groups = finder.Find(files, ct);
        var plan = new Plan("Duplicados");
        foreach (var g in groups)
            foreach (var f in g.Files.Where(f => !f.Equals(g.Keep, StringComparison.OrdinalIgnoreCase)))
                plan.Actions.Add(new ProposedAction(ActionKind.Quarantine, f, null, "space.duplicate",
                    $"Idéntico a {g.Keep} (se conserva porque {g.KeepReason})", Risk.Bajo, true, g.Size));
        if (finder.SkippedCloudOnly > 0) plan.Notes.Add($"{finder.SkippedCloudOnly} archivo(s) solo en la nube no se leyeron para no forzar su descarga.");
        return (plan, finder.FilesHashedFull);
    }

    // ---------------- Programas y juegos ----------------

    private async void LoadPrograms(object s, RoutedEventArgs e)
    {
        var (progs, games) = await Task.Run(() => (UsageSources.Programs(), UsageSources.SteamGames()));
        var now = DateTime.UtcNow;
        string Ago(DateTime? d) => d == null ? "sin dato" : $"hace {(int)(now - d.Value).TotalDays} días ({d.Value.ToLocalTime():dd/MM/yyyy})";
        Programs.ItemsSource = progs.OrderBy(p => p.LastUsedUtc ?? DateTime.MinValue).Select(p => new { P = p, Name = p.Name, Size = p.SizeBytes is long b ? Plan.FormatBytes(b) : "?", Last = Ago(p.LastUsedUtc) }).ToList();
        Games.ItemsSource = games.Select(g => new { G = g, Size = Plan.FormatBytes(g.SizeBytes), Last = Ago(g.LastPlayedUtc) }).ToList();
    }

    private async void Uninstall(object s, RoutedEventArgs e)
    {
        if (Programs.SelectedItem == null) return;
        var p = (ProgramUsage)Programs.SelectedItem.GetType().GetProperty("P")!.GetValue(Programs.SelectedItem)!;
        if (string.IsNullOrWhiteSpace(p.UninstallCommand)) { MessageBox.Show("Este programa no registró un desinstalador. Usa Configuración > Aplicaciones."); return; }
        // Algunos launchers (Riot) no dejan desinstalar mientras están abiertos: se avisa en la MISMA confirmación.
        var blocking = LauncherGuard.Blocking(p.UninstallCommand);
        var extra = blocking is { } b
            ? $"\n\nAntes cerraré {b.Launcher}, que está abierto y bloquea la desinstalación ({string.Join(", ", b.Processes)}). Si tienes una partida abierta, se cerrará."
            : "";
        if (MessageBox.Show(Window.GetWindow(this), $"Se abrirá el desinstalador oficial de:\n\n{p.Name}\n\nComando: {p.UninstallCommand}{extra}\n\nOpticloud no borra carpetas por su cuenta. ¿Continuar?",
                "Desinstalar", MessageBoxButton.YesNo, blocking != null ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (blocking is { } bl)
        {
            UninstallBtn.IsEnabled = false;
            UninstallBtn.Content = "Cerrando " + bl.Launcher + "…";
            await Task.Run(() => LauncherGuard.Close(bl.Processes));
            await Task.Delay(1500); // margen para que liberen sus archivos
            UninstallBtn.Content = "Desinstalar seleccionado…";
            UninstallBtn.IsEnabled = true;
            if (LauncherGuard.Blocking(p.UninstallCommand) is { } still)
            {
                MessageBox.Show(Window.GetWindow(this), $"No pude cerrar del todo {still.Launcher} ({string.Join(", ", still.Processes)}). Ciérralo desde su icono en la bandeja y vuelve a intentarlo.",
                    "Desinstalar", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        var cmd = Environment.ExpandEnvironmentVariables(p.UninstallCommand.Trim());
        string exe, args;
        if (cmd.StartsWith('"')) { var end = cmd.IndexOf('"', 1); exe = cmd[1..end]; args = cmd[(end + 1)..].Trim(); }
        else { var i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); exe = i > 0 ? cmd[..(i + 4)] : cmd; args = i > 0 ? cmd[(i + 4)..].Trim() : ""; }
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Restos que deja el desinstalador de Riot (VALORANT, LoL): a cuarentena, solo si el juego ya no está instalado.</summary>
    private async void RiotCleanup(object s, RoutedEventArgs e)
    {
        RiotBtn.IsEnabled = false;
        try
        {
            var found = await Task.Run(() => RiotLeftovers.Find(new RegistryInstalledPrograms()));
            if (found.Count == 0)
            {
                MessageBox.Show(Window.GetWindow(this), "No hay restos de juegos de Riot desinstalados.\n(Si el juego sigue instalado o abierto, primero desinstálalo.)", "Restos de Riot");
                return;
            }
            var movable = found.Where(f => !f.NeedsAdmin).ToList();
            var admin = found.Where(f => f.NeedsAdmin).ToList();
            var msg = string.Join("\n", movable.Select(f => $"• {f.Product}: {f.Path} ({Plan.FormatBytes(f.Size)})"));
            if (admin.Count > 0) msg += "\n\nNecesitan permisos de administrador (no los toco):\n" + string.Join("\n", admin.Select(f => $"• {f.Path} ({Plan.FormatBytes(f.Size)})"));
            if (movable.Count == 0) { MessageBox.Show(Window.GetWindow(this), msg, "Restos de Riot"); return; }
            if (MessageBox.Show(Window.GetWindow(this), $"Restos de juegos ya desinstalados:\n\n{msg}\n\nVan a la cuarentena ({Services.Config.Cuarentena.Dias} días, se pueden restaurar). ¿Continuar?",
                    "Restos de Riot", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var actions = movable.Select(f => new ProposedAction(ActionKind.Quarantine, f.Path, null, "riot.restos",
                $"Restos de {f.Product} tras desinstalarlo", Risk.Bajo, true, f.Size)).ToList();
            var r = await Task.Run(() => { using var db = Services.OpenDb(); return Services.Executor(db).Execute("Restos de Riot", actions); });
            MessageBox.Show(Window.GetWindow(this), $"Hechas: {r.Done} · Omitidas: {r.Skipped} · Fallidas: {r.Failed}\n\n" + string.Join("\n", r.Messages), "Restos de Riot");
            LoadQuarantine(); RefreshAccounting();
        }
        finally { RiotBtn.IsEnabled = true; }
    }

    private void UninstallGame(object s, RoutedEventArgs e)
    {
        if (Games.SelectedItem == null) return;
        var g = (GameUsage)Games.SelectedItem.GetType().GetProperty("G")!.GetValue(Games.SelectedItem)!;
        if (!System.Text.RegularExpressions.Regex.IsMatch(g.AppId, @"^\d+$")) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Se abrirá Steam para desinstalar {g.Name} ({Plan.FormatBytes(g.SizeBytes)}).\nOpticloud nunca borra carpetas de juegos. ¿Continuar?",
                "Desinstalar juego", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Services.OpenWithShell($"steam://uninstall/{g.AppId}");
    }

    // ---------------- Inicio de Windows ----------------

    private void LoadStartup()
    {
        var mgr = new StartupManager(Services.Db, new WindowsStartupRegistry());
        Startup.ItemsSource = mgr.List().Select(x => new
        {
            E = x,
            Estado = x.Enabled ? "Habilitado" : "Deshabilitado",
            Donde = x.NeedsAdmin ? "para todos" : "tu usuario",
            Boton = x.Enabled ? "Deshabilitar" : "Habilitar",
            Puede = !x.NeedsAdmin,
        }).OrderBy(x => x.E.Name).ToList();
    }

    private void ToggleStartup(object s, RoutedEventArgs e)
    {
        var item = ((FrameworkElement)s).Tag;
        var entry = (StartupEntry)item.GetType().GetProperty("E")!.GetValue(item)!;
        var enable = !entry.Enabled;
        if (MessageBox.Show(Window.GetWindow(this), $"{(enable ? "Habilitar" : "Deshabilitar")} el arranque automático de {entry.Name}?\n\nNo se borra nada y se puede deshacer.",
                "Inicio de Windows", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var (ok, msg, _) = new StartupManager(Services.Db, new WindowsStartupRegistry()).SetEnabled(entry, enable);
        MessageBox.Show(Window.GetWindow(this), msg, "Inicio de Windows", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        LoadStartup();
    }

    // ---------------- Cuarentena ----------------

    private void LoadQuarantine()
    {
        try
        {
            var ex = Services.Executor(Services.Db);
            var q = ex.Quarantine();
            var items = ex.History(2000).Where(h => h.Kind == ActionKind.Quarantine && h.Status == EntryStatus.Hecho && h.Dest != "papelera:").ToList();
            Quarantine.ItemsSource = items.Select(h => new
            {
                E = h,
                Nombre = Path.GetFileName(h.Source.TrimEnd('\\')),
                Tam = Plan.FormatBytes(h.Size),
                Vence = h.QuarantineUntilUtc is DateTime u ? (u <= DateTime.UtcNow ? "VENCIDO" : u.ToLocalTime().ToString("dd/MM/yyyy")) : "",
            }).ToList();
            QStatus.Text = $"{q.Items} elemento(s), {Plan.FormatBytes(q.Bytes)} · {q.Expired.Count} vencido(s). Al vencer no se borra nada: tú decides.";
        }
        catch (Exception ex) { QStatus.Text = ex.Message; }
    }

    private void Restore(object s, RoutedEventArgs e)
    {
        if (Quarantine.SelectedItem == null) return;
        var h = (JournalEntry)Quarantine.SelectedItem.GetType().GetProperty("E")!.GetValue(Quarantine.SelectedItem)!;
        var r = Services.Executor(Services.Db).Undo(h.Id);
        MessageBox.Show(Window.GetWindow(this), r.Message, "Restaurar", MessageBoxButton.OK, r.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        LoadQuarantine(); RefreshAccounting();
    }

    private void PurgeExpired(object s, RoutedEventArgs e)
    {
        var ex = Services.Executor(Services.Db);
        var expired = ex.Quarantine().Expired;
        if (expired.Count == 0) { MessageBox.Show(Window.GetWindow(this), "No hay nada vencido.", "Cuarentena"); return; }
        if (MessageBox.Show(Window.GetWindow(this),
                $"Se borrarán DEFINITIVAMENTE {expired.Count} elemento(s) ({Plan.FormatBytes(expired.Sum(x => x.Size))}) que llevan más de {Services.Config.Cuarentena.Dias} días en cuarentena.\n\nEsto no se puede deshacer. ¿Vaciar?",
                "Vaciar cuarentena", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var freed = ex.Purge(expired.Select(x => x.Id));
        MessageBox.Show(Window.GetWindow(this), $"Liberados {Plan.FormatBytes(freed)}.", "Cuarentena");
        LoadQuarantine(); RefreshAccounting();
    }

    /// <summary>Para las capturas de desarrollo.</summary>
    public async Task AnalyzeForScreenshotAsync()
    {
        var (progs, games) = await Task.Run(() => (UsageSources.Programs(), UsageSources.SteamGames()));
        LoadPrograms(this, new RoutedEventArgs());
        await Task.Delay(300);
    }
}
