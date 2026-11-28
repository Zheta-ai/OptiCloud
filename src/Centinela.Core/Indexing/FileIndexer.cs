using System.Diagnostics;
using System.IO.Enumeration;
using Centinela.Core.Data;
using Centinela.Core.Util;
using Microsoft.Data.Sqlite;

namespace Centinela.Core.Indexing;

public sealed record IndexStats(string Root, int Entries, int Removed, long ElapsedMs);

public sealed record FileEntry(string Path, string Name, string Ext, bool IsDir, long Size, long MtimeMs, long AtimeMs, int Attrs);

/// <summary>
/// Índice de metadatos (nunca lee contenido). Escaneo completo de una raíz y
/// actualizaciones puntuales para el vigilante.
/// </summary>
public sealed class FileIndexer
{
    private readonly CentinelaDb _db;
    private readonly HashSet<string> _excludedNames;

    public FileIndexer(CentinelaDb db, IEnumerable<string> excludedNames)
    {
        _db = db;
        _excludedNames = new HashSet<string>(excludedNames, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsExcludedPath(string path)
    {
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            if (_excludedNames.Contains(part)) return true;
        return false;
    }

    /// <summary>Errores del último recorrido (permisos, carpetas dañadas). Se reportan, no se ocultan.</summary>
    public List<FsError> LastErrors { get; } = [];

    /// <summary>Enumera metadatos de una raíz sin seguir junctions/enlaces (evita bucles y escapes).</summary>
    public IEnumerable<FileEntry> Enumerate(string root)
    {
        foreach (var it in SafeEnumerator.Enumerate(root, LastErrors, skipName: _excludedNames.Contains))
            yield return new FileEntry(it.Path, it.Name, it.IsDir ? "" : System.IO.Path.GetExtension(it.Name).ToLowerInvariant(),
                it.IsDir, it.Size, PathUtil.ToUnixMs(it.MtimeUtc), PathUtil.ToUnixMs(it.AtimeUtc), (int)it.Attrs);
    }

    /// <summary>Escaneo completo de una raíz: inserta/actualiza y elimina lo que ya no existe.</summary>
    public IndexStats FullScan(string root, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        root = PathUtil.Normalize(root);
        if (!Directory.Exists(root)) return new IndexStats(root, 0, RemoveSubtree(root, includeSelf: false), sw.ElapsedMilliseconds);

        var gen = DateTime.UtcNow.Ticks;
        int count = 0;
        LastErrors.Clear();
        var tx = _db.Connection.BeginTransaction();
        var cmd = UpsertCommand(tx);
        try
        {
            foreach (var entry in Enumerate(root))
            {
                ct.ThrowIfCancellationRequested();
                Bind(cmd, entry, root, gen);
                cmd.ExecuteNonQuery();
                if (++count % 2000 == 0)
                {
                    tx.Commit(); tx.Dispose(); cmd.Dispose();
                    tx = _db.Connection.BeginTransaction();
                    cmd = UpsertCommand(tx);
                }
            }
            tx.Commit();
        }
        finally { cmd.Dispose(); tx.Dispose(); }

        // Lo que estaba bajo una carpeta que hoy no se pudo leer NO se da por borrado.
        foreach (var err in LastErrors)
        {
            var prefix = err.Directory.EndsWith('\\') ? err.Directory : err.Directory + "\\";
            using var keep = _db.Command("UPDATE files SET scan_gen=$g WHERE path>=$a AND path<$b");
            keep.Parameters.AddWithValue("$g", gen);
            keep.Parameters.AddWithValue("$a", prefix);
            keep.Parameters.AddWithValue("$b", prefix + '￿');
            keep.ExecuteNonQuery();
        }

        using var del = _db.Command("DELETE FROM files WHERE root=$r AND scan_gen<$g");
        del.Parameters.AddWithValue("$r", root);
        del.Parameters.AddWithValue("$g", gen);
        var removed = del.ExecuteNonQuery();
        return new IndexStats(root, count, removed, sw.ElapsedMilliseconds);
    }

    /// <summary>Actualiza una ruta concreta (usado por el vigilante). Si es carpeta nueva, indexa su contenido.</summary>
    public void Refresh(string path, string root)
    {
        path = PathUtil.Normalize(path);
        if (IsExcludedPath(path.Substring(Math.Min(path.Length, root.Length)))) return;
        var gen = DateTime.UtcNow.Ticks;
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists) { RemoveSubtree(path, includeSelf: true); return; }

        using var tx = _db.Connection.BeginTransaction();
        using var cmd = UpsertCommand(tx);
        Bind(cmd, ToEntry(info), root, gen);
        cmd.ExecuteNonQuery();
        if (info is DirectoryInfo && (info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var e in Enumerate(path))
            {
                Bind(cmd, e, root, gen);
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    public int RemoveSubtree(string path, bool includeSelf)
    {
        path = PathUtil.Normalize(path);
        var prefix = path.EndsWith('\\') ? path : path + "\\";
        // Rango [prefix, prefix + U+FFFF): todo lo que empieza por "ruta\".
        using var cmd = _db.Command(includeSelf
            ? "DELETE FROM files WHERE path=$p OR (path>=$a AND path<$b)"
            : "DELETE FROM files WHERE path>=$a AND path<$b");
        cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$a", prefix);
        cmd.Parameters.AddWithValue("$b", prefix + '￿');
        return cmd.ExecuteNonQuery();
    }

    public long Count()
    {
        using var cmd = _db.Command("SELECT count(*) FROM files");
        return (long)cmd.ExecuteScalar()!;
    }

    private static FileEntry ToEntry(FileSystemInfo i) => new(
        PathUtil.Normalize(i.FullName), i.Name, i is FileInfo ? i.Extension.ToLowerInvariant() : "",
        i is DirectoryInfo, i is FileInfo f ? f.Length : 0,
        PathUtil.ToUnixMs(i.LastWriteTimeUtc), PathUtil.ToUnixMs(i.LastAccessTimeUtc), (int)i.Attributes);

    private SqliteCommand UpsertCommand(SqliteTransaction tx)
    {
        var cmd = _db.Command("""
            INSERT INTO files(path,name,ext,is_dir,size,mtime,atime,attrs,root,scan_gen)
            VALUES($path,$name,$ext,$dir,$size,$mtime,$atime,$attrs,$root,$gen)
            ON CONFLICT(path) DO UPDATE SET
                ext=excluded.ext, is_dir=excluded.is_dir, size=excluded.size, mtime=excluded.mtime,
                atime=excluded.atime, attrs=excluded.attrs, root=excluded.root, scan_gen=excluded.scan_gen
            """, tx);
        foreach (var p in new[] { "$path", "$name", "$ext", "$dir", "$size", "$mtime", "$atime", "$attrs", "$root", "$gen" })
            cmd.Parameters.Add(new SqliteParameter(p, null));
        cmd.Prepare();
        return cmd;
    }

    private static void Bind(SqliteCommand cmd, FileEntry e, string root, long gen)
    {
        var p = cmd.Parameters;
        p["$path"].Value = e.Path;
        p["$name"].Value = e.Name;
        p["$ext"].Value = e.Ext;
        p["$dir"].Value = e.IsDir ? 1 : 0;
        p["$size"].Value = e.Size;
        p["$mtime"].Value = e.MtimeMs;
        p["$atime"].Value = e.AtimeMs;
        p["$attrs"].Value = e.Attrs;
        p["$root"].Value = root;
        p["$gen"].Value = gen;
    }
}
