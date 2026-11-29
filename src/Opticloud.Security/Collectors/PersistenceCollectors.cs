using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Opticloud.Security.Collectors;

public interface IPersistenceCollector
{
    string Kind { get; }
    string Label { get; }
    IReadOnlyList<PersistenceItem> Collect(List<string> errors);
}

/// <summary>Extrae la ruta del ejecutable de una línea de comando ("C:\x y\a.exe" -arg, rundll32 x.dll,...).</summary>
public static class CommandPath
{
    public static string? ExtractExe(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var c = Environment.ExpandEnvironmentVariables(command.Trim());
        if (c.StartsWith(@"\??\")) c = c[4..];
        if (c.StartsWith('"'))
        {
            var end = c.IndexOf('"', 1);
            return end > 1 ? c[1..end] : null;
        }
        if (c.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            c = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), c[12..]);
        if (c.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
            c = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), c);
        var m = Regex.Match(c, @"^(.+?\.(exe|com|bat|cmd|ps1|vbs|js|dll|sys|scr))(\s|,|$)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : c.Split(' ')[0];
    }
}

/// <summary>Claves Run/RunOnce de HKCU y HKLM (64 y 32 bits).</summary>
public sealed class RunKeysCollector(IReadOnlyList<(RegistryKey Hive, string Path, string Label)>? keys = null) : IPersistenceCollector
{
    public string Kind => "run";
    public string Label => "claves Run/RunOnce";

    public static readonly IReadOnlyList<(RegistryKey, string, string)> DefaultKeys =
    [
        (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU"),
        (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "HKCU"),
        (Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKLM"),
        (Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "HKLM"),
        (Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "HKLM32"),
        (Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", "HKLM32"),
    ];

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var list = new List<PersistenceItem>();
        foreach (var (hive, path, label) in keys ?? DefaultKeys)
        {
            try
            {
                using var k = hive.OpenSubKey(path);
                if (k == null) continue;
                foreach (var name in k.GetValueNames())
                {
                    var v = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? "";
                    list.Add(new PersistenceItem(Kind, $@"{label}\{path}\{name}", v, CommandPath.ExtractExe(v), $"{name} ({label} {Path.GetFileName(path)})"));
                }
            }
            catch (Exception ex) { errors.Add($"{label}\\{path}: {ex.Message}"); }
        }
        return list;
    }
}

/// <summary>Carpetas de Inicio del usuario y de todos los usuarios. Resuelve el destino de los .lnk.</summary>
public sealed class StartupFolderCollector(IReadOnlyList<string>? folders = null) : IPersistenceCollector
{
    public string Kind => "startup-folder";
    public string Label => "carpetas de Inicio";

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var dirs = folders ??
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
        ];
        var list = new List<PersistenceItem>();
        foreach (var d in dirs.Where(Directory.Exists))
        {
            foreach (var f in Directory.EnumerateFiles(d))
            {
                if (Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                var target = f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutTarget(f, errors) : f;
                list.Add(new PersistenceItem(Kind, f, target ?? f, CommandPath.ExtractExe(target) ?? f, Path.GetFileName(f)));
            }
        }
        return list;
    }

    private static string? ShortcutTarget(string lnk, List<string> errors)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return null;
            dynamic shell = Activator.CreateInstance(t)!;
            try
            {
                dynamic sc = shell.CreateShortcut(lnk);
                string target = sc.TargetPath ?? "";
                string args = sc.Arguments ?? "";
                return args.Length > 0 ? $"\"{target}\" {args}" : target;
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
        catch (Exception ex) { errors.Add($"{lnk}: {ex.Message}"); return null; }
    }
}

/// <summary>Tareas programadas visibles para el usuario (COM del Programador de tareas, incluidas ocultas).</summary>
public sealed class ScheduledTaskCollector : IPersistenceCollector
{
    public string Kind => "task";
    public string Label => "tareas programadas";

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var list = new List<PersistenceItem>();
        var t = Type.GetTypeFromProgID("Schedule.Service");
        if (t == null) { errors.Add("Programador de tareas no disponible"); return list; }
        dynamic svc = Activator.CreateInstance(t)!;
        try
        {
            svc.Connect();
            Walk(svc.GetFolder(@"\"), list, errors);
        }
        catch (Exception ex) { errors.Add("Tareas programadas: " + ex.Message); }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(svc); }
        return list;
    }

    private void Walk(dynamic folder, List<PersistenceItem> list, List<string> errors)
    {
        try
        {
            foreach (dynamic task in folder.GetTasks(1 /* TASK_ENUM_HIDDEN */))
            {
                try
                {
                    string path = task.Path;
                    var actions = new List<string>();
                    string? exe = null;
                    foreach (dynamic a in task.Definition.Actions)
                    {
                        if ((int)a.Type == 0) // TASK_ACTION_EXEC
                        {
                            string p = a.Path ?? "";
                            string args = a.Arguments ?? "";
                            actions.Add($"\"{p}\" {args}".Trim());
                            exe ??= CommandPath.ExtractExe($"\"{Environment.ExpandEnvironmentVariables(p.Trim('"'))}\"");
                        }
                        else actions.Add($"(acción COM {(string?)a.ClassId})");
                    }
                    list.Add(new PersistenceItem(Kind, path, string.Join(" && ", actions), exe, path));
                }
                catch (Exception ex) { errors.Add("Tarea ilegible: " + ex.Message); }
            }
            foreach (dynamic sub in folder.GetFolders(0)) Walk(sub, list, errors);
        }
        catch (Exception ex) { errors.Add($"Carpeta de tareas: {ex.Message}"); }
    }
}

/// <summary>Servicios y drivers desde el registro (legible sin admin).</summary>
public sealed class ServicesCollector(bool drivers) : IPersistenceCollector
{
    public string Kind => drivers ? "driver" : "service";
    public string Label => drivers ? "drivers" : "servicios";

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var list = new List<PersistenceItem>();
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (root == null) { errors.Add("No pude abrir la lista de servicios"); return list; }
        foreach (var name in root.GetSubKeyNames())
        {
            try
            {
                using var k = root.OpenSubKey(name);
                if (k?.GetValue("Type") is not int type) continue;
                // 0x80 = instancia por usuario (p. ej. AarSvc_a203a): su sufijo cambia en cada inicio de sesión.
                // La persistencia real es la plantilla sin sufijo, que sí se vigila.
                if ((type & 0x80) != 0) continue;
                var isDriver = (type & 0x3) != 0;      // 1 kernel, 2 sistema de archivos
                var isService = (type & 0x30) != 0;    // 0x10 propio, 0x20 compartido (0x50/0x60 por usuario)
                if (drivers ? !isDriver : !isService) continue;
                var image = k.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? "";
                var dll = "";
                using (var p = k.OpenSubKey("Parameters"))
                    dll = p?.GetValue("ServiceDll", "", RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? "";
                var value = dll.Length > 0 ? $"{image} | ServiceDll={dll}" : image;
                // Drivers: algunos se reinstalan con nombre aleatorio en la misma carpeta (p. ej. el SDK de CPUID que usa iCUE).
                // Se compara la carpeta; un driver que cambia de carpeta sí es un cambio.
                if (drivers) value = Path.GetDirectoryName(image.Replace(@"\??\", "")) ?? image;
                var display = k.GetValue("DisplayName")?.ToString() ?? name;
                if (display.StartsWith('@')) display = name; // nombre localizado en recurso: usamos el nombre corto
                list.Add(new PersistenceItem(Kind, name, value, CommandPath.ExtractExe(dll.Length > 0 ? dll : image), display));
            }
            catch (Exception ex) { errors.Add($"Servicio {name}: {ex.Message}"); }
        }
        return list;
    }
}

/// <summary>Suscripciones de eventos WMI permanentes (root\subscription), vía COM de WMI.</summary>
public sealed class WmiSubscriptionCollector : IPersistenceCollector
{
    public string Kind => "wmi";
    public string Label => "suscripciones WMI";

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var list = new List<PersistenceItem>();
        try
        {
            var t = Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!;
            dynamic locator = Activator.CreateInstance(t)!;
            dynamic svc = locator.ConnectServer(".", @"root\subscription");
            foreach (var (cls, prop) in new[] { ("__EventFilter", "Query"), ("CommandLineEventConsumer", "CommandLineTemplate"),
                         ("ActiveScriptEventConsumer", "ScriptText"), ("__FilterToConsumerBinding", "Consumer") })
            {
                foreach (dynamic o in svc.ExecQuery($"SELECT * FROM {cls}"))
                {
                    string rel = o.Path_.RelPath;
                    string v;
                    try { v = Convert.ToString(o.Properties_.Item(prop).Value) ?? ""; } catch { v = ""; }
                    string? exe = cls == "CommandLineEventConsumer" ? CommandPath.ExtractExe(v) : null;
                    list.Add(new PersistenceItem(Kind, rel, v.Length > 400 ? v[..400] : v, exe, $"{cls}: {rel}"));
                }
            }
        }
        catch (Exception ex) { errors.Add("WMI root\\subscription: " + ex.Message); }
        return list;
    }
}

/// <summary>Image File Execution Options con "Debugger" (secuestro de ejecución).</summary>
public sealed class IfeoCollector : IPersistenceCollector
{
    public string Kind => "ifeo";
    public string Label => "IFEO (Debugger)";

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var list = new List<PersistenceItem>();
        foreach (var path in new[] { @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options", @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options" })
        {
            try
            {
                using var root = Registry.LocalMachine.OpenSubKey(path);
                if (root == null) continue;
                foreach (var exe in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(exe);
                    if (k?.GetValue("Debugger") is string dbg && dbg.Length > 0)
                        list.Add(new PersistenceItem(Kind, $@"{path}\{exe}", dbg, CommandPath.ExtractExe(dbg), $"{exe} → {dbg}"));
                }
            }
            catch (Exception ex) { errors.Add("IFEO: " + ex.Message); }
        }
        return list;
    }
}

/// <summary>Extensiones de navegadores Chromium instalados (Brave, Chrome, Edge). Lee solo manifest.json.</summary>
public sealed class BrowserExtensionCollector(IReadOnlyList<(string Browser, string UserData)>? browsers = null) : IPersistenceCollector
{
    public string Kind => "browser-ext";
    public string Label => "extensiones de navegador";

    public IReadOnlyList<PersistenceItem> Collect(List<string> errors)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var list = new List<PersistenceItem>();
        foreach (var (browser, userData) in browsers ??
                 [("Brave", Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data")),
                  ("Chrome", Path.Combine(local, @"Google\Chrome\User Data")),
                  ("Edge", Path.Combine(local, @"Microsoft\Edge\User Data"))])
        {
            if (!Directory.Exists(userData)) continue;
            foreach (var profile in Directory.EnumerateDirectories(userData))
            {
                var ext = Path.Combine(profile, "Extensions");
                if (!Directory.Exists(ext)) continue;
                foreach (var idDir in Directory.EnumerateDirectories(ext))
                {
                    var id = Path.GetFileName(idDir);
                    var verDir = Directory.EnumerateDirectories(idDir).OrderByDescending(d => d).FirstOrDefault();
                    if (verDir == null) continue;
                    var (name, perms) = ReadManifest(verDir, errors);
                    var profileName = Path.GetFileName(profile);
                    list.Add(new PersistenceItem(Kind, $"{browser}|{profileName}|{id}", name, null,
                        $"{name} ({browser}, perfil {profileName}{(perms.Length > 0 ? ", permisos: " + perms : "")})"));
                }
            }
        }
        return list;
    }

    private static (string Name, string Perms) ReadManifest(string dir, List<string> errors)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "?" : "?";
            if (name.StartsWith("__MSG_") && root.TryGetProperty("default_locale", out var dl))
                name = Localized(dir, dl.GetString() ?? "en", name[6..^2]) ?? name;
            var perms = new List<string>();
            foreach (var key in new[] { "permissions", "host_permissions" })
                if (root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Array)
                    perms.AddRange(p.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
            var risky = perms.Where(p => p is "<all_urls>" or "webRequest" or "webRequestBlocking" or "nativeMessaging" or "debugger" or "proxy" or "cookies" or "history" or "clipboardRead" || p.Contains("://*/")).Distinct();
            return (name, string.Join(", ", risky));
        }
        catch (Exception ex) { errors.Add($"Extensión {dir}: {ex.Message}"); return ("?", ""); }
    }

    private static string? Localized(string dir, string locale, string key)
    {
        try
        {
            var f = Path.Combine(dir, "_locales", locale, "messages.json");
            if (!File.Exists(f)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Name.Equals(key, StringComparison.OrdinalIgnoreCase) && p.Value.TryGetProperty("message", out var m)) return m.GetString();
        }
        catch { }
        return null;
    }
}
