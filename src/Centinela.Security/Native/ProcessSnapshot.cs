using System.Runtime.InteropServices;

namespace Centinela.Security.Native;

public sealed record ProcInfo(
    int Pid, int ParentPid, string Name, string? Path, string? CommandLine,
    DateTime? CreatedUtc, TimeSpan? CpuTime, bool Accessible);

/// <summary>
/// Foto de los procesos sin WMI ni admin: Toolhelp32 (pid, padre, nombre) + consulta limitada
/// (ruta, línea de comando, hora de creación, CPU). Los procesos protegidos o de otros usuarios
/// salen con Accessible=false: se cuentan y se reportan, no se inventan datos.
/// </summary>
public static class ProcessSnapshot
{
    public static List<ProcInfo> Take(bool withCommandLine = true)
    {
        var list = new List<ProcInfo>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == new IntPtr(-1)) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref e)) return list;
            do
            {
                var pid = (int)e.th32ProcessID;
                string? path = null, cmd = null; DateTime? created = null; TimeSpan? cpu = null; bool ok = false;
                if (pid > 4)
                {
                    var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
                    if (h != IntPtr.Zero)
                    {
                        try
                        {
                            path = QueryPath(h);
                            if (withCommandLine) cmd = QueryCommandLine(h);
                            if (GetProcessTimes(h, out var c, out _, out var k, out var u))
                            {
                                created = DateTime.FromFileTimeUtc(c);
                                cpu = TimeSpan.FromTicks(k + u);
                            }
                            ok = path != null;
                        }
                        finally { CloseHandle(h); }
                    }
                }
                list.Add(new ProcInfo(pid, (int)e.th32ParentProcessID, e.szExeFile, path, cmd, created, cpu, ok));
            } while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    private static string? QueryPath(IntPtr h)
    {
        var buf = new char[32768];
        uint size = (uint)buf.Length;
        return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, (int)size) : null;
    }

    private static string? QueryCommandLine(IntPtr h)
    {
        // ProcessCommandLineInformation (60): UNICODE_STRING seguido de los datos. Funciona con acceso limitado (Win 8.1+).
        int len = 4096;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                int st = NtQueryInformationProcess(h, 60, buf, len, out var ret);
                if (st == unchecked((int)0xC0000004) || st == unchecked((int)0x80000005)) { len = Math.Max(ret, len * 2); continue; }
                if (st != 0) return null;
                var length = (ushort)Marshal.ReadInt16(buf);
                var ptr = Marshal.ReadIntPtr(buf, IntPtr.Size); // UNICODE_STRING { USHORT Length; USHORT Max; [pad]; PWSTR Buffer }
                return length == 0 || ptr == IntPtr.Zero ? "" : Marshal.PtrToStringUni(ptr, length / 2);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return null;
    }

    private const uint TH32CS_SNAPPROCESS = 0x2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, char[] buf, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr info, int len, out int retLen);
}
