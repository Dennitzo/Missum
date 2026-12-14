using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Missum.App.Services;

/// <summary>The processes that listen on a local TCP port (IPv4 and IPv6), read from the system's listener table.</summary>
internal static partial class LocalPortOwners
{
    private const int AddressFamilyInterNetwork = 2;
    private const int AddressFamilyInterNetworkV6 = 23;
    private const int OwnerProcessListener = 3; // TCP_TABLE_OWNER_PID_LISTENER
    private const uint InsufficientBuffer = 122;

    /// <summary>Process ids listening on <paramref name="port"/>; empty when nothing listens there or the table cannot be read.</summary>
    public static IReadOnlyCollection<int> Listening(int port)
    {
        var owners = new HashSet<int>();
        // Row sizes of MIB_TCPROW_OWNER_PID (24 bytes, port at 8, owner at 20) and MIB_TCP6ROW_OWNER_PID (56, 20, 52).
        Read(AddressFamilyInterNetwork, 24, 8, 20, port, owners);
        Read(AddressFamilyInterNetworkV6, 56, 20, 52, port, owners);
        return owners;
    }

    private static void Read(int family, int rowSize, int portOffset, int ownerOffset, int port, HashSet<int> owners)
    {
        var size = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(Math.Max(size, 4));
            try
            {
                var status = GetExtendedTcpTable(buffer, ref size, false, family, OwnerProcessListener, 0);
                if (status == InsufficientBuffer) continue;
                if (status != 0) return;
                var count = Marshal.ReadInt32(buffer);
                for (var index = 0; index < count; index++)
                {
                    var row = buffer + 4 + index * rowSize;
                    // The port is stored in network byte order in the low two bytes of a DWORD.
                    var local = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(row, portOffset));
                    if (local == port) owners.Add(Marshal.ReadInt32(row, ownerOffset));
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort,
        int addressFamily, int tableClass, uint reserved);
}
