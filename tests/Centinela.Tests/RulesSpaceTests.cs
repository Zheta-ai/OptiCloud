using System.IO.Compression;
using Centinela.Core.Config;
using Centinela.Core.Data;
using Centinela.Core.Indexing;
using Centinela.Core.Plans;
using Centinela.Core.Reaper;
using Centinela.Core.Rules;
using Centinela.Core.Space;
using Centinela.Core.Sys;
using Centinela.Core.Zones;

namespace Centinela.Tests;

public class RulesSpaceTests
{
    private static (InboxRulesEngine Engine, OrdenConfig Cfg) MakeEngine(Sandbox sb, bool reaperOpen = false, IEnumerable<string>? extraReadOnly = null)
    {
        var cfg = new OrdenConfig
        {
            DestinoAudio = sb.P("E/Descargas"),
            DestinoVideos = sb.P("Videos"),
            DestinoImagenes = sb.P("Imagenes"),
            CarpetaUniversidad = sb.P("Universidad"),
            SemestreActual = "5to Semestre",
        };
        cfg.PalabrasClave["Informatica Forense"] = ["esteganografia"];
        sb.Dir("Universidad/5to Semestre/Informatica Forense");
        sb.Dir("Universidad/5to Semestre/Redes ll");
        sb.Dir("Universidad/5to Semestre/Mate aplicada a la computacion");
        var zones = new ZoneGuard((extraReadOnly ?? []).Select(p => (p, "zona de prueba")), []);
        var programs = new FakeInstalledPrograms([
            new InstalledProgram("Git", "2.56.1", null, "HKLM"),
            new InstalledProgram("PythonSoftwareFoundation.PythonManager", "26.4.240.0", null, "MSIX"),
        ]);
        var units = ReaperAnalyzer.FindUnits([sb.Root], [sb.P("Descargas")]);
        return (new InboxRulesEngine(cfg, zones, programs, units, () => reaperOpen), cfg);
    }

    [Fact]
    public void Bandeja_propone_cada_regla_sin_tocar_nada()
    {
        using var sb = new Sandbox("inbox");
        sb.File("Descargas/Git-2.56.1-64-bit.exe", 2048);
        sb.File("Descargas/python-manager-26.4.msix", 2048);
        sb.File("Descargas/Programa-Desconocido-1.0.exe", 2048);
        // zip ya extraído
        sb.File("Descargas/Fotos/a.jpg", 300, seed: 1);
        sb.File("Descargas/Fotos/b.jpg", 400, seed: 2);
        using (var z = ZipFile.Open(sb.P("Descargas/Fotos.zip"), ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(sb.P("Descargas/Fotos/a.jpg"), "a.jpg");
            z.CreateEntryFromFile(sb.P("Descargas/Fotos/b.jpg"), "b.jpg");
        }
        // copia "(1)" idéntica y otra distinta
        sb.File("Descargas/doc.pdf", 5000, seed: 7);
        sb.Copy("Descargas/doc.pdf", "Descargas/doc (1).pdf");
        sb.File("Descargas/otro (1).pdf", 5000, seed: 8);
        sb.File("Descargas/otro.pdf", 5000, seed: 9);
        // U, audio, vídeo, imagen, acceso directo
        sb.File("Descargas/Laboratorio7_Esteganografia_Montalvo.pdf");
        sb.File("Descargas/Tarea 6 - Logaritmo Discreto.pdf");
        sb.File("Descargas/beat original free.mp3");
        sb.File("Descargas/VIDEO DE WASAP.mp4");
        sb.File("Descargas/Shinpei & Ushio.png");
        sb.File("Descargas/Juego.lnk");

        var snapshot = Directory.GetFiles(sb.Root, "*", SearchOption.AllDirectories).OrderBy(x => x).ToList();
        var (engine, _) = MakeEngine(sb);
        var plan = engine.Simulate(sb.P("Descargas"));

        ProposedAction A(string name) => Assert.Single(plan.Actions, a => Path.GetFileName(a.Source) == name);
        Assert.Equal("inbox.installer-used", A("Git-2.56.1-64-bit.exe").RuleId);
        Assert.Contains("misma versión", A("Git-2.56.1-64-bit.exe").Reason);
        Assert.Equal("inbox.installer-used", A("python-manager-26.4.msix").RuleId);
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("Programa-Desconocido-1.0.exe"));
        Assert.Equal("inbox.zip-extracted", A("Fotos.zip").RuleId);
        Assert.Equal("inbox.copy-duplicate", A("doc (1).pdf").RuleId);
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("otro (1).pdf") && a.RuleId == "inbox.copy-duplicate");
        Assert.Equal(sb.P(@"Universidad\5to Semestre\Informatica Forense\Laboratorio7_Esteganografia_Montalvo.pdf"), A("Laboratorio7_Esteganografia_Montalvo.pdf").Destination, ignoreCase: true);
        Assert.Equal("inbox.uni-unknown", A("Tarea 6 - Logaritmo Discreto.pdf").RuleId); // no adivina la materia
        Assert.Equal(sb.P(@"E\Descargas\beat original free.mp3"), A("beat original free.mp3").Destination, ignoreCase: true);
        Assert.Equal("inbox.video", A("VIDEO DE WASAP.mp4").RuleId);
        Assert.Equal("inbox.image", A("Shinpei & Ushio.png").RuleId);
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith(".lnk"));
        Assert.All(plan.Actions.Where(a => a.Kind is ActionKind.Move or ActionKind.Quarantine), a => Assert.True(a.Reversible));

        // Simulación: nada cambió en disco.
        Assert.Equal(snapshot, Directory.GetFiles(sb.Root, "*", SearchOption.AllDirectories).OrderBy(x => x).ToList());
        Assert.False(Directory.Exists(sb.P("E/Descargas")));
    }

    [Fact]
    public void Audio_usado_por_rpp_se_marca_y_no_se_mueve()
    {
        using var sb = new Sandbox("inbox-reaper");
        var beat = sb.File("Descargas/beat_v37.wav");
        sb.File("Descargas/suelto.wav");
        sb.Text("Musica/Tema/Tema.rpp", Sandbox.Rpp(("WAVE", $"FILE \"{beat}\"")));
        var (engine, _) = MakeEngine(sb);
        var plan = engine.Simulate(sb.P("Descargas"));
        var flag = Assert.Single(plan.Actions, a => a.Source.EndsWith("beat_v37.wav"));
        Assert.Equal(ActionKind.Flag, flag.Kind);
        Assert.Contains("Tema.rpp", flag.Reason);
        Assert.Contains("Save project as", flag.Reason);
        Assert.Equal(ActionKind.Move, Assert.Single(plan.Actions, a => a.Source.EndsWith("suelto.wav")).Kind);
    }

    [Fact]
    public void Con_reaper_abierto_no_se_analiza_musica()
    {
        using var sb = new Sandbox("inbox-reaper-open");
        sb.File("Descargas/toma.wav");
        var (engine, _) = MakeEngine(sb, reaperOpen: true);
        var plan = engine.Simulate(sb.P("Descargas"));
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("toma.wav"));
        Assert.Contains(plan.Notes, n => n.Contains("REAPER está abierto"));
    }

    [Fact]
    public void Conflicto_de_nombre_en_destino_usa_sufijo_y_nunca_sobrescribe()
    {
        using var sb = new Sandbox("inbox-conflict");
        sb.File("Videos/clip.mp4");
        sb.File("Descargas/clip.mp4");
        var (engine, _) = MakeEngine(sb);
        var a = Assert.Single(engine.Simulate(sb.P("Descargas")).Actions);
        Assert.Equal(sb.P("Videos/clip (2).mp4"), a.Destination, ignoreCase: true);
    }

    [Fact]
    public void Destino_en_zona_protegida_se_rechaza()
    {
        using var sb = new Sandbox("inbox-zone");
        sb.File("Descargas/clip.mp4");
        var (engine, _) = MakeEngine(sb, extraReadOnly: [sb.P("Videos")]);
        var plan = engine.Simulate(sb.P("Descargas"));
        Assert.Empty(plan.Actions);
        Assert.Contains(plan.Notes, n => n.Contains("zona protegida"));
    }

    [Fact]
    public void ZoneGuard_detecta_escape_por_junction_y_por_puntos()
    {
        using var sb = new Sandbox("zones");
        var protegida = sb.Dir("Protegida");
        sb.File("Protegida/sistema.dll");
        sb.Dir("Personal");
        Sandbox.CreateJunction(sb.P("Personal/atajo"), protegida);
        var z = new ZoneGuard([(protegida, "prueba")], [sb.P("Personal/Partidas")]);

        Assert.True(z.IsReadOnly(sb.P("Personal/atajo/sistema.dll"), out _));        // por junction
        Assert.True(z.IsReadOnly(sb.Root + @"\Personal\..\Protegida\x", out _));      // por ".."
        Assert.False(z.IsReadOnly(sb.P("Personal/foto.png"), out _));
        Assert.True(z.IsProtected(sb.P("Personal/Partidas/save1.sav"), out var why));
        Assert.Contains("no mover", why);
    }

    [Fact]
    public void ZoneGuard_por_defecto_protege_windows_y_program_files()
    {
        var z = ZoneGuard.CreateDefault(new CentinelaConfig(), Sandbox.SandboxRoot);
        Assert.True(z.IsReadOnly(@"C:\Windows\System32\drivers\etc\hosts", out _));
        Assert.True(z.IsReadOnly(@"C:\Program Files\REAPER (x64)\reaper.exe", out _));
        Assert.True(z.IsReadOnly(@"C:\ProgramData\Microsoft", out _));
        Assert.True(z.IsReadOnly(@"C:\Program Files (x86)\Steam\steamapps\common\Deadlock", out _));
    }

    [Fact]
    public void Duplicados_por_hash_conservan_la_copia_ordenada_y_excluyen_reaper()
    {
        using var sb = new Sandbox("dups");
        var ordenada = sb.File("Universidad/apuntes.pdf", 3 * 1024 * 1024, seed: 5);
        var bajada = sb.Copy("Universidad/apuntes.pdf", "Descargas/apuntes (1).pdf");
        sb.File("Descargas/mismo_tamano_distinto.pdf", 3 * 1024 * 1024, seed: 6);
        var enProyecto = sb.Copy("Universidad/apuntes.pdf", "Musica/Tema/apuntes.pdf");
        sb.Text("Musica/Tema/Tema.rpp", Sandbox.Rpp());
        var units = ReaperAnalyzer.FindUnits([sb.Root], []);

        var finder = new DuplicateFinder(1024 * 1024, p => ReaperAnalyzer.UnitContaining(units, p) != null, [sb.P("Descargas")]);
        var files = Directory.GetFiles(sb.Root, "*", SearchOption.AllDirectories).Select(f => (f, new FileInfo(f).Length));
        var g = Assert.Single(finder.Find(files));
        Assert.Equal(2, g.Files.Count);
        Assert.DoesNotContain(enProyecto, g.Files, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ordenada, g.Keep, ignoreCase: true);
        Assert.Contains(bajada, g.Files, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, finder.FilesHashedFull); // el distinto se descarta en el hash parcial
    }

    [Fact]
    public void Limpieza_de_temp_respeta_antiguedad_y_shaders_con_juego_abierto()
    {
        using var sb = new Sandbox("cleanup");
        var old = DateTime.UtcNow.AddDays(-20);
        sb.File("Temp/viejo.tmp", 1000, mtimeUtc: old);
        sb.File("Temp/carpeta_vieja/x.bin", 2000, mtimeUtc: old);
        sb.File("Temp/nuevo.tmp", 3000);
        sb.File("Temp/mixta/viejo.bin", 10, mtimeUtc: old);
        sb.File("Temp/mixta/nuevo.bin", 10);
        sb.File("Shaders/cache.bin", 5000);
        var loc = new CleanupLocations(sb.P("Temp"), [(sb.P("Shaders"), "Caché de prueba")], sb.P("Dumps"), IncludeRecycleBin: false);

        var plan = CleanupCatalog.Analyze(loc, 7, 30, gameRunning: () => false);
        var temp = plan.Actions.Where(a => a.RuleId == "space.temp").Select(a => Path.GetFileName(a.Source)).OrderBy(x => x).ToList();
        Assert.Equal(["carpeta_vieja", "viejo.tmp"], temp); // "mixta" tiene algo reciente: se deja
        Assert.Contains(plan.Actions, a => a.RuleId == "space.shader-cache" && a.Consequence!.Contains("tirones"));

        var playing = CleanupCatalog.Analyze(loc, 7, 30, gameRunning: () => true);
        Assert.DoesNotContain(playing.Actions, a => a.RuleId == "space.shader-cache");
        Assert.True(File.Exists(sb.P("Temp/viejo.tmp"))); // solo analiza
    }

    [Fact]
    public void Grandes_y_viejos_usa_mtime_si_el_ultimo_acceso_no_es_fiable()
    {
        using var sb = new Sandbox("largeold");
        var viejo = sb.File("D/viejo.bin", 2048, mtimeUtc: DateTime.UtcNow.AddDays(-400));
        File.SetLastAccessTimeUtc(viejo, DateTime.UtcNow); // "abierto hoy"
        using var db = new CentinelaDb(sb.P("data/c.db"));
        new FileIndexer(db, []).FullScan(sb.P("D"));

        var fiable = LargeOldFinder.Find(db, 1_000_000, 1024, 180, lastAccessReliable: true, _ => false);
        Assert.Empty(fiable.Actions); // lo abrí hoy: no es "sin uso"
        var noFiable = LargeOldFinder.Find(db, 1_000_000, 1024, 180, lastAccessReliable: false, _ => false);
        Assert.Single(noFiable.Actions);
        Assert.Contains("NO es fiable", noFiable.Notes[0]);
    }

    [Fact]
    public void Prueba_de_ultimo_acceso_en_esta_unidad()
    {
        using var sb = new Sandbox("atime");
        var r = LastAccessProbe.Run(sb.P("probe"));
        Assert.False(string.IsNullOrEmpty(r.Detail)); // el resultado (fiable o no) se reporta, no se asume
        Assert.Empty(Directory.GetFiles(sb.P("probe")));
    }

    [Fact]
    public void Config_por_defecto_se_serializa_y_se_relee_igual()
    {
        using var sb = new Sandbox("config");
        var cfg = new CentinelaConfig();
        cfg.Orden.PalabrasClave["Redes ll"] = ["vlan", "ospf"];
        var path = sb.Text("config.toml", ConfigLoader.Serialize(cfg));
        var text = File.ReadAllText(path);
        Assert.Contains("carpetas_vigiladas", text);
        var back = ConfigLoader.Load(path);
        Assert.Null(back.Error);
        Assert.Equal(cfg.Indice.CarpetasVigiladas, back.Config.Indice.CarpetasVigiladas);
        Assert.Equal(["vlan", "ospf"], back.Config.Orden.PalabrasClave["Redes ll"]);
        Assert.Equal(90, back.Config.General.RetrasoArranqueSegundos);
    }

    [Fact]
    public void Config_de_ejemplo_del_repo_es_valida_y_coincide_con_los_defaults()
    {
        var path = Path.Combine(Path.GetDirectoryName(Sandbox.SandboxRoot)!, "config.ejemplo.toml");
        var r = ConfigLoader.Load(path);
        Assert.Null(r.Error);
        var d = new CentinelaConfig();
        Assert.Equal(d.Indice.CarpetasVigiladas, r.Config.Indice.CarpetasVigiladas);
        Assert.Equal(d.Zonas.NoMover, r.Config.Zonas.NoMover);
        Assert.Equal(d.ModoSilencio.Procesos, r.Config.ModoSilencio.Procesos);
        Assert.Equal(@"E:\Descargas", r.Config.Orden.DestinoAudio);
        Assert.Equal(d.Espacio.GrandeMb, r.Config.Espacio.GrandeMb);
    }

    [Fact]
    public void Config_invalida_vuelve_a_valores_por_defecto_y_avisa()
    {
        using var sb = new Sandbox("config-bad");
        var path = sb.Text("config.toml", "[cuarentena]\ndias = 0\n");
        var r = ConfigLoader.Load(path);
        Assert.NotNull(r.Error);
        Assert.Equal(30, r.Config.Cuarentena.Dias);
        var broken = sb.Text("roto.toml", "[general\nesto no es toml");
        Assert.NotNull(ConfigLoader.Load(broken).Error);
    }
}
