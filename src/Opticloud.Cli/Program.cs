using System.Diagnostics;
using System.Text;
using Opticloud.Core.Config;
using Opticloud.Core.Data;
using Opticloud.Core.Indexing;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Search;
using Opticloud.Core.Space;
using Opticloud.Core.Sys;

// Herramienta de desarrollo. TODOS los comandos son de solo lectura sobre archivos reales;
// lo único que escribe es la base de datos en la ruta que se le indique (usar _sandbox).
Console.OutputEncoding = Encoding.UTF8;
if (args.Length == 0) { Usage(); return 1; }

switch (args[0])
{
    case "rpp":
    {
        var r = RppParser.Parse(args[1]);
        Console.WriteLine($"Proyecto: {r.ProjectPath}");
        Console.WriteLine($"RECORD_PATH: {r.RecordPath ?? "(vacío)"}");
        Console.WriteLine($"Fuentes: {r.Media.Count}  únicas: {r.Media.Select(m => m.ResolvedPath).Distinct(StringComparer.OrdinalIgnoreCase).Count()}");
        foreach (var m in r.Media.DistinctBy(m => m.ResolvedPath.ToLowerInvariant()))
        {
            var where = !m.Exists ? "FALTA" : Opticloud.Core.Util.PathUtil.IsUnder(m.ResolvedPath, Path.GetDirectoryName(r.ProjectPath)!) ? "dentro" : "FUERA";
            Console.WriteLine($"  [{where,-6}] {m.SourceType,-6} línea {m.LineNumber,6}  {m.RawPath}{(m.ResolvedByFallback ? "  (encontrado por nombre)" : "")}");
        }
        foreach (var w in r.Warnings) Console.WriteLine("  aviso: " + w);
        return 0;
    }
    case "reaper":
    {
        if (ProcessProbe.IsReaperRunning()) { Console.WriteLine("REAPER está abierto: no analizo música."); return 2; }
        var cfg = new OpticloudConfig();
        var loose = cfg.Orden.BandejasEntrada.Concat([@"%USERPROFILE%\Documents", @"%USERPROFILE%\Music"]).Select(Opticloud.Core.Util.PathUtil.Normalize);
        var sw = Stopwatch.StartNew();
        var units = ReaperAnalyzer.FindUnits(args.Skip(1), loose);
        Console.WriteLine($"{units.Count} unidades, {units.Sum(u => u.RppFiles.Count)} .rpp, {sw.ElapsedMilliseconds} ms\n");
        foreach (var u in units.OrderBy(u => u.Folder))
        {
            Console.WriteLine($"{(u.IsFragile ? "FRÁGIL" : "ok    ")}  {u.Folder}  ({u.RppFiles.Count} .rpp, {u.ReferencedFiles.Count} medios)");
            if (u.IsFragile) Console.WriteLine($"        motivo: {u.FragileReason}; fuera: {Plan.FormatBytes(u.OutsideBytes)}");
            foreach (var g in u.OutsideRefs.GroupBy(r => Path.GetDirectoryName(r.Ref.ResolvedPath)!, StringComparer.OrdinalIgnoreCase))
                Console.WriteLine($"        fuera → {g.Key} ({g.Select(x => x.Ref.ResolvedPath).Distinct(StringComparer.OrdinalIgnoreCase).Count()} archivos)");
            if (u.MissingRefs.Count > 0) Console.WriteLine($"        faltan: {u.MissingRefs.Select(r => r.Ref.RawPath).Distinct().Count()} archivos");
            foreach (var g in u.Candidates.GroupBy(c => c.RuleId))
                Console.WriteLine($"        candidato {g.Key}: {g.Count()} ({Plan.FormatBytes(g.Sum(c => c.SizeBytes))})");
            foreach (var w in u.Warnings.Take(3)) Console.WriteLine("        aviso: " + w);
        }
        return 0;
    }
    case "index":
    {
        // index <db> <raíz>...   (mide el índice inicial)
        using var db = new OpticloudDb(args[1]);
        var cfg = new OpticloudConfig();
        var idx = new FileIndexer(db, cfg.Indice.ExcluirNombres);
        var reaper = ProcessProbe.IsReaperRunning();
        var total = Stopwatch.StartNew();
        foreach (var root in args.Skip(2))
        {
            if (reaper && cfg.Indice.CarpetasMusica.Any(m => Opticloud.Core.Util.PathUtil.IsUnder(root, m))) { Console.WriteLine($"{root}: saltado (REAPER abierto)"); continue; }
            var st = idx.FullScan(root);
            Console.WriteLine($"{st.Root}: {st.Entries} entradas, {st.ElapsedMs} ms{(idx.LastErrors.Count > 0 ? $", {idx.LastErrors.Count} carpeta(s) ilegibles" : "")}");
            foreach (var e in idx.LastErrors.Take(5)) Console.WriteLine($"   error {e.Win32Error}{(e.IsDiskError ? " (DISCO)" : "")}: {e.Directory}");
        }
        Console.WriteLine($"TOTAL: {idx.Count()} entradas en {total.ElapsedMilliseconds} ms; SQLite {db.SqliteVersion()}; FTS sin tildes: {db.FtsRemovesDiacritics}; tamaño BD: {Plan.FormatBytes(new FileInfo(args[1]).Length)}");
        return 0;
    }
    case "search":
    {
        using var db = new OpticloudDb(args[1]);
        var s = new SearchService(db);
        s.Search("calentamiento");
        foreach (var q in args.Skip(2))
        {
            var sw = Stopwatch.StartNew();
            var r = s.Search(q);
            Console.WriteLine($"'{q}': {r.Count} resultados en {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }
        return 0;
    }
    case "space":
    {
        var cfg = new OpticloudConfig();
        var plan = CleanupCatalog.Analyze(CleanupLocations.ForCurrentUser(), cfg.Espacio.DiasTemp, cfg.Espacio.DiasVolcados,
            () => false);
        foreach (var g in plan.Actions.GroupBy(a => a.RuleId))
            Console.WriteLine($"{g.Key,-20} {g.Count(),6} elementos  {Plan.FormatBytes(g.Sum(a => a.SizeBytes)),10}   {g.First().Reason}{(g.Key == "space.disk-error" ? "\n      " + g.First().Consequence : "")}");
        foreach (var n in plan.Notes) Console.WriteLine("nota: " + n);
        Console.WriteLine($"TOTAL regenerable propuesto: {Plan.FormatBytes(plan.TotalBytes(ActionKind.DeleteRegenerable))}");
        return 0;
    }
    case "seguridad":
    {
        // seguridad <db>   revisión completa de solo lectura; la BD guarda la línea base.
        using var db = new OpticloudDb(args[1]);
        var engine = new Opticloud.Security.SecurityEngine(db);
        var sw = Stopwatch.StartNew();
        var report = engine.RunFullReview();
        var fresh = engine.Persist(report);
        Console.WriteLine($"Revisión en {sw.ElapsedMilliseconds} ms. Alertas: {report.Alerts.Count} ({fresh.Count} nuevas)\n");
        foreach (var a in report.Alerts.OrderByDescending(a => a.Level).ThenBy(a => a.DetectorId))
            Console.WriteLine(a.Render(learningMode: true) + "\n");
        Console.WriteLine(report.Summary());
        foreach (var e in report.Errors.Take(15)) Console.WriteLine("error: " + e);
        return 0;
    }
    case "alertas":
    {
        // alertas <db> [nivel mínimo 0-2]   lee las alertas guardadas
        using var db = new OpticloudDb(args[1]);
        var min = args.Length > 2 ? int.Parse(args[2]) : 0;
        using var cmd = db.Command("SELECT created, body FROM sec_alerts WHERE level >= $l ORDER BY created");
        cmd.Parameters.AddWithValue("$l", min);
        using var r = cmd.ExecuteReader();
        while (r.Read()) Console.WriteLine($"{Opticloud.Core.Util.PathUtil.FromUnixMs(r.GetInt64(0)).ToLocalTime():HH:mm:ss}\n{r.GetString(1)}\n");
        return 0;
    }
    case "autostart":
    {
        // autostart status | register <agente.exe> | disable | remove
        switch (args[1])
        {
            case "status": Console.WriteLine($"Estado: {AutoStart.Status()?.ToString() ?? "no existe"} · {AutoStart.RegisteredCommand()}"); break;
            case "register": AutoStart.Register(Path.GetFullPath(args[2])); Console.WriteLine($"Tarea registrada: {AutoStart.RegisteredCommand()} (habilitada: {AutoStart.Status()})"); break;
            case "disable": AutoStart.SetEnabled(false); Console.WriteLine("Deshabilitada."); break;
            case "remove": AutoStart.Remove(); Console.WriteLine("Eliminada."); break;
        }
        return 0;
    }
    case "integridad":
    {
        // integridad <db>   PRAGMA integrity_check + verificación del índice FTS5
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={args[1]};Mode=ReadOnly;Pooling=False");
        c.Open();
        foreach (var sql in new[] { "PRAGMA integrity_check", "INSERT INTO files_fts(files_fts, rank) VALUES('integrity-check', 1)" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            try { using var r = cmd.ExecuteReader(); var lines = new List<string>(); while (r.Read()) lines.Add(r.GetValue(0)?.ToString() ?? ""); Console.WriteLine($"{sql}: {(lines.Count == 0 ? "ok" : string.Join(" | ", lines.Take(8)))}"); }
            catch (Exception ex) { Console.WriteLine($"{sql}: ERROR {ex.Message}"); }
        }
        foreach (var t in new[] { "files", "sec_baseline", "sec_alerts", "sec_trust", "act_journal" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT count(*) FROM {t}";
            try { Console.WriteLine($"{t}: {cmd.ExecuteScalar()} filas"); } catch (Exception ex) { Console.WriteLine($"{t}: ERROR {ex.Message}"); }
        }
        return 0;
    }
    case "recuperar":
    {
        // recuperar <db>   prueba de la recuperación automática (usar sobre una COPIA)
        Console.WriteLine("quick_check: " + DbHealth.QuickCheck(args[1]));
        Console.WriteLine(DbHealth.RecoverIfCorrupt(args[1], Console.WriteLine) ?? "Estaba sana: no se tocó.");
        Console.WriteLine("quick_check nueva: " + DbHealth.QuickCheck(args[1]));
        return 0;
    }
    case "organizar":
    {
        // Simulación de "Organizar por disco" con la configuración por defecto (solo lectura).
        var cfg = new OpticloudConfig();
        var loose = cfg.Orden.BandejasEntrada.Concat([@"%USERPROFILE%\Documents", @"%USERPROFILE%\Music"]).Select(Opticloud.Core.Util.PathUtil.Normalize);
        var units = ReaperAnalyzer.FindUnits(cfg.Indice.CarpetasMusica.Concat(cfg.Orden.FuentesOrganizar).Select(Opticloud.Core.Util.PathUtil.Normalize).Where(Directory.Exists), loose);
        var plan = new Opticloud.Core.Rules.DriveOrganizer(cfg.Orden, Opticloud.Core.Zones.ZoneGuard.CreateDefault(cfg, AppContext.BaseDirectory), units, ProcessProbe.IsReaperRunning).Simulate();
        foreach (var g in plan.Actions.GroupBy(a => (a.Kind, a.RuleId)).OrderBy(g => g.Key.RuleId))
            Console.WriteLine($"{g.Key.Kind,-6} {g.Key.RuleId,-26} {g.Count(),4}  {Plan.FormatBytes(g.Sum(a => a.SizeBytes)),9}   ej.: {Path.GetFileName(g.First().Source.TrimEnd('\\'))} → {g.First().Destination}");
        foreach (var n in plan.Notes) Console.WriteLine("nota: " + n);
        return 0;
    }
    case "bandeja":
    case "aplicar":
    {
        // bandeja <carpeta>                      → lista numerada de propuestas (simulación, no toca nada)
        // aplicar <carpeta> <n1,n2,...|regla:x>  → ejecuta SOLO lo indicado, con historial y deshacer en la BD real
        var cfg = ConfigLoader.Load(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Opticloud\config.toml")).Config;
        if (ProcessProbe.IsReaperRunning()) { Console.WriteLine("REAPER está abierto: ciérralo antes de ordenar."); return 2; }
        var inbox = Opticloud.Core.Util.PathUtil.Normalize(args[1]);
        var loose = cfg.Orden.BandejasEntrada.Concat([@"%USERPROFILE%\Documents", @"%USERPROFILE%\Music"]).Select(Opticloud.Core.Util.PathUtil.Normalize);
        List<ReaperUnit> Units() => ReaperAnalyzer.FindUnits(cfg.Indice.CarpetasMusica.Concat(cfg.Orden.BandejasEntrada).Concat(cfg.Indice.CarpetasVigiladas)
            .Select(Opticloud.Core.Util.PathUtil.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists), loose, f => f.Contains(".opticloud-cuarentena", StringComparison.OrdinalIgnoreCase));
        var zones = Opticloud.Core.Zones.ZoneGuard.CreateDefault(cfg, AppContext.BaseDirectory);
        var plan = new Opticloud.Core.Rules.InboxRulesEngine(cfg.Orden, zones, new RegistryInstalledPrograms(), Units(), ProcessProbe.IsReaperRunning).Simulate(inbox);
        var list = plan.Actions.OrderBy(a => a.RuleId).ThenBy(a => a.Source).ToList();
        if (args[0] == "bandeja")
        {
            for (int i = 0; i < list.Count; i++)
            {
                var a = list[i];
                Console.WriteLine($"{i + 1,3}. [{a.RuleId}] {Path.GetFileName(a.Source.TrimEnd('\\'))} ({Plan.FormatBytes(a.SizeBytes)}) → {a.Destination ?? (a.Kind == ActionKind.Quarantine ? "cuarentena" : "solo aviso")} · {a.Reason}");
            }
            foreach (var n in plan.Notes) Console.WriteLine("nota: " + n);
            return 0;
        }
        var sel = args[2].StartsWith("regla:")
            ? list.Where(a => args[2][6..].Split(',').Contains(a.RuleId)).ToList()
            : args[2].Split(',').Select(s => list[int.Parse(s) - 1]).ToList();
        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Opticloud");
        using var db = new OpticloudDb(Path.Combine(dataDir, "opticloud.db"));
        var loc = CleanupLocations.ForCurrentUser();
        var exec = new Opticloud.Core.Actions.ActionExecutor(db, new Opticloud.Core.Actions.ExecutorContext
        {
            Zones = Opticloud.Core.Zones.ZoneGuard.CreateDefault(cfg, AppContext.BaseDirectory, dataDir),
            ReaperUnits = Units,
            IsReaperRunning = ProcessProbe.IsReaperRunning,
            MusicRoots = cfg.Indice.CarpetasMusica.Select(Opticloud.Core.Util.PathUtil.Normalize).ToList(),
            RegenerableRoots = new[] { loc.UserTemp, loc.CrashDumps }.Concat(loc.ShaderCaches.Select(x => x.Path)).ToList(),
            QuarantineDays = cfg.Cuarentena.Dias,
            UseRecycleBin = cfg.Cuarentena.UsarPapelera,
        });
        var r = exec.Execute($"Fase 7 · {Path.GetFileName(inbox)} · {args[2]}", sel);
        Console.WriteLine($"Lote {r.BatchId}: hechas {r.Done}, omitidas {r.Skipped}, fallidas {r.Failed}; a cuarentena {Plan.FormatBytes(r.BytesToQuarantine)}");
        foreach (var m in r.Messages) Console.WriteLine("  " + m);
        return 0;
    }
    case "escritorio":
    {
        var cfg = new OpticloudConfig();
        var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var games = cfg.ModoSilencio.CarpetasJuegos.Concat(Opticloud.Core.Zones.GameLibraryLocator.FindLibraries()).Select(Opticloud.Core.Util.PathUtil.Normalize).ToList();
        var plan = new Opticloud.Core.Rules.DesktopOrganizer(cfg.Orden, Opticloud.Core.Zones.ZoneGuard.CreateDefault(cfg, AppContext.BaseDirectory), new RegistryInstalledPrograms(),
            ReaperAnalyzer.FindUnits([desk], []), ProcessProbe.IsReaperRunning, games).Simulate(desk);
        foreach (var a in plan.Actions.OrderBy(a => a.Destination)) Console.WriteLine($"{Path.GetFileName(a.Source.TrimEnd('\\')),-40} → {a.Destination}");
        return 0;
    }
    case "papelera":
    {
        var ok = RecycleBin.TryQuery(out var b, out var n);
        Console.WriteLine($"ok={ok} elementos={n} tamaño={Plan.FormatBytes(b)}");
        return 0;
    }
    case "atime":
    {
        var r = LastAccessProbe.Run(args[1]);
        Console.WriteLine($"Fiable: {r.Reliable}. {r.Detail}");
        return 0;
    }
    default: Usage(); return 1;
}

static void Usage() => Console.WriteLine("Uso: opticloud-cli rpp <archivo.rpp> | reaper <raíz>... | index <db> <raíz>... | search <db> <consulta>... | space | atime <carpeta-de-prueba>");
