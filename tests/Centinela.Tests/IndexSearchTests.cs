using System.Diagnostics;
using Centinela.Core.Data;
using Centinela.Core.Indexing;
using Centinela.Core.Search;
using Centinela.Core.Util;

namespace Centinela.Tests;

public class IndexSearchTests
{
    private static readonly string[] Excl = ["$RECYCLE.BIN", ".git", "excluida"];

    [Fact]
    public void Escaneo_completo_indexa_y_reescaneo_elimina_lo_borrado()
    {
        using var sb = new Sandbox("idx-full");
        sb.File("Docs/Tarea 6 - Logaritmo Discreto.pdf");
        sb.File("Docs/sub/notas.txt");
        sb.File("excluida/secreto.txt");
        using var db = new CentinelaDb(sb.P("data/c.db"));
        var idx = new FileIndexer(db, Excl);

        var st = idx.FullScan(sb.P("Docs"));
        Assert.Equal(3, st.Entries); // 2 archivos + carpeta "sub"

        File.Delete(sb.P("Docs/sub/notas.txt"));
        var st2 = idx.FullScan(sb.P("Docs"));
        Assert.Equal(1, st2.Removed);
        Assert.Equal(2, idx.Count());
    }

    [Fact]
    public void No_indexa_carpetas_excluidas_ni_sigue_junctions()
    {
        using var sb = new Sandbox("idx-junction");
        sb.File("raiz/a.txt");
        sb.File("raiz/excluida/b.txt");
        var target = sb.Dir("fuera");
        sb.File("fuera/c.txt");
        var link = sb.P("raiz/enlace");
        Sandbox.CreateJunction(link, target);
        using var db = new CentinelaDb(sb.P("data/c.db"));
        var idx = new FileIndexer(db, Excl);
        idx.FullScan(sb.P("raiz"));
        var s = new SearchService(db);
        Assert.Single(s.Search("a.txt"));
        Assert.Empty(s.Search("b.txt"));
        Assert.Empty(s.Search("c.txt")); // no entró por el enlace
    }

    [Fact]
    public void Busqueda_por_subcadena_extension_tipo_carpeta_y_etiqueta()
    {
        using var sb = new Sandbox("search");
        sb.File("U/Laboratorio7_Esteganografia_Montalvo.pdf");
        sb.File("U/P2GMESTEG2046.pdf");
        sb.File("M/beat_v37.wav");
        sb.File("M/tema_v38.mp3");
        sb.Dir("U/Informatica Forense");
        using var db = new CentinelaDb(sb.P("data/c.db"));
        new FileIndexer(db, Excl).FullScan(sb.Root);
        var s = new SearchService(db);

        Assert.Equal(2, s.Search("esteg").Count);                       // subcadena en mitad del nombre
        Assert.Single(s.Search("esteg ext:pdf montalvo"));
        Assert.Equal(2, s.Search("tipo:audio").Count);
        Assert.Single(s.Search("forense tipo:carpeta"));
        Assert.Single(s.Search("v3 ext:wav"));                          // término corto (<3) usa LIKE

        s.AddTag(sb.P("M/beat_v37.wav"), "#beats");
        Assert.Single(s.Search("#beats"));
        Assert.Empty(s.Search(""));
    }

    [Fact]
    public void Busqueda_ignora_tildes_si_sqlite_lo_soporta()
    {
        using var sb = new Sandbox("search-tildes");
        sb.File("Matemáticas discretas.pdf");
        using var db = new CentinelaDb(sb.P("data/c.db"));
        new FileIndexer(db, Excl).FullScan(sb.Root);
        var s = new SearchService(db);
        Assert.Single(s.Search("matemát"));
        if (db.FtsRemovesDiacritics) Assert.Single(s.Search("matemat"));
    }

    [Fact]
    public void Muestra_donde_estaba_antes_un_archivo_movido()
    {
        using var sb = new Sandbox("search-moved");
        var p = sb.File("Nuevo/informe.pdf");
        using var db = new CentinelaDb(sb.P("data/c.db"));
        new FileIndexer(db, Excl).FullScan(sb.Root);
        using (var cmd = db.Command("INSERT INTO move_history(old_path,new_path,moved_at) VALUES($o,$n,$t)"))
        {
            cmd.Parameters.AddWithValue("$o", @"C:\Users\x\Downloads\informe.pdf");
            cmd.Parameters.AddWithValue("$n", p);
            cmd.Parameters.AddWithValue("$t", PathUtil.ToUnixMs(DateTime.UtcNow));
            cmd.ExecuteNonQuery();
        }
        var r = Assert.Single(new SearchService(db).Search("informe"));
        Assert.Equal(@"C:\Users\x\Downloads\informe.pdf", r.PreviousPath);
    }

    [Fact]
    public void Busqueda_responde_en_menos_de_100ms_con_30000_entradas()
    {
        using var sb = new Sandbox("search-perf");
        using var db = new CentinelaDb(sb.P("data/c.db"));
        using (var tx = db.Connection.BeginTransaction())
        {
            using var cmd = db.Command("INSERT INTO files(path,name,ext,is_dir,size,mtime,atime,attrs,root) VALUES($p,$n,'.wav',0,1,$m,0,0,'X')", tx);
            var pp = cmd.Parameters.Add("$p", Microsoft.Data.Sqlite.SqliteType.Text);
            var pn = cmd.Parameters.Add("$n", Microsoft.Data.Sqlite.SqliteType.Text);
            var pm = cmd.Parameters.Add("$m", Microsoft.Data.Sqlite.SqliteType.Integer);
            var rnd = new Random(1);
            string[] words = ["beat", "voz", "tema", "cover", "julieta", "sombras", "tarea", "lab", "forense", "redes", "stem", "mix"];
            for (int i = 0; i < 30_000; i++)
            {
                var name = $"{words[rnd.Next(words.Length)]}_{words[rnd.Next(words.Length)]}_v{i}.wav";
                pn.Value = name; pp.Value = $@"X:\carpeta{i % 300}\{name}"; pm.Value = i;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        var s = new SearchService(db);
        s.Search("calentar"); // primera consulta (prepara caché)
        var times = new List<double>();
        foreach (var q in new[] { "jul", "julieta voz", "sombras ext:wav", "v12", "for", "stem mix" })
        {
            var sw = Stopwatch.StartNew();
            var r = s.Search(q);
            times.Add(sw.Elapsed.TotalMilliseconds);
            Assert.NotEmpty(r);
        }
        Assert.True(times.Max() < 100, "máximo " + times.Max().ToString("0.0") + " ms");
    }

    [Fact]
    public async Task Vigilante_aplica_creacion_renombrado_y_borrado()
    {
        using var sb = new Sandbox("watcher");
        var root = sb.Dir("Inbox");
        using var db = new CentinelaDb(sb.P("data/c.db"));
        var idx = new FileIndexer(db, Excl);
        idx.FullScan(root);
        using var w = new IndexWatcher(idx, [root], TimeSpan.FromMilliseconds(200));
        var applied = new SemaphoreSlim(0);
        w.Applied += () => applied.Release();
        w.Start();

        var f = sb.File("Inbox/nuevo.pdf");
        Assert.True(await WaitFor(() => Count(db, "nuevo.pdf") == 1));

        File.Move(f, sb.P("Inbox/renombrado.pdf"));
        Assert.True(await WaitFor(() => Count(db, "renombrado.pdf") == 1 && Count(db, "nuevo.pdf") == 0));

        Directory.CreateDirectory(sb.P("Inbox/carpeta"));
        sb.File("Inbox/carpeta/dentro.txt");
        Assert.True(await WaitFor(() => Count(db, "dentro.txt") == 1));

        Directory.Delete(sb.P("Inbox/carpeta"), true);
        Assert.True(await WaitFor(() => Count(db, "dentro.txt") == 0));
    }

    [Fact]
    public async Task Vigilante_en_pausa_acumula_y_aplica_al_reanudar()
    {
        using var sb = new Sandbox("watcher-pause");
        var root = sb.Dir("Musica");
        using var db = new CentinelaDb(sb.P("data/c.db"));
        var idx = new FileIndexer(db, Excl);
        var paused = true;
        using var w = new IndexWatcher(idx, [root], TimeSpan.FromMilliseconds(100)) { IsRootPaused = _ => paused };
        w.Start();
        sb.File("Musica/toma.wav");
        await Task.Delay(800);
        Assert.Equal(0, Count(db, "toma.wav")); // REAPER abierto / modo silencio: no se procesa
        paused = false;
        w.Kick();
        Assert.True(await WaitFor(() => Count(db, "toma.wav") == 1));
    }

    private static long Count(CentinelaDb db, string name)
    {
        // Conexión separada: el vigilante escribe desde su propio hilo.
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.Connection.DataSource};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM files WHERE name=$n";
        cmd.Parameters.AddWithValue("$n", name);
        return (long)cmd.ExecuteScalar()!;
    }

    private static async Task<bool> WaitFor(Func<bool> cond, int timeoutMs = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return true;
            await Task.Delay(100);
        }
        return cond();
    }
}
