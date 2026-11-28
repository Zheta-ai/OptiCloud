using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Opticloud.Security.Native;

/// <summary>
/// Uso de GPU por proceso con el contador "\GPU Engine(*)\Utilization Percentage" (PDH, nombre en inglés
/// para que funcione con Windows en español). Sin admin. Suma 3D + Compute por PID.
/// </summary>
public sealed class GpuSampler : IDisposable
{
    private IntPtr _query;
    private IntPtr _counter;
    public bool Available { get; }
    public string? Error { get; }

    public GpuSampler()
    {
        if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) { Error = "PdhOpenQuery falló"; return; }
        var st = PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counter);
        if (st != 0) { Error = $"Contador de GPU no disponible (0x{st:X8})"; return; }
        PdhCollectQueryData(_query); // primera lectura: base para la siguiente
        Available = true;
    }

    /// <summary>% de GPU (3D + Compute) por PID desde la última llamada.</summary>
    public Dictionary<int, double> Sample()
    {
        var result = new Dictionary<int, double>();
        if (!Available) return result;
        if (PdhCollectQueryData(_query) != 0) return result;
        uint size = 0, count = 0;
        var st = PdhGetFormattedCounterArrayW(_counter, PDH_FMT_DOUBLE, ref size, ref count, IntPtr.Zero);
        if (st != PDH_MORE_DATA || size == 0) return result;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(_counter, PDH_FMT_DOUBLE, ref size, ref count, buf) != 0) return result;
            var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(buf + i * itemSize);
                var name = Marshal.PtrToStringUni(item.szName) ?? "";
                // pid_1234_luid_0x..._phys_0_eng_0_engtype_3D
                var m = Regex.Match(name, @"pid_(\d+)_.*engtype_(3D|Compute\w*)", RegexOptions.IgnoreCase);
                if (!m.Success || item.FmtValue.CStatus != 0) continue;
                var pid = int.Parse(m.Groups[1].Value);
                result[pid] = result.GetValueOrDefault(pid) + item.FmtValue.doubleValue;
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return result;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }

    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE { public uint CStatus; public double doubleValue; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_W { public IntPtr szName; public PDH_FMT_COUNTERVALUE FmtValue; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr items);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
}
