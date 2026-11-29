namespace Opticloud.Core.Config;

// Modelo de config.toml. Los nombres se escriben en snake_case en el archivo
// (p. ej. CarpetasVigiladas -> carpetas_vigiladas).

public sealed class OpticloudConfig
{
    public GeneralConfig General { get; set; } = new();
    public IndiceConfig Indice { get; set; } = new();
    public ModoSilencioConfig ModoSilencio { get; set; } = new();
    public ZonasConfig Zonas { get; set; } = new();
    public OrdenConfig Orden { get; set; } = new();
    public EspacioConfig Espacio { get; set; } = new();
    public CuarentenaConfig Cuarentena { get; set; } = new();
}

public sealed class GeneralConfig
{
    public int RetrasoArranqueSegundos { get; set; } = 90;
    public int MinutosInactividad { get; set; } = 5;
    /// <summary>Cada alerta añade una línea técnica y la técnica MITRE ATT&CK.</summary>
    public bool ModoAprendizaje { get; set; } = true;
    /// <summary>Notificación semanal con el resumen de lo encontrado (apagada por defecto).</summary>
    public bool ResumenSemanal { get; set; } = false;
}

public sealed class IndiceConfig
{
    public List<string> CarpetasVigiladas { get; set; } =
    [
        @"%USERPROFILE%\Downloads",
        @"%USERPROFILE%\Desktop",
        @"%USERPROFILE%\Documents",
        @"%USERPROFILE%\Music",
        @"%USERPROFILE%\Pictures",
        @"%USERPROFILE%\Videos",
        @"D:\Universidad",
        @"D:\Certrificados",
        @"D:\Curso Linux y Hacking",
        @"E:\",
    ];

    /// <summary>Carpetas de música: no se analizan ni tocan si REAPER está abierto.</summary>
    public List<string> CarpetasMusica { get; set; } = [@"E:\", @"%USERPROFILE%\Music", @"%USERPROFILE%\Documents\REAPER Media"];

    /// <summary>Nombres de carpeta que nunca se indexan (en cualquier nivel).</summary>
    public List<string> ExcluirNombres { get; set; } = ["$RECYCLE.BIN", "System Volume Information", ".git", "node_modules", ".opticloud-cuarentena"];

    public string AtajoBusqueda { get; set; } = "Ctrl+Alt+Space";
}

public sealed class ModoSilencioConfig
{
    public List<string> Procesos { get; set; } = ["reaper.exe", "obs64.exe", "TikTok LIVE Studio.exe", "veadotube mini.exe"];

    public List<string> CarpetasJuegos { get; set; } =
    [
        @"C:\Program Files (x86)\Steam\steamapps\common",
        @"C:\Program Files\Epic Games",
        @"C:\Riot Games",
    ];

    /// <summary>Procesos dentro de carpetas de juegos que NO activan el modo silencio.</summary>
    public List<string> Excepciones { get; set; } =
    [
        "wallpaper64.exe", "wallpaper32.exe", "webwallpaper32.exe", "EpicGamesLauncher.exe", "EpicWebHelper.exe",
        "RiotClientServices.exe", "RiotClientCrashHandler.exe", "RiotClientUx.exe", "RiotClientUxRender.exe", "steamwebhelper.exe",
    ];
}

public sealed class ZonasConfig
{
    /// <summary>Zonas extra de solo lectura, además de Windows, Program Files, ProgramData y las bibliotecas de juegos.</summary>
    public List<string> SoloLecturaExtra { get; set; } = [];

    /// <summary>Carpetas que se indexan para buscar pero nunca se mueven (partidas guardadas, datos de programas).</summary>
    public List<string> NoMover { get; set; } =
    [
        @"%USERPROFILE%\Documents\Dead Space (2023)",
        @"%USERPROFILE%\Documents\CAPCOM",
        @"%USERPROFILE%\Documents\League of Legends",
        @"%USERPROFILE%\Documents\CD Projekt Red",
        @"%USERPROFILE%\Documents\NFS Most Wanted",
        @"%USERPROFILE%\Documents\Marvel",
        @"%USERPROFILE%\Documents\Rainmeter",
        @"%USERPROFILE%\Documents\Topaz VideoAI Projects",
        @"%USERPROFILE%\Documents\Topaz Video Projects",
        @"%USERPROFILE%\Documents\Virtual Machines",
        @"%USERPROFILE%\Documents\Visual Studio 18",
        @"%USERPROFILE%\Documents\My Web Sites",
        @"%USERPROFILE%\Documents\IISExpress",
        @"%USERPROFILE%\Documents\MATLAB",
        @"%USERPROFILE%\Documents\OneNote Notebooks",
        @"%USERPROFILE%\Documents\Custom Office Templates",
        @"%USERPROFILE%\Documents\REAPER Media",
    ];
}

public sealed class OrdenConfig
{
    /// <summary>Carpetas que funcionan como bandeja de entrada.</summary>
    public List<string> BandejasEntrada { get; set; } = [@"%USERPROFILE%\Downloads", @"%USERPROFILE%\Desktop"];

    public string DestinoAudio { get; set; } = @"E:\Descargas";
    public string DestinoVideos { get; set; } = @"%USERPROFILE%\Videos";
    public string DestinoImagenes { get; set; } = @"%USERPROFILE%\Pictures";

    public string CarpetaUniversidad { get; set; } = @"D:\Universidad";

    /// <summary>"Organizar por disco": carpetas de C: que se revisan.</summary>
    public List<string> FuentesOrganizar { get; set; } = [@"%USERPROFILE%\Downloads", @"%USERPROFILE%\Desktop", @"%USERPROFILE%\Documents"];
    public string DestinoCertificados { get; set; } = @"D:\Certrificados";
    public string DestinoProyectosReaper { get; set; } = @"E:\Proyectos REAPER";
    /// <summary>Espacio que siempre se deja libre en el disco de destino.</summary>
    public int ReservaLibreMb { get; set; } = 1024;
    /// <summary>Nombre exacto de la carpeta del semestre en curso (hoy con el typo original).</summary>
    public string SemestreActual { get; set; } = "5to Sesmetre";

    /// <summary>Materia (nombre de carpeta) -> palabras clave extra. Las palabras del nombre de la carpeta se usan siempre.</summary>
    public Dictionary<string, List<string>> PalabrasClave { get; set; } = new();

    /// <summary>Palabras que indican "es algo de la U" aunque no se sepa la materia.</summary>
    public List<string> PalabrasEntrega { get; set; } = ["tarea", "laboratorio", "lab", "informe", "deber", "taller", "examen", "practica", "proyecto", "consulta", "ensayo"];
}

public sealed class EspacioConfig
{
    public int DiasTemp { get; set; } = 7;
    public int DiasVolcados { get; set; } = 30;
    public int DuplicadosTamanoMinimoKb { get; set; } = 1024;
    public int GrandeMb { get; set; } = 500;
    public int GrandeViejoMb { get; set; } = 100;
    public int DiasSinUso { get; set; } = 180;
    public int DiasProgramaSinUso { get; set; } = 90;
    public int DiasJuegoSinUso { get; set; } = 60;
}

public sealed class CuarentenaConfig
{
    public int Dias { get; set; } = 30;
    public bool UsarPapelera { get; set; } = false;
}
