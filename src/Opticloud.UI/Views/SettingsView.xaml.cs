using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Opticloud.Core.Config;
using Opticloud.Core.Sys;
using Opticloud.Security;

namespace Opticloud.UI.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        var c = Services.Config;
        Hotkey.Text = c.Indice.AtajoBusqueda;
        Learning.IsChecked = c.General.ModoAprendizaje;
        Weekly.IsChecked = c.General.ResumenSemanal;
        QDays.Text = c.Cuarentena.Dias.ToString();
        UseBin.IsChecked = c.Cuarentena.UsarPapelera;
        AudioDest.Text = c.Orden.DestinoAudio;
        Semester.Text = c.Orden.SemestreActual;
        Watched.Text = string.Join(Environment.NewLine, c.Indice.CarpetasVigiladas);
        QuietProcs.Text = string.Join(Environment.NewLine, c.ModoSilencio.Procesos);
        LoadTrust();
        LoadAutoStart();
    }

    private void LoadTrust() => Trust.ItemsSource = new SecurityStore(Services.Db).LoadTrust().OrderBy(t => t.Kind).ThenBy(t => t.Value).ToList();

    private void Save(object s, RoutedEventArgs e)
    {
        var c = Services.Config;
        if (!int.TryParse(QDays.Text, out var days)) { SaveStatus.Text = "Días de cuarentena: escribe un número."; return; }
        c.Indice.AtajoBusqueda = Hotkey.Text.Trim();
        c.General.ModoAprendizaje = Learning.IsChecked == true;
        c.General.ResumenSemanal = Weekly.IsChecked == true;
        c.Cuarentena.Dias = days;
        c.Cuarentena.UsarPapelera = UseBin.IsChecked == true;
        c.Orden.DestinoAudio = AudioDest.Text.Trim();
        c.Orden.SemestreActual = Semester.Text.Trim();
        c.Indice.CarpetasVigiladas = Lines(Watched.Text);
        c.ModoSilencio.Procesos = Lines(QuietProcs.Text);
        var problems = ConfigLoader.Validate(c);
        if (problems.Count > 0) { SaveStatus.Text = string.Join("; ", problems); Services.ReloadConfig(); return; }
        // Copia de seguridad del archivo anterior (por si tenía comentarios hechos a mano).
        if (File.Exists(Services.ConfigPath)) File.Copy(Services.ConfigPath, Services.ConfigPath + ".anterior", overwrite: true);
        File.WriteAllText(Services.ConfigPath, "# Configuración de Opticloud (guardada desde Ajustes).\n" + ConfigLoader.Serialize(c));
        Services.ReloadConfig();
        SaveStatus.Text = "Guardado. El agente lo recarga solo; las carpetas vigiladas nuevas se aplican al reiniciar Opticloud.";
    }

    private static List<string> Lines(string t) => t.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void OpenConfig(object s, RoutedEventArgs e) => Services.OpenWithShell(Services.ConfigPath);
    private void OpenData(object s, RoutedEventArgs e) => Services.OpenWithShell(Services.DataDir);

    private void TrustFile(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Elige el archivo en el que confías (p. ej. un plugin VST sin firma)", Filter = "Ejecutables y plugins|*.exe;*.dll;*.vst3;*.clap|Todos|*.*" };
        if (dlg.ShowDialog() != true) return;
        string hash;
        using (var fs = File.OpenRead(dlg.FileName)) hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
        var store = new SecurityStore(Services.Db);
        foreach (var scope in new[] { TrustScope.Firma, TrustScope.Ubicacion, TrustScope.Red, TrustScope.Recursos })
            store.AddTrust(new TrustEntry("sha256", hash, scope, Path.GetFileName(dlg.FileName)));
        Services.BumpTrust();
        LoadTrust();
    }

    private void RemoveTrust(object s, RoutedEventArgs e)
    {
        if (Trust.SelectedItem is not TrustEntry t) return;
        new SecurityStore(Services.Db).RemoveTrust(t);
        Services.BumpTrust();
        LoadTrust();
    }

    // ---------------- Arranque automático ----------------

    private void LoadAutoStart()
    {
        var st = AutoStart.Status();
        var cmd = AutoStart.RegisteredCommand();
        AutoStatus.Text = st switch
        {
            null => "No está configurado. Al activarlo se crea una tarea programada de tu usuario (sin admin) que abre Opticloud 90 s después de iniciar sesión, con prioridad baja.",
            true => $"Activo: Opticloud arranca 90 s después de iniciar sesión. ({cmd})",
            false => $"Desactivado (la tarea existe pero no corre). ({cmd})",
        };
        AutoOn.IsEnabled = st != true;
        AutoOff.IsEnabled = st == true;
    }

    private void AutoEnable(object s, RoutedEventArgs e)
    {
        var agent = Path.Combine(AppContext.BaseDirectory, "Opticloud.Agent.exe");
        if (!File.Exists(agent)) { AutoStatus.Text = "No encuentro Opticloud.Agent.exe junto a la interfaz."; return; }
        if (MessageBox.Show(Window.GetWindow(this),
                $"Se creará la tarea programada \"{AutoStart.TaskName}\" de tu usuario:\n\n• Al iniciar sesión, con 90 s de retraso\n• Sin permisos de administrador\n• Prioridad baja\n• Ejecuta: {agent}\n\nSe puede desactivar aquí mismo. ¿Crear?",
                "Arranque automático", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            if (AutoStart.Status() == null) AutoStart.Register(agent);
            else AutoStart.SetEnabled(true);
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "No se pudo", MessageBoxButton.OK, MessageBoxImage.Error); }
        LoadAutoStart();
    }

    private void AutoDisable(object s, RoutedEventArgs e)
    {
        try { AutoStart.SetEnabled(false); }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message); }
        LoadAutoStart();
    }
}
