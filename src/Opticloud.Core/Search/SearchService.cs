using System.Text;
using Opticloud.Core.Data;
using Opticloud.Core.Util;

namespace Opticloud.Core.Search;

public sealed record SearchResult(string Path, string Name, bool IsDir, long Size, DateTime ModifiedUtc, string? PreviousPath);

/// <summary>
/// Búsqueda sobre el índice. Sintaxis:
///   texto libre (subcadenas), ext:pdf, tipo:audio|video|imagen|doc|carpeta|zip|exe, en:Universidad, #etiqueta
/// </summary>
public sealed class SearchService
{
    private static readonly Dictionary<string, string[]> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio"] = [".wav", ".mp3", ".flac", ".ogg", ".aif", ".aiff", ".m4a", ".wv", ".opus"],
        ["video"] = [".mp4", ".mkv", ".webm", ".mov", ".avi"],
        ["imagen"] = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".heic"],
        ["doc"] = [".pdf", ".doc", ".docx", ".ppt", ".pptx", ".xls", ".xlsx", ".txt", ".md", ".odt", ".pbix"],
        ["zip"] = [".zip", ".7z", ".rar", ".tar", ".gz"],
        ["exe"] = [".exe", ".msi", ".msix", ".msixbundle", ".appx"],
        ["reaper"] = [".rpp"],
    };

    private readonly OpticloudDb _db;
    public SearchService(OpticloudDb db) => _db = db;

    public IReadOnlyList<SearchResult> Search(string query, int limit = 50)
    {
        var terms = new List<string>();
        var exts = new List<string>();
        var inPaths = new List<string>();
        var tags = new List<string>();
        bool? dirsOnly = null;

        foreach (var raw in Tokenize(query))
        {
            if (raw.StartsWith("ext:", StringComparison.OrdinalIgnoreCase) && raw.Length > 4)
                exts.Add("." + raw[4..].TrimStart('.').ToLowerInvariant());
            else if (raw.StartsWith("tipo:", StringComparison.OrdinalIgnoreCase) && raw.Length > 5)
            {
                var t = raw[5..];
                if (t.Equals("carpeta", StringComparison.OrdinalIgnoreCase)) dirsOnly = true;
                else if (Types.TryGetValue(t, out var list)) exts.AddRange(list);
            }
            else if (raw.StartsWith("en:", StringComparison.OrdinalIgnoreCase) && raw.Length > 3)
                inPaths.Add(raw[3..]);
            else if (raw.StartsWith('#') && raw.Length > 1)
                tags.Add(raw[1..]);
            else if (raw.Length > 0)
                terms.Add(raw);
        }

        var sql = new StringBuilder("SELECT f.path, f.name, f.is_dir, f.size, f.mtime, ");
        sql.Append("(SELECT m.old_path FROM move_history m WHERE m.new_path=f.path ORDER BY m.moved_at DESC LIMIT 1) ");
        sql.Append("FROM files f ");
        using var cmd = _db.Command("");
        var where = new List<string>();

        var ftsTerms = terms.Where(t => t.Length >= 3).ToList();
        var shortTerms = terms.Where(t => t.Length < 3).ToList();
        if (ftsTerms.Count > 0)
        {
            sql.Append("JOIN files_fts ON files_fts.rowid=f.id ");
            where.Add("files_fts MATCH $fts");
            // Cada término como frase entre comillas = subcadena exacta (trigram). Solo sobre el nombre.
            var fts = string.Join(" AND ", ftsTerms.Select(t => "name:\"" + Normalize(t).Replace("\"", "\"\"") + "\""));
            cmd.Parameters.AddWithValue("$fts", fts);
        }
        for (int i = 0; i < shortTerms.Count; i++)
        {
            where.Add($"f.name LIKE $s{i} ESCAPE '\\'");
            cmd.Parameters.AddWithValue($"$s{i}", "%" + EscapeLike(shortTerms[i]) + "%");
        }
        if (exts.Count > 0)
        {
            var names = exts.Distinct().Select((e, i) => { cmd.Parameters.AddWithValue($"$e{i}", e); return $"$e{i}"; });
            where.Add($"f.ext IN ({string.Join(",", names)})");
        }
        for (int i = 0; i < inPaths.Count; i++)
        {
            where.Add($"f.path LIKE $in{i} ESCAPE '\\'");
            cmd.Parameters.AddWithValue($"$in{i}", "%" + EscapeLike(inPaths[i]) + "%");
        }
        for (int i = 0; i < tags.Count; i++)
        {
            where.Add($"EXISTS (SELECT 1 FROM tags t WHERE t.path=f.path AND t.tag=$t{i})");
            cmd.Parameters.AddWithValue($"$t{i}", tags[i]);
        }
        if (dirsOnly == true) where.Add("f.is_dir=1");
        if (where.Count == 0) return [];

        sql.Append("WHERE ").Append(string.Join(" AND ", where)).Append(' ');
        // Primero los que empiezan por el primer término, luego los más recientes.
        if (terms.Count > 0)
        {
            sql.Append("ORDER BY CASE WHEN f.name LIKE $first ESCAPE '\\' THEN 0 ELSE 1 END, f.is_dir DESC, f.mtime DESC ");
            cmd.Parameters.AddWithValue("$first", EscapeLike(terms[0]) + "%");
        }
        else sql.Append("ORDER BY f.mtime DESC ");
        sql.Append("LIMIT $limit");
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.CommandText = sql.ToString();

        var results = new List<SearchResult>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            results.Add(new SearchResult(r.GetString(0), r.GetString(1), r.GetInt64(2) == 1, r.GetInt64(3),
                PathUtil.FromUnixMs(r.GetInt64(4)), r.IsDBNull(5) ? null : r.GetString(5)));
        return results;
    }

    // Con remove_diacritics el tokenizador ya ignora tildes; sin él, se busca tal cual.
    private static string Normalize(string t) => t;

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>Separa por espacios respetando comillas: "mi archivo" ext:pdf</summary>
    private static IEnumerable<string> Tokenize(string q)
    {
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (var ch in q)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    public void AddTag(string path, string tag)
    {
        using var cmd = _db.Command("INSERT OR IGNORE INTO tags(path,tag) VALUES($p,$t)");
        cmd.Parameters.AddWithValue("$p", PathUtil.Normalize(path));
        cmd.Parameters.AddWithValue("$t", tag.Trim().TrimStart('#'));
        cmd.ExecuteNonQuery();
    }

    public void RemoveTag(string path, string tag)
    {
        using var cmd = _db.Command("DELETE FROM tags WHERE path=$p AND tag=$t");
        cmd.Parameters.AddWithValue("$p", PathUtil.Normalize(path));
        cmd.Parameters.AddWithValue("$t", tag.Trim().TrimStart('#'));
        cmd.ExecuteNonQuery();
    }
}
