using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Opticloud.Core.Sys;

// Instalador de Opticloud: para el usuario actual, sin permisos de administrador.
//   OpticloudSetup.exe                  → instala (pregunta antes)
//   OpticloudSetup.exe /uninstall       → desinstala (pregunta si conservar historial y cuarentena)
//   OpticloudSetup.exe --test-dir <dir> → solo extrae en <dir>, sin preguntas ni accesos (pruebas)

const string App = "Opticloud";
var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var dest = Path.Combine(local, "Programs", App);
var data = Path.Combine(local, App);
var name = UserName.First();

if (args.Length >= 2 && args[0] == "--test-dir") { Extract(args[1]); return 0; }
if (args.Contains("/uninstall", StringComparer.OrdinalIgnoreCase)) return Uninstall();

if (Ask($"¡Hola, {name}! ✦\n\nBienvenido a Opticloud: vigila la seguridad de tu PC, ordena tus archivos y te muestra lo que ocupa espacio.\n\n" +
        $"Solo propone: nada se mueve ni se borra sin tu aprobación, y todo se puede deshacer. Es 100 % local.\n\n" +
        $"Se instalará para tu usuario (sin permisos de administrador) en:\n{dest}\n\n¿Instalar?", MB_ICONINFORMATION) != IDYES)
    return 1;

try
{
    StopRunning();
    Extract(dest);
    File.Copy(Environment.ProcessPath!, Path.Combine(dest, "OpticloudSetup.exe"), overwrite: true); // para desinstalar
    var ui = Path.Combine(dest, "Opticloud.UI.exe");
    var agent = Path.Combine(dest, "Opticloud.Agent.exe");
    foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs") })
        Shortcut(Path.Combine(dir, App + ".lnk"), ui, dest);
    RegisterUninstall(ui);

    if (Ask($"{name}, ¿quieres que Opticloud arranque solo al iniciar sesión?\n\nArranca 90 segundos después, con prioridad baja, para no frenar tu PC. Se puede desactivar en Ajustes.", MB_ICONQUESTION) == IDYES)
        AutoStart.Register(agent);

    Process.Start(new ProcessStartInfo(agent) { UseShellExecute = false, WorkingDirectory = dest })?.Dispose();
    Process.Start(new ProcessStartInfo(ui) { UseShellExecute = false, WorkingDirectory = dest })?.Dispose();
    Show($"¡Listo, {name}! Opticloud ya está instalado.\n\nLo tienes en el Escritorio, en el menú Inicio y junto al reloj (bandeja). El buscador se abre con Ctrl+Alt+F.", MB_ICONINFORMATION);
    return 0;
}
catch (Exception ex)
{
    Show("No se pudo completar la instalación:\n\n" + ex.Message, MB_ICONERROR);
    return 2;
}

int Uninstall()
{
    if (Ask($"{name}, ¿desinstalar Opticloud?", MB_ICONQUESTION) != IDYES) return 1;
    var keep = Ask("¿Quieres conservar tu historial y la cuarentena?\n\nSí: se quedan en " + data + " (por si lo reinstalas).\nNo: se borran.\n\n" +
                   "Ojo: si hay archivos en cuarentena, revísalos antes; la carpeta oculta .opticloud-cuarentena de cada disco NO se borra.", MB_ICONQUESTION) == IDYES;
    StopRunning();
    AutoStart.Remove();
    foreach (var lnk in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), App + ".lnk"),
                                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs", App + ".lnk") })
        try { File.Delete(lnk); } catch { }
    Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + App, throwOnMissingSubKey: false);
    if (!keep) try { Directory.Delete(data, recursive: true); } catch { }
    // El propio instalador está dentro de la carpeta: se borra con un cmd que espera a que este proceso termine.
    var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
    foreach (var a in new[] { "/c", "timeout", "/t", "2", "/nobreak", ">nul", "&", "rmdir", "/s", "/q", dest }) psi.ArgumentList.Add(a);
    Process.Start(psi)?.Dispose();
    Show($"Opticloud se desinstaló. ¡Hasta pronto, {name}!", MB_ICONINFORMATION);
    return 0;
}

void Extract(string target)
{
    using var payload = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip");
    if (payload == null) throw new InvalidOperationException("Este instalador no trae la app dentro (falta payload.zip).");
    Directory.CreateDirectory(target);
    using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
    var root = Path.GetFullPath(target).TrimEnd('\\') + "\\";
    foreach (var e in zip.Entries)
    {
        var path = Path.GetFullPath(Path.Combine(target, e.FullName));
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Ruta inválida en el paquete: " + e.FullName); // zip-slip
        if (e.Name.Length == 0) { Directory.CreateDirectory(path); continue; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        e.ExtractToFile(path, overwrite: true);
    }
}

void StopRunning()
{
    foreach (var pn in new[] { "Opticloud.Agent", "Opticloud.UI" })
        foreach (var p in Process.GetProcessesByName(pn))
        {
            try { if (p.MainModule?.FileName?.StartsWith(dest, StringComparison.OrdinalIgnoreCase) == true) { p.Kill(); p.WaitForExit(5000); } } catch { }
            p.Dispose();
        }
}

void Shortcut(string lnk, string target, string workDir)
{
    var t = Type.GetTypeFromProgID("WScript.Shell");
    if (t == null) return;
    dynamic shell = Activator.CreateInstance(t)!;
    try
    {
        dynamic s = shell.CreateShortcut(lnk);
        s.TargetPath = target;
        s.WorkingDirectory = workDir;
        s.IconLocation = target + ",0";
        s.Description = "Opticloud: seguridad, orden y espacio";
        s.Save();
    }
    finally { Marshal.FinalReleaseComObject(shell); }
}

void RegisterUninstall(string icon)
{
    using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + App);
    k.SetValue("DisplayName", App);
    k.SetValue("DisplayVersion", "1.0.0");
    k.SetValue("Publisher", "Opticloud");
    k.SetValue("DisplayIcon", icon);
    k.SetValue("InstallLocation", dest);
    k.SetValue("UninstallString", $"\"{Path.Combine(dest, "OpticloudSetup.exe")}\" /uninstall");
    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    var kb = new DirectoryInfo(dest).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024;
    k.SetValue("EstimatedSize", (int)kb, RegistryValueKind.DWord);
}

int Ask(string text, uint icon) => MessageBoxW(IntPtr.Zero, text, "Opticloud", MB_YESNO | icon);
void Show(string text, uint icon) => MessageBoxW(IntPtr.Zero, text, "Opticloud", MB_OK | icon);

partial class Program
{
    internal const uint MB_OK = 0x0, MB_YESNO = 0x4, MB_ICONERROR = 0x10, MB_ICONQUESTION = 0x20, MB_ICONINFORMATION = 0x40;
    internal const int IDYES = 6;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
