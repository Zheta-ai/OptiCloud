using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace Opticloud.Security.Collectors;

/// <summary>Configuración de red que el malware suele tocar: archivo hosts, proxy del sistema y DNS.</summary>
public sealed class NetConfigCollector(string? hostsPath = null) : IPersistenceCollector
{
    public string Kind => "netcfg";
    public string Label => "hosts, proxy y DNS";

    public string HostsPath { get; } = hostsPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var list = new List<PersistenceItem>();
        var active = ActiveHostsLines(errors);
        list.Add(new PersistenceItem(Kind, "hosts", string.Join(" ; ", active), HostsPath,
            active.Count == 0 ? "archivo hosts (sin entradas activas)" : $"archivo hosts ({active.Count} entradas activas)"));

        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            var v = $"enable={k?.GetValue("ProxyEnable") ?? 0} server={k?.GetValue("ProxyServer") ?? ""} pac={k?.GetValue("AutoConfigURL") ?? ""}";
            list.Add(new PersistenceItem(Kind, "proxy", v, null, "proxy del sistema (" + v + ")"));
        }
        catch (Exception ex) { errors.Add("Proxy: " + ex.Message); }

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                // Sin el "%n" de IPv6: es el índice de interfaz y cambia al reiniciar.
                var dns = string.Join(",", ni.GetIPProperties().DnsAddresses.Select(a => a.ToString().Split('%')[0]).Distinct().OrderBy(s => s));
                if (dns.Length == 0) continue;
                list.Add(new PersistenceItem(Kind, "dns:" + ni.Name, dns, null, $"DNS de {ni.Name}: {dns}"));
            }
        }
        catch (Exception ex) { errors.Add("DNS: " + ex.Message); }
        return list;
    }

    public List<string> ActiveHostsLines(List<string> errors)
    {
        try
        {
            return File.ReadAllLines(HostsPath)
                .Select(l => { var i = l.IndexOf('#'); return (i >= 0 ? l[..i] : l).Trim(); })
                .Where(l => l.Length > 0)
                .Select(l => string.Join(' ', l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)))
                .ToList();
        }
        catch (Exception ex) { errors.Add("hosts: " + ex.Message); return []; }
    }

    private static readonly string[] Sensitive =
    [
        "microsoft.com", "windowsupdate.com", "update.microsoft.com", "google.com", "github.com", "virustotal.com",
        "office.com", "live.com", "apple.com", "steampowered.com", "steamcommunity.com", "epicgames.com", "riotgames.com",
        "discord.com", "tiktok.com", "paypal.com", "binance.com", "pichincha.com", "produbanco.com", "bancoguayaquil.com",
    ];

    /// <summary>Entradas de hosts que redirigen dominios sensibles a una IP que no es 0.0.0.0/127.0.0.1 (o que bloquean actualizaciones/antivirus).</summary>
    public static IEnumerable<(string Line, bool BlocksSecurity)> SuspiciousHosts(IEnumerable<string> lines)
    {
        foreach (var l in lines)
        {
            var parts = l.Split(' ');
            if (parts.Length < 2) continue;
            var ip = parts[0];
            var sinkhole = ip is "0.0.0.0" or "127.0.0.1" or "::1" or "::";
            foreach (var host in parts.Skip(1))
            {
                var h = host.ToLowerInvariant();
                // El dominio más específico primero (update.microsoft.com antes que microsoft.com).
                var match = Sensitive.OrderByDescending(s => s.Length).FirstOrDefault(s => h == s || h.EndsWith("." + s));
                if (match == null) continue;
                var security = match is "windowsupdate.com" or "update.microsoft.com" or "virustotal.com" || h.Contains("defender") || h.Contains("wdcp");
                if (!sinkhole) yield return (l, false);
                else if (security) yield return (l, true);
                break;
            }
        }
    }
}
