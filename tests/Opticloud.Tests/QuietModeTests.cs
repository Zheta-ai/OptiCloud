using Opticloud.Core.Config;
using Opticloud.Core.Sys;

namespace Opticloud.Tests;

public class QuietModeTests
{
    private static readonly QuietModeDetector D = new(new ModoSilencioConfig());
    private const UserNotificationState Normal = UserNotificationState.AcceptsNotifications;

    [Fact]
    public void Reaper_obs_y_tiktok_activan_silencio_con_solo_estar_abiertos()
    {
        Assert.Equal("REAPER abierto", D.Evaluate([("reaper.exe", @"C:\Program Files\REAPER (x64)\reaper.exe")], Normal).Reason);
        Assert.True(D.Evaluate([("obs64.exe", null)], Normal).Quiet);
        Assert.True(D.Evaluate([("TikTok LIVE Studio.exe", null)], Normal).Quiet);
    }

    [Fact]
    public void Juego_solo_cuenta_si_esta_en_primer_plano()
    {
        var cp = @"C:\Program Files (x86)\Steam\steamapps\common\Cyberpunk 2077\bin\x64\Cyberpunk2077.exe";
        var procs = new[] { ("Cyberpunk2077.exe", (string?)cp) };
        Assert.False(D.Evaluate(procs, Normal, foregroundPath: @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe").Quiet);
        var playing = D.Evaluate(procs, Normal, foregroundPath: cp);
        Assert.True(playing.Quiet);
        Assert.Contains("Cyberpunk2077", playing.Reason);
    }

    [Fact]
    public void Apps_de_steam_de_fondo_no_activan_silencio()
    {
        // Hallazgo real de la Fase 5: winrtutil64.exe (ayudante de Wallpaper Engine) dejaba a Opticloud en silencio permanente.
        var wp = @"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\bin\winrtutil64.exe";
        Assert.False(D.Evaluate([("winrtutil64.exe", wp), ("wallpaper64.exe", wp)], Normal, foregroundPath: @"C:\Windows\explorer.exe").Quiet);
    }

    [Fact]
    public void Pantalla_completa_activa_silencio_y_lo_normal_no()
    {
        Assert.True(D.Evaluate([], UserNotificationState.RunningD3DFullScreen).Quiet);
        Assert.True(D.Evaluate([], UserNotificationState.PresentationMode).Quiet);
        Assert.False(D.Evaluate([("brave.exe", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe")], Normal).Quiet);
    }

    [Fact]
    public void Estado_real_de_pantalla_y_primer_plano_se_leen()
    {
        Assert.True(Enum.IsDefined(QuietModeDetector.ScreenState()));
        _ = QuietModeDetector.ForegroundProcessPath(); // puede ser null (sin ventana en primer plano), pero no debe fallar
    }
}
