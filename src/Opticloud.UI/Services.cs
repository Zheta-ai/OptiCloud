using System.Diagnostics;
using System.IO;
using Opticloud.Core.Actions;
using Opticloud.Core.Config;
using Opticloud.Core.Data;
using Opticloud.Core.Reaper;
using Opticloud.Core.Space;
using Opticloud.Core.Sys;
using Opticloud.Core.Util;
using Opticloud.Core.Zones;

namespace Opticloud.UI;

/// <summary>Acceso compartido a datos y configuración. Cada tarea en segundo plano abre su propia conexión SQLite.</summary>
public static class Services
{
    public static string DataDir { get; private set; } = "";
    public static string ConfigPath { get; private set; } = "";
    public static string DbPath => Path.Combine(DataDir, "opticloud.db");
    public static OpticloudConfig Config { get; private set; } = new();
    public static string? ConfigError { get; private set; }
    public static OpticloudDb Db { get; private set; } = null!; // solo hilo de la interfaz

    public static void Init(string? dataDir, string? configPath)
    {
        DataDir = dataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Opticloud");
        ConfigPath = configPath ?? Path.Combine(DataDir, "config.toml");
        Directory.CreateDirectory(DataDir);
        ReloadConfig();
        Db = new OpticloudDb(DbPath);
    }

    public static void ReloadConfig()
    {
        var r = ConfigLoader.Load(ConfigPath);
        Config = r.Config;
        ConfigError = r.Error;
    }

    public static OpticloudDb OpenDb() => new(DbPath);

    public static ZoneGuard Zones() => ZoneGuard.CreateDefault(Config, AppContext.BaseDirectory, DataDir);

    public static IEnumerable<string> LooseFolders() =>
        Config.Orden.BandejasEntrada.Concat([@"%USERPROFILE%\Documents", @"%USERPROFILE%\Music"]).Select(PathUtil.Normalize);

    public static List<ReaperUnit> ReaperUnits() =>
        ReaperAnalyzer.FindUnits(Config.Indice.CarpetasMusica.Concat(Config.Orden.BandejasEntrada).Concat(Config.Indice.CarpetasVigiladas)
                .Select(PathUtil.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists),
            LooseFolders(), f => f.Contains(".opticloud-cuarentena", StringComparison.OrdinalIgnoreCase));

    public static ActionExecutor Executor(OpticloudDb db)
    {
        var loc = CleanupLocations.ForCurrentUser();
        return new ActionExecutor(db, new ExecutorContext
        {
            Zones = Zones(),
            ReaperUnits = ReaperUnits,
            IsReaperRunning = ProcessProbe.IsReaperRunning,
            MusicRoots = Config.Indice.CarpetasMusica.Select(PathUtil.Normalize).ToList(),
            RegenerableRoots = new[] { loc.UserTemp, loc.CrashDumps }.Concat(loc.ShaderCaches.Select(s => s.Path)).ToList(),
            QuarantineDays = Config.Cuarentena.Dias,
            UseRecycleBin = Config.Cuarentena.UsarPapelera,
        });
    }

    /// <summary>Avisa al agente que cambió la lista de confianza (lo lee en su próximo ciclo).</summary>
    public static void BumpTrust() => Db.SetMeta("trust_rev", DateTime.UtcNow.Ticks.ToString());

    public static void Reveal(string path)
    {
        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        if (File.Exists(path) || Directory.Exists(path)) psi.ArgumentList.Add("/select," + path);
        else psi.ArgumentList.Add(Path.GetDirectoryName(path) ?? path);
        Process.Start(psi)?.Dispose();
    }

    public static void OpenWithShell(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    public static void Dispose() => Db?.Dispose();
}
