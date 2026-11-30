using System.Xml.Linq;
using Opticloud.Core.Sys;

namespace Opticloud.Tests;

public class Phase5Tests
{
    [Fact]
    public void Xml_de_la_tarea_de_inicio_es_valido_con_retraso_y_sin_privilegios()
    {
        var xml = AutoStart.BuildTaskXml(@"C:\Users\x\AppData\Local\Programs\Opticloud\Opticloud.Agent.exe", 90, "S-1-5-21-1-2-3-1000");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("PT90S", doc.Descendants(ns + "Delay").Single().Value);
        Assert.Equal("LeastPrivilege", doc.Descendants(ns + "RunLevel").Single().Value); // nunca elevado
        Assert.Equal("PT0S", doc.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal(@"C:\Users\x\AppData\Local\Programs\Opticloud\Opticloud.Agent.exe", doc.Descendants(ns + "Command").Single().Value);
    }

    [Fact]
    public void Xml_escapa_rutas_con_caracteres_especiales()
    {
        var xml = AutoStart.BuildTaskXml(@"C:\Users\Sebastián & <x>\Opticloud.Agent.exe", 90, "S-1");
        var cmd = XDocument.Parse(xml).Descendants(XName.Get("Command", "http://schemas.microsoft.com/windows/2004/02/mit/task")).Single().Value;
        Assert.Equal(@"C:\Users\Sebastián & <x>\Opticloud.Agent.exe", cmd);
    }

    [Fact]
    public void Solo_los_desinstaladores_de_riot_activan_el_cierre_del_launcher()
    {
        Assert.Null(LauncherGuard.Blocking(@"""C:\Program Files\Algo\uninst.exe"" /S"));
        // Con el comando de Riot solo hay bloqueo si su cliente está abierto; nunca debe fallar ni incluir Vanguard.
        var r = LauncherGuard.Blocking(@"""C:\Riot Games\Riot Client\RiotClientServices.exe"" --uninstall-product=valorant --uninstall-patchline=live");
        if (r is { } b) Assert.DoesNotContain(b.Processes, p => p.StartsWith("vg", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Rot13_de_userassist()
    {
        Assert.Equal(@"{6D809377-6AF0-444B-8957-A3773F02200E}\Brave.exe", UsageSources.Rot13(@"{6Q809377-6NS0-444O-8957-N3773S02200R}\Oenir.rkr"));
    }

    [Fact]
    public void Fuentes_de_uso_reales_se_leen_sin_inventar()
    {
        var progs = UsageSources.Programs();
        Assert.NotEmpty(progs);
        Assert.All(progs.Where(p => p.LastUsedUtc == null), p => Assert.Equal("sin dato", p.LastUsedSource));
        var games = UsageSources.SteamGames();
        Assert.All(games, g => Assert.True(g.SizeBytes >= 0));
    }
}
