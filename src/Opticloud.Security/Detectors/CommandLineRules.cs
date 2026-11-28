using System.Text;
using System.Text.RegularExpressions;

namespace Opticloud.Security.Detectors;

public sealed record CommandFinding(string Kind, string Explanation, MitreRef Mitre, bool Severe);

/// <summary>Reglas sobre líneas de comando (PowerShell/cmd) típicas de malware.</summary>
public static class CommandLineRules
{
    private static readonly RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // -e, -en, -enc, ... -encodedcommand, -ec  seguido de base64 largo
    private static readonly Regex Encoded = new(@"(?:^|\s)[-/](?:e|ec|en|enc|enco|encod|encode|encoded|encodedc\w*)\s+([A-Za-z0-9+/=]{16,})", O);
    private static readonly Regex Hidden = new(@"(?:^|\s)[-/]w(?:i|in|ind|indo|indow|indows|indowst\w*)?\s+(?:hidden|h|1)\b", O);
    private static readonly Regex Cradle = new(@"\b(?:iex|invoke-expression)\b|downloadstring|downloadfile|downloaddata|invoke-webrequest|\biwr\b|invoke-restmethod|\birm\b|net\.webclient|start-bitstransfer|frombase64string|\[convert\]::", O);
    private static readonly Regex Url = new(@"https?://", O);

    public static List<CommandFinding> Analyze(string? commandLine)
    {
        var list = new List<CommandFinding>();
        if (string.IsNullOrWhiteSpace(commandLine)) return list;
        var m = Encoded.Match(commandLine);
        if (m.Success)
        {
            var decoded = TryDecodeUtf16(m.Groups[1].Value);
            list.Add(new CommandFinding("encoded",
                "PowerShell con un comando codificado en Base64 (oculta lo que ejecuta)" + (decoded != null ? $". Decodificado: «{Trim(decoded)}»" : ""),
                Mitre.CommandObfuscation, true));
            if (decoded != null && Cradle.IsMatch(decoded))
                list.Add(new CommandFinding("cradle", "El comando decodificado descarga o ejecuta código desde fuera", Mitre.PowerShell, true));
        }
        if (Hidden.IsMatch(commandLine))
            list.Add(new CommandFinding("hidden", "Se ejecuta con la ventana oculta", Mitre.HiddenWindow, false));
        if (Cradle.IsMatch(commandLine))
            list.Add(new CommandFinding("cradle", "Descarga o ejecuta código dinámico (IEX/DownloadString/Base64)", Mitre.PowerShell, Url.IsMatch(commandLine)));
        return list;
    }

    public static bool LooksMalicious(string? commandLine) => Analyze(commandLine).Any(f => f.Severe || f.Kind == "cradle");

    public static string? TryDecodeUtf16(string b64)
    {
        try
        {
            var bytes = Convert.FromBase64String(b64.Length % 4 == 0 ? b64 : b64 + new string('=', 4 - b64.Length % 4));
            var s = Encoding.Unicode.GetString(bytes);
            return s.All(c => c >= 0x20 || c is '\r' or '\n' or '\t') ? s : null;
        }
        catch { return null; }
    }

    private static string Trim(string s) => s.Length > 160 ? s[..160] + "…" : s;
}
