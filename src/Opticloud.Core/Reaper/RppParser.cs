using System.Text;
using Opticloud.Core.Util;

namespace Opticloud.Core.Reaper;

public enum MediaLocation { InsideProject, OutsideProject, Missing }

public sealed record RppMediaRef(
    string RawPath,        // tal como aparece en el .rpp
    string ResolvedPath,   // ruta absoluta donde está (o debería estar)
    bool Exists,
    bool ResolvedByFallback, // REAPER lo encontraría buscando por nombre en la carpeta del proyecto
    string SourceType,     // WAVE, MP3, FLAC, VIDEO, MIDI...
    int LineNumber);

public sealed record RppParseResult(string ProjectPath, IReadOnlyList<RppMediaRef> Media, string? RecordPath, IReadOnlyList<string> Warnings);

/// <summary>
/// Lector de proyectos REAPER (.rpp, texto). SOLO LECTURA: nunca escribe en el archivo.
/// Extrae las líneas FILE dentro de bloques &lt;SOURCE ...&gt; (incluidas fuentes anidadas, p. ej. SECTION).
/// </summary>
public static class RppParser
{
    public static RppParseResult Parse(string rppPath)
    {
        rppPath = PathUtil.Normalize(rppPath);
        var projectDir = Path.GetDirectoryName(rppPath)!;
        var media = new List<RppMediaRef>();
        var warnings = new List<string>();
        var stack = new List<(string Block, string Arg)>();
        string? recordPath = null;
        int lineNo = 0;

        using var fs = new FileStream(rppPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            lineNo++;
            var t = line.AsSpan().Trim();
            if (t.Length == 0) continue;

            if (t[0] == '<')
            {
                var tokens = Tokenize(t[1..].ToString());
                stack.Add((tokens.Count > 0 ? tokens[0] : "", tokens.Count > 1 ? tokens[1] : ""));
                continue;
            }
            if (t.Length == 1 && t[0] == '>')
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                else warnings.Add($"Línea {lineNo}: '>' sin bloque abierto");
                continue;
            }
            if (stack.Count == 0) continue;
            var top = stack[^1];

            if (top.Block.Equals("SOURCE", StringComparison.OrdinalIgnoreCase) && t.StartsWith("FILE", StringComparison.Ordinal)
                && (t.Length == 4 || char.IsWhiteSpace(t[4])))
            {
                var tokens = Tokenize(t.ToString());
                if (tokens.Count < 2 || tokens[1].Length == 0) { warnings.Add($"Línea {lineNo}: FILE vacío"); continue; }
                media.Add(Resolve(tokens[1], projectDir, recordPath, top.Arg, lineNo));
            }
            else if (stack.Count == 1 && top.Block.Equals("REAPER_PROJECT", StringComparison.OrdinalIgnoreCase)
                     && t.StartsWith("RECORD_PATH", StringComparison.Ordinal))
            {
                var tokens = Tokenize(t.ToString());
                if (tokens.Count >= 2 && tokens[1].Length > 0) recordPath = tokens[1];
            }
        }
        if (stack.Count != 0) warnings.Add($"El archivo termina con {stack.Count} bloque(s) sin cerrar (¿.rpp truncado?)");
        return new RppParseResult(rppPath, media, recordPath, warnings);
    }

    private static RppMediaRef Resolve(string raw, string projectDir, string? recordPath, string sourceType, int lineNo)
    {
        var cleaned = raw.Replace('/', '\\');
        string primary;
        try
        {
            primary = Path.IsPathFullyQualified(cleaned)
                ? PathUtil.Normalize(cleaned)
                : PathUtil.Normalize(Path.Combine(projectDir, cleaned));
        }
        catch (Exception) { return new RppMediaRef(raw, cleaned, false, false, sourceType, lineNo); }

        if (File.Exists(primary)) return new RppMediaRef(raw, primary, true, false, sourceType, lineNo);

        // REAPER, si no encuentra el archivo, lo busca por nombre en la carpeta del proyecto y en su ruta de grabación.
        var fileName = Path.GetFileName(cleaned);
        var candidates = new List<string> { Path.Combine(projectDir, fileName) };
        if (!string.IsNullOrEmpty(recordPath))
        {
            var rp = recordPath.Replace('/', '\\');
            candidates.Add(Path.IsPathFullyQualified(rp) ? Path.Combine(rp, fileName) : Path.Combine(projectDir, rp, fileName));
        }
        foreach (var c in candidates)
        {
            var n = PathUtil.Normalize(c);
            if (File.Exists(n)) return new RppMediaRef(raw, n, true, true, sourceType, lineNo);
        }
        return new RppMediaRef(raw, primary, false, false, sourceType, lineNo);
    }

    /// <summary>
    /// Tokenizador con las reglas de comillas de REAPER: un token puede ir entre ", ' o `
    /// (se usa la que no aparece dentro del texto). Sin comillas, se separa por espacios.
    /// </summary>
    public static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            var c = s[i];
            if (c is '"' or '\'' or '`')
            {
                var end = s.IndexOf(c, i + 1);
                if (end < 0) { tokens.Add(s[(i + 1)..]); break; }
                tokens.Add(s[(i + 1)..end]);
                i = end + 1;
            }
            else
            {
                int start = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
                tokens.Add(s[start..i]);
            }
        }
        return tokens;
    }
}
