using Opticloud.Core.Config;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Rules;
using Opticloud.Core.Sys;
using Opticloud.Core.Zones;

namespace Opticloud.Tests;

public class DesktopOrganizerTests
{
    [Fact]
    public void Ordena_accesos_fotos_videos_y_carpetas_de_medios()
    {
        using var sb = new Sandbox("escritorio");
        var desk = sb.Dir("Escritorio");
        sb.Text("Escritorio/ULTRAKILL.url", "[InternetShortcut]\nURL=steam://rungameid/1229490\n");
        sb.Text("Escritorio/Wiki.url", "[InternetShortcut]\nURL=https://example.org\n");
        sb.File("Escritorio/VALORANT.lnk");
        sb.File("Escritorio/Visual Studio Code.lnk");
        sb.File("Escritorio/clip.webm");
        sb.File("Escritorio/foto.png");
        sb.File("Escritorio/Clips juego/a.webm");
        sb.File("Escritorio/Clips juego/b.mp4");
        sb.File("Escritorio/Instalador VAC/setup.exe");
        sb.File("Escritorio/tabla.csv");
        sb.Dir("Escritorio/Juegos"); // ya existe: no se mueve a sí misma
        sb.Text("Escritorio/OBS Studio.url", "[InternetShortcut]\nURL=steam://rungameid/1905180\n"); // app de Steam
        sb.File("Escritorio/osu!.lnk");                                                              // juego fuera de Steam
        sb.File("Escritorio/Opticloud.lnk");

        var cfg = new OrdenConfig { DestinoVideos = sb.P("Videos"), DestinoImagenes = sb.P("Imagenes"), CarpetaUniversidad = sb.P("U"), DestinoAudio = sb.P("E") };
        var games = new[] { sb.P("Juegos instalados") };
        string? Target(string lnk) => Path.GetFileName(lnk) == "VALORANT.lnk" ? sb.P(@"Juegos instalados\VALORANT\live\VALORANT.exe") : @"C:\Program Files\Code\Code.exe";
        var plan = new DesktopOrganizer(cfg, new ZoneGuard([], []), new FakeInstalledPrograms([]), ReaperAnalyzer.FindUnits([desk], []), () => false, games, Target).Simulate(desk);

        string? To(string name) => Assert.Single(plan.Actions, a => Path.GetFileName(a.Source.TrimEnd('\\')) == name).Destination;
        Assert.Equal(sb.P(@"Escritorio\Juegos\ULTRAKILL.url"), To("ULTRAKILL.url"), ignoreCase: true);
        Assert.Equal(sb.P(@"Escritorio\Apps\Wiki.url"), To("Wiki.url"), ignoreCase: true);
        Assert.Equal(sb.P(@"Escritorio\Juegos\VALORANT.lnk"), To("VALORANT.lnk"), ignoreCase: true);
        Assert.Equal(sb.P(@"Escritorio\Apps\Visual Studio Code.lnk"), To("Visual Studio Code.lnk"), ignoreCase: true);
        Assert.Equal(sb.P(@"Videos\clip.webm"), To("clip.webm"), ignoreCase: true);
        Assert.Equal(sb.P(@"Imagenes\foto.png"), To("foto.png"), ignoreCase: true);
        Assert.Equal(sb.P(@"Videos\Clips juego"), To("Clips juego"), ignoreCase: true);
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("Instalador VAC") || a.Source.EndsWith("tabla.csv") || a.Source.EndsWith(@"\Juegos"));
        Assert.All(plan.Actions, a => Assert.Equal(ActionKind.Move, a.Kind));
        Assert.Equal(sb.P(@"Escritorio\Apps\OBS Studio.url"), To("OBS Studio.url"), ignoreCase: true);
        Assert.Equal(sb.P(@"Escritorio\Juegos\osu!.lnk"), To("osu!.lnk"), ignoreCase: true);
        Assert.DoesNotContain(plan.Actions, a => a.Source.EndsWith("Opticloud.lnk"));
    }
}
