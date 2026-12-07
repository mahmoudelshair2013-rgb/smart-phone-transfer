using System.Net;

namespace FamilySafeTransfer.Adb;

internal readonly record struct AdbOwnedTcpRow(int ProcessId, AdbOwnedSocket Socket);

/// <summary>
/// Checks an already-captured TCP owner table for one exact reciprocal Fast connection.
/// This does not observe a process, open a socket, or prove a USB lease.
/// </summary>
internal static class FastLoopbackOwnershipProof
{
    private const int TcpStateEstablished = 5;
    private const string EndpointsUnconfirmed = "FAST_SYNC_CONNECTION_ENDPOINTS_UNCONFIRMED";
    private const string OwnershipUnconfirmed = "FAST_SYNC_CONNECTION_OWNERSHIP_UNCONFIRMED";

    internal static void RequireExactReciprocalTuple(IReadOnlyCollection<AdbOwnedTcpRow> snapshot,
        int appPid, IPEndPoint client, int serverPid, IPEndPoint server)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateEndpoints(appPid, client, serverPid, server);
        int clientPort = client.Port;
        int serverPort = server.Port;

        bool sawClient = false, sawServer = false;
        foreach (AdbOwnedTcpRow row in snapshot)
        {
            AdbOwnedSocket socket = row.Socket ?? throw new InvalidOperationException(OwnershipUnconfirmed);
            // Other connections are outside this proof. Do not replace the private server's isolation monitor.
            if (!IPAddress.Loopback.Equals(socket.LocalAddress) || !IPAddress.Loopback.Equals(socket.RemoteAddress))
                continue;
            bool clientDirection = socket.LocalPort == clientPort && socket.RemotePort == serverPort;
            bool serverDirection = socket.LocalPort == serverPort && socket.RemotePort == clientPort;
            if (!clientDirection && !serverDirection) continue;

            if (socket.Protocol != AdbOwnedSocketProtocol.Tcp || socket.IsListener || socket.NativeState != TcpStateEstablished
                || (clientDirection ? row.ProcessId != appPid || sawClient : row.ProcessId != serverPid || sawServer))
                throw new InvalidOperationException(OwnershipUnconfirmed);

            if (clientDirection) sawClient = true;
            else sawServer = true;
        }

        if (!sawClient || !sawServer) throw new InvalidOperationException(OwnershipUnconfirmed);
    }

    internal static void ValidateEndpoints(int appPid, IPEndPoint client, int serverPid, IPEndPoint server)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(server);
        if (appPid <= 0 || serverPid <= 0 || appPid == serverPid
            || client.Port == 0 || server.Port == 0 || client.Port == server.Port
            || !IPAddress.Loopback.Equals(client.Address) || !IPAddress.Loopback.Equals(server.Address))
            throw new InvalidOperationException(EndpointsUnconfirmed);
    }
}
