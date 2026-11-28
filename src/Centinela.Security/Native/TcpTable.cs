using System.Net;
using System.Runtime.InteropServices;

namespace Centinela.Security.Native;

public enum TcpState { Closed = 1, Listen = 2, SynSent = 3, SynRcvd = 4, Established = 5, FinWait1 = 6, FinWait2 = 7, CloseWait = 8, Closing = 9, LastAck = 10, TimeWait = 11, DeleteTcb = 12 }

public sealed record Connection(string Proto, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort, TcpState State, int Pid);

/// <summary>Tablas TCP/UDP con PID del dueño (GetExtendedTcpTable/UdpTable), sin admin.</summary>
public static class ConnectionTable
{
    public static List<Connection> Take()
    {
        var list = new List<Connection>();
        ReadTcp(2 /* AF_INET */, list);
        ReadTcp(23 /* AF_INET6 */, list);
        ReadUdp(2, list);
        ReadUdp(23, list);
        return list;
    }

    public static bool IsLoopback(IPAddress a) => IPAddress.IsLoopback(a);
    public static bool IsAny(IPAddress a) => a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any);

    public static bool IsPrivateOrLocal(IPAddress a)
    {
        if (IPAddress.IsLoopback(a) || IsAny(a)) return true;
        if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6UniqueLocal) return true;
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4(); else return false;
        }
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    private static void ReadTcp(int af, List<Connection> list)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, 5 /* TCP_TABLE_OWNER_PID_ALL */, 0);
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, af, 5, 0) != 0) return;
            int n = Marshal.ReadInt32(buf);
            var row = buf + 4;
            for (int i = 0; i < n; i++)
            {
                if (af == 2)
                {
                    // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid (6 x DWORD)
                    var state = (TcpState)Marshal.ReadInt32(row);
                    var la = new IPAddress((uint)Marshal.ReadInt32(row, 4));
                    var lp = Port(Marshal.ReadInt32(row, 8));
                    var ra = new IPAddress((uint)Marshal.ReadInt32(row, 12));
                    var rp = Port(Marshal.ReadInt32(row, 16));
                    var pid = Marshal.ReadInt32(row, 20);
                    list.Add(new Connection("TCP", la, lp, ra, rp, state, pid));
                    row += 24;
                }
                else
                {
                    // MIB_TCP6ROW_OWNER_PID: localAddr[16], localScope, localPort, remoteAddr[16], remoteScope, remotePort, state, pid
                    var la = new IPAddress(Bytes(row, 16));
                    var lp = Port(Marshal.ReadInt32(row, 20));
                    var ra = new IPAddress(Bytes(row + 24, 16));
                    var rp = Port(Marshal.ReadInt32(row, 44));
                    var state = (TcpState)Marshal.ReadInt32(row, 48);
                    var pid = Marshal.ReadInt32(row, 52);
                    list.Add(new Connection("TCP", la, lp, ra, rp, state, pid));
                    row += 56;
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void ReadUdp(int af, List<Connection> list)
    {
        int size = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, 1 /* UDP_TABLE_OWNER_PID */, 0);
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, af, 1, 0) != 0) return;
            int n = Marshal.ReadInt32(buf);
            var row = buf + 4;
            for (int i = 0; i < n; i++)
            {
                if (af == 2)
                {
                    var la = new IPAddress((uint)Marshal.ReadInt32(row));
                    var lp = Port(Marshal.ReadInt32(row, 4));
                    var pid = Marshal.ReadInt32(row, 8);
                    list.Add(new Connection("UDP", la, lp, IPAddress.Any, 0, TcpState.Listen, pid));
                    row += 12;
                }
                else
                {
                    var la = new IPAddress(Bytes(row, 16));
                    var lp = Port(Marshal.ReadInt32(row, 20));
                    var pid = Marshal.ReadInt32(row, 24);
                    list.Add(new Connection("UDP", la, lp, IPAddress.IPv6Any, 0, TcpState.Listen, pid));
                    row += 28;
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static int Port(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

    private static byte[] Bytes(IntPtr p, int n) { var b = new byte[n]; Marshal.Copy(p, b, 0, n); return b; }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);
}
