using Opticloud.Core.Data;
using Opticloud.Core.Plans;
using Opticloud.Core.Util;

namespace Opticloud.Core.Space;

/// <summary>Archivos grandes y/o sin uso desde el índice. Si el último acceso no es fiable, usa la fecha de modificación.</summary>
public static class LargeOldFinder
{
    public static Plan Find(OpticloudDb db, long bigBytes, long bigOldBytes, int unusedDays, bool lastAccessReliable,
        Func<string, bool> isExcluded, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var cutoff = PathUtil.ToUnixMs(now.AddDays(-unusedDays));
        var plan = new Plan("Archivos grandes y viejos");
        plan.Notes.Add(lastAccessReliable
            ? "\"Sin uso\" = ni abierto ni modificado (el último acceso de NTFS es fiable en esta PC)."
            : "\"Sin uso\" = sin modificar. El último acceso de NTFS NO es fiable aquí, así que no sé si lo abriste.");

        using var cmd = db.Command($"""
            SELECT path, size, mtime, atime FROM files
            WHERE is_dir=0 AND size >= $mid
              AND (size >= $big OR {(lastAccessReliable ? "max(mtime, atime)" : "mtime")} < $cut)
            ORDER BY size DESC LIMIT 500
            """);
        cmd.Parameters.AddWithValue("$mid", bigOldBytes);
        cmd.Parameters.AddWithValue("$big", bigBytes);
        cmd.Parameters.AddWithValue("$cut", cutoff);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var path = r.GetString(0);
            if (isExcluded(path)) continue;
            var size = r.GetInt64(1);
            var lastUse = PathUtil.FromUnixMs(lastAccessReliable ? Math.Max(r.GetInt64(2), r.GetInt64(3)) : r.GetInt64(2));
            var days = (int)(now - lastUse).TotalDays;
            var reason = size >= bigBytes && days < unusedDays
                ? $"Archivo grande ({Plan.FormatBytes(size)})"
                : $"{Plan.FormatBytes(size)}, {(lastAccessReliable ? "sin uso" : "sin modificar")} hace {days} días";
            plan.Actions.Add(new ProposedAction(ActionKind.Quarantine, path, null, "space.large-old", reason,
                days >= unusedDays ? Risk.Medio : Risk.Alto, true, size, "Va a cuarentena; se restaura con un clic."));
        }
        return plan;
    }
}
