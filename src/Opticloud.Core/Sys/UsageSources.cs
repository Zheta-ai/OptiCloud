using System.Text.RegularExpressions;
using Microsoft.Win32;
using Opticloud.Core.Util;

namespace Opticloud.Core.Sys;

public sealed record ProgramUsage(string Name, string? Version, string? InstallLocation, long? SizeBytes, DateTime? LastUsedUtc, string LastUsedSource, string? UninstallCommand);

public sealed record GameUsage(string AppId, string Name, string Launcher, long SizeBytes, DateTime? LastPlayedUtc, string InstallDir);

/// <summary>
/// "Programas que no uso" y "Juegos" con datos reales de esta PC (solo lectura):
///  - UserAssist (HKCU): último uso de lo que abriste desde el Explorador/Inicio. Nombres en ROT13.
///  - Steam: LastPlayed y SizeOnDisk de los appmanifest.
/// Si no hay dato fiable, LastUsedUtc queda en null y se dice "sin dato" (no se inventa).
/// </summary>
public static class UsageSources
{
    public static Dictionary<string, DateTime> UserAssistLastRun()
    {
        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist");
        if (root == null) return result;
        foreach (var guid in root.GetSubKeyNames())
        {
            using var count = root.OpenSubKey(guid + @"\Count");
            if (count == null) continue;
            foreach (var name in count.GetValueNames())
            {
                if (count.GetValue(name) is not byte[] b || b.Length < 68) continue;
                var ft = BitConverter.ToInt64(b, 60);
                if (ft <= 0) continue;
                var decoded = Rot13(name);
                var when = DateTime.FromFileTimeUtc(ft);
                var exe = Path.GetFileName(decoded.Replace('/', '\\'));
                foreach (var key in new[] { decoded, exe })
                    if (!result.TryGetValue(key, out var prev) || when > prev) result[key] = when;
            }
        }
        return result;
    }

    public static string Rot13(string s) => new(s.Select(c => c switch
    {
        >= 'a' and <= 'z' => (char)('a' + (c - 'a' + 13) % 26),
        >= 'A' and <= 'Z' => (char)('A' + (c - 'A' + 13) % 26),
        _ => c,
    }).ToArray());

    public static List<ProgramUsage> Programs()
    {
        var ua = UserAssistLastRun();
        var list = new List<ProgramUsage>();
        void Read(RegistryKey hive, string path)
        {
            using var key = hive.OpenSubKey(path);
            if (key == null) return;
            foreach (var n in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(n);
                if (k?.GetValue("DisplayName") is not string dn || string.IsNullOrWhiteSpace(dn)) continue;
                if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                if (k.GetValue("ParentKeyName") != null) continue; // actualizaciones/parches
                var loc = (k.GetValue("InstallLocation") as string)?.Trim('"');
                long? size = k.GetValue("EstimatedSize") is int kb ? kb * 1024L : null;
                var uninstall = k.GetValue("QuietUninstallString") as string ?? k.GetValue("UninstallString") as string;
                var (last, src) = FindLastUse(dn, loc, ua);
                list.Add(new ProgramUsage(dn.Trim(), k.GetValue("DisplayVersion") as string, loc, size, last, src, uninstall));
            }
        }
        Read(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall");
        Read(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
        Read(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall");
        return list.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderBy(p => p.Name).ToList();
    }

    private static (DateTime?, string) FindLastUse(string name, string? installLocation, Dictionary<string, DateTime> ua)
    {
        DateTime? best = null;
        if (!string.IsNullOrEmpty(installLocation))
        {
            var loc = installLocation.TrimEnd('\\') + "\\";
            foreach (var (k, v) in ua)
                if (k.StartsWith(loc, StringComparison.OrdinalIgnoreCase) && (best == null || v > best)) best = v;
        }
        if (best == null)
        {
            // Accesos directos del menú Inicio: "...\Programs\<Nombre>.lnk"
            var norm = Regex.Replace(PathUtil.Fold(name), "[^a-z0-9]", "");
            foreach (var (k, v) in ua)
            {
                if (!k.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                var ln = Regex.Replace(PathUtil.Fold(Path.GetFileNameWithoutExtension(k)), "[^a-z0-9]", "");
                if (ln.Length >= 4 && (norm.StartsWith(ln) || ln.StartsWith(norm)) && (best == null || v > best)) best = v;
            }
        }
        return best != null ? (best, "UserAssist") : (null, "sin dato");
    }

    public static List<GameUsage> SteamGames(string steamRoot = @"C:\Program Files (x86)\Steam")
    {
        var list = new List<GameUsage>();
        var libs = new List<string> { Path.Combine(steamRoot, "steamapps") };
        var vdf = Path.Combine(steamRoot, @"steamapps\libraryfolders.vdf");
        if (File.Exists(vdf))
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                libs.Add(Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps"));
        foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
            foreach (var acf in Directory.EnumerateFiles(lib, "appmanifest_*.acf"))
            {
                var t = File.ReadAllText(acf);
                string V(string key) => Regex.Match(t, $"\"{key}\"\\s+\"([^\"]*)\"").Groups[1].Value;
                var name = V("name");
                if (name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase)) continue;
                long.TryParse(V("SizeOnDisk"), out var size);
                DateTime? last = long.TryParse(V("LastPlayed"), out var lp) && lp > 0 ? DateTimeOffset.FromUnixTimeSeconds(lp).UtcDateTime : null;
                list.Add(new GameUsage(V("appid"), name, "Steam", size, last, Path.Combine(lib, "common", V("installdir"))));
            }
        return list.OrderByDescending(g => g.SizeBytes).ToList();
    }
}
