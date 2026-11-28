using Opticloud.Core.Actions;
using Opticloud.Core.Config;
using Opticloud.Core.Data;
using Opticloud.Core.Indexing;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Rules;
using Opticloud.Core.Search;
using Opticloud.Core.Space;
using Opticloud.Core.Sys;
using Opticloud.Core.Zones;

namespace Opticloud.Tests;

/// <summary>Fase 4: acciones REALES, pero solo sobre archivos falsos dentro de _sandbox.</summary>
[Collection("SafeFsGlobal")] // un test cambia un interruptor estático: no correr en paralelo con otros de este grupo
public class ActionTests
{
    private sealed class Env : IDisposable
    {
        public Sandbox Sb { get; }
        public OpticloudDb Db { get; }
        public ActionExecutor Exec { get; private set; }
        public bool ReaperOpen;
        public DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        public List<string> NoMover { get; } = [];
        public List<string> ReadOnly { get; } = [];

        public Env(string name)
        {
            Sb = new Sandbox(name);
            Db = new OpticloudDb(Sb.P("data/o.db"));
            Exec = Build();
        }

        public ActionExecutor Build() => Exec = new ActionExecutor(Db, new ExecutorContext
        {
            Zones = new ZoneGuard(ReadOnly.Select(r => (r, "zona de prueba")), NoMover),
            ReaperUnits = () => ReaperAnalyzer.FindUnits([Sb.Root], [Sb.P("Descargas")], f => f.Contains(".opticloud-cuarentena")),
            IsReaperRunning = () => ReaperOpen,
            MusicRoots = [Sb.P("Musica")],
            RegenerableRoots = [Sb.P("Temp"), Sb.P("Shaders")],
            QuarantineRootFor = _ => Sb.P(".opticloud-cuarentena"),
            Clock = () => Now,
        });

        public static ProposedAction Move(string src, string dst, long size = 0) =>
            new(ActionKind.Move, src, dst, "test.move", "prueba", Risk.Bajo, true, size);
        public static ProposedAction Quar(string src, string rule = "test.quarantine") =>
            new(ActionKind.Quarantine, src, null, rule, "prueba", Risk.Medio, true, 0);
        public static ProposedAction Del(string src, string rule = "space.temp") =>
            new(ActionKind.DeleteRegenerable, src, null, rule, "prueba", Risk.Bajo, false, 0);

        public void Dispose() { Db.Dispose(); Sb.Dispose(); }
    }

    private static string Hash(string p) => DuplicateFinder.FullHash(p);

    // ---------------- Flujo completo: simular → aprobar → ejecutar → deshacer ----------------

    [Fact]
    public void Flujo_completo_bandeja_aprobar_ejecutar_y_deshacer_todo()
    {
        using var env = new Env("act-flujo");
        var sb = env.Sb;
        sb.File("Descargas/doc.pdf", 5000, seed: 7);
        var copia = sb.Copy("Descargas/doc.pdf", "Descargas/doc (1).pdf");
        var video = sb.File("Descargas/VIDEO DE WASAP.mp4", 3000);
        var audio = sb.File("Descargas/beat original free.mp3", 2000);
        var noAprobado = sb.File("Descargas/foto.png", 100);
        var hashes = new[] { copia, video, audio }.ToDictionary(p => p, Hash);

        var cfg = new OrdenConfig { DestinoAudio = sb.P("E/Descargas"), DestinoVideos = sb.P("Videos"), DestinoImagenes = sb.P("Imagenes"), CarpetaUniversidad = sb.P("U"), SemestreActual = "5to" };
        var units = ReaperAnalyzer.FindUnits([sb.Root], [sb.P("Descargas")]);
        var plan = new InboxRulesEngine(cfg, new ZoneGuard([], []), new FakeInstalledPrograms([]), units, () => false).Simulate(sb.P("Descargas"));

        // Seba aprueba todo menos la imagen.
        var approved = plan.Actions.Where(a => !a.Source.EndsWith("foto.png")).ToList();
        var r = env.Exec.Execute("Descargas (prueba)", approved);

        Assert.Equal(3, r.Done);
        Assert.Equal(0, r.Failed);
        Assert.False(File.Exists(copia));
        Assert.True(File.Exists(sb.P("Videos/VIDEO DE WASAP.mp4")));
        Assert.True(File.Exists(sb.P("E/Descargas/beat original free.mp3")));
        Assert.True(File.Exists(noAprobado)); // lo no aprobado no se toca
        var q = env.Exec.Quarantine();
        Assert.Equal(1, q.Items);
        Assert.Equal(5000, q.Bytes);
        Assert.Equal((0L, 5000L), env.Exec.SpaceAccounting()); // en cuarentena todavía ocupa espacio
        // En la cuarentena queda la ruta original por escrito, por si se perdiera la base de datos.
        var qEntry = env.Exec.History().Single(h => h.Kind == ActionKind.Quarantine);
        Assert.Equal(copia + Environment.NewLine, File.ReadAllText(Path.Combine(Path.GetDirectoryName(qEntry.Dest!)!, "origen.txt")));

        // Deshacer el lote completo: todo vuelve idéntico y las carpetas creadas desaparecen.
        var undo = env.Exec.UndoBatch(r.BatchId);
        Assert.All(undo, u => Assert.True(u.Ok, u.Message));
        foreach (var (p, h) in hashes) Assert.Equal(h, Hash(p));
        Assert.False(Directory.Exists(sb.P("E/Descargas")));
        Assert.False(Directory.Exists(sb.P("Videos")));
        Assert.All(env.Exec.History().Where(h => h.BatchId == r.BatchId), h => Assert.Equal(EntryStatus.Deshecho, h.Status));
    }

    [Fact]
    public void Busqueda_muestra_donde_estaba_y_las_etiquetas_siguen_al_archivo()
    {
        using var env = new Env("act-search");
        var f = env.Sb.File("Descargas/apuntes redes.pdf", 1000);
        var search = new SearchService(env.Db);
        search.AddTag(f, "examen");
        var dest = env.Sb.P("U/Redes/apuntes redes.pdf");
        env.Exec.Execute("mover", [Env.Move(f, dest, 1000)]);
        new FileIndexer(env.Db, []).FullScan(env.Sb.P("U"));

        var hit = Assert.Single(search.Search("#examen"));
        Assert.Equal(dest, hit.Path, ignoreCase: true);
        Assert.Equal(f, hit.PreviousPath, ignoreCase: true);
    }

    // ---------------- Nunca sobrescribir, revalidar antes de actuar ----------------

    [Fact]
    public void Destino_ocupado_al_ejecutar_usa_otro_nombre_y_no_sobrescribe()
    {
        using var env = new Env("act-ocupado");
        var src = env.Sb.File("Descargas/clip.mp4", 100, seed: 1);
        var plan = Env.Move(src, env.Sb.P("Videos/clip.mp4"), 100);
        var existente = env.Sb.File("Videos/clip.mp4", 50, seed: 2); // apareció después del análisis
        var before = Hash(existente);
        env.Exec.Execute("x", [plan]);
        Assert.Equal(before, Hash(existente));
        Assert.True(File.Exists(env.Sb.P("Videos/clip (2).mp4")));
    }

    [Fact]
    public void Si_el_archivo_cambio_o_desaparecio_desde_el_analisis_se_omite()
    {
        using var env = new Env("act-revalida");
        var a = env.Sb.File("Descargas/a.pdf", 100);
        var b = env.Sb.File("Descargas/b.pdf", 100);
        var plan = new[] { Env.Move(a, env.Sb.P("U/a.pdf"), 100), Env.Move(b, env.Sb.P("U/b.pdf"), 100) };
        File.AppendAllText(a, "editado después del análisis");
        File.Delete(b);
        var r = env.Exec.Execute("x", plan);
        Assert.Equal(2, r.Skipped);
        Assert.True(File.Exists(a));
        Assert.Contains(r.Messages, m => m.Contains("cambió"));
        Assert.Contains(r.Messages, m => m.Contains("ya no existe"));
    }

    [Fact]
    public void Zonas_protegidas_y_no_mover_se_respetan_al_ejecutar()
    {
        using var env = new Env("act-zonas");
        var save = env.Sb.File("Documentos/Dead Space/save.dat", 100);
        var foto = env.Sb.File("Descargas/foto.png", 100);
        env.NoMover.Add(env.Sb.P("Documentos/Dead Space"));
        env.ReadOnly.Add(env.Sb.P("Sistema"));
        env.Build();
        var r = env.Exec.Execute("x", [Env.Quar(save), Env.Move(foto, env.Sb.P("Sistema/foto.png"), 100)]);
        Assert.Equal(2, r.Skipped);
        Assert.True(File.Exists(save));
        Assert.True(File.Exists(foto));
    }

    // ---------------- REAPER ----------------

    [Fact]
    public void Reaper_reglas_al_ejecutar()
    {
        using var env = new Env("act-reaper");
        var sb = env.Sb;
        var fuera = sb.File("Descargas/beat_v37.wav", 200);
        sb.File("Musica/Tema/Audio/voz.wav", 300);
        var huerfano = sb.File("Musica/Tema/Audio/huerfano.wav", 400);
        var peaks = sb.File("Musica/Tema/Audio/voz.wav.reapeaks", 50);
        var letra = sb.File("Musica/Tema/letra.txt", 60);
        sb.Text("Musica/Tema/Tema.rpp", Sandbox.Rpp(("WAVE", "FILE \"Audio/voz.wav\""), ("WAVE", $"FILE \"{fuera}\"")));

        var r = env.Exec.Execute("x",
        [
            Env.Move(fuera, sb.P("E/Descargas/beat_v37.wav"), 200),                  // lo usa un .rpp
            Env.Move(sb.P("Musica/Tema/Audio/voz.wav"), sb.P("Otro/voz.wav"), 300),  // lo usa un .rpp (dentro del proyecto)
            Env.Move(letra, sb.P("Otro/letra.txt"), 60),                              // archivo suelto dentro de un proyecto
            Env.Move(sb.P("Musica/Tema"), sb.P("Otro/Tema")),                       // proyecto frágil completo
            Env.Quar(huerfano, "reaper.unused-audio"),                               // limpieza propuesta por el análisis: sí
            Env.Del(peaks, "reaper.peaks"),                                          // picos regenerables: sí
        ]);
        Assert.Equal(2, r.Done);
        Assert.Equal(4, r.Skipped);
        Assert.True(File.Exists(fuera));
        Assert.True(File.Exists(letra));
        Assert.True(File.Exists(sb.P("Musica/Tema/Audio/voz.wav")));
        Assert.Contains(r.Messages, m => m.Contains("lo usa un proyecto REAPER"));
        Assert.Contains(r.Messages, m => m.Contains("se mueve completa o no se toca"));
        Assert.Contains(r.Messages, m => m.Contains("no se puede mover"));
        Assert.False(File.Exists(huerfano));
        Assert.False(File.Exists(peaks));
    }

    [Fact]
    public void Proyecto_completo_se_mueve_solo_con_rutas_relativas()
    {
        using var env = new Env("act-reaper-unidad");
        var sb = env.Sb;
        sb.File("Musica/Rel/Audio/a.wav", 100);
        sb.Text("Musica/Rel/Rel.rpp", Sandbox.Rpp(("WAVE", "FILE \"Audio/a.wav\"")));
        var absAudio = sb.File("Musica/Abs/Audio/b.wav", 100);
        sb.Text("Musica/Abs/Abs.rpp", Sandbox.Rpp(("WAVE", $"FILE \"{absAudio}\"")));

        var r = env.Exec.Execute("x", [Env.Move(sb.P("Musica/Rel"), sb.P("Proyectos/Rel")), Env.Move(sb.P("Musica/Abs"), sb.P("Proyectos/Abs"))]);
        Assert.Equal(1, r.Done);
        Assert.True(File.Exists(sb.P("Proyectos/Rel/Rel.rpp")));
        Assert.True(File.Exists(sb.P("Proyectos/Rel/Audio/a.wav")));
        Assert.True(Directory.Exists(sb.P("Musica/Abs")));
        Assert.Contains(r.Messages, m => m.Contains("rutas absolutas"));
    }

    [Fact]
    public void Con_reaper_abierto_no_se_toca_musica()
    {
        using var env = new Env("act-reaper-open");
        var wav = env.Sb.File("Musica/suelto.wav", 100);
        var pdf = env.Sb.File("Descargas/x.pdf", 100);
        env.ReaperOpen = true;
        var r = env.Exec.Execute("x", [Env.Quar(wav), Env.Move(pdf, env.Sb.P("U/x.pdf"), 100)]);
        Assert.Equal(1, r.Done);   // el PDF sí
        Assert.True(File.Exists(wav));
        Assert.Contains(r.Messages, m => m.Contains("REAPER está abierto"));
    }

    // ---------------- Borrado directo (solo regenerables) ----------------

    [Fact]
    public void Borrado_directo_solo_en_temporales_y_nunca_entra_en_junctions()
    {
        using var env = new Env("act-borrado");
        var sb = env.Sb;
        var importante = sb.File("Documentos/tesis.docx", 500);
        var tempViejo = sb.File("Temp/viejo/x.bin", 300);
        // Un temporal con una junction hacia Documentos: borrar el temporal NO puede borrar Documentos.
        Sandbox.CreateJunction(sb.P("Temp/viejo/enlace"), sb.P("Documentos"));
        sb.File("Shaders/nv/cache.bin", 700);

        var r = env.Exec.Execute("x",
        [
            Env.Del(sb.P("Temp/viejo")),
            Env.Del(sb.P("Shaders"), "space.shader-cache"),
            Env.Del(importante),  // fuera de las raíces regenerables: rechazado
        ]);
        Assert.Equal(2, r.Done);
        Assert.Equal(1, r.Skipped);
        Assert.True(File.Exists(importante));               // ni por la junction ni directamente
        Assert.False(Directory.Exists(sb.P("Temp/viejo")));
        Assert.True(Directory.Exists(sb.P("Shaders")));     // la caché se vacía, la carpeta se queda
        Assert.Empty(Directory.EnumerateFileSystemEntries(sb.P("Shaders")));
        Assert.Equal(1000, r.BytesFreed);
        Assert.False(env.Exec.Undo(env.Exec.History().First(h => h.Status == EntryStatus.Hecho).Id).Ok); // no se deshace un borrado
        Assert.Equal((1000L, 0L), env.Exec.SpaceAccounting());
    }

    // ---------------- Deshacer con cuidado ----------------

    [Fact]
    public void Deshacer_no_pisa_cambios_hechos_despues_del_movimiento()
    {
        using var env = new Env("act-undo-cambio");
        var src = env.Sb.File("Descargas/notas.pdf", 100);
        var dst = env.Sb.P("U/notas.pdf");
        var r = env.Exec.Execute("x", [Env.Move(src, dst, 100)]);
        File.AppendAllText(dst, "lo edité en su nueva ubicación");
        var u = env.Exec.Undo(env.Exec.History().Single(h => h.BatchId == r.BatchId).Id);
        Assert.False(u.Ok);
        Assert.Contains("cambió", u.Message);
        Assert.True(File.Exists(dst));
    }

    [Fact]
    public void Deshacer_con_el_nombre_original_ocupado_restaura_con_otro_nombre()
    {
        using var env = new Env("act-undo-ocupado");
        var src = env.Sb.File("Descargas/clip.mp4", 100, seed: 3);
        var h = Hash(src);
        var r = env.Exec.Execute("x", [Env.Quar(src)]);
        env.Sb.File("Descargas/clip.mp4", 10, seed: 4); // alguien creó otro con el mismo nombre
        var u = env.Exec.Undo(env.Exec.History().Single(x => x.BatchId == r.BatchId).Id);
        Assert.True(u.Ok, u.Message);
        Assert.Contains("clip (2).mp4", u.Message);
        Assert.Equal(h, Hash(env.Sb.P("Descargas/clip (2).mp4")));
    }

    // ---------------- Cuarentena: vencimiento y vaciado ----------------

    [Fact]
    public void Cuarentena_vence_a_los_30_dias_y_se_vacia_solo_cuando_se_pide()
    {
        using var env = new Env("act-cuarentena");
        var f = env.Sb.File("Descargas/viejo.zip", 2048);
        env.Exec.Execute("x", [Env.Quar(f)]);
        Assert.Empty(env.Exec.Quarantine().Expired);
        env.Now = env.Now.AddDays(31);
        var exp = Assert.Single(env.Exec.Quarantine().Expired);
        Assert.True(Directory.Exists(env.Sb.P(".opticloud-cuarentena"))); // vencido pero NO borrado: Opticloud pregunta
        Assert.True(env.Exec.Purge([exp.Id]) >= 2048); // el archivo + su nota "origen.txt"
        Assert.Equal(0, env.Exec.Quarantine().Items);
        Assert.Equal((2048L, 0L), env.Exec.SpaceAccounting());
        Assert.False(env.Exec.Undo(exp.Id).Ok);
    }

    // ---------------- Corte de luz a mitad ----------------

    [Fact]
    public void Recuperacion_tras_un_corte_a_mitad_de_lote()
    {
        using var env = new Env("act-corte");
        var a = env.Sb.File("Descargas/a.pdf", 100);
        var b = env.Sb.File("Descargas/b.pdf", 100);
        env.Exec.Execute("previo", []);
        // Simulamos el diario de un lote que se cortó: dos entradas "pendientes".
        using (var cmd = env.Db.Command("INSERT INTO act_journal(batch_id,kind,rule,reason,source,dest,size,status,created) VALUES(1,0,'r','x',$s,$d,100,0,0)"))
        {
            cmd.Parameters.AddWithValue("$s", a);
            cmd.Parameters.AddWithValue("$d", env.Sb.P("U/a.pdf"));
            cmd.ExecuteNonQuery();
            cmd.Parameters["$s"].Value = b;
            cmd.Parameters["$d"].Value = env.Sb.P("U/b.pdf");
            cmd.ExecuteNonQuery();
        }
        Directory.CreateDirectory(env.Sb.P("U"));
        File.Move(a, env.Sb.P("U/a.pdf")); // a sí llegó a moverse antes del corte; b no
        var notes = env.Build().Recover();
        Assert.Equal(2, notes.Count);
        var h = env.Exec.History();
        Assert.Equal(EntryStatus.Hecho, h.Single(x => x.Source == a).Status);
        Assert.Equal(EntryStatus.Fallido, h.Single(x => x.Source == b).Status);
        Assert.True(env.Exec.Undo(h.Single(x => x.Source == a).Id).Ok); // y se puede deshacer
    }

    // ---------------- Copia verificada entre unidades (forzada en C:) ----------------

    [Fact]
    public void Movimiento_entre_unidades_copia_verifica_y_borra()
    {
        using var env = new Env("act-crossvol");
        var f = env.Sb.File("Descargas/grande.wav", 300_000, seed: 9);
        var d = env.Sb.File("Descargas/carpeta/sub/x.txt", 1000);
        var h = Hash(f);
        SafeFs.ForceCrossVolumeForTests = true;
        try
        {
            SafeFs.Move(f, env.Sb.P("E/grande.wav"));
            SafeFs.Move(env.Sb.P("Descargas/carpeta"), env.Sb.P("E/carpeta"));
        }
        finally { SafeFs.ForceCrossVolumeForTests = false; }
        Assert.Equal(h, Hash(env.Sb.P("E/grande.wav")));
        Assert.False(File.Exists(f));
        Assert.True(File.Exists(env.Sb.P("E/carpeta/sub/x.txt")));
        Assert.False(Directory.Exists(env.Sb.P("Descargas/carpeta")));
        Assert.Empty(Directory.GetFiles(env.Sb.P("E"), "*.opticloud-tmp", SearchOption.AllDirectories));
    }

    // ---------------- Nombres de entregas ----------------

    [Fact]
    public void Nombres_con_fecha_para_entregas_y_se_deshacen()
    {
        using var env = new Env("act-nombres");
        var f = env.Sb.File("U/Redes/Laboratorio7_Esteganografia_Montalvo.pdf", 100, mtimeUtc: new DateTime(2026, 11, 11, 15, 0, 0, DateTimeKind.Utc));
        env.Sb.File("U/Redes/2026-10-01_ya tiene fecha.pdf", 100);
        env.Sb.File("U/Redes/foto.png", 100);
        var plan = DeliverableNaming.ProposeForFolder(env.Sb.P("U"), new ZoneGuard([], []));
        var a = Assert.Single(plan.Actions);
        Assert.Equal($"{new DateTime(2026, 11, 11, 15, 0, 0, DateTimeKind.Utc).ToLocalTime():yyyy-MM-dd}_Laboratorio7_Esteganografia_Montalvo.pdf", Path.GetFileName(a.Destination));
        var r = env.Exec.Execute("nombres", plan.Actions);
        Assert.Equal(1, r.Done);
        Assert.True(env.Exec.Undo(env.Exec.History().Single(h => h.BatchId == r.BatchId).Id).Ok);
        Assert.True(File.Exists(f));
    }

    // ---------------- Programas de inicio (registro simulado) ----------------

    [Fact]
    public void Inicio_se_desactiva_como_el_administrador_de_tareas_y_se_deshace()
    {
        using var sb = new Sandbox("act-startup");
        using var db = new OpticloudDb(sb.P("data/o.db"));
        var reg = new FakeStartupRegistry();
        reg.Run[StartupLocation.RunUser] = new() { ["Discord"] = "Discord.exe --start", ["Steam"] = "steam.exe -silent" };
        reg.Run[StartupLocation.RunMachine] = new() { ["iCUE"] = "icue.exe" };
        var mgr = new StartupManager(db, reg);

        var list = mgr.List();
        Assert.Equal(3, list.Count);
        Assert.All(list, e => Assert.True(e.Enabled));
        var discord = list.Single(e => e.Name == "Discord");
        var (ok, _, id) = mgr.SetEnabled(discord, false);
        Assert.True(ok);
        Assert.Equal(0x03, reg.Approved[(StartupLocation.RunUser, "Discord")][0]);
        Assert.False(mgr.List().Single(e => e.Name == "Discord").Enabled);
        Assert.True(reg.Run[StartupLocation.RunUser].ContainsKey("Discord")); // la entrada Run NO se borra

        Assert.True(mgr.Undo(id!.Value).Ok);
        Assert.True(mgr.List().Single(e => e.Name == "Discord").Enabled);
        Assert.False(mgr.SetEnabled(list.Single(e => e.Name == "iCUE"), false).Ok); // HKLM: requiere admin
    }
}
