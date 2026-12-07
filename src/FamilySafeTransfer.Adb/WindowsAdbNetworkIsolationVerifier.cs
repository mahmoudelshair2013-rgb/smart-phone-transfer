using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace FamilySafeTransfer.Adb;

internal enum AdbOwnedSocketProtocol
{
    Tcp = 1,
    Udp = 2,
}

internal sealed record AdbOwnedSocket(
    AdbOwnedSocketProtocol Protocol,
    IPAddress LocalAddress,
    int LocalPort,
    IPAddress RemoteAddress,
    int RemotePort,
    bool IsListener,
    int NativeState = 0);

internal static class WindowsAdbNetworkIsolationVerifier
{
    private const int AddressFamilyInet = 2;
    private const int AddressFamilyInet6 = 23;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorNoData = 232;
    private const int MaximumTableBytes = 16 * 1024 * 1024;
    private const int MaximumRows = 4096;
    internal const int MaximumTableReadAttempts = 3;
    private const int TcpStateListen = 2;
    private const int TcpStateEstablished = 5;

    // No probe connection or name lookup is needed to establish listener ownership.
    internal static bool ObserveProcessLoopbackListener(int processId, int expectedServerPort)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ADB network isolation verification requires Windows.");
        }

        if (processId <= 0 || expectedServerPort is <= 0 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(processId));
        }

        List<AdbOwnedSocket> sockets = [];
        sockets.AddRange(ReadTcpTable(AddressFamilyInet, processId));
        sockets.AddRange(ReadTcpTable(AddressFamilyInet6, processId));
        sockets.AddRange(ReadUdpTable(AddressFamilyInet, processId));
        sockets.AddRange(ReadUdpTable(AddressFamilyInet6, processId));
        return ObserveSnapshotLoopbackListener(sockets, expectedServerPort);
    }

    internal static void EnsureSnapshotIsLoopbackOnly(
        IReadOnlyCollection<AdbOwnedSocket> sockets,
        int expectedServerPort)
    {
        if (!ObserveSnapshotLoopbackListener(sockets, expectedServerPort))
            throw new InvalidOperationException("The owned ADB process has no verified loopback listener.");
    }

    internal static bool ObserveSnapshotLoopbackListener(
        IReadOnlyCollection<AdbOwnedSocket> sockets,
        int expectedServerPort)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        if (expectedServerPort is <= 0 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedServerPort));
        }

        bool foundExpectedListener = false;
        HashSet<(int Local, int Remote)>? internalPairs = null;
        foreach (AdbOwnedSocket socket in sockets)
        {
            if (socket.Protocol != AdbOwnedSocketProtocol.Tcp)
            {
                throw new InvalidOperationException("ADB_UNEXPECTED_SOCKET_PROTOCOL");
            }

            if (!IsLoopback(socket.LocalAddress))
            {
                string addressClass = socket.LocalAddress.Equals(IPAddress.Any)
                    || socket.LocalAddress.Equals(IPAddress.IPv6Any)
                    ? "ANY"
                    : "EXTERNAL";
                throw new InvalidOperationException($"ADB_TCP_LOCAL_ADDRESS_{addressClass}");
            }

            if (socket.LocalPort != expectedServerPort)
            {
                // AOSP on Windows emulates socketpair with two established 127.0.0.1
                // connections. The native table was filtered to the daemon PID. Require
                // one exact reverse row, not just a local address or a guessed port.
                if (socket.IsListener || socket.NativeState != TcpStateEstablished
                    || !socket.LocalAddress.Equals(IPAddress.Loopback) || !socket.RemoteAddress.Equals(IPAddress.Loopback)
                    || socket.LocalPort is <= 0 or > IPEndPoint.MaxPort || socket.RemotePort is <= 0 or > IPEndPoint.MaxPort
                    || socket.LocalPort == socket.RemotePort || socket.RemotePort == expectedServerPort
                    || !(internalPairs ??= []).Add((socket.LocalPort, socket.RemotePort)))
                    throw new InvalidOperationException("ADB_UNEXPECTED_SERVER_LOCAL_PORT");
                continue;
            }

            if (socket.IsListener)
            {
                foundExpectedListener = true;
                continue;
            }

            if (!IsLoopback(socket.RemoteAddress)
                || socket.RemotePort is <= 0 or > IPEndPoint.MaxPort)
            {
                string remoteClass = socket.RemoteAddress.Equals(IPAddress.Any)
                    || socket.RemoteAddress.Equals(IPAddress.IPv6Any)
                    ? "ANY"
                    : "EXTERNAL";
                throw new InvalidOperationException($"ADB_TCP_REMOTE_{remoteClass}");
            }
        }

        if (internalPairs is not null)
            foreach ((int local, int remote) in internalPairs)
                if (!internalPairs.Contains((remote, local)))
                    throw new InvalidOperationException("ADB_UNPAIRED_INTERNAL_CONNECTION");

        return foundExpectedListener;
    }

    /// <summary>Reads both exact IPv4 connection orientations from one complete Windows owner snapshot.</summary>
    internal static void RequireFastReciprocalConnection(int appPid, IPEndPoint client, int serverPid, IPEndPoint server)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Fast USB connection ownership requires Windows.");
        FastLoopbackOwnershipProof.ValidateEndpoints(appPid, client, serverPid, server);
        var rows = ReadFastReciprocalRows(static (IntPtr buffer, ref int size) => GetExtendedTcpTable(
            buffer, ref size, order: false, AddressFamilyInet, TcpTableClass.OwnerPidAll, reserved: 0), client.Port, server.Port);
        FastLoopbackOwnershipProof.RequireExactReciprocalTuple(rows, appPid, client, serverPid, server);
    }

    internal static IReadOnlyList<AdbOwnedTcpRow> ReadFastReciprocalRows(NativeTableReader reader, int clientPort, int serverPort)
    {
        // MIB_TCPROW_OWNER_PID: six native DWORDs. Keep the PID of every candidate, not just expected owners.
        using NativeTable table = NativeTable.Read(reader, rowSize: 24);
        return table.ReadRows<AdbOwnedTcpRow>((row, rows) =>
        {
            int local = ReadNetworkPort(row, 8);
            int remote = ReadNetworkPort(row, 16);
            if (!((local == clientPort && remote == serverPort) || (local == serverPort && remote == clientPort))) return;
            int state = Marshal.ReadInt32(row, 0);
            rows.Add(new(Marshal.ReadInt32(row, 20), new(AdbOwnedSocketProtocol.Tcp,
                ReadIpv4(row, 4), local, ReadIpv4(row, 12), remote, state == TcpStateListen, state)));
        });
    }

#if FST_G4_JOURNAL_LAB
    internal static void EnsureOwnedAcceptedFastConnection(int processId, IPEndPoint server, IPEndPoint client)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(client);
        if (processId <= 0 || server.Port <= 0 || client.Port <= 0 || !server.Address.Equals(IPAddress.Loopback)
            || !client.Address.Equals(IPAddress.Loopback))
            throw new InvalidOperationException("FAST_SYNC_CONNECTION_NOT_LOOPBACK");
        if (!ReadTcpTable(AddressFamilyInet, processId).Any(row => row.Protocol == AdbOwnedSocketProtocol.Tcp
            && !row.IsListener && row.NativeState == 5 && row.LocalAddress.Equals(server.Address) && row.LocalPort == server.Port
            && row.RemoteAddress.Equals(client.Address) && row.RemotePort == client.Port))
            throw new InvalidOperationException("FAST_SYNC_ACCEPTED_CONNECTION_OWNERSHIP_UNCONFIRMED");
    }
#endif

    internal static IReadOnlyList<AdbOwnedSocket> ReadTcpTable(int addressFamily, int processId)
    {
        int rowSize = addressFamily == AddressFamilyInet ? 24 : 56;
        using NativeTable table = NativeTable.Read(
            (IntPtr buffer, ref int size) => GetExtendedTcpTable(
                buffer,
                ref size,
                order: false,
                addressFamily,
                TcpTableClass.OwnerPidAll,
                reserved: 0), rowSize);
        if (table.IsEmpty)
        {
            return [];
        }

        return table.ReadRows((row, sockets) =>
        {
            int ownerOffset = addressFamily == AddressFamilyInet ? 20 : 52;
            if (Marshal.ReadInt32(row, ownerOffset) != processId) return;
            int state;
            IPAddress localAddress;
            int localPort;
            IPAddress remoteAddress;
            int remotePort;
            if (addressFamily == AddressFamilyInet)
            {
                state = Marshal.ReadInt32(row, 0);
                localAddress = ReadIpv4(row, 4);
                localPort = ReadNetworkPort(row, 8);
                remoteAddress = ReadIpv4(row, 12);
                remotePort = ReadNetworkPort(row, 16);
            }
            else
            {
                localAddress = ReadIpv6(row, 0, Marshal.ReadInt32(row, 16));
                localPort = ReadNetworkPort(row, 20);
                remoteAddress = ReadIpv6(row, 24, Marshal.ReadInt32(row, 40));
                remotePort = ReadNetworkPort(row, 44);
                state = Marshal.ReadInt32(row, 48);
            }

            sockets.Add(new AdbOwnedSocket(AdbOwnedSocketProtocol.Tcp, localAddress, localPort, remoteAddress,
                remotePort, state == TcpStateListen, state));
        });
    }

    private static IReadOnlyList<AdbOwnedSocket> ReadUdpTable(int addressFamily, int processId)
    {
        int rowSize = addressFamily == AddressFamilyInet ? 12 : 28;
        using NativeTable table = NativeTable.Read(
            (IntPtr buffer, ref int size) => GetExtendedUdpTable(
                buffer,
                ref size,
                order: false,
                addressFamily,
                UdpTableClass.OwnerPid,
                reserved: 0), rowSize);
        if (table.IsEmpty)
        {
            return [];
        }

        return table.ReadRows((row, sockets) =>
        {
            int ownerOffset = addressFamily == AddressFamilyInet ? 8 : 24;
            if (Marshal.ReadInt32(row, ownerOffset) != processId) return;
            IPAddress localAddress;
            int localPort;
            if (addressFamily == AddressFamilyInet)
            {
                localAddress = ReadIpv4(row, 0);
                localPort = ReadNetworkPort(row, 4);
            }
            else
            {
                localAddress = ReadIpv6(row, 0, Marshal.ReadInt32(row, 16));
                localPort = ReadNetworkPort(row, 20);
            }

            sockets.Add(new AdbOwnedSocket(AdbOwnedSocketProtocol.Udp, localAddress, localPort, IPAddress.None, 0,
                IsListener: false));
        });
    }

    private static IPAddress ReadIpv4(IntPtr row, int offset)
    {
        byte[] bytes = BitConverter.GetBytes(Marshal.ReadInt32(row, offset));
        return new IPAddress(bytes);
    }

    private static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address)
        || (address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4()));

    private static IPAddress ReadIpv6(IntPtr row, int offset, int scopeId)
    {
        byte[] bytes = new byte[16];
        Marshal.Copy(IntPtr.Add(row, offset), bytes, 0, bytes.Length);
        return new IPAddress(bytes, unchecked((uint)scopeId));
    }

    private static int ReadNetworkPort(IntPtr row, int offset)
    {
        uint value = unchecked((uint)Marshal.ReadInt32(row, offset));
        return (int)(((value & 0xFFU) << 8) | ((value >> 8) & 0xFFU));
    }

    internal delegate int NativeTableReader(IntPtr buffer, ref int size);

    internal sealed class NativeTable : IDisposable
    {
        private IntPtr _buffer;
        private readonly int _rowSize;
        private readonly int _count;

        private NativeTable(IntPtr buffer, int rowSize, int count)
        {
            _buffer = buffer;
            _rowSize = rowSize;
            _count = count;
        }

        internal bool IsEmpty => _count == 0;

        internal static NativeTable Read(NativeTableReader reader, int rowSize)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowSize);
            int size = 0;
            int result = reader(IntPtr.Zero, ref size);
            if (result == ErrorNoData)
                return new NativeTable(IntPtr.Zero, rowSize, 0);

            if (result != ErrorInsufficientBuffer)
                throw new Win32Exception(result, "Windows refused the owned network endpoint query.");

            // Only a strictly larger, bounded size on ERROR_INSUFFICIENT_BUFFER may be retried.
            // No partial result, invalid endpoint, or rejected policy snapshot is ever accepted.
            for (int attempt = 0; attempt < MaximumTableReadAttempts; attempt++)
            {
                int capacity = size;
                if (capacity is < sizeof(int) or > MaximumTableBytes)
                    throw new InvalidDataException("ADB_ENDPOINT_TABLE_SIZE_UNCONFIRMED");
                IntPtr buffer = Marshal.AllocHGlobal(capacity);
                try
                {
                    Marshal.WriteInt32(buffer, -1);
                    result = reader(buffer, ref size);
                    if (result == ErrorNoData) return new NativeTable(IntPtr.Zero, rowSize, 0);
                    if (result == ErrorInsufficientBuffer)
                    {
                        if (size <= capacity || size > MaximumTableBytes)
                            throw new InvalidDataException("ADB_ENDPOINT_TABLE_GROWTH_UNCONFIRMED");
                        continue;
                    }
                    if (result != 0) throw new Win32Exception(result, "Windows failed the owned network endpoint query.");
                    if (size < sizeof(int) || size > capacity)
                        throw new InvalidDataException("ADB_ENDPOINT_TABLE_BYTE_COUNT_UNCONFIRMED");
                    int count = Marshal.ReadInt32(buffer);
                    if (count is < 0 or > MaximumRows || count > (size - sizeof(int)) / rowSize)
                        throw new InvalidDataException("ADB_ENDPOINT_TABLE_ROW_COUNT_UNCONFIRMED");

                    NativeTable table = new(buffer, rowSize, count);
                    buffer = IntPtr.Zero; // Transfer exactly one allocation to the table.
                    return table;
                }
                finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
            }
            throw new Win32Exception(ErrorInsufficientBuffer, "ADB_ENDPOINT_TABLE_GROWTH_LIMIT");
        }

        internal IReadOnlyList<AdbOwnedSocket> ReadRows(Action<IntPtr, List<AdbOwnedSocket>> readRow) =>
            ReadRows<AdbOwnedSocket>(readRow);

        internal IReadOnlyList<T> ReadRows<T>(Action<IntPtr, List<T>> readRow)
        {
            if (IsEmpty) return [];
            ObjectDisposedException.ThrowIf(_buffer == IntPtr.Zero, this);
            List<T> sockets = [];
            IntPtr firstRow = IntPtr.Add(_buffer, sizeof(int));
            for (int index = 0; index < _count; index++)
            {
                readRow(IntPtr.Add(firstRow, checked(index * _rowSize)), sockets);
            }

            return sockets;
        }

        public void Dispose()
        {
            IntPtr buffer = Interlocked.Exchange(ref _buffer, IntPtr.Zero);
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    private enum TcpTableClass
    {
        OwnerPidAll = 5,
    }

    private enum UdpTableClass
    {
        OwnerPid = 1,
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int GetExtendedTcpTable(
        IntPtr table,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily,
        TcpTableClass tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int GetExtendedUdpTable(
        IntPtr table,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily,
        UdpTableClass tableClass,
        uint reserved);
}
