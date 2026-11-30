using Opticloud.Core.Actions;
using Opticloud.Core.Data;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Sys;
using Opticloud.Core.Zones;

namespace Opticloud.Tests;

public class RiotLeftoversTests
{
    [Fact]
    public void Solo_son_restos_si_el_juego_ya_no_esta_instalado_ni_abierto()
    {
        using var sb = new Sandbox("riot-restos");
        sb.File("Riot Games/VALORANT/live/ShooterGame/x.pak", 2048);
        sb.File("Local/VALORANT/Saved/Logs/log.txt", 100);
        sb.File("Riot Games/League of Legends/Game/y.wad", 100);
        var roots = new[] { sb.P("Riot Games") };
        var installedLol = new FakeInstalledPrograms([new InstalledProgram("League of Legends", null, null, "HKCU")]);

        var found = RiotLeftovers.Find(installedLol, roots, sb.P("Local"), _ => false);
        Assert.Equal(2, found.Count);                                   // carpeta del juego + AppData de VALORANT
        Assert.All(found, f => Assert.Equal("VALORANT", f.Product));     // LoL sigue instalado: no se toca
        Assert.Empty(RiotLeftovers.Find(installedLol, roots, sb.P("Local"), n => n.StartsWith("VALORANT"))); // abierto: no
    }

    [Fact]
    public void El_ejecutor_solo_acepta_restos_verificados_aunque_esten_en_zona_de_juegos()
    {
        using var sb = new Sandbox("riot-exec");
        var resto = sb.Dir("Riot Games/VALORANT");
        sb.File("Riot Games/VALORANT/x.pak", 512);
        var otroJuego = sb.Dir("Riot Games/League of Legends");
        sb.File("Riot Games/League of Legends/y.wad", 512);
        using var db = new OpticloudDb(sb.P("data/o.db"));
        var exec = new ActionExecutor(db, new ExecutorContext
        {
            Zones = new ZoneGuard([(sb.P("Riot Games"), "carpeta de juegos")], []),
            ReaperUnits = () => [],
            IsReaperRunning = () => false,
            QuarantineRootFor = _ => sb.P(".q"),
            RiotLeftoverCheck = p => p.Equals(resto, StringComparison.OrdinalIgnoreCase),
        });
        ProposedAction Q(string p, string rule) => new(ActionKind.Quarantine, p, null, rule, "x", Risk.Bajo, true, 0);
        var r = exec.Execute("restos", [Q(resto, "riot.restos"), Q(otroJuego, "riot.restos"), Q(otroJuego, "test.otra")]);
        Assert.Equal(1, r.Done);
        Assert.False(Directory.Exists(resto));
        Assert.True(Directory.Exists(otroJuego)); // ni como "resto" sin verificar ni con otra regla
        Assert.True(exec.UndoBatch(r.BatchId).All(u => u.Ok));
        Assert.True(Directory.Exists(resto));
    }
}
