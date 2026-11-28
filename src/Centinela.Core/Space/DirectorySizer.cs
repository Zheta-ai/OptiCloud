namespace Centinela.Core.Space;

public sealed class SizeNode
{
    public required string Path { get; init; }
    public long Bytes { get; set; }
    public int Files { get; set; }
    public DateTime NewestWriteUtc { get; set; } = DateTime.MinValue;
    public List<SizeNode> Children { get; } = [];
    public List<Centinela.Core.Util.FsError> Errors { get; } = [];
}

/// <summary>Árbol de tamaños (para el mapa del panel Espacio). Solo metadatos, no sigue enlaces.</summary>
public static class DirectorySizer
{
    public static SizeNode Measure(string path, int depth = 2, int topChildren = 20, CancellationToken ct = default)
    {
        var node = new SizeNode { Path = path };
        DirectoryInfo di;
        try { di = new DirectoryInfo(path); if (!di.Exists) return node; }
        catch { return node; }

        IEnumerable<FileSystemInfo> entries;
        try { entries = di.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList(); }
        catch { return node; }

        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (e is FileInfo f)
            {
                node.Bytes += f.Length;
                node.Files++;
                if (f.LastWriteTimeUtc > node.NewestWriteUtc) node.NewestWriteUtc = f.LastWriteTimeUtc;
            }
            else if (e is DirectoryInfo d && (d.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                var child = depth > 0 ? Measure(d.FullName, depth - 1, topChildren, ct) : Flat(d.FullName, ct);
                node.Bytes += child.Bytes;
                node.Files += child.Files;
                if (child.NewestWriteUtc > node.NewestWriteUtc) node.NewestWriteUtc = child.NewestWriteUtc;
                if (depth > 0) node.Children.Add(child);
            }
        }
        node.Children.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        if (node.Children.Count > topChildren) node.Children.RemoveRange(topChildren, node.Children.Count - topChildren);
        return node;
    }

    /// <summary>Suma total sin construir hijos. Los errores (permisos, disco dañado) quedan en Errors.</summary>
    public static SizeNode Flat(string path, CancellationToken ct = default)
    {
        var node = new SizeNode { Path = path };
        foreach (var f in Centinela.Core.Util.SafeEnumerator.Enumerate(path, node.Errors))
        {
            ct.ThrowIfCancellationRequested();
            if (f.IsDir) continue;
            node.Bytes += f.Size;
            node.Files++;
            if (f.MtimeUtc > node.NewestWriteUtc) node.NewestWriteUtc = f.MtimeUtc;
        }
        return node;
    }
}
