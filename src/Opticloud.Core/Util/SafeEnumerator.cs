using System.IO.Enumeration;

namespace Opticloud.Core.Util;

public sealed record FsItem(string Path, string Name, bool IsDir, long Size, DateTime MtimeUtc, DateTime AtimeUtc, FileAttributes Attrs);

public sealed record FsError(string Directory, int Win32Error)
{
    /// <summary>Errores que indican un problema del disco/sistema de archivos, no de permisos.</summary>
    public bool IsDiskError => Win32Error is 1392 /* ERROR_FILE_CORRUPT */ or 1393 /* ERROR_DISK_CORRUPT */ or 23 /* ERROR_CRC */;
}

/// <summary>
/// Recorrido recursivo que NO se detiene ante errores (acceso denegado, carpetas dañadas,
/// rutas que desaparecen): los anota con la carpeta exacta y sigue. No entra en junctions/enlaces.
/// </summary>
public static class SafeEnumerator
{
    private sealed class OneDir : FileSystemEnumerator<FsItem>
    {
        private readonly Func<string, bool>? _skip;
        public int LastError;
        public OneDir(string dir, Func<string, bool>? skip)
            : base(dir, new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false })
            => _skip = skip;

        protected override FsItem TransformEntry(ref FileSystemEntry e) => new(
            e.ToFullPath(), e.FileName.ToString(), e.IsDirectory, e.IsDirectory ? 0 : e.Length,
            e.LastWriteTimeUtc.UtcDateTime, e.LastAccessTimeUtc.UtcDateTime, e.Attributes);

        protected override bool ShouldIncludeEntry(ref FileSystemEntry e) => _skip == null || !_skip(e.FileName.ToString());

        protected override bool ContinueOnError(int error) { LastError = error; return false; }
    }

    public static IEnumerable<FsItem> Enumerate(string root, List<FsError> errors, bool recurse = true, Func<string, bool>? skipName = null)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            var items = new List<FsItem>();
            OneDir? en = null;
            try
            {
                en = new OneDir(dir, skipName);
                while (en.MoveNext()) items.Add(en.Current);
                if (en.LastError != 0) errors.Add(new FsError(dir, en.LastError));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(new FsError(dir, en?.LastError is > 0 ? en.LastError : ex.HResult & 0xFFFF));
            }
            finally { en?.Dispose(); }

            foreach (var it in items)
            {
                yield return it;
                if (recurse && it.IsDir && (it.Attrs & FileAttributes.ReparsePoint) == 0) pending.Push(it.Path);
            }
        }
    }
}
