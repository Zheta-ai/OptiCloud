using Opticloud.Core.Data;
using Opticloud.Core.Util;

namespace Opticloud.Security;

public sealed record BaselineDiff(List<PersistenceItem> Added, List<(PersistenceItem Old, PersistenceItem New)> Changed, List<PersistenceItem> Removed, bool FirstRun);

public enum TrustScope { Todo, Firma, Ubicacion, Red, Recursos }

public sealed record TrustEntry(string Kind, string Value, TrustScope Scope, string Note);

/// <summary>Línea base, alertas y lista de confianza en la misma SQLite local.</summary>
public sealed class SecurityStore
{
    private readonly OpticloudDb _db;

    public SecurityStore(OpticloudDb db)
    {
        _db = db;
        _db.Exec("""
            CREATE TABLE IF NOT EXISTS sec_baseline(
                kind TEXT NOT NULL, key TEXT NOT NULL COLLATE NOCASE, value TEXT NOT NULL, target TEXT, display TEXT NOT NULL,
                first_seen INTEGER NOT NULL, PRIMARY KEY(kind, key));
            CREATE TABLE IF NOT EXISTS sec_baseline_kinds(kind TEXT PRIMARY KEY, created INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS sec_alerts(
                id INTEGER PRIMARY KEY, created INTEGER NOT NULL, level INTEGER NOT NULL, detector TEXT NOT NULL,
                title TEXT NOT NULL, body TEXT NOT NULL, dedup TEXT NOT NULL, subject TEXT, status TEXT NOT NULL DEFAULT 'nueva');
            CREATE INDEX IF NOT EXISTS ix_sec_alerts_dedup ON sec_alerts(dedup, created);
            CREATE TABLE IF NOT EXISTS sec_sigcache(
                path TEXT NOT NULL COLLATE NOCASE, size INTEGER NOT NULL, mtime INTEGER NOT NULL,
                status INTEGER NOT NULL, signer TEXT, catalog INTEGER NOT NULL, code INTEGER NOT NULL, PRIMARY KEY(path, size, mtime));
            CREATE TABLE IF NOT EXISTS sec_trust(
                kind TEXT NOT NULL, value TEXT NOT NULL COLLATE NOCASE, scope INTEGER NOT NULL, note TEXT NOT NULL, created INTEGER NOT NULL,
                PRIMARY KEY(kind, value, scope));
            """);

        // v2 (2026-11-28): cambió el formato de drivers (carpeta), puertos (sin PID) y DNS (sin %índice).
        // Se rehace la línea base de esos tipos para no generar cientos de "cambios" falsos.
        if (_db.GetMeta("baseline_ver") != "2")
        {
            _db.Exec("DELETE FROM sec_baseline WHERE kind IN ('driver','listen','netcfg','service'); DELETE FROM sec_baseline_kinds WHERE kind IN ('driver','listen','netcfg','service');");
            _db.SetMeta("baseline_ver", "2");
        }
    }

    // ---------- Línea base ----------

    /// <summary>
    /// Compara contra la línea base y la actualiza. La primera vez de cada tipo solo guarda (no alerta):
    /// lo que ya estaba al instalar se considera "conocido".
    /// </summary>
    public BaselineDiff DiffAndUpdate(string kind, IReadOnlyCollection<PersistenceItem> current)
    {
        var old = new Dictionary<string, PersistenceItem>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = _db.Command("SELECT key, value, target, display FROM sec_baseline WHERE kind=$k"))
        {
            cmd.Parameters.AddWithValue("$k", kind);
            using var r = cmd.ExecuteReader();
            while (r.Read()) old[r.GetString(0)] = new PersistenceItem(kind, r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3));
        }
        bool firstRun;
        using (var cmd = _db.Command("SELECT count(*) FROM sec_baseline_kinds WHERE kind=$k"))
        {
            cmd.Parameters.AddWithValue("$k", kind);
            firstRun = (long)cmd.ExecuteScalar()! == 0;
        }

        var added = new List<PersistenceItem>();
        var changed = new List<(PersistenceItem, PersistenceItem)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in current)
        {
            if (!seen.Add(item.Key)) continue;
            if (!old.TryGetValue(item.Key, out var prev)) added.Add(item);
            else if (!string.Equals(prev.Value, item.Value, StringComparison.OrdinalIgnoreCase)) changed.Add((prev, item));
        }
        var removed = old.Values.Where(o => !seen.Contains(o.Key)).ToList();

        using var tx = _db.Connection.BeginTransaction();
        var now = PathUtil.ToUnixMs(DateTime.UtcNow);
        foreach (var a in added.Concat(changed.Select(c => c.Item2)))
        {
            using var up = _db.Command("""
                INSERT INTO sec_baseline(kind,key,value,target,display,first_seen) VALUES($k,$key,$v,$t,$d,$n)
                ON CONFLICT(kind,key) DO UPDATE SET value=excluded.value, target=excluded.target, display=excluded.display
                """, tx);
            up.Parameters.AddWithValue("$k", kind);
            up.Parameters.AddWithValue("$key", a.Key);
            up.Parameters.AddWithValue("$v", a.Value);
            up.Parameters.AddWithValue("$t", (object?)a.TargetPath ?? DBNull.Value);
            up.Parameters.AddWithValue("$d", a.Display);
            up.Parameters.AddWithValue("$n", now);
            up.ExecuteNonQuery();
        }
        foreach (var r in removed)
        {
            using var del = _db.Command("DELETE FROM sec_baseline WHERE kind=$k AND key=$key", tx);
            del.Parameters.AddWithValue("$k", kind);
            del.Parameters.AddWithValue("$key", r.Key);
            del.ExecuteNonQuery();
        }
        if (firstRun)
        {
            using var k = _db.Command("INSERT OR IGNORE INTO sec_baseline_kinds(kind,created) VALUES($k,$n)", tx);
            k.Parameters.AddWithValue("$k", kind);
            k.Parameters.AddWithValue("$n", now);
            k.ExecuteNonQuery();
        }
        tx.Commit();
        return firstRun ? new BaselineDiff([], [], [], true) : new BaselineDiff(added, changed, removed, false);
    }

    // ---------- Alertas ----------

    /// <summary>Guarda la alerta salvo que exista la misma (dedup) en las últimas <paramref name="window"/>. Devuelve si es nueva.</summary>
    public bool SaveAlert(Alert a, TimeSpan window, bool learningMode = true)
    {
        using (var q = _db.Command("SELECT count(*) FROM sec_alerts WHERE dedup=$d AND created>=$c"))
        {
            q.Parameters.AddWithValue("$d", a.DedupKey);
            q.Parameters.AddWithValue("$c", PathUtil.ToUnixMs(a.CreatedUtc - window));
            if ((long)q.ExecuteScalar()! > 0) return false;
        }
        using var cmd = _db.Command("INSERT INTO sec_alerts(created,level,detector,title,body,dedup,subject) VALUES($c,$l,$det,$t,$b,$d,$s)");
        cmd.Parameters.AddWithValue("$c", PathUtil.ToUnixMs(a.CreatedUtc));
        cmd.Parameters.AddWithValue("$l", (int)a.Level);
        cmd.Parameters.AddWithValue("$det", a.DetectorId);
        cmd.Parameters.AddWithValue("$t", a.Title);
        cmd.Parameters.AddWithValue("$b", a.Render(learningMode));
        cmd.Parameters.AddWithValue("$d", a.DedupKey);
        cmd.Parameters.AddWithValue("$s", (object?)a.SubjectPath ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return true;
    }

    public sealed record StoredAlert(long Id, DateTime CreatedUtc, AlertLevel Level, string Detector, string Title, string Body, string Dedup, string? Subject, string Status);

    /// <summary>Alertas guardadas. Estados: "nueva", "revisada", "ignorada" (Es mío).</summary>
    public List<StoredAlert> ListAlerts(int limit = 300, bool includeHandled = true)
    {
        using var cmd = _db.Command($"SELECT id,created,level,detector,title,body,dedup,subject,status FROM sec_alerts {(includeHandled ? "" : "WHERE status='nueva'")} ORDER BY id DESC LIMIT $l");
        cmd.Parameters.AddWithValue("$l", limit);
        var list = new List<StoredAlert>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new StoredAlert(r.GetInt64(0), PathUtil.FromUnixMs(r.GetInt64(1)), (AlertLevel)r.GetInt32(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8)));
        return list;
    }

    public void SetAlertStatus(long id, string status)
    {
        using var cmd = _db.Command("UPDATE sec_alerts SET status=$s WHERE id=$id");
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>"Es mío, ignorar siempre": esa alerta concreta no vuelve a salir.</summary>
    public void DismissForever(StoredAlert a)
    {
        AddTrust(new TrustEntry("dedup", a.Dedup, TrustScope.Todo, $"Es mío: {a.Title}"));
        using var cmd = _db.Command("UPDATE sec_alerts SET status='ignorada' WHERE dedup=$d");
        cmd.Parameters.AddWithValue("$d", a.Dedup);
        cmd.ExecuteNonQuery();
    }

    public void RemoveTrust(TrustEntry e)
    {
        using var cmd = _db.Command("DELETE FROM sec_trust WHERE kind=$k AND value=$v AND scope=$s");
        cmd.Parameters.AddWithValue("$k", e.Kind);
        cmd.Parameters.AddWithValue("$v", e.Value);
        cmd.Parameters.AddWithValue("$s", (int)e.Scope);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Alertas abiertas (sin revisar) por nivel, para el color de la bandeja y la pestaña Inicio.</summary>
    public (int Urgente, int Revisar) OpenCounts()
    {
        using var cmd = _db.Command("SELECT COALESCE(SUM(level=2),0), COALESCE(SUM(level=1),0) FROM sec_alerts WHERE status='nueva'");
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1));
    }

    public long AlertCount(AlertLevel? level = null)
    {
        using var cmd = _db.Command(level == null ? "SELECT count(*) FROM sec_alerts" : "SELECT count(*) FROM sec_alerts WHERE level=$l");
        if (level != null) cmd.Parameters.AddWithValue("$l", (int)level);
        return (long)cmd.ExecuteScalar()!;
    }

    // ---------- Caché de firmas (ruta + tamaño + fecha: si el archivo cambia, se vuelve a verificar) ----------

    public Opticloud.Security.Native.SignatureInfo VerifyCached(string path)
    {
        long size, mtime;
        try { var fi = new FileInfo(path); if (!fi.Exists) return Native.Authenticode.Verify(path); size = fi.Length; mtime = fi.LastWriteTimeUtc.Ticks; }
        catch { return Native.Authenticode.Verify(path); }
        using (var q = _db.Command("SELECT status, signer, catalog, code FROM sec_sigcache WHERE path=$p AND size=$s AND mtime=$m"))
        {
            q.Parameters.AddWithValue("$p", path);
            q.Parameters.AddWithValue("$s", size);
            q.Parameters.AddWithValue("$m", mtime);
            using var r = q.ExecuteReader();
            if (r.Read())
                return new Native.SignatureInfo((Native.SignatureStatus)r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt32(2) == 1, (uint)r.GetInt64(3));
        }
        var sig = Native.Authenticode.Verify(path);
        if (sig.Status is Native.SignatureStatus.NotAccessible or Native.SignatureStatus.Error) return sig; // no se cachea lo que falló
        using var ins = _db.Command("INSERT OR REPLACE INTO sec_sigcache(path,size,mtime,status,signer,catalog,code) VALUES($p,$s,$m,$st,$sg,$c,$code)");
        ins.Parameters.AddWithValue("$p", path);
        ins.Parameters.AddWithValue("$s", size);
        ins.Parameters.AddWithValue("$m", mtime);
        ins.Parameters.AddWithValue("$st", (int)sig.Status);
        ins.Parameters.AddWithValue("$sg", (object?)sig.Signer ?? DBNull.Value);
        ins.Parameters.AddWithValue("$c", sig.ByCatalog ? 1 : 0);
        ins.Parameters.AddWithValue("$code", (long)sig.Code);
        ins.ExecuteNonQuery();
        return sig;
    }

    // ---------- Lista de confianza ----------

    public void AddTrust(TrustEntry e)
    {
        using var cmd = _db.Command("INSERT OR REPLACE INTO sec_trust(kind,value,scope,note,created) VALUES($k,$v,$s,$n,$c)");
        cmd.Parameters.AddWithValue("$k", e.Kind);
        cmd.Parameters.AddWithValue("$v", e.Value);
        cmd.Parameters.AddWithValue("$s", (int)e.Scope);
        cmd.Parameters.AddWithValue("$n", e.Note);
        cmd.Parameters.AddWithValue("$c", PathUtil.ToUnixMs(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    public List<TrustEntry> LoadTrust()
    {
        var list = new List<TrustEntry>();
        using var cmd = _db.Command("SELECT kind,value,scope,note FROM sec_trust");
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new TrustEntry(r.GetString(0), r.GetString(1), (TrustScope)r.GetInt32(2), r.GetString(3)));
        return list;
    }
}
