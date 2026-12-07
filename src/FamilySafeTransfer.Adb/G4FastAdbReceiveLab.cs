#if FST_G4_JOURNAL_LAB
using System.Net;
using System.Net.Sockets;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>The fixture-only connection gate; its shared read-only framing has no connection authority.</summary>
internal static class G4FastAdbReceiveLab
{
    internal const int MaximumRemotePathBytes = AdbReadOnlySyncPayload.MaximumRemotePathBytes;

    internal static async ValueTask<Stream> OpenOwnedConnectionAsync(AdbPrivateServer server, CancellationToken token)
    {
        if (!server.IsBoundToSingleUsbDevice || server.Endpoint.Port <= 0) throw new InvalidOperationException("FAST_SYNC_SERVER_NOT_BOUND");
        server.EnsureAvailable();
        Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            IPEndPoint peer = new(IPAddress.Loopback, server.Endpoint.Port);
            await socket.ConnectAsync(peer, token).ConfigureAwait(false);
            if (socket.RemoteEndPoint is not IPEndPoint remote || !peer.Equals(remote) || socket.LocalEndPoint is not IPEndPoint local)
                throw new InvalidDataException("FAST_SYNC_NON_OWNED_ENDPOINT");
            WindowsAdbNetworkIsolationVerifier.EnsureOwnedAcceptedFastConnection(server.OwnedProcessId, peer, local);
            server.EnsureAvailable();
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static ValueTask<IFastDownloadPayload> OpenAsync(Func<CancellationToken, ValueTask<Stream>> connect,
        DeviceIdentity device, CanonicalAndroidPath root, CanonicalAndroidPath path, long length,
        Action<bool> onClosed, CancellationToken token, TimeSpan? limit = null) =>
        AdbReadOnlySyncPayload.OpenAsync(connect, device, root, path, length, onClosed, token, limit);

    internal static void ValidatePath(CanonicalAndroidPath root, CanonicalAndroidPath path, long length) =>
        AdbReadOnlySyncPayload.ValidatePath(root, path, length);
}
#endif
