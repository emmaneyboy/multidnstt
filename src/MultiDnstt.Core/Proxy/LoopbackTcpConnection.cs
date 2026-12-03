using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MultiDnstt.Core.Proxy;

internal static class LoopbackTcpConnection
{
    private static readonly uint Loopback = BitConverter.ToUInt32(IPAddress.Loopback.GetAddressBytes());

    internal static bool IsOwnedBy(int sourcePort, int listenPort, int processId)
    {
        const uint insufficientBuffer = 122;
        const int ownerPidConnections = 4;
        var source = BinaryPrimitives.ReverseEndianness((ushort)sourcePort);
        var destination = BinaryPrimitives.ReverseEndianness((ushort)listenPort);
        var size = 0;
        byte[]? buffer = null;

        // The table can grow between the size query and the read.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = GetExtendedTcpTable(buffer, ref size, false, (int)AddressFamily.InterNetwork, ownerPidConnections, 0);
            if (result == insufficientBuffer)
            {
                buffer = new byte[size];
                continue;
            }

            if (result != 0 || buffer is null || buffer.Length < sizeof(int))
            {
                return false;
            }

            var count = BinaryPrimitives.ReadInt32LittleEndian(buffer);
            var rows = MemoryMarshal.Cast<byte, TcpRow>(buffer.AsSpan(sizeof(int)));
            if ((uint)count > (uint)rows.Length)
            {
                return false;
            }

            foreach (var row in rows[..count])
            {
                if (row.ProcessId == processId && row.LocalAddress == Loopback && row.RemoteAddress == Loopback &&
                    (ushort)row.LocalPort == source && (ushort)row.RemotePort == destination)
                {
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public int ProcessId;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort,
        int addressFamily, int tableClass, uint reserved);
}
