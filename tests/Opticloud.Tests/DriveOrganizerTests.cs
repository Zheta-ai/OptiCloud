using Opticloud.Core.Actions;
using Opticloud.Core.Config;
using Opticloud.Core.Data;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Rules;
using Opticloud.Core.Zones;

namespace Opticloud.Tests;

public class DriveOrganizerTests
{
    private static OrdenConfig Cfg(Sandbox sb) => new()
    {
        CarpetaUniversidad = sb.P("D/Universidad"),
        SemestreActual = "5to",
        DestinoCertificados = sb.P("D/Certificados"),
        DestinoAudio = sb.P("E/Descargas"),
        DestinoProyectosReaper = sb.P("E/Proyectos REAPER"),
        FuentesOrganizar = [sb.P("C/Descargas"), sb.P("C/Documentos")],
        ReservaLibreMb = 1,
    };

    private static DriveOrganizer Make(Sandbox sb, OrdenConfig cfg, long freeBytes = long.MaxValue / 4, bool crossVolume = false, IEnumerable<string>? noMove = null) =>
        new(cfg, new ZoneGuard([], noMove ?? []), ReaperAnalyzer.FindUnits([sb.Root], [sb.P("C/Descargas")]), () => false,
            freeSpace: _ => freeBytes, sameVolume: crossVolume ? (_, _) => false : null);

    [Fact]
    public void Reconoce_cada_cosa_y_propone_su_disco()
    {
        using var sb = new Sandbox("org-clasifica");
        sb.Dir("D/Universidad/5to/Informatica Forense");
        sb.File("C/Descargas/Laboratorio7_Esteganografia_Forense.pdf");
        sb.File("C/Documentos/trabajos/Tarea 6 Logaritmos.docx");
        sb.File("C/Descargas/Certificado CCNA Cisco Netacad.pdf");
        sb.File("C/Descargas/AWS Cloud Practitioner badge.png");
        sb.File("C/Descargas/beat suelto.mp3");
        var usado = sb.File("C/Descargas/voz_v10.wav");
        sb.Text("C/Descargas/lloro.rpp", Sandbox.Rpp(("WAVE", "FILE \"voz_v10.wav\""))); // .rpp suelto que usa ese audio
        sb.File("C/Documentos/Tema/Audio/a.wav");
        sb.Text("C/Documentos/Tema/Tema.rpp", Sandbox.Rpp(("WAVE", "FILE \"Audio/a.wav\"")));    // proyecto movible
        var fuera = sb.File("C/Descargas/sample.wav");
        sb.Text("C/Documentos/Fragil/Fragil.rpp", Sandbox.Rpp(("WAVE", $"FILE \"{fuera}\"")));   // proyecto frágil
        sb.File("C/Documentos/Partidas/save.pdf");
        sb.File("C/Descargas/foto vacaciones.jpg");

        var plan = Make(sb, Cfg(sb), noMove: [sb.P("C/Documentos/Partidas")]).Simulate();
        ProposedAction A(string name) => Assert.Single(plan.Actions, a => Path.GetFileName(a.Source.TrimEnd('\\')) == name);

        Assert.Equal(sb.P(@"D\Universidad\5to\Informatica Forense\Laboratorio7_Esteganografia_Forense.pdf"), A("Laboratorio7_Esteganografia_Forense.pdf").Destination, ignoreCase: true);
        Assert.Equal(sb.P(@"D\Universidad\5to\_Por clasificar\Tarea 6 Logaritmos.docx"), A("Tarea 6 Logaritmos.docx").Destination, ignoreCase: true);
        Assert.Equal(sb.P(@"D\Certificados\Cisco\Certificado CCNA Cisco Netacad.pdf"), A("Certificado CCNA Cisco Netacad.pdf").Destination, ignoreCase: true);
        Assert.Equal(sb.P(@"D\Certificados\AWS\AWS Cloud Practitioner badge.png"), A("AWS Cloud Practitioner badge.png").Destination, ignoreCase: true);
        Assert.Equal(sb.P(@"E\Descargas\beat suelto.mp3"), A("beat suelto.mp3").Destination, ignoreCase: true);
        Assert.Equal(ActionKind.Flag, A("voz_v10.wav").Kind);                                    // lo usa un .rpp
        Assert.Equal(sb.P(@"E\Proyectos REAPER\Tema"), A("Tema").Destination, ignoreCase: true);  // proyecto completo
        Assert.Equal(ActionKind.Flag, A("Fragil").Kind);                                          // frágil: no se mueve
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("a.wav"));                      // nada suelto de un proyecto
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("save.pdf"));                   // zona "no mover"
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("foto vacaciones.jpg"));        // no es de ningún disco
    }

    [Fact]
    public void Lo_que_no_cabe_en_el_disco_de_destino_se_avisa_y_no_se_mueve()
    {
        using var sb = new Sandbox("org-espacio");
        sb.File("C/Descargas/grande.wav", 3 * 1024 * 1024);
        sb.File("C/Descargas/chico.mp3", 200 * 1024);
        // 2.5 MB libres, 1 MB de reserva → caben 1.5 MB.
        var plan = Make(sb, Cfg(sb), freeBytes: 2_621_440, crossVolume: true).Simulate();
        var big = Assert.Single(plan.Actions, a => a.Source.EndsWith("grande.wav"));
        Assert.Equal(ActionKind.Flag, big.Kind);
        Assert.Contains("no cabe", big.Reason);
        Assert.Equal(ActionKind.Move, Assert.Single(plan.Actions, a => a.Source.EndsWith("chico.mp3")).Kind);
        Assert.Contains(plan.Notes, n => n.Contains("recibiría"));
    }

    [Fact]
    public void Aplicar_mueve_el_proyecto_completo_y_se_puede_deshacer()
    {
        using var sb = new Sandbox("org-aplicar");
        var audio = sb.File("C/Documentos/Tema/Audio/a.wav", 4096, seed: 3);
        sb.Text("C/Documentos/Tema/Tema.rpp", Sandbox.Rpp(("WAVE", "FILE \"Audio/a.wav\"")));
        var h = DuplicateFinder_Hash(audio);
        var plan = Make(sb, Cfg(sb)).Simulate();
        using var db = new OpticloudDb(sb.P("data/o.db"));
        var exec = new ActionExecutor(db, new ExecutorContext
        {
            Zones = new ZoneGuard([], []),
            ReaperUnits = () => ReaperAnalyzer.FindUnits([sb.Root], [sb.P("C/Descargas")]),
            IsReaperRunning = () => false,
            QuarantineRootFor = _ => sb.P(".q"),
        });
        var r = exec.Execute("organizar", plan.Actions.Where(a => a.Kind == ActionKind.Move));
        Assert.Equal(1, r.Done);
        Assert.True(File.Exists(sb.P("E/Proyectos REAPER/Tema/Tema.rpp")));
        Assert.Equal(h, DuplicateFinder_Hash(sb.P("E/Proyectos REAPER/Tema/Audio/a.wav")));
        Assert.True(exec.UndoBatch(r.BatchId).All(u => u.Ok));
        Assert.Equal(h, DuplicateFinder_Hash(audio));
    }

    private static string DuplicateFinder_Hash(string p) => Opticloud.Core.Space.DuplicateFinder.FullHash(p);
}
