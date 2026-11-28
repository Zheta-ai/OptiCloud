using System.IO.Hashing;

namespace Opticloud.Core.Actions;

/// <summary>Operaciones de archivo cuidadosas: nunca sobrescriben, nunca siguen junctions al borrar, verifican copias.</summary>
public static class SafeFs
{
    /// <summary>Huella rápida para reconocer "el mismo archivo" al deshacer: XxHash3 de los primeros y últimos 64 KB + tamaño.</summary>
    public static string Fingerprint(string path)
    {
        if (Directory.Exists(path)) return "dir";
        var len = new FileInfo(path).Length;
        return Space.DuplicateFinder.PartialHash(path, len) + ":" + len;
    }

    public static string FullHash(string path) => Space.DuplicateFinder.FullHash(path);

    public static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Mueve archivo o carpeta sin sobrescribir. Misma unidad: renombrado atómico.
    /// Distinta unidad: copia → verifica hash → borra el origen. Devuelve las carpetas que tuvo que crear.
    /// </summary>
    /// <summary>Solo para tests: fuerza la ruta "entre unidades" (copia + verificación) aunque sea la misma unidad.</summary>
    internal static bool ForceCrossVolumeForTests;

    public static List<string> Move(string source, string dest)
    {
        if (File.Exists(dest) || Directory.Exists(dest)) throw new IOException($"El destino ya existe: {dest}");
        var created = EnsureParent(dest);
        var isDir = Directory.Exists(source);
        if (SameVolume(source, dest) && !ForceCrossVolumeForTests)
        {
            if (isDir) Directory.Move(source, dest);
            else File.Move(source, dest, overwrite: false);
            return created;
        }
        if (isDir) CopyDirVerified(source, dest);
        else CopyFileVerified(source, dest);
        DeleteTree(source, out var locked);
        if (locked.Count > 0) throw new IOException($"Copiado a {dest}, pero no pude borrar {locked.Count} archivo(s) del origen (en uso). Quedan en ambos lados.");
        return created;
    }

    private static void CopyFileVerified(string source, string dest)
    {
        var tmp = dest + ".opticloud-tmp";
        File.Copy(source, tmp, overwrite: false);
        if (FullHash(source) != FullHash(tmp)) { File.Delete(tmp); throw new IOException($"La copia de {source} no coincide (hash distinto); no se borró el original."); }
        File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(source));
        File.SetCreationTimeUtc(tmp, File.GetCreationTimeUtc(source));
        File.Move(tmp, dest, overwrite: false);
    }

    private static void CopyDirVerified(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var e in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if ((e.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException($"La carpeta contiene un enlace ({e.FullName}); no la muevo entre unidades.");
            var target = Path.Combine(dest, e.Name);
            if (e is DirectoryInfo) CopyDirVerified(e.FullName, target);
            else CopyFileVerified(e.FullName, target);
        }
    }

    public static List<string> EnsureParent(string path)
    {
        var created = new List<string>();
        var dir = Path.GetDirectoryName(path)!;
        var stack = new Stack<string>();
        while (!Directory.Exists(dir)) { stack.Push(dir); dir = Path.GetDirectoryName(dir)!; }
        while (stack.Count > 0) { var d = stack.Pop(); Directory.CreateDirectory(d); created.Add(d); }
        return created;
    }

    /// <summary>Borra archivo o carpeta. Los enlaces/junctions se borran como enlace (nunca se entra en su destino). Los archivos en uso se saltan.</summary>
    public static long DeleteTree(string path, out List<string> locked)
    {
        locked = [];
        long freed = 0;
        if (File.Exists(path))
        {
            var len = new FileInfo(path).Length;
            try { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); freed += len; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { locked.Add(path); }
            return freed;
        }
        if (!Directory.Exists(path)) return 0;
        var di = new DirectoryInfo(path);
        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) { di.Delete(false); return 0; }
        foreach (var e in di.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }))
        {
            var sub = DeleteTree(e.FullName, out var l);
            freed += sub;
            locked.AddRange(l);
        }
        try { di.Attributes = FileAttributes.Directory; di.Delete(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { if (locked.Count == 0) locked.Add(path); }
        return freed;
    }

    public static long SizeOf(string path)
    {
        if (File.Exists(path)) return new FileInfo(path).Length;
        if (!Directory.Exists(path)) return 0;
        long s = 0;
        var errors = new List<Util.FsError>();
        foreach (var f in Util.SafeEnumerator.Enumerate(path, errors)) if (!f.IsDir) s += f.Size;
        return s;
    }

    public static void RemoveEmptyDirs(IEnumerable<string> dirs)
    {
        foreach (var d in dirs.OrderByDescending(d => d.Length))
            try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
    }
}
