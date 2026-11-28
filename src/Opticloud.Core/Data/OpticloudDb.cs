using Microsoft.Data.Sqlite;

namespace Opticloud.Core.Data;

/// <summary>Base de datos SQLite local (modo WAL). Una conexión por instancia; no es thread-safe.</summary>
public sealed class OpticloudDb : IDisposable
{
    public const int SchemaVersion = 1;
    public SqliteConnection Connection { get; }
    public bool FtsRemovesDiacritics { get; private set; }

    public OpticloudDb(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        Connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString());
        Connection.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-2000;");
        Migrate();
    }

    public void Exec(string sql)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public SqliteCommand Command(string sql, SqliteTransaction? tx = null)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }

    public string? GetMeta(string key)
    {
        using var cmd = Command("SELECT value FROM meta WHERE key=$k");
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string value)
    {
        using var cmd = Command("INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value");
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private void Migrate()
    {
        Exec("CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);");
        var v = GetMeta("schema_version");
        if (v == null)
        {
            Exec("""
                CREATE TABLE files(
                    id       INTEGER PRIMARY KEY,
                    path     TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    name     TEXT NOT NULL,
                    ext      TEXT NOT NULL,
                    is_dir   INTEGER NOT NULL,
                    size     INTEGER NOT NULL,
                    mtime    INTEGER NOT NULL,
                    atime    INTEGER NOT NULL,
                    attrs    INTEGER NOT NULL,
                    root     TEXT NOT NULL COLLATE NOCASE,
                    scan_gen INTEGER NOT NULL DEFAULT 0);
                CREATE INDEX ix_files_ext ON files(ext);
                CREATE INDEX ix_files_root ON files(root);
                CREATE INDEX ix_files_size ON files(size);

                CREATE TABLE tags(
                    path TEXT NOT NULL COLLATE NOCASE,
                    tag  TEXT NOT NULL COLLATE NOCASE,
                    PRIMARY KEY(path, tag));

                CREATE TABLE move_history(
                    id        INTEGER PRIMARY KEY,
                    old_path  TEXT NOT NULL COLLATE NOCASE,
                    new_path  TEXT NOT NULL COLLATE NOCASE,
                    moved_at  INTEGER NOT NULL,
                    action_id INTEGER);
                CREATE INDEX ix_move_new ON move_history(new_path);
                """);

            // FTS5 con trigramas: permite buscar cualquier subcadena de >= 3 caracteres.
            try
            {
                Exec("CREATE VIRTUAL TABLE files_fts USING fts5(name, path, content='files', content_rowid='id', tokenize='trigram remove_diacritics 1');");
                FtsRemovesDiacritics = true;
            }
            catch (SqliteException)
            {
                Exec("CREATE VIRTUAL TABLE files_fts USING fts5(name, path, content='files', content_rowid='id', tokenize='trigram');");
            }
            Exec("""
                CREATE TRIGGER files_ai AFTER INSERT ON files BEGIN
                    INSERT INTO files_fts(rowid, name, path) VALUES (new.id, new.name, new.path);
                END;
                CREATE TRIGGER files_ad AFTER DELETE ON files BEGIN
                    INSERT INTO files_fts(files_fts, rowid, name, path) VALUES ('delete', old.id, old.name, old.path);
                END;
                CREATE TRIGGER files_au AFTER UPDATE OF name, path ON files BEGIN
                    INSERT INTO files_fts(files_fts, rowid, name, path) VALUES ('delete', old.id, old.name, old.path);
                    INSERT INTO files_fts(rowid, name, path) VALUES (new.id, new.name, new.path);
                END;
                """);
            SetMeta("fts_diacritics", FtsRemovesDiacritics ? "1" : "0");
            SetMeta("schema_version", SchemaVersion.ToString());
        }
        else
        {
            FtsRemovesDiacritics = GetMeta("fts_diacritics") == "1";
        }
    }

    public string SqliteVersion()
    {
        using var cmd = Command("SELECT sqlite_version()");
        return (string)cmd.ExecuteScalar()!;
    }

    public void Dispose() => Connection.Dispose();
}
