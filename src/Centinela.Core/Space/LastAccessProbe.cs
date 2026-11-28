namespace Centinela.Core.Space;

public sealed record LastAccessProbeResult(bool Reliable, string Detail);

/// <summary>
/// Comprueba empíricamente si NTFS actualiza la fecha de último acceso en esta unidad:
/// crea un archivo de prueba, le pone un último acceso de hace 3 días, lo lee y mira si cambió.
/// Solo usa un archivo propio dentro de <paramref name="probeDir"/>.
/// </summary>
public static class LastAccessProbe
{
    public static LastAccessProbeResult Run(string probeDir)
    {
        Directory.CreateDirectory(probeDir);
        var file = Path.Combine(probeDir, $"centinela-atime-probe-{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(file, new byte[4096]);
            var old = DateTime.UtcNow.AddDays(-3);
            File.SetLastAccessTimeUtc(file, old);
            var before = File.GetLastAccessTimeUtc(file);

            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var buf = new byte[4096];
                _ = fs.Read(buf, 0, buf.Length);
            }
            var after = File.GetLastAccessTimeUtc(file);
            var updated = after > before.AddHours(1);
            return new LastAccessProbeResult(updated,
                updated
                    ? $"Sí se actualiza (antes {before:yyyy-MM-dd HH:mm}, después de leer {after:yyyy-MM-dd HH:mm} UTC)."
                    : $"NO se actualizó al leer (sigue en {after:yyyy-MM-dd HH:mm} UTC). Se usará la fecha de modificación.");
        }
        finally
        {
            try { File.Delete(file); } catch { /* archivo propio de prueba */ }
        }
    }
}
