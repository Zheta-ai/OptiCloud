using Opticloud.Core.Config;

namespace Opticloud.Agent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Primero de todo: nunca cargar DLL desde el directorio actual ni el PATH.
        Native.SetDefaultDllDirectories(Native.LOAD_LIBRARY_SEARCH_SYSTEM32 | Native.LOAD_LIBRARY_SEARCH_APPLICATION_DIR | Native.LOAD_LIBRARY_SEARCH_USER_DIRS);

        string? dataDir = null;
        string? configPath = null;
        bool selfTest = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data" when i + 1 < args.Length: dataDir = args[++i]; break;
                case "--config" when i + 1 < args.Length: configPath = args[++i]; break;
                case "--selftest": selfTest = true; break;
                case "--render-icons" when i + 1 < args.Length:
                {
                    // Desarrollo: guarda el ícono de la bandeja en sus 4 estados como PNG y sale.
                    var dir = args[++i];
                    Directory.CreateDirectory(dir);
                    using var icons = new TrayIcons();
                    foreach (var st in Enum.GetValues<TrayState>())
                        using (var bmp = icons.For(st).ToBitmap()) bmp.Save(Path.Combine(dir, $"bandeja-{st}.png"));
                    return 0;
                }
            }
        }
        dataDir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Opticloud");
        configPath ??= Path.Combine(dataDir, "config.toml");

        // Una sola instancia por usuario.
        using var mutex = new Mutex(true, @"Local\Opticloud.Agent", out var first);
        if (!first) return 0;

        Directory.CreateDirectory(dataDir);
        if (!File.Exists(configPath))
            File.WriteAllText(configPath, "# Configuración de Opticloud. Se puede editar desde Ajustes o a mano.\n" + ConfigLoader.Serialize(new OpticloudConfig()));
        var logPath = Path.Combine(dataDir, "agent.log");
        void Log(string m) { try { File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {m}{Environment.NewLine}"); } catch { } }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("ERROR NO CONTROLADO: " + e.ExceptionObject);
        // Si la base de datos está dañada, se aparta, se rescata lo legible y el índice se rehace (no se pierde historial ni confianza).
        try { Opticloud.Core.Data.DbHealth.RecoverIfCorrupt(Path.Combine(dataDir, "opticloud.db"), Log); }
        catch (Exception ex) { Log("No pude verificar/recuperar la base de datos: " + ex.Message); }

        var cfg = ConfigLoader.Load(configPath);
        ApplicationConfiguration.Initialize();
        using var ctx = new AgentContext(dataDir, configPath, cfg.Config, cfg.Error, selfTest);
        Application.Run(ctx);
        return 0;
    }
}
