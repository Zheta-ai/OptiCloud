using Centinela.Core.Util;

namespace Centinela.Security;

/// <summary>
/// Lista de confianza. Tipos de entrada:
///  - "dedup":  una alerta concreta ("Es mío, ignorar siempre").
///  - "path":   ruta exacta de un ejecutable, o carpeta si termina en "\".
///  - "signer": firmante (sujeto del certificado), p. ej. "Discord Inc.".
///  - "sha256": hash del archivo (para plugins VST sin firma).
/// El alcance limita qué detectores silencia: confiar en un firmante NO silencia "nombre que imita al sistema"
/// ni "PowerShell codificado", que siempre se avisan.
/// </summary>
public sealed class TrustList
{
    private readonly List<TrustEntry> _entries;

    public TrustList(IEnumerable<TrustEntry> entries) => _entries = entries.ToList();

    public IReadOnlyList<TrustEntry> Entries => _entries;

    /// <summary>Firmantes que se ven a diario en esta PC (Fase 0). Solo afectan a firma/ubicación/red/recursos.</summary>
    public static IEnumerable<TrustEntry> Defaults()
    {
        string[] signers =
        [
            "Microsoft Windows", "Microsoft Corporation", "Microsoft Windows Publisher", "Discord Inc.", "Valve", "Valve Corp.",
            "Epic Games Inc.", "Riot Games, Inc.", "NVIDIA Corporation", "Advanced Micro Devices, Inc.", "Corsair Memory, Inc.",
            "Logitech Inc", "Focusrite Audio Engineering Ltd", "Cockos Incorporated", "Brave Software, Inc.", "Anthropic, PBC",
            "Apple Inc.", "Overwolf Ltd", "Wondershare Technology Group Co.,Ltd", "MiniTool Software Limited", "Oracle America, Inc.",
            "VMware, Inc.", "Broadcom Inc.", "OBS Project", "TikTok Pte. Ltd.", "Python Software Foundation",
        ];
        foreach (var s in signers)
            foreach (var scope in new[] { TrustScope.Firma, TrustScope.Ubicacion, TrustScope.Red, TrustScope.Recursos })
                yield return new TrustEntry("signer", s, scope, "Predeterminado (Fase 0)");
        // Wallpaper Engine y OBS usan GPU estando "inactivo": no son mineros.
        yield return new TrustEntry("path", @"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\", TrustScope.Recursos, "Wallpaper Engine");
        yield return new TrustEntry("path", @"C:\Program Files (x86)\Steam\steamapps\common\", TrustScope.Recursos, "Juegos de Steam");
    }

    /// <summary>¿Seba marcó esta alerta concreta como "Es mío, ignorar siempre"?</summary>
    public bool IsDismissed(Alert a) =>
        _entries.Any(e => e.Kind == "dedup" && e.Value.Equals(a.DedupKey, StringComparison.OrdinalIgnoreCase));

    public bool IsTrusted(Alert a, TrustScope scope)
    {
        foreach (var e in _entries)
        {
            if (e.Kind == "dedup" && e.Value.Equals(a.DedupKey, StringComparison.OrdinalIgnoreCase)) return true;
            if (e.Scope != scope && e.Scope != TrustScope.Todo) continue;
            switch (e.Kind)
            {
                case "signer" when a.Signer != null && a.Signer.Equals(e.Value, StringComparison.OrdinalIgnoreCase): return true;
                case "path" when a.SubjectPath != null && MatchesPath(a.SubjectPath, e.Value): return true;
                case "sha256" when a.SubjectPath != null && HashMatches(a.SubjectPath, e.Value): return true;
            }
        }
        return false;
    }

    private static bool MatchesPath(string subject, string entry) =>
        entry.EndsWith('\\') ? PathUtil.IsUnder(subject, entry) : PathUtil.Normalize(subject).Equals(PathUtil.Normalize(entry), StringComparison.OrdinalIgnoreCase);

    private readonly Dictionary<string, string?> _hashCache = new(StringComparer.OrdinalIgnoreCase);

    private bool HashMatches(string path, string expected)
    {
        if (!_hashCache.TryGetValue(path, out var h))
        {
            try
            {
                using var fs = File.OpenRead(path);
                h = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
            }
            catch { h = null; }
            _hashCache[path] = h;
        }
        return h != null && h.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}
