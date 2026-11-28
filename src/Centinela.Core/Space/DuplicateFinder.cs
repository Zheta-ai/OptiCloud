using System.IO.Hashing;
using Centinela.Core.Util;

namespace Centinela.Core.Space;

public sealed record DuplicateGroup(long Size, string Hash, IReadOnlyList<string> Files, string Keep, string KeepReason)
{
    public long WastedBytes => Size * (Files.Count - 1);
}

/// <summary>
/// Duplicados: tamaño → hash parcial (XxHash3 de 64 KB al inicio y al final) → hash completo (XxHash128).
/// Solo lee el contenido para calcular hashes (excepción permitida). Nunca lee archivos solo-nube.
/// </summary>
public sealed class DuplicateFinder
{
    private const int PartialChunk = 64 * 1024;
    private readonly long _minSize;
    private readonly Func<string, bool> _isExcluded;
    private readonly IReadOnlyList<string> _inboxFolders;

    public int FilesHashedFull { get; private set; }
    public int SkippedCloudOnly { get; private set; }

    public DuplicateFinder(long minSize, Func<string, bool> isExcluded, IEnumerable<string> inboxFolders)
    {
        _minSize = minSize;
        _isExcluded = isExcluded;
        _inboxFolders = inboxFolders.Select(PathUtil.Normalize).ToList();
    }

    public List<DuplicateGroup> Find(IEnumerable<(string Path, long Size)> files, CancellationToken ct = default)
    {
        var bySize = files.Where(f => f.Size >= _minSize && !_isExcluded(f.Path))
            .GroupBy(f => f.Size).Where(g => g.Count() > 1);

        var result = new List<DuplicateGroup>();
        foreach (var sizeGroup in bySize)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = new List<string>();
            foreach (var (path, _) in sizeGroup)
            {
                FileAttributes attrs;
                try { attrs = File.GetAttributes(path); } catch { continue; }
                if (PathUtil.IsCloudOnly(attrs)) { SkippedCloudOnly++; continue; }
                candidates.Add(path);
            }
            if (candidates.Count < 2) continue;

            foreach (var partialGroup in candidates.GroupBy(p => TryHash(() => PartialHash(p, sizeGroup.Key))).Where(g => g.Key != null && g.Count() > 1))
            {
                foreach (var fullGroup in partialGroup.GroupBy(p => TryHash(() => { FilesHashedFull++; return FullHash(p); })).Where(g => g.Key != null && g.Count() > 1))
                {
                    var list = fullGroup.ToList();
                    var (keep, why) = ChooseKeeper(list);
                    result.Add(new DuplicateGroup(sizeGroup.Key, fullGroup.Key!, list, keep, why));
                }
            }
        }
        return result.OrderByDescending(g => g.WastedBytes).ToList();
    }

    /// <summary>Conserva la copia "ordenada": fuera de bandejas de entrada, sin " (1)", la más antigua, ruta más corta.</summary>
    public (string Keep, string Reason) ChooseKeeper(IReadOnlyList<string> files)
    {
        var ranked = files.OrderBy(f => _inboxFolders.Any(i => PathUtil.IsUnder(f, i)) ? 1 : 0)
            .ThenBy(f => LooksLikeCopy(f) ? 1 : 0)
            .ThenBy(f => SafeMtime(f))
            .ThenBy(f => f.Length)
            .ToList();
        var keep = ranked[0];
        var reason = !_inboxFolders.Any(i => PathUtil.IsUnder(keep, i)) && files.Any(f => _inboxFolders.Any(i => PathUtil.IsUnder(f, i)))
            ? "está en una carpeta ordenada (las otras están en Descargas/Escritorio)"
            : !LooksLikeCopy(keep) && files.Any(LooksLikeCopy) ? "las otras tienen nombre de copia, p. ej. \"(1)\""
            : "es la más antigua";
        return (keep, reason);
    }

    public static bool LooksLikeCopy(string path) =>
        System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(path), @"(\s\(\d+\)|\s-\s(copia|copy)(\s\(\d+\))?)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static DateTime SafeMtime(string f) { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MaxValue; } }

    private static string? TryHash(Func<string> f) { try { return f(); } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; } }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);

    public static string PartialHash(string path, long size)
    {
        using var fs = OpenRead(path);
        var h = new XxHash3();
        var buf = new byte[PartialChunk];
        int n = fs.ReadAtLeast(buf, (int)Math.Min(PartialChunk, size), throwOnEndOfStream: false);
        h.Append(buf.AsSpan(0, n));
        if (size > PartialChunk * 2)
        {
            fs.Seek(-PartialChunk, SeekOrigin.End);
            n = fs.ReadAtLeast(buf, PartialChunk, throwOnEndOfStream: false);
            h.Append(buf.AsSpan(0, n));
        }
        return Convert.ToHexString(h.GetCurrentHash());
    }

    public static string FullHash(string path)
    {
        using var fs = OpenRead(path);
        var h = new XxHash128();
        h.Append(fs);
        return Convert.ToHexString(h.GetCurrentHash());
    }
}
