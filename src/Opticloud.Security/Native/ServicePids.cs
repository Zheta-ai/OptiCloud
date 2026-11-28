using System.Runtime.InteropServices;
using Microsoft.Win32;
using Opticloud.Security.Collectors;

namespace Opticloud.Security.Native;

/// <summary>
/// PID → servicio(s) y su ejecutable, sin admin (EnumServicesStatusEx solo pide permiso de enumerar).
/// Sirve para saber qué servicio de SYSTEM está detrás de un puerto abierto.
/// </summary>
public static class ServicePids
{
    public static Dictionary<int, (string Names, string? ImagePath)> Map()
    {
        var result = new Dictionary<int, (string, string?)>();
        var scm = OpenSCManagerW(null, null, SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return result;
        try
        {
            uint needed = 0, count = 0, resume = 0;
            EnumServicesStatusExW(scm, 0, SERVICE_WIN32, SERVICE_ACTIVE, IntPtr.Zero, 0, ref needed, ref count, ref resume, null);
            if (needed == 0) return result;
            var buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                resume = 0;
                if (!EnumServicesStatusExW(scm, 0, SERVICE_WIN32, SERVICE_ACTIVE, buf, needed, ref needed, ref count, ref resume, null)) return result;
                var size = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();
                var byPid = new Dictionary<int, List<string>>();
                for (int i = 0; i < count; i++)
                {
                    var e = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(buf + i * size);
                    var pid = (int)e.ServiceStatusProcess.dwProcessId;
                    if (pid <= 0) continue;
                    var name = Marshal.PtrToStringUni(e.lpServiceName) ?? "?";
                    if (!byPid.TryGetValue(pid, out var l)) byPid[pid] = l = [];
                    l.Add(name);
                }
                using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
                foreach (var (pid, names) in byPid)
                {
                    string? image = null;
                    try
                    {
                        using var k = root?.OpenSubKey(names[0]);
                        image = CommandPath.ExtractExe(k?.GetValue("ImagePath")?.ToString());
                    }
                    catch { }
                    result[pid] = (string.Join(", ", names), image);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(scm); }
        return result;
    }

    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004, SERVICE_WIN32 = 0x30, SERVICE_ACTIVE = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESSW
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? db, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusExW(IntPtr scm, int infoLevel, uint type, uint state, IntPtr buf, uint bufSize,
        ref uint needed, ref uint returned, ref uint resume, string? group);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr h);
}
