#if FST_G4_JOURNAL_LAB
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>One read-only, uncompressed AOSP sync RECV. No general command surface and no reconnect.</summary>
internal sealed class G4FastAdbReceiveLab : Stream, IFastDownloadPayload
{
    private const int MaximumDataBytes = 64 * 1024;
    internal const int MaximumRemotePathBytes = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TimeSpan DefaultInactivity = TimeSpan.FromSeconds(30);
    private readonly Stream _wire;
    private readonly Action<bool> _onClosed;
    private readonly byte[] _header = new byte[8];
    private readonly CancellationTokenSource _inactivity;
    private readonly CancellationToken _jobToken;
    private readonly TimeSpan _deadline;
    private long _remaining;
    private int _frameRemaining;
    private int _reading;
    private bool _done;
    private bool _receiptTaken;
    private bool _faulted;
    private bool _closed;

    private G4FastAdbReceiveLab(Stream wire, long length, CancellationToken token, TimeSpan deadline, Action<bool> onClosed)
    {
        _wire = wire; _remaining = length; _deadline = deadline; _onClosed = onClosed;
        _jobToken = token;
        _inactivity = CancellationTokenSource.CreateLinkedTokenSource(token);
    }

    public Stream Content => this;
    public override bool CanRead => !_closed;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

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

    internal static async ValueTask<IFastDownloadPayload> OpenAsync(Func<CancellationToken, ValueTask<Stream>> connect,
        DeviceIdentity device, CanonicalAndroidPath root, CanonicalAndroidPath path, long length,
        Action<bool> onClosed, CancellationToken token, TimeSpan? limit = null)
    {
        token.ThrowIfCancellationRequested();
        byte[] request = MakeRequest(root, path, length);
        string transport = device.TransportId;
        if (!ulong.TryParse(transport, NumberStyles.None, CultureInfo.InvariantCulture, out ulong transportId)
            || transportId == 0 || transportId.ToString(CultureInfo.InvariantCulture) != transport)
            throw new DomainException("FAST_SYNC_TRANSPORT_ID_NOT_CANONICAL");
        TimeSpan deadline = limit ?? DefaultInactivity;
        using CancellationTokenSource open = CancellationTokenSource.CreateLinkedTokenSource(token);
        open.CancelAfter(deadline);
        Stream? established = null;
        G4FastAdbReceiveLab? stream = null;
        try
        {
            established = await connect(open.Token).ConfigureAwait(false);
            stream = new(established, length, token, deadline, onClosed);
            await stream.WriteHostCommandAsync("host:transport-id:" + transport, open.Token).ConfigureAwait(false);
            await stream.WriteHostCommandAsync("sync:", open.Token).ConfigureAwait(false);
            await stream._wire.WriteAsync(request.AsMemory(), open.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return stream;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Close();
            throw new AdbTransportException("FAST_SYNC_OPEN_TIMEOUT");
        }
        catch (SocketException)
        {
            Close();
            throw new AdbTransportException("FAST_SYNC_CONNECT_LOST");
        }
        catch { Close(); throw; }

        void Close()
        {
            if (stream is not null) stream.Dispose();
            else { established?.Dispose(); onClosed(false); }
        }
    }

    internal static void ValidatePath(CanonicalAndroidPath root, CanonicalAndroidPath path, long length) => _ = MakeRequest(root, path, length);

    private static byte[] MakeRequest(CanonicalAndroidPath root, CanonicalAndroidPath path, long length)
    {
        if (!root.Contains(path) || string.Equals(root.Canonical, path.Canonical, StringComparison.Ordinal) || length < 0)
            throw new DomainException("FAST_SYNC_SCOPE_OR_LENGTH_INVALID");
        try
        {
            int count = StrictUtf8.GetByteCount(path.Canonical);
            if (count is 0 or > MaximumRemotePathBytes) throw new DomainException("FAST_SYNC_PATH_TOO_LONG");
            byte[] request = new byte[8 + count];
            "RECV"u8.CopyTo(request);
            BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), count);
            _ = StrictUtf8.GetBytes(path.Canonical.AsSpan(), request.AsSpan(8));
            return request;
        }
        catch (EncoderFallbackException) { throw new DomainException("FAST_SYNC_PATH_NOT_UTF8"); }
    }

    private async ValueTask WriteHostCommandAsync(string message, CancellationToken token)
    {
        byte[] request = Encoding.ASCII.GetBytes(message.Length.ToString("X4", CultureInfo.InvariantCulture) + message);
        await _wire.WriteAsync(request.AsMemory(), token).ConfigureAwait(false);
        await _wire.ReadExactlyAsync(_header.AsMemory(0, 4), token).ConfigureAwait(false);
        if (!_header.AsSpan(0, 4).SequenceEqual("OKAY"u8))
            throw new AdbTransportException("FAST_SYNC_HOST_REFUSED"); // Do not read or display remote diagnostics.
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0) throw new InvalidOperationException("FAST_SYNC_CONCURRENT_READ");
        using CancellationTokenRegistration abort = cancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _inactivity);
        try
        {
            _inactivity.Token.ThrowIfCancellationRequested();
            if (_faulted) throw new AdbTransportException("FAST_SYNC_READER_RETIRED");
            if (_done || buffer.IsEmpty) return 0;
            _inactivity.CancelAfter(_deadline);
            // Aggregate multiple bounded DATA frames into the caller's buffer, not a whole-file allocation.
            int copied = 0;
            while (copied < buffer.Length)
            {
                if (_frameRemaining == 0)
                {
                    // Return already-complete chunks at the approved length boundary. Next read owes DONE.
                    if (_remaining == 0 && copied != 0) return copied;
                    await _wire.ReadExactlyAsync(_header.AsMemory(), _inactivity.Token).ConfigureAwait(false);
                    uint count = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(4));
                    if (_header.AsSpan(0, 4).SequenceEqual("DONE"u8))
                    {
                        if (count != 0 || _remaining != 0) throw new AdbTransportException("FAST_SYNC_DONE_LENGTH_MISMATCH");
                        _done = true;
                        return copied;
                    }
                    if (_header.AsSpan(0, 4).SequenceEqual("FAIL"u8)) throw new AdbTransportException("FAST_SYNC_DEVICE_REFUSED");
                    if (!_header.AsSpan(0, 4).SequenceEqual("DATA"u8) || count is 0 or > MaximumDataBytes || count > _remaining)
                        throw new AdbTransportException("FAST_SYNC_INVALID_OR_EXCESS_DATA");
                    _frameRemaining = (int)count;
                }
                int requested = Math.Min(buffer.Length - copied, _frameRemaining);
                await _wire.ReadExactlyAsync(buffer.Slice(copied, requested), _inactivity.Token).ConfigureAwait(false);
                _inactivity.CancelAfter(_deadline);
                _remaining -= requested; _frameRemaining -= requested; copied += requested;
            }
            return copied;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_jobToken.IsCancellationRequested)
        {
            _faulted = true;
            throw new AdbTransportException("FAST_SYNC_INACTIVITY_TIMEOUT");
        }
        catch (EndOfStreamException)
        {
            _faulted = true;
            throw new AdbTransportException("FAST_SYNC_EOF_WITHOUT_RECEIPT");
        }
        catch { _faulted = true; throw; }
        finally
        {
            _inactivity.CancelAfter(Timeout.InfiniteTimeSpan);
            Volatile.Write(ref _reading, 0);
        }
    }

    public async ValueTask RequireCompleteAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_faulted || !_done || _remaining != 0 || _frameRemaining != 0 || _receiptTaken
            || Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
            throw new AdbTransportException("FAST_SYNC_COMPLETE_RECEIPT_REQUIRED");
        using CancellationTokenRegistration abort = token.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _inactivity);
        try
        {
            _inactivity.CancelAfter(_deadline);
            // End this single-file sync service and require orderly EOF, not a second reply or any trailing data.
            "QUIT\0\0\0\0"u8.CopyTo(_header);
            await _wire.WriteAsync(_header.AsMemory(), _inactivity.Token).ConfigureAwait(false);
            if (await _wire.ReadAsync(_header.AsMemory(0, 1), _inactivity.Token).ConfigureAwait(false) != 0)
                throw new AdbTransportException("FAST_SYNC_TRAILING_BYTES_AFTER_DONE");
            _inactivity.Token.ThrowIfCancellationRequested();
            _receiptTaken = true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_jobToken.IsCancellationRequested)
        {
            _faulted = true;
            throw new AdbTransportException("FAST_SYNC_INACTIVITY_TIMEOUT");
        }
        catch { _faulted = true; throw; }
        finally { _inactivity.CancelAfter(Timeout.InfiniteTimeSpan); Volatile.Write(ref _reading, 0); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            try { _wire.Dispose(); }
            finally { _inactivity.Dispose(); _onClosed(_receiptTaken && !_faulted); }
        }
        base.Dispose(disposing);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
#endif
