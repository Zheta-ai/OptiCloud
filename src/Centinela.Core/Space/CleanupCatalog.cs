using System.Runtime.InteropServices;
using Centinela.Core.Plans;

namespace Centinela.Core.Space;

/// <summary>Rutas de limpieza. En tests se pasan rutas de la carpeta de prueba.</summary>
public sealed record CleanupLocations(
    string UserTemp,
    IReadOnlyList<(string Path, string Label)> ShaderCaches,
    string CrashDumps,
    bool IncludeRecycleBin)
{
    public static CleanupLocations ForCurrentUser()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new CleanupLocations(
            Path.GetTempPath(),
            [
                (Path.Combine(local, @"NVIDIA\DXCache"), "Caché de shaders NVIDIA (DirectX)"),
                (Path.Combine(local, @"NVIDIA\GLCache"), "Caché de shaders NVIDIA (OpenGL/Vulkan)"),
                (Path.Combine(local, "D3DSCache"), "Caché de shaders de DirectX"),
                (Path.Combine(local, @"AMD\DxCache"), "Caché de shaders AMD"),
            ],
            Path.Combine(local, "CrashDumps"),
            IncludeRecycleBin: true);
    }
}

/// <summary>Sugerencias de espacio regenerable. Solo analiza; las acciones las aplica el ejecutor tras aprobación.</summary>
public static class CleanupCatalog
{
    public static Plan Analyze(CleanupLocations loc, int tempDays, int dumpDays, Func<bool> gameRunning, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var plan = new Plan("Espacio regenerable");

        // Temporales del usuario: cada elemento de primer nivel cuyo contenido más nuevo tenga > N días.
        if (Directory.Exists(loc.UserTemp))
        {
            var cutoff = now.AddDays(-tempDays);
            long skippedRecent = 0;
            foreach (var e in new DirectoryInfo(loc.UserTemp).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true }))
            {
                var node = e is DirectoryInfo d && (d.Attributes & FileAttributes.ReparsePoint) == 0
                    ? DirectorySizer.Flat(d.FullName)
                    : new SizeNode { Path = e.FullName, Bytes = e is FileInfo f ? f.Length : 0, Files = 1, NewestWriteUtc = e.LastWriteTimeUtc };
                var newest = node.NewestWriteUtc == DateTime.MinValue ? e.LastWriteTimeUtc : node.NewestWriteUtc;
                var diskErrors = node.Errors.Where(x => x.IsDiskError).ToList();
                if (diskErrors.Count > 0)
                {
                    plan.Actions.Add(new ProposedAction(ActionKind.Flag, e.FullName, null, "space.disk-error",
                        $"Windows dice que {diskErrors.Count} carpeta(s) aquí están dañadas o ilegibles (p. ej. {diskErrors[0].Directory}). No se propone borrar; primero hay que revisar el disco.",
                        Risk.Alto, false, node.Bytes,
                        "Recomendado: en una terminal como administrador, \"chkdsk C: /scan\" (revisión en línea, no reinicia ni repara sola)."));
                    continue;
                }
                if (newest < cutoff)
                    plan.Actions.Add(new ProposedAction(ActionKind.DeleteRegenerable, e.FullName, null, "space.temp",
                        $"Temporal sin cambios desde hace más de {tempDays} días", Risk.Bajo, false, node.Bytes,
                        "Nada visible. Si algún archivo está en uso, se salta."));
                else skippedRecent += node.Bytes;
            }
            if (skippedRecent > 0) plan.Notes.Add($"Temp: {Plan.FormatBytes(skippedRecent)} modificados en los últimos {tempDays} días se dejan.");
        }

        // Cachés de shaders.
        var playing = gameRunning();
        foreach (var (path, label) in loc.ShaderCaches)
        {
            if (!Directory.Exists(path)) continue;
            var n = DirectorySizer.Flat(path);
            if (n.Bytes == 0) continue;
            if (playing) { plan.Notes.Add($"{label}: hay un juego abierto, no se propone ahora."); continue; }
            plan.Actions.Add(new ProposedAction(ActionKind.DeleteRegenerable, path, null, "space.shader-cache",
                label, Risk.Bajo, false, n.Bytes,
                "Los juegos pueden dar tirones la primera vez que los abras mientras regeneran los shaders."));
        }

        // Volcados de errores viejos.
        if (Directory.Exists(loc.CrashDumps))
            foreach (var f in new DirectoryInfo(loc.CrashDumps).EnumerateFiles("*.dmp", new EnumerationOptions { IgnoreInaccessible = true }))
                if (f.LastWriteTimeUtc < now.AddDays(-dumpDays))
                    plan.Actions.Add(new ProposedAction(ActionKind.DeleteRegenerable, f.FullName, null, "space.crashdump",
                        $"Volcado de error de hace más de {dumpDays} días", Risk.Bajo, false, f.Length,
                        "Solo sirve para diagnosticar ese fallo concreto."));

        if (loc.IncludeRecycleBin && RecycleBin.TryQuery(out var rbBytes, out var rbItems) && rbBytes > 0)
            plan.Actions.Add(new ProposedAction(ActionKind.DeleteRegenerable, "Papelera de reciclaje", null, "space.recyclebin",
                $"{rbItems} elemento(s) en la Papelera", Risk.Bajo, false, rbBytes,
                "Vaciarla es definitivo: lo que hay ahí ya no se puede restaurar."));

        plan.Actions.Add(new ProposedAction(ActionKind.OfficialTool, "Windows (actualizaciones, Windows\\Temp, WinSxS)", null, "space.windows",
            "Lo de Windows se limpia solo con herramientas oficiales: Configuración > Sistema > Almacenamiento > Archivos temporales, o el Liberador de espacio.",
            Risk.Bajo, false, 0, "Centinela no borra nada de C:\\Windows."));
        return plan;
    }
}

public static class RecycleBin
{
    // En x64 la estructura usa alineación natural (24 bytes); con Pack=4 mediría 20 y la API la rechaza.
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    /// <summary>Tamaño total de la Papelera de todas las unidades (solo lectura).</summary>
    public static bool TryQuery(out long bytes, out long items)
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        var hr = SHQueryRecycleBinW(null, ref info);
        bytes = info.i64Size; items = info.i64NumItems;
        return hr == 0;
    }
}
