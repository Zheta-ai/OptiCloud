using Microsoft.Win32;

namespace Centinela.Core.Sys;

public sealed record InstalledProgram(string Name, string? Version, string? InstallLocation, string Source);

public interface IInstalledProgramsSource
{
    IReadOnlyList<InstalledProgram> GetAll();
}

/// <summary>
/// Lee programas instalados del registro (solo lectura): claves Uninstall (HKLM 64/32 y HKCU)
/// y paquetes MSIX/Appx del usuario (AppModel\Repository\Packages).
/// </summary>
public sealed class RegistryInstalledPrograms : IInstalledProgramsSource
{
    private IReadOnlyList<InstalledProgram>? _cache;

    public IReadOnlyList<InstalledProgram> GetAll() => _cache ??= Load();

    private static List<InstalledProgram> Load()
    {
        var list = new List<InstalledProgram>();
        void ReadUninstall(RegistryKey hive, string subkey, string source)
        {
            using var key = hive.OpenSubKey(subkey);
            if (key == null) return;
            foreach (var name in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(name);
                if (k?.GetValue("DisplayName") is not string dn || string.IsNullOrWhiteSpace(dn)) continue;
                if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                list.Add(new InstalledProgram(dn.Trim(), k.GetValue("DisplayVersion") as string, k.GetValue("InstallLocation") as string, source));
            }
        }
        const string U = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        ReadUninstall(Registry.LocalMachine, U, "HKLM");
        ReadUninstall(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", "HKLM32");
        ReadUninstall(Registry.CurrentUser, U, "HKCU");

        using (var pk = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
        {
            if (pk != null)
                foreach (var full in pk.GetSubKeyNames())
                {
                    // Nombre_Versión_Arquitectura_Recurso_Editor
                    var parts = full.Split('_');
                    if (parts.Length >= 2) list.Add(new InstalledProgram(parts[0], parts[1], null, "MSIX"));
                }
        }
        return list;
    }
}

public sealed class FakeInstalledPrograms(IEnumerable<InstalledProgram> programs) : IInstalledProgramsSource
{
    private readonly List<InstalledProgram> _list = programs.ToList();
    public IReadOnlyList<InstalledProgram> GetAll() => _list;
}
