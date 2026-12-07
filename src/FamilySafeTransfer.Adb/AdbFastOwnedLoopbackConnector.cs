using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Adb;

/// <summary>Opens only the assigned private listener. This never sends ADB commands or discovers another server.</summary>
internal static class AdbFastOwnedLoopbackConnector
{
    internal static async ValueTask<Stream> OpenAsync(AdbPrivateServer server, FastDownloadAdmission admission,
        Func<Guid?> currentLease, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(currentLease);
        if (!server.MatchesBoundUsbSerial(admission.Device.Serial))
            throw new AdbTransportException("FAST_CONNECTOR_SERVER_NOT_BOUND");

        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token, server.IsolationBlockedToken);
        return await OpenWithProofAsync(server.OwnedProcessId, server.Endpoint.Port, RequireBoundOwner,
            exception => server.BlockAndCloseOwnedJob(AdbPrivateServer.ClassifyEndpointFailure(exception)), opening.Token).ConfigureAwait(false);

        void RequireBoundOwner()
        {
            if (currentLease() != admission.LeaseGeneration) throw new AdbTransportException("FAST_CONNECTOR_LEASE_NOT_CURRENT");
            server.EnsureAvailable();
        }
    }

    // Isolated connector core. The ordinary entry point above, not a caller-supplied host or port in the UI,
    // derives these inputs from the live private server and the current manager-issued operation.
    internal static async ValueTask<Stream> OpenWithProofAsync(int serverPid, int assignedPort, Action requireOwner,
        Action<Exception> refuseOwnership, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(requireOwner);
        ArgumentNullException.ThrowIfNull(refuseOwnership);
        token.ThrowIfCancellationRequested();
        requireOwner();
        ObserveOwnership(() =>
        {
            if (!WindowsAdbNetworkIsolationVerifier.ObserveProcessLoopbackListener(serverPid, assignedPort))
                throw new InvalidOperationException("FAST_CONNECTOR_LISTENER_NOT_CONFIRMED");
        });
        token.ThrowIfCancellationRequested();
        requireOwner();

        IPEndPoint server = new(IPAddress.Loopback, assignedPort);
        Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(server, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ObserveOwnership(() =>
            {
                if (socket.RemoteEndPoint is not IPEndPoint remote || !server.Equals(remote) || socket.LocalEndPoint is not IPEndPoint local)
                    throw new InvalidDataException("FAST_CONNECTOR_UNEXPECTED_SOCKET_ENDPOINTS");
                WindowsAdbNetworkIsolationVerifier.RequireFastReciprocalConnection(Environment.ProcessId, local, serverPid, remote);
            });
            requireOwner();
            token.ThrowIfCancellationRequested();
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }

        void ObserveOwnership(Action observe)
        {
            try { observe(); }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or ArgumentException)
            {
                refuseOwnership(error);
                throw new AdbTransportException("FAST_CONNECTOR_OWNERSHIP_UNCONFIRMED");
            }
        }
    }
}
