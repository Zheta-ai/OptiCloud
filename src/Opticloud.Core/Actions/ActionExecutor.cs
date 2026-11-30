using System.Runtime.InteropServices;
using Opticloud.Core.Data;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Util;
using Opticloud.Core.Zones;

namespace Opticloud.Core.Actions;

public enum EntryStatus { Pendiente, Hecho, Fallido, Omitido, Deshecho, DeshacerFallido, Vaciado }

public sealed record JournalEntry(
    long Id, long BatchId, ActionKind Kind, string RuleId, string Reason, string Source, string? Dest, long Size,
    EntryStatus Status, string? Error, DateTime CreatedUtc, DateTime? DoneUtc, DateTime? QuarantineUntilUtc, bool Undoable);

public sealed record BatchResult(long BatchId, int Done, int Skipped, int Failed, long BytesFreed, long BytesToQuarantine, List<string> Messages);

public sealed record UndoResult(bool Ok, string Message);

public sealed record QuarantineSummary(int Items, long Bytes, IReadOnlyList<JournalEntry> Expired);

/// <summary>Lo que el ejecutor necesita saber del mundo. En tests se rellena con rutas del sandbox.</summary>
public sealed class ExecutorContext
{
    public required ZoneGuard Zones { get; init; }
    /// <summary>Unidades REAPER actuales (se recalculan justo antes de ejecutar).</summary>
    public required Func<IReadOnlyCollection<ReaperUnit>> ReaperUnits { get; init; }
    public required Func<bool> IsReaperRunning { get; init; }
    public IReadOnlyList<string> MusicRoots { get; init; } = [];
    /// <summary>Únicas raíces donde se permite el borrado directo (temporales, cachés, volcados).</summary>
    public IReadOnlyList<string> RegenerableRoots { get; init; } = [];
    public int QuarantineDays { get; init; } = 30;
    public bool UseRecycleBin { get; init; }
    /// <summary>Carpeta de cuarentena para una ruta (por defecto &lt;unidad&gt;:\.opticloud-cuarentena). Debe estar en la MISMA unidad.</summary>
    public Func<string, string> QuarantineRootFor { get; init; } = p => Path.Combine(Path.GetPathRoot(Path.GetFullPath(p))!, ".opticloud-cuarentena");
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;
    /// <summary>Verificación de restos de Riot al ejecutar (por defecto: registro real; en tests se inyecta).</summary>
    public Func<string, bool> RiotLeftoverCheck { get; init; } = p => Sys.RiotLeftovers.IsVerifiedLeftover(p, new Sys.RegistryInstalledPrograms());
}

/// <summary>
/// Aplica SOLO las acciones aprobadas, con diario de escritura anticipada: primero anota la intención,
/// después actúa y al final marca el resultado. Todo movimiento se puede deshacer; lo "borrado" va a cuarentena.
/// Vuelve a validar cada acción justo antes de ejecutarla (el plan pudo quedar viejo).
/// </summary>
public sealed class ActionExecutor
{
    private readonly OpticloudDb _db;
    private readonly ExecutorContext _ctx;

    public ActionExecutor(OpticloudDb db, ExecutorContext ctx)
    {
        _db = db;
        _ctx = ctx;
        _db.Exec("""
            CREATE TABLE IF NOT EXISTS act_batches(id INTEGER PRIMARY KEY, created INTEGER NOT NULL, title TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS act_journal(
                id INTEGER PRIMARY KEY, batch_id INTEGER NOT NULL, kind INTEGER NOT NULL, rule TEXT NOT NULL, reason TEXT NOT NULL,
                source TEXT NOT NULL, dest TEXT, size INTEGER NOT NULL, fingerprint TEXT, created_dirs TEXT,
                status INTEGER NOT NULL, error TEXT, created INTEGER NOT NULL, done_at INTEGER, undone_at INTEGER, quarantine_until INTEGER);
            CREATE INDEX IF NOT EXISTS ix_act_status ON act_journal(status);
            """);
    }

    // =====================================================================================
    // Ejecutar
    // =====================================================================================

    public BatchResult Execute(string title, IEnumerable<ProposedAction> approved)
    {
        var now = _ctx.Clock();
        long batchId;
        using (var b = _db.Command("INSERT INTO act_batches(created,title) VALUES($c,$t); SELECT last_insert_rowid();"))
        {
            b.Parameters.AddWithValue("$c", PathUtil.ToUnixMs(now));
            b.Parameters.AddWithValue("$t", title);
            batchId = (long)b.ExecuteScalar()!;
        }

        int done = 0, skipped = 0, failed = 0;
        long freed = 0, toQuarantine = 0;
        var messages = new List<string>();
        var units = _ctx.ReaperUnits();
        var pinned = ReaperAnalyzer.PinnedFiles(units);
        var reaperOpen = _ctx.IsReaperRunning();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var a in approved)
        {
            if (a.Kind is ActionKind.Flag or ActionKind.OfficialTool or ActionKind.Uninstall)
            {
                skipped++; messages.Add($"{Name(a)}: no es una acción de archivos (se gestiona aparte)."); continue;
            }
            var problem = Validate(a, units, pinned, reaperOpen);
            if (problem != null)
            {
                Journal(batchId, a, null, null, null, EntryStatus.Omitido, problem, now);
                skipped++; messages.Add($"{Name(a)}: omitido — {problem}"); continue;
            }

            string? dest = a.Kind switch
            {
                ActionKind.Move or ActionKind.Rename => PathUtil.FindFreeName(PathUtil.Normalize(a.Destination!), reserved),
                _ => null,
            };
            if (dest != null) reserved.Add(dest);
            var fp = SafeTry(() => SafeFs.Fingerprint(a.Source));
            var size = a.Kind == ActionKind.DeleteRegenerable && a.RuleId == "space.recyclebin" ? a.SizeBytes : SafeFs.SizeOf(a.Source);

            // 1) Intención en el diario ANTES de tocar nada.
            var id = Journal(batchId, a, dest, fp, size, EntryStatus.Pendiente, null, now);
            try
            {
                switch (a.Kind)
                {
                    case ActionKind.Move:
                    case ActionKind.Rename:
                    {
                        var created = SafeFs.Move(a.Source, dest!);
                        SetCreatedDirs(id, created);
                        RecordMove(a.Source, dest!, id, now);
                        messages.Add($"{Name(a)} → {dest}");
                        break;
                    }
                    case ActionKind.Quarantine:
                    {
                        if (_ctx.UseRecycleBin)
                        {
                            RecycleBin.Send(a.Source);
                            UpdateDest(id, "papelera:", null);
                            messages.Add($"{Name(a)} → Papelera de Windows");
                        }
                        else
                        {
                            var qdest = QuarantinePath(a.Source, batchId, id);
                            var created = SafeFs.Move(a.Source, qdest);
                            File.WriteAllText(Path.Combine(Path.GetDirectoryName(qdest)!, "origen.txt"), a.Source + Environment.NewLine);
                            SetCreatedDirs(id, created);
                            UpdateDest(id, qdest, now.AddDays(_ctx.QuarantineDays));
                            messages.Add($"{Name(a)} → cuarentena ({_ctx.QuarantineDays} días)");
                        }
                        toQuarantine += size;
                        break;
                    }
                    case ActionKind.DeleteRegenerable:
                    {
                        long f;
                        List<string> locked;
                        if (a.RuleId == "space.recyclebin") { RecycleBin.Empty(); f = size; locked = []; }
                        else if (_ctx.RegenerableRoots.Any(r => PathUtil.Normalize(r).Equals(PathUtil.Normalize(a.Source), StringComparison.OrdinalIgnoreCase)))
                        {
                            // Es la raíz misma (p. ej. una caché de shaders): se vacía su contenido y la carpeta se queda.
                            f = 0; locked = [];
                            foreach (var child in Directory.EnumerateFileSystemEntries(a.Source))
                            {
                                f += SafeFs.DeleteTree(child, out var l);
                                locked.AddRange(l);
                            }
                        }
                        else f = SafeFs.DeleteTree(a.Source, out locked);
                        freed += f;
                        messages.Add($"{Name(a)}: borrado ({Plan.FormatBytes(f)}){(locked.Count > 0 ? $", {locked.Count} en uso se saltaron" : "")}");
                        break;
                    }
                }
                SetStatus(id, EntryStatus.Hecho, null, now);
                done++;
            }
            catch (Exception ex)
            {
                SetStatus(id, EntryStatus.Fallido, ex.Message, now);
                failed++;
                messages.Add($"{Name(a)}: FALLÓ — {ex.Message}");
            }
        }
        return new BatchResult(batchId, done, skipped, failed, freed, toQuarantine, messages);
    }

    /// <summary>Validación al momento de ejecutar. Devuelve el motivo para NO hacerlo, o null si se puede.</summary>
    private string? Validate(ProposedAction a, IReadOnlyCollection<ReaperUnit> units, HashSet<string> pinned, bool reaperOpen)
    {
        if (a.RuleId == "space.recyclebin") return null; // vaciar la Papelera no tiene ruta de origen
        string src;
        try { src = PathUtil.Normalize(a.Source); } catch { return "ruta inválida"; }
        var isDir = Directory.Exists(src);
        if (!isDir && !File.Exists(src)) return "ya no existe";
        if (!isDir && a.SizeBytes > 0 && a.Kind != ActionKind.DeleteRegenerable && new FileInfo(src).Length != a.SizeBytes)
            return "cambió desde que se analizó (otro tamaño); vuelve a analizar";
        if (PathUtil.IsCloudOnly(File.GetAttributes(src))) return "solo está en la nube; moverlo forzaría la descarga";

        var unit = units.FirstOrDefault(u => !u.IsLoose && PathUtil.IsUnder(src, u.Folder));
        var touchesMusic = unit != null || pinned.Contains(src) || _ctx.MusicRoots.Any(m => PathUtil.IsUnder(src, m))
                           || units.Any(u => !u.IsLoose && isDir && PathUtil.IsUnder(u.Folder, src));
        if (reaperOpen && touchesMusic) return "REAPER está abierto: no se toca nada de música";

        if (a.Kind == ActionKind.DeleteRegenerable)
        {
            var isPeaks = !isDir && src.EndsWith(".reapeaks", StringComparison.OrdinalIgnoreCase);
            if (!isPeaks && !_ctx.RegenerableRoots.Any(r => PathUtil.IsUnder(src, r)))
                return "el borrado directo solo se permite en temporales y cachés conocidos";
            if (_ctx.Zones.IsReadOnly(src, out var why0)) return $"zona protegida ({why0})";
            return null;
        }

        // Única excepción a las zonas de juegos: restos verificados de Riot, siempre a cuarentena.
        if (a.RuleId == "riot.restos")
            return a.Kind == ActionKind.Quarantine && _ctx.RiotLeftoverCheck(src) ? null : "ya no es un resto verificado de un juego de Riot desinstalado";

        if (_ctx.Zones.IsProtected(src, out var why)) return $"zona protegida ({why})";

        // REAPER: un archivo usado por un .rpp nunca se mueve suelto; dentro de un proyecto, solo limpiezas propuestas por el análisis REAPER.
        if (!isDir && pinned.Contains(src)) return "lo usa un proyecto REAPER; no se mueve suelto";
        if (unit != null && !PathUtil.Normalize(unit.Folder).Equals(src, StringComparison.OrdinalIgnoreCase))
        {
            if (!(a.Kind == ActionKind.Quarantine && a.RuleId.StartsWith("reaper.", StringComparison.Ordinal)))
                return $"está dentro del proyecto REAPER {unit.Folder}; la carpeta se mueve completa o no se toca";
        }
        if (isDir)
        {
            foreach (var u in units.Where(u => !u.IsLoose && PathUtil.IsUnder(u.Folder, src)))
                if (!u.IsMovable) return $"contiene el proyecto REAPER {u.Folder}, que no se puede mover: {u.NotMovableReason}";
            // Moverla dejaría colgados archivos que otros proyectos referencian por ruta.
            var outsideUsers = units.Where(u => !PathUtil.IsUnder(u.Folder, src)).SelectMany(u => u.ReferencedFiles).Where(f => PathUtil.IsUnder(f, src)).ToList();
            if (outsideUsers.Count > 0) return $"contiene {outsideUsers.Count} archivo(s) que usan otros proyectos REAPER";
        }

        if (a.Kind is ActionKind.Move or ActionKind.Rename)
        {
            if (string.IsNullOrWhiteSpace(a.Destination)) return "falta el destino";
            var dst = PathUtil.Normalize(a.Destination);
            if (_ctx.Zones.IsReadOnly(dst, out var why2)) return $"el destino está en zona protegida ({why2})";
            if (isDir && PathUtil.IsUnder(dst, src)) return "no se puede mover una carpeta dentro de sí misma";
        }
        return null;
    }

    private string QuarantinePath(string source, long batchId, long id)
    {
        var root = _ctx.QuarantineRootFor(source);
        if (!SafeFs.SameVolume(root, source)) throw new IOException("La cuarentena debe estar en la misma unidad que el archivo.");
        if (!Directory.Exists(root))
        {
            var di = Directory.CreateDirectory(root);
            di.Attributes |= FileAttributes.Hidden;
        }
        return Path.Combine(root, batchId.ToString(), id.ToString(), Path.GetFileName(source.TrimEnd('\\')));
    }

    // =====================================================================================
    // Deshacer
    // =====================================================================================

    public UndoResult Undo(long journalId)
    {
        var e = Get(journalId);
        if (e == null) return new(false, "No existe esa acción en el historial.");
        if (e.Status != EntryStatus.Hecho) return new(false, $"Estado {e.Status}: no hay nada que deshacer.");
        if (!e.Undoable) return new(false, "Era un borrado de algo regenerable: no se puede deshacer (por eso solo se permite en temporales y cachés).");
        if (e.Dest == "papelera:") return new(false, "Está en la Papelera de Windows: restáuralo desde ahí (clic derecho > Restaurar).");
        if (e.Dest == null || !(File.Exists(e.Dest) || Directory.Exists(e.Dest)))
            return Fail(e, "El archivo ya no está donde lo dejé (¿lo moviste o borraste después?). No toco nada.");

        var fp = GetFingerprint(e.Id);
        var nowFp = SafeTry(() => SafeFs.Fingerprint(e.Dest));
        if (fp != null && nowFp != null && fp != nowFp)
            return Fail(e, "El archivo cambió desde que lo moví. Para no perder tus cambios, no lo devuelvo automáticamente.");

        var back = PathUtil.FindFreeName(e.Source);
        var renamed = !back.Equals(e.Source, StringComparison.OrdinalIgnoreCase);
        try
        {
            SafeFs.Move(e.Dest, back);
            SafeFs.RemoveEmptyDirs(GetCreatedDirs(e.Id));
            if (e.Kind == ActionKind.Quarantine)
            {
                var qdir = Path.GetDirectoryName(e.Dest)!;
                try { File.Delete(Path.Combine(qdir, "origen.txt")); } catch { }
                SafeFs.RemoveEmptyDirs([qdir, Path.GetDirectoryName(qdir)!]);
            }
            else RecordMove(e.Dest, back, e.Id, _ctx.Clock());
            using var cmd = _db.Command("UPDATE act_journal SET status=$s, undone_at=$t WHERE id=$id");
            cmd.Parameters.AddWithValue("$s", (int)EntryStatus.Deshecho);
            cmd.Parameters.AddWithValue("$t", PathUtil.ToUnixMs(_ctx.Clock()));
            cmd.Parameters.AddWithValue("$id", e.Id);
            cmd.ExecuteNonQuery();
            return new(true, renamed ? $"Restaurado como {back} (el nombre original ya estaba ocupado)." : $"Restaurado en {back}.");
        }
        catch (Exception ex) { return Fail(e, ex.Message); }
    }

    /// <summary>Deshace un lote completo, en orden inverso.</summary>
    public List<UndoResult> UndoBatch(long batchId)
    {
        var ids = new List<long>();
        using (var q = _db.Command("SELECT id FROM act_journal WHERE batch_id=$b AND status=$s ORDER BY id DESC"))
        {
            q.Parameters.AddWithValue("$b", batchId);
            q.Parameters.AddWithValue("$s", (int)EntryStatus.Hecho);
            using var r = q.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt64(0));
        }
        return ids.Select(Undo).ToList();
    }

    private UndoResult Fail(JournalEntry e, string msg)
    {
        using var cmd = _db.Command("UPDATE act_journal SET error=$e WHERE id=$id");
        cmd.Parameters.AddWithValue("$e", "Deshacer: " + msg);
        cmd.Parameters.AddWithValue("$id", e.Id);
        cmd.ExecuteNonQuery();
        return new(false, msg);
    }

    // =====================================================================================
    // Recuperación tras un corte, cuarentena e historial
    // =====================================================================================

    /// <summary>Al arrancar: decide qué pasó con las acciones que quedaron "pendientes" (corte de luz, cierre forzado).</summary>
    public List<string> Recover()
    {
        var notes = new List<string>();
        foreach (var e in Query("status=$s", ("$s", (int)EntryStatus.Pendiente)))
        {
            var srcExists = File.Exists(e.Source) || Directory.Exists(e.Source);
            var dstExists = e.Dest != null && e.Dest != "papelera:" && (File.Exists(e.Dest) || Directory.Exists(e.Dest));
            if (e.Dest != null && File.Exists(e.Dest + ".opticloud-tmp")) { try { File.Delete(e.Dest + ".opticloud-tmp"); } catch { } }
            EntryStatus st;
            string note;
            if (e.Kind == ActionKind.DeleteRegenerable) { st = EntryStatus.Fallido; note = "borrado interrumpido (pudo quedar a medias; era regenerable)"; }
            else if (!srcExists && dstExists) { st = EntryStatus.Hecho; note = "se completó antes del corte"; }
            else if (srcExists && !dstExists) { st = EntryStatus.Fallido; note = "no llegó a hacerse; el archivo sigue en su sitio"; }
            else if (srcExists && dstExists) { st = EntryStatus.Fallido; note = "quedó en ambos lados (copia entre unidades interrumpida); revisa el destino"; }
            else { st = EntryStatus.Fallido; note = "no encuentro el archivo ni en el origen ni en el destino"; }
            SetStatus(e.Id, st, st == EntryStatus.Hecho ? null : "Recuperación: " + note, _ctx.Clock());
            notes.Add($"{Path.GetFileName(e.Source)}: {note}");
        }
        return notes;
    }

    public QuarantineSummary Quarantine()
    {
        var items = Query("kind=$k AND status=$s AND dest<>'papelera:'", ("$k", (int)ActionKind.Quarantine), ("$s", (int)EntryStatus.Hecho));
        var now = _ctx.Clock();
        return new(items.Count, items.Sum(i => i.Size), items.Where(i => i.QuarantineUntilUtc <= now).ToList());
    }

    /// <summary>Vacía definitivamente elementos de la cuarentena. Solo se llama después de que Seba lo confirme.</summary>
    public long Purge(IEnumerable<long> journalIds)
    {
        long freed = 0;
        foreach (var id in journalIds)
        {
            var e = Get(id);
            if (e is not { Kind: ActionKind.Quarantine, Status: EntryStatus.Hecho } || e.Dest == null || e.Dest == "papelera:") continue;
            var qdir = Path.GetDirectoryName(e.Dest)!;
            freed += SafeFs.DeleteTree(qdir, out _);
            SafeFs.RemoveEmptyDirs([Path.GetDirectoryName(qdir)!]);
            SetStatus(id, EntryStatus.Vaciado, null, _ctx.Clock());
        }
        return freed;
    }

    /// <summary>Espacio ya liberado (borrados + cuarentena vaciada) y espacio que se liberará al vaciar la cuarentena.</summary>
    public (long Freed, long PendingInQuarantine) SpaceAccounting()
    {
        using var cmd = _db.Command("""
            SELECT
              COALESCE(SUM(CASE WHEN (kind=$del AND status=$done) OR status=$purged THEN size END),0),
              COALESCE(SUM(CASE WHEN kind=$q AND status=$done THEN size END),0)
            FROM act_journal
            """);
        cmd.Parameters.AddWithValue("$del", (int)ActionKind.DeleteRegenerable);
        cmd.Parameters.AddWithValue("$done", (int)EntryStatus.Hecho);
        cmd.Parameters.AddWithValue("$purged", (int)EntryStatus.Vaciado);
        cmd.Parameters.AddWithValue("$q", (int)ActionKind.Quarantine);
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt64(0), r.GetInt64(1));
    }

    public List<JournalEntry> History(int limit = 200) => Query("1=1 ORDER BY id DESC LIMIT " + limit);

    public JournalEntry? Get(long id) => Query("id=$id", ("$id", id)).FirstOrDefault();

    // =====================================================================================
    // Diario (SQLite)
    // =====================================================================================

    private long Journal(long batchId, ProposedAction a, string? dest, string? fp, long? size, EntryStatus st, string? error, DateTime now)
    {
        using var cmd = _db.Command("""
            INSERT INTO act_journal(batch_id,kind,rule,reason,source,dest,size,fingerprint,status,error,created)
            VALUES($b,$k,$r,$re,$s,$d,$sz,$fp,$st,$e,$c); SELECT last_insert_rowid();
            """);
        cmd.Parameters.AddWithValue("$b", batchId);
        cmd.Parameters.AddWithValue("$k", (int)a.Kind);
        cmd.Parameters.AddWithValue("$r", a.RuleId);
        cmd.Parameters.AddWithValue("$re", a.Reason);
        cmd.Parameters.AddWithValue("$s", a.RuleId == "space.recyclebin" ? a.Source : SafeNormalize(a.Source));
        cmd.Parameters.AddWithValue("$d", (object?)dest ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sz", size ?? a.SizeBytes);
        cmd.Parameters.AddWithValue("$fp", (object?)fp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$st", (int)st);
        cmd.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c", PathUtil.ToUnixMs(now));
        return (long)cmd.ExecuteScalar()!;
    }

    private void SetStatus(long id, EntryStatus st, string? error, DateTime now)
    {
        using var cmd = _db.Command("UPDATE act_journal SET status=$s, error=COALESCE($e, error), done_at=$t WHERE id=$id");
        cmd.Parameters.AddWithValue("$s", (int)st);
        cmd.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$t", PathUtil.ToUnixMs(now));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private void UpdateDest(long id, string dest, DateTime? until)
    {
        using var cmd = _db.Command("UPDATE act_journal SET dest=$d, quarantine_until=$u WHERE id=$id");
        cmd.Parameters.AddWithValue("$d", dest);
        cmd.Parameters.AddWithValue("$u", until is { } u ? PathUtil.ToUnixMs(u) : DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private void SetCreatedDirs(long id, List<string> dirs)
    {
        if (dirs.Count == 0) return;
        using var cmd = _db.Command("UPDATE act_journal SET created_dirs=$d WHERE id=$id");
        cmd.Parameters.AddWithValue("$d", string.Join('\n', dirs));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private List<string> GetCreatedDirs(long id)
    {
        using var cmd = _db.Command("SELECT created_dirs FROM act_journal WHERE id=$id");
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is string s ? s.Split('\n').ToList() : [];
    }

    private string? GetFingerprint(long id)
    {
        using var cmd = _db.Command("SELECT fingerprint FROM act_journal WHERE id=$id");
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>"Antes estaba en": alimenta la búsqueda y mueve las etiquetas con el archivo.</summary>
    private void RecordMove(string from, string to, long actionId, DateTime now)
    {
        using (var cmd = _db.Command("INSERT INTO move_history(old_path,new_path,moved_at,action_id) VALUES($o,$n,$t,$a)"))
        {
            cmd.Parameters.AddWithValue("$o", from);
            cmd.Parameters.AddWithValue("$n", to);
            cmd.Parameters.AddWithValue("$t", PathUtil.ToUnixMs(now));
            cmd.Parameters.AddWithValue("$a", actionId);
            cmd.ExecuteNonQuery();
        }
        var prefix = from.TrimEnd('\\') + "\\";
        using var tags = _db.Command("""
            UPDATE OR IGNORE tags SET path = CASE WHEN path=$from THEN $to ELSE $to || substr(path, length($from)+1) END
            WHERE path=$from OR (path>=$a AND path<$b)
            """);
        tags.Parameters.AddWithValue("$from", from);
        tags.Parameters.AddWithValue("$to", to);
        tags.Parameters.AddWithValue("$a", prefix);
        tags.Parameters.AddWithValue("$b", prefix + '￿');
        tags.ExecuteNonQuery();
    }

    private List<JournalEntry> Query(string where, params (string, object)[] p)
    {
        using var cmd = _db.Command("SELECT id,batch_id,kind,rule,reason,source,dest,size,status,error,created,done_at,quarantine_until FROM act_journal WHERE " + where);
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v);
        var list = new List<JournalEntry>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var kind = (ActionKind)r.GetInt32(2);
            list.Add(new JournalEntry(r.GetInt64(0), r.GetInt64(1), kind, r.GetString(3), r.GetString(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6), r.GetInt64(7), (EntryStatus)r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9),
                PathUtil.FromUnixMs(r.GetInt64(10)), r.IsDBNull(11) ? null : PathUtil.FromUnixMs(r.GetInt64(11)),
                r.IsDBNull(12) ? null : PathUtil.FromUnixMs(r.GetInt64(12)), kind != ActionKind.DeleteRegenerable));
        }
        return list;
    }

    private static string Name(ProposedAction a) => a.RuleId == "space.recyclebin" ? "Papelera" : Path.GetFileName(a.Source.TrimEnd('\\'));
    private static string SafeNormalize(string p) { try { return PathUtil.Normalize(p); } catch { return p; } }
    private static string? SafeTry(Func<string> f) { try { return f(); } catch { return null; } }
}

/// <summary>Papelera de Windows (opcional en Ajustes, y para vaciarla si Seba lo aprueba).</summary>
public static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW op);

    /// <summary>Envía a la Papelera (FOF_ALLOWUNDO): se restaura desde la Papelera de Windows.</summary>
    public static void Send(string path)
    {
        const uint FO_DELETE = 3;
        const ushort FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMATION = 0x10, FOF_SILENT = 0x4, FOF_NOERRORUI = 0x400, FOF_WANTNUKEWARNING = 0x4000;
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = Path.GetFullPath(path) + "\0\0", // lista terminada en doble nulo
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
        };
        var r = SHFileOperationW(ref op);
        if (r != 0 || op.fAnyOperationsAborted) throw new IOException($"No pude enviarlo a la Papelera (código {r}).");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? root, uint flags);

    public static void Empty()
    {
        const uint SHERB_NOCONFIRMATION = 0x1, SHERB_NOPROGRESSUI = 0x2, SHERB_NOSOUND = 0x4;
        var hr = SHEmptyRecycleBinW(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
        if (hr != 0 && hr != unchecked((int)0x8000FFFF)) throw new IOException($"No pude vaciar la Papelera (0x{hr:X8}).");
    }
}
