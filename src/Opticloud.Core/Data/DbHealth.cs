using Microsoft.Data.Sqlite;

namespace Opticloud.Core.Data;

/// <summary>
/// Salud de la base de datos. Si está dañada: se aparta (no se borra), se crea una nueva y se rescatan
/// las tablas que todavía se puedan leer. El índice de archivos no se rescata: se reconstruye solo.
/// </summary>
public static class DbHealth
{
    private static readonly HashSet<string> Rebuildable = new(StringComparer.OrdinalIgnoreCase) { "files" };

    public static string QuickCheck(string dbPath)
    {
        try
        {
            using var c = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check(5)";
            using var r = cmd.ExecuteReader();
            var lines = new List<string>();
            while (r.Read()) lines.Add(r.GetString(0));
            return string.Join(" | ", lines);
        }
        catch (Exception ex) { return "error: " + ex.Message; }
    }

    private static string QuickCheckOpen(OpticloudDb db)
    {
        using var cmd = db.Command("PRAGMA quick_check(5)");
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read()) lines.Add(r.GetString(0));
        return string.Join(" | ", lines);
    }

    /// <summary>Devuelve null si estaba sana; si no, un resumen de lo que se hizo.</summary>
    public static string? RecoverIfCorrupt(string dbPath, Action<string>? log = null)
    {
        if (!File.Exists(dbPath)) return null;
        var check = QuickCheck(dbPath);
        if (check == "ok") return null;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var damaged = Path.Combine(Path.GetDirectoryName(dbPath)!, $"opticloud.danada-{stamp}.db");
        File.Move(dbPath, damaged);
        foreach (var ext in new[] { "-wal", "-shm" })
            if (File.Exists(dbPath + ext)) File.Move(dbPath + ext, damaged + ext);
        log?.Invoke($"Base de datos dañada ({check}). Apartada como {Path.GetFileName(damaged)}; creando una nueva.");

        var saved = new List<string>();
        var lost = new List<string>();
        using (var fresh = new OpticloudDb(dbPath))
        {
            fresh.Exec($"ATTACH DATABASE '{damaged.Replace("'", "''")}' AS d");
            var tables = new List<(string Name, string Sql)>();
            try
            {
                using var q = fresh.Command("SELECT name, sql FROM d.sqlite_master WHERE type='table' AND sql IS NOT NULL AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'files_fts%'");
                using var r = q.ExecuteReader();
                while (r.Read()) tables.Add((r.GetString(0), r.GetString(1)));
            }
            catch (Exception ex) { lost.Add("esquema: " + ex.Message); }

            foreach (var (name, sql) in tables)
            {
                if (Rebuildable.Contains(name)) continue;
                try
                {
                    using (var exists = fresh.Command("SELECT count(*) FROM main.sqlite_master WHERE type='table' AND name=$n"))
                    {
                        exists.Parameters.AddWithValue("$n", name);
                        if ((long)exists.ExecuteScalar()! == 0) fresh.Exec(sql);
                    }
                    // "WHERE 1" desactiva la optimización de transferencia de SQLite, que copiaría los índices
                    // dañados tal cual desde el archivo viejo. Así cada fila se reinserta y los índices se rehacen.
                    fresh.Exec($"INSERT OR IGNORE INTO main.\"{name}\" SELECT * FROM d.\"{name}\" WHERE 1");
                    saved.Add(name);
                }
                catch (Exception ex) { lost.Add($"{name} ({ex.Message})"); }
            }
            fresh.Exec("DETACH DATABASE d");
            var after = QuickCheckOpen(fresh);
            if (after != "ok") lost.Add("la base nueva no pasó la verificación: " + after);
        }
        var summary = $"Rescatadas: {string.Join(", ", saved)}." + (lost.Count > 0 ? $" No se pudieron leer: {string.Join("; ", lost)}." : "") + " El índice de archivos se reconstruye solo.";
        log?.Invoke(summary);
        return summary;
    }
}
