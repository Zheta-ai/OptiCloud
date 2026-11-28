using Centinela.Core.Plans;
using Centinela.Core.Reaper;

namespace Centinela.Tests;

public class ReaperTests
{
    [Fact]
    public void Tokenizer_respeta_las_tres_comillas_de_reaper()
    {
        Assert.Equal(["FILE", @"C:\a b\c.wav"], RppParser.Tokenize("FILE \"C:\\a b\\c.wav\""));
        Assert.Equal(["FILE", "it's \"x\".wav"], RppParser.Tokenize("FILE `it's \"x\".wav`"));
        Assert.Equal(["FILE", "say \"hi\".wav"], RppParser.Tokenize("FILE 'say \"hi\".wav'"));
        Assert.Equal(["FILE", "sin_espacios.wav", "1"], RppParser.Tokenize("FILE sin_espacios.wav 1"));
    }

    [Fact]
    public void Parser_resuelve_relativas_absolutas_anidadas_y_faltantes()
    {
        using var sb = new Sandbox("rpp-parse");
        var proj = sb.Dir("Musica/MiTema");
        var voz = sb.File("Musica/MiTema/Audio/voz.wav");
        var beatAbs = sb.File("Musica/MiTema/beat con espacio.wav");
        var fuera = sb.File("Descargas/sample externo.wav");
        sb.Text("Musica/MiTema/MiTema.rpp", Sandbox.Rpp(
            ("WAVE", "FILE \"Audio/voz.wav\""),
            ("WAVE", $"FILE \"{beatAbs}\""),
            ("SECTION", $"FILE \"{fuera}\""),
            ("MP3", "FILE \"no_existe.mp3\"")));

        var r = RppParser.Parse(Path.Combine(proj, "MiTema.rpp"));

        Assert.Empty(r.Warnings);
        Assert.Equal("Audio", r.RecordPath);
        Assert.Equal(4, r.Media.Count);
        Assert.Equal(voz, r.Media[0].ResolvedPath, ignoreCase: true);
        Assert.True(r.Media[0].Exists);
        Assert.Equal(beatAbs, r.Media[1].ResolvedPath, ignoreCase: true);
        Assert.Equal(fuera, r.Media[2].ResolvedPath, ignoreCase: true);
        Assert.Equal("WAVE", r.Media[2].SourceType); // fuente anidada dentro de SECTION
        Assert.False(r.Media[3].Exists);
    }

    [Fact]
    public void Parser_usa_el_fallback_de_reaper_por_nombre_en_record_path()
    {
        using var sb = new Sandbox("rpp-fallback");
        var real = sb.File("P/Audio/toma.wav");
        sb.Text("P/p.rpp", Sandbox.Rpp(("WAVE", @"FILE ""C:\ruta\vieja\que\ya\no\existe\toma.wav""")));
        var r = RppParser.Parse(sb.P("P/p.rpp"));
        Assert.True(r.Media[0].Exists);
        Assert.True(r.Media[0].ResolvedByFallback);
        Assert.Equal(real, r.Media[0].ResolvedPath, ignoreCase: true);
    }

    [Fact]
    public void Proyecto_con_audio_fuera_es_fragil_y_sus_archivos_quedan_fijados()
    {
        using var sb = new Sandbox("rpp-fragil");
        sb.File("Musica/Tema/Audio/voz.wav");
        var fuera = sb.File("Descargas/beat_v37.wav");
        sb.Text("Musica/Tema/Tema.rpp", Sandbox.Rpp(("WAVE", "FILE \"Audio/voz.wav\""), ("WAVE", $"FILE \"{fuera}\"")));

        var units = ReaperAnalyzer.FindUnits([sb.Root], [sb.P("Descargas")]);
        var u = Assert.Single(units);
        Assert.True(u.IsFragile);
        Assert.Single(u.OutsideRefs);
        Assert.Contains(fuera, ReaperAnalyzer.PinnedFiles(units), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Candidatos_respetan_todas_las_versiones_del_proyecto()
    {
        using var sb = new Sandbox("rpp-candidatos");
        sb.File("T/Audio/usado_v1.wav");
        sb.File("T/Audio/usado_v2.wav");
        var huerfano = sb.File("T/Audio/huerfano.wav");
        var peaks = sb.File("T/Audio/usado_v1.wav.reapeaks");
        var bak = sb.File("T/T-2026-11-20_1530.rpp-bak");
        sb.Text("T/T.rpp", Sandbox.Rpp(("WAVE", "FILE \"Audio/usado_v1.wav\"")));
        sb.Text("T/T_v2.rpp", Sandbox.Rpp(("WAVE", "FILE \"Audio/usado_v2.wav\""))); // otra versión del proyecto

        var u = Assert.Single(ReaperAnalyzer.FindUnits([sb.Root], []));
        Assert.False(u.IsFragile);
        Assert.Equal(2, u.RppFiles.Count);

        var unused = u.Candidates.Where(c => c.RuleId == "reaper.unused-audio").Select(c => c.Source).ToList();
        Assert.Equal([huerfano], unused, StringComparer.OrdinalIgnoreCase); // usado_v2 NO es candidato: lo usa T_v2.rpp
        Assert.Contains(u.Candidates, c => c.Source.Equals(peaks, StringComparison.OrdinalIgnoreCase) && c.Kind == ActionKind.DeleteRegenerable && c.Risk == Risk.Bajo);
        Assert.Contains(u.Candidates, c => c.Source.Equals(bak, StringComparison.OrdinalIgnoreCase) && c.Kind == ActionKind.Quarantine);
        Assert.All(u.Candidates.Where(c => c.RuleId == "reaper.unused-audio"), c => Assert.Contains("Clean current project directory", c.Reason));
    }

    [Fact]
    public void Audio_de_un_proyecto_usado_por_otro_proyecto_no_es_candidato()
    {
        using var sb = new Sandbox("rpp-cruzado");
        var compartido = sb.File("A/Audio/stem_bateria.wav");
        sb.File("A/Audio/huerfano.wav");
        sb.Text("A/A.rpp", Sandbox.Rpp());                                    // A no lo usa
        sb.Text("B/B.rpp", Sandbox.Rpp(("WAVE", $"FILE \"{compartido}\"")));   // B sí, por ruta absoluta
        var units = ReaperAnalyzer.FindUnits([sb.Root], []);
        var a = Assert.Single(units, u => u.Folder.EndsWith(@"\A", StringComparison.OrdinalIgnoreCase));
        var unused = a.Candidates.Where(c => c.RuleId == "reaper.unused-audio").Select(c => Path.GetFileName(c.Source)).ToList();
        Assert.Equal(["huerfano.wav"], unused);
        Assert.Contains(a.Warnings, w => w.Contains("otro proyecto"));
    }

    [Fact]
    public void Carpeta_de_proyecto_anidada_pertenece_a_la_exterior()
    {
        using var sb = new Sandbox("rpp-anidado");
        sb.Text("Cover/cover.rpp", Sandbox.Rpp());
        sb.Text("Cover/ep/cover_ep.rpp", Sandbox.Rpp());
        var u = Assert.Single(ReaperAnalyzer.FindUnits([sb.Root], []));
        Assert.Equal(sb.P("Cover"), u.Folder, ignoreCase: true);
        Assert.Equal(2, u.RppFiles.Count);
    }

    [Fact]
    public void Rpp_suelto_en_bandeja_no_convierte_la_carpeta_en_proyecto()
    {
        using var sb = new Sandbox("rpp-suelto");
        var audio = sb.File("Descargas/voz_v10.wav");
        var otro = sb.File("Descargas/otro.wav");
        sb.Text("Descargas/lloro.rpp", Sandbox.Rpp(("WAVE", "FILE \"voz_v10.wav\"")));
        var units = ReaperAnalyzer.FindUnits([sb.Root], [sb.P("Descargas")]);
        var u = Assert.Single(units);
        Assert.True(u.IsLoose);
        Assert.True(u.IsFragile);
        Assert.Empty(u.Candidates); // no propone limpiar Descargas como si fuera del proyecto
        var pinned = ReaperAnalyzer.PinnedFiles(units);
        Assert.Contains(audio, pinned, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(otro, pinned, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parser_nunca_modifica_el_rpp()
    {
        using var sb = new Sandbox("rpp-readonly");
        var rpp = sb.Text("X/x.rpp", Sandbox.Rpp(("WAVE", "FILE \"a.wav\"")));
        var before = File.ReadAllBytes(rpp);
        var mtime = File.GetLastWriteTimeUtc(rpp);
        RppParser.Parse(rpp);
        ReaperAnalyzer.FindUnits([sb.Root], []);
        Assert.Equal(before, File.ReadAllBytes(rpp));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(rpp));
    }
}
