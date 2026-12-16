using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace SshJobs.Features.Server;

/// <summary>
/// Владелец слушающего TCP-порта по таблицам ядра. Нужен, чтобы при занятом порте сказать,
/// кто именно его держит: netstat/PowerShell не запускаем — они добавляют секунды к старту.
/// </summary>
internal static class PortOwner
{
    public sealed record Owner(int Pid, string Name);

    public static Owner? Find(int port)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var pid = FindPid(port);
        if (pid is not > 0)
        {
            return null;
        }

        return new Owner(pid.Value, ProcessName(pid.Value));
    }

    private static int? FindPid(int port) => FindPidV4(port) ?? FindPidV6(port);

    private static int? FindPidV4(int port)
    {
        var table = ReadTable(AfInet, TcpTableOwnerPidListener);
        if (table is null)
        {
            return null;
        }

        try
        {
            var count = Marshal.ReadInt32(table.Value.Buffer);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(IntPtr.Add(table.Value.Rows, i * rowSize));
                if (LocalPort(row.LocalPort) == port)
                {
                    return (int)row.OwningPid;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(table.Value.Buffer);
        }

        return null;
    }

    private static int? FindPidV6(int port)
    {
        var table = ReadTable(AfInet6, TcpTableOwnerPidListener);
        if (table is null)
        {
            return null;
        }

        try
        {
            var count = Marshal.ReadInt32(table.Value.Buffer);
            var rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(IntPtr.Add(table.Value.Rows, i * rowSize));
                if (LocalPort(row.LocalPort) == port)
                {
                    return (int)row.OwningPid;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(table.Value.Buffer);
        }

        return null;
    }

    /// <summary>Порт в таблице — в network byte order в младших 16 битах DWORD.</summary>
    private static int LocalPort(uint value)
        => (ushort)IPAddress.NetworkToHostOrder((short)(value & 0xFFFF));

    private static (IntPtr Buffer, IntPtr Rows)? ReadTable(int family, int tableClass)
    {
        var size = 0;
        var rc = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, tableClass, 0);
        if (rc != ErrorInsufficientBuffer || size <= 0)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(size);
        rc = GetExtendedTcpTable(buffer, ref size, false, family, tableClass, 0);
        if (rc != 0)
        {
            Marshal.FreeHGlobal(buffer);
            return null;
        }

        return (buffer, IntPtr.Add(buffer, sizeof(int)));
    }

    private static string ProcessName(int pid)
    {
        try
        {
            return Process.GetProcessById(pid).ProcessName;
        }
        catch
        {
            // Процесс уже завершился или доступ к нему закрыт — pid всё равно полезен.
            return "unknown";
        }
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const uint ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }
}
