using System.Globalization;
using System.Text;

namespace Centinela.Core.Util;

/// <summary>Utilidades de rutas. Todas las comparaciones son sin distinguir mayúsculas (NTFS).</summary>
public static class PathUtil
{
    // Atributos de archivos "solo en la nube" (OneDrive y otros proveedores de Cloud Files).
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    public const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>Ruta absoluta, sin "..", sin separador final (salvo raíz de unidad).</summary>
    public static string Normalize(string path)
    {
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        var root = Path.GetPathRoot(full) ?? string.Empty;
        if (full.Length > root.Length)
            full = full.TrimEnd('\\', '/');
        return full;
    }

    /// <summary>True si <paramref name="path"/> es igual a <paramref name="root"/> o está dentro.</summary>
    public static bool IsUnder(string path, string root)
    {
        var p = Normalize(path);
        var r = Normalize(root);
        if (p.Equals(r, StringComparison.OrdinalIgnoreCase)) return true;
        var withSep = r.EndsWith('\\') ? r : r + "\\";
        return p.StartsWith(withSep, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCloudOnly(FileAttributes a) =>
        (a & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;

    /// <summary>
    /// Resuelve junctions y enlaces simbólicos en cualquier tramo de la ruta, para que
    /// un enlace dentro de una carpeta personal no permita "escapar" a una zona protegida.
    /// </summary>
    public static string ResolveLinks(string path, int maxHops = 32)
    {
        var current = Normalize(path);
        for (int hop = 0; hop < maxHops; hop++)
        {
            var changed = false;
            var root = Path.GetPathRoot(current)!;
            var parts = current.Substring(root.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var built = root;
            for (int i = 0; i < parts.Length; i++)
            {
                built = Path.Combine(built, parts[i]);
                FileSystemInfo info = Directory.Exists(built) ? new DirectoryInfo(built) : new FileInfo(built);
                if (!info.Exists) break;
                if ((info.Attributes & FileAttributes.ReparsePoint) == 0) continue;
                string? target;
                try { target = info.LinkTarget; } catch { target = null; }
                if (string.IsNullOrEmpty(target)) continue; // reparse point que no es enlace (p. ej. OneDrive)
                if (!Path.IsPathRooted(target))
                    target = Path.Combine(Path.GetDirectoryName(built)!, target);
                if (target.StartsWith(@"\??\", StringComparison.Ordinal)) target = target[4..];
                var rest = string.Join('\\', parts.Skip(i + 1));
                current = Normalize(rest.Length > 0 ? Path.Combine(target, rest) : target);
                changed = true;
                break;
            }
            if (!changed) return current;
        }
        throw new IOException($"Demasiados enlaces encadenados en: {path}");
    }

    /// <summary>Quita tildes y pasa a minúsculas para comparar palabras clave.</summary>
    public static string Fold(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Si <paramref name="destination"/> existe (o está reservado), devuelve "nombre (2).ext", "(3)"...</summary>
    public static string FindFreeName(string destination, ISet<string>? reserved = null)
    {
        bool Taken(string p) => File.Exists(p) || Directory.Exists(p) || (reserved?.Contains(p) ?? false);
        if (!Taken(destination)) return destination;
        var dir = Path.GetDirectoryName(destination)!;
        var name = Path.GetFileNameWithoutExtension(destination);
        var ext = Path.GetExtension(destination);
        for (int n = 2; n < 10_000; n++)
        {
            var candidate = Path.Combine(dir, $"{name} ({n}){ext}");
            if (!Taken(candidate)) return candidate;
        }
        throw new IOException($"No encontré un nombre libre para {destination}");
    }

    public static long ToUnixMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    public static DateTime FromUnixMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
}
