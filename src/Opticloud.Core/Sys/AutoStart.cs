using System.Security;
using System.Security.Principal;

namespace Opticloud.Core.Sys;

/// <summary>
/// Arranque automático con una tarea programada de TU usuario (sin admin):
/// al iniciar sesión, con 90 s de retraso, prioridad baja, sin límite de tiempo y reinicio si falla.
/// Se crea solo con permiso de Seba y se puede desactivar desde Ajustes.
/// </summary>
public static class AutoStart
{
    public const string TaskName = "Opticloud";

    public static string BuildTaskXml(string agentExe, int delaySeconds, string userSid)
    {
        static string X(string s) => SecurityElement.Escape(s)!;
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>Opticloud</Author>
                <Description>Arranca Opticloud (bandeja) al iniciar sesión, con retraso para no frenar el arranque.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{X(userSid)}</UserId>
                  <Delay>PT{delaySeconds}S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{X(userSid)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <RestartOnFailure><Interval>PT5M</Interval><Count>3</Count></RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{X(agentExe)}</Command>
                  <WorkingDirectory>{X(Path.GetDirectoryName(agentExe)!)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static dynamic Service()
    {
        var t = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Programador de tareas no disponible");
        dynamic svc = Activator.CreateInstance(t)!;
        svc.Connect();
        return svc;
    }

    /// <summary>Estado actual: null si no existe; true/false si existe y está habilitada o no.</summary>
    public static bool? Status()
    {
        try { dynamic task = Service().GetFolder(@"\").GetTask(TaskName); return (bool)task.Enabled; }
        catch { return null; }
    }

    public static string? RegisteredCommand()
    {
        try
        {
            dynamic task = Service().GetFolder(@"\").GetTask(TaskName);
            foreach (dynamic a in task.Definition.Actions) return (string)a.Path;
        }
        catch { }
        return null;
    }

    public static void Register(string agentExe, int delaySeconds = 90)
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        const int TASK_CREATE_OR_UPDATE = 6, TASK_LOGON_INTERACTIVE_TOKEN = 3;
        Service().GetFolder(@"\").RegisterTask(TaskName, BuildTaskXml(agentExe, delaySeconds, sid), TASK_CREATE_OR_UPDATE, null, null, TASK_LOGON_INTERACTIVE_TOKEN, null);
    }

    public static void SetEnabled(bool enabled)
    {
        dynamic task = Service().GetFolder(@"\").GetTask(TaskName);
        task.Enabled = enabled;
    }

    public static void Remove()
    {
        try { Service().GetFolder(@"\").DeleteTask(TaskName, 0); } catch { }
    }
}
