using System.Buffers.Binary;
using System.Net.Sockets;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Wire identity: device major/minor pair, not the existing toybox st_dev value.</summary>
internal readonly record struct AdbDescriptorReadStamp(ulong Device, ulong Inode, long Length,
    long ModifiedSeconds, ulong ModifiedNanoseconds, long ChangedSeconds, ulong ChangedNanoseconds)
{
    internal bool IsValid => Device != 0 && Inode != 0 && Length >= 0
        && ModifiedNanoseconds < 1_000_000_000 && ChangedNanoseconds < 1_000_000_000;

    internal bool MatchesPlanningStamp(AndroidFileStamp planned)
    {
        // statx sends separate major/minor components; toybox %d prints st_dev.
        // Linux new_encode_dev admits a 12-bit major and 20-bit minor.
        ulong major = Device >> 32, minor = Device & uint.MaxValue;
        if (!IsValid || major > 0xfff || minor > 0xfffff) return false;
        ulong statDevice = (minor & 0xff) | (major << 8) | ((minor & ~0xffUL) << 12);
        return planned.Device == statDevice && planned.Inode == Inode && planned.Length == Length
            && planned.ModifiedUnixSeconds == ModifiedSeconds && planned.ChangedUnixSeconds == ChangedSeconds;
    }

    internal string ToCommandToken()
    {
        Span<byte> fields = stackalloc byte[56];
        BinaryPrimitives.WriteUInt64LittleEndian(fields, Device);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[8..], Inode);
        BinaryPrimitives.WriteInt64LittleEndian(fields[16..], Length);
        BinaryPrimitives.WriteInt64LittleEndian(fields[24..], ModifiedSeconds);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[32..], ModifiedNanoseconds);
        BinaryPrimitives.WriteInt64LittleEndian(fields[40..], ChangedSeconds);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[48..], ChangedNanoseconds);
        return Convert.ToHexStringLower(fields);
    }
}

/// <summary>
/// Receiver for one already-admitted ADB shell-v2 wire. No command, connector, write address,
/// or authority to claim content verification. The native read-only helper supplies the descriptor proof.
/// </summary>
internal sealed class AdbDescriptorReadWire : Stream, IFastDownloadPayload
{
    private const int MaximumPacketBytes = 1024 * 1024, ObservationBytes = 80;
    private const byte StdoutChannel = 1, ExitChannel = 3;
    private static readonly TimeSpan MaximumInactivity = TimeSpan.FromSeconds(30);
    private readonly Stream _wire;
    private readonly CancellationToken _lifetime;
    private readonly TimeSpan _inactivity;
    private readonly AdbDescriptorReadStamp _approved;
    private readonly byte[] _challenge;
    private readonly byte[] _packet = new byte[5];
    private readonly byte[] _observation = new byte[ObservationBytes];
    private long _remaining;
    private int _stdoutRemaining;
    private int _inProgress;
    private int _closed;
    private bool _retired;
    private bool _terminal;

    private AdbDescriptorReadWire(Stream wire, AdbDescriptorReadStamp approved, Guid challenge,
        CancellationToken lifetime, TimeSpan inactivity)
    {
        _wire = wire;
        _approved = approved;
        _remaining = approved.Length;
        _challenge = challenge.ToByteArray(bigEndian: true);
        _lifetime = lifetime;
        _inactivity = inactivity;
    }

    internal static async ValueTask<IFastDownloadPayload> OpenAsync(Stream wire, AdbDescriptorReadStamp approved,
        Guid challenge, CancellationToken lifetime, TimeSpan? inactivity = null, CancellationToken opening = default)
    {
        ArgumentNullException.ThrowIfNull(wire);
        try
        {
            lifetime.ThrowIfCancellationRequested();
            TimeSpan limit = inactivity ?? MaximumInactivity;
            if (challenge == Guid.Empty || !approved.IsValid || !wire.CanRead || limit <= TimeSpan.Zero || limit > MaximumInactivity)
                throw new AdbTransportException("FAST_DESCRIPTOR_RECEIVE_NOT_ADMITTED");

            var reader = new AdbDescriptorReadWire(wire, approved, challenge, lifetime, limit);
            using var timer = reader.MakeTimer(opening);
            await reader.ReadStdoutAsync(reader._observation, timer).ConfigureAwait(false);
            reader.RequireExpectedObservation("FSTFD1H!"u8);
            timer.Token.ThrowIfCancellationRequested();
            return reader;
        }
        catch (Exception failure)
        {
            await wire.DisposeAsync().ConfigureAwait(false);
            ThrowNormalized(failure, lifetime, opening);
            throw;
        }
    }

    /// <summary>Read a single challenge-bound, metadata-only result and terminal exit; the caller owns the wire.</summary>
    internal static async ValueTask<AdbDescriptorReadStamp> ObserveAsync(Stream wire, long expectedLength, Guid challenge,
        CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(wire);
        if (expectedLength < 0 || challenge == Guid.Empty || !wire.CanRead)
            throw new AdbTransportException("FAST_DESCRIPTOR_RECEIVE_NOT_ADMITTED");
        var reader = new AdbDescriptorReadWire(wire, default, challenge, lifetime, MaximumInactivity);
        try
        {
            using var timer = reader.MakeTimer(default);
            await reader.ReadStdoutAsync(reader._observation, timer).ConfigureAwait(false);
            AdbDescriptorReadStamp stamp = reader.ReadObservation("FSTFD1O!"u8);
            if (stamp.Length != expectedLength) throw new AdbTransportException("FAST_DESCRIPTOR_OBSERVATION_CHANGED");
            await reader.RequireExitAsync(timer).ConfigureAwait(false);
            return stamp;
        }
        catch (Exception failure)
        {
            ThrowNormalized(failure, lifetime, default);
            throw;
        }
    }

#if FST_G4_JOURNAL_LAB
    /// <summary>Reads one admitted lab directory reply. No connection, command, phone write or path fallback.</summary>
    internal static async ValueTask<AdbDescriptorDirectoryReceipt> ObserveDirectoryAsync(Stream wire,
        G4DescriptorSourceScope scope, CanonicalAndroidPath directory, Guid challenge, CancellationToken live)
    {
        ArgumentNullException.ThrowIfNull(wire);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(directory);
        live.ThrowIfCancellationRequested();
        G4DescriptorSourceChannelLab.RequireFixture(scope);
        if (!CanonicalAndroidPath.Parse(scope.Root).Contains(directory))
            throw new AdbTransportException("FAST_DIRECTORY_SCOPE_REFUSED");

        return await ReadDirectoryAsync(wire, directory, challenge, live).ConfigureAwait(false);
    }
#endif

    /// <summary>Parses a reply for an address already admitted by its owner. Does not open a connection.</summary>
    internal static async ValueTask<AdbDescriptorDirectoryReceipt> ReadDirectoryAsync(Stream wire,
        CanonicalAndroidPath directory, Guid challenge, CancellationToken live)
    {
        ArgumentNullException.ThrowIfNull(wire);
        ArgumentNullException.ThrowIfNull(directory);
        live.ThrowIfCancellationRequested();
        if (!wire.CanRead || challenge == Guid.Empty) throw new AdbTransportException("FAST_DIRECTORY_SCOPE_REFUSED");
        var reader = new AdbDescriptorReadWire(wire, default, default, live, MaximumInactivity);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(live);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var timer = reader.MakeTimer(deadline.Token);
        try
        {
            byte[] first = new byte[AdbDescriptorDirectoryReceipt.HeaderBytes], last = new byte[first.Length];
            await reader.ReadStdoutAsync(first, timer).ConfigureAwait(false);
            var header = AdbDescriptorDirectoryReceipt.ParseHeader(first, directory, challenge);
            byte[] body = new byte[header.BodyBytes];
            await reader.ReadStdoutAsync(body, timer).ConfigureAwait(false);
            await reader.ReadStdoutAsync(last, timer).ConfigureAwait(false);
            await reader.RequireExitAsync(timer).ConfigureAwait(false);
            var result = AdbDescriptorDirectoryReceipt.ParseBody(directory, header, first, body, last);
            timer.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception failure)
        {
            ThrowNormalized(failure, live, default);
            throw;
        }
    }

    internal static async ValueTask<byte[]> ReadFixedOutputAsync(Stream wire, int length, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(wire);
        if (length is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(length));
        var reader = new AdbDescriptorReadWire(wire, default, default, token, MaximumInactivity);
        byte[] result = new byte[length];
        using var timer = reader.MakeTimer(default);
        try
        {
            await reader.ReadStdoutAsync(result, timer).ConfigureAwait(false);
            await reader.RequireExitAsync(timer).ConfigureAwait(false);
            return result;
        }
        catch (Exception failure)
        {
            ThrowNormalized(failure, token, default);
            throw;
        }
    }

    public Stream Content => this;
    public override bool CanRead => Volatile.Read(ref _closed) == 0;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            using var timer = MakeTimer(cancellationToken);
            timer.Token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, _remaining);
            if (count == 0) return 0; // Payload length is not a terminal receipt.
            await ReadStdoutAsync(buffer[..count], timer).ConfigureAwait(false);
            timer.Token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(!CanRead, this);
            _remaining -= count;
            return count;
        }
        catch (Exception failure)
        {
            _retired = true;
            ThrowNormalized(failure, _lifetime, cancellationToken);
            throw;
        }
        finally { Volatile.Write(ref _inProgress, 0); }
    }

    public async ValueTask RequireCompleteAsync(CancellationToken token)
    {
        Enter();
        try
        {
            using var timer = MakeTimer(token);
            timer.Token.ThrowIfCancellationRequested();
            if (_remaining != 0) throw new AdbTransportException("FAST_DESCRIPTOR_LENGTH_NOT_CONSUMED");
            await ReadStdoutAsync(_observation, timer).ConfigureAwait(false);
            RequireExpectedObservation("FSTFD1T!"u8);
            await RequireExitAsync(timer).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(!CanRead, this);
            _terminal = true;
        }
        catch (Exception failure)
        {
            _retired = true;
            ThrowNormalized(failure, _lifetime, token);
            throw;
        }
        finally { Volatile.Write(ref _inProgress, 0); }
    }

    private void Enter()
    {
        ObjectDisposedException.ThrowIf(!CanRead, this);
        if (Interlocked.CompareExchange(ref _inProgress, 1, 0) != 0)
            throw new InvalidOperationException("FAST_DESCRIPTOR_CONCURRENT_OPERATION");
        if (_retired || _terminal)
        {
            Volatile.Write(ref _inProgress, 0);
            throw new AdbTransportException("FAST_DESCRIPTOR_READER_RETIRED");
        }
    }

    private CancellationTokenSource MakeTimer(CancellationToken caller)
    {
        var timer = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, caller);
        timer.CancelAfter(_inactivity);
        return timer;
    }

    private async ValueTask ReadStdoutAsync(Memory<byte> target, CancellationTokenSource timer)
    {
        while (!target.IsEmpty)
        {
            if (_stdoutRemaining == 0)
            {
                await ReadWireAsync(_packet, timer).ConfigureAwait(false);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(_packet.AsSpan(1));
                if (_packet[0] != StdoutChannel || size is 0 or > MaximumPacketBytes)
                    throw new AdbTransportException("FAST_DESCRIPTOR_STDOUT_FRAME_REQUIRED");
                _stdoutRemaining = (int)size;
            }
            int take = Math.Min(target.Length, _stdoutRemaining);
            await ReadWireAsync(target[..take], timer).ConfigureAwait(false);
            _stdoutRemaining -= take;
            target = target[take..];
        }
    }

    private async ValueTask ReadWireAsync(Memory<byte> bytes, CancellationTokenSource timer)
    {
        while (!bytes.IsEmpty)
        {
            timer.Token.ThrowIfCancellationRequested();
            int read = await _wire.ReadAsync(bytes, timer.Token).ConfigureAwait(false);
            if (read <= 0 || read > bytes.Length) throw new AdbTransportException("FAST_DESCRIPTOR_WIRE_INCOMPLETE");
            timer.CancelAfter(_inactivity);
            bytes = bytes[read..];
        }
    }

    private async ValueTask RequireExitAsync(CancellationTokenSource timer)
    {
        if (_stdoutRemaining != 0) throw new AdbTransportException("FAST_DESCRIPTOR_EXTRA_STDOUT");
        await ReadWireAsync(_packet, timer).ConfigureAwait(false);
        if (_packet[0] != ExitChannel || BinaryPrimitives.ReadUInt32LittleEndian(_packet.AsSpan(1)) != 1)
            throw new AdbTransportException("FAST_DESCRIPTOR_EXIT_FRAME_REQUIRED");
        await ReadWireAsync(_packet.AsMemory(0, 1), timer).ConfigureAwait(false);
        if (_packet[0] != 0) throw new AdbTransportException("FAST_DESCRIPTOR_REMOTE_FAILURE");
        if (await _wire.ReadAsync(_packet.AsMemory(0, 1), timer.Token).ConfigureAwait(false) != 0)
            throw new AdbTransportException("FAST_DESCRIPTOR_TRAILING_DATA");
        timer.Token.ThrowIfCancellationRequested();
    }

    private void RequireExpectedObservation(ReadOnlySpan<byte> marker)
    {
        if (ReadObservation(marker) != _approved) throw new AdbTransportException("FAST_DESCRIPTOR_OBSERVATION_CHANGED");
    }

    private AdbDescriptorReadStamp ReadObservation(ReadOnlySpan<byte> marker)
    {
        ReadOnlySpan<byte> raw = _observation;
        if (!raw[..8].SequenceEqual(marker) || !raw.Slice(8, 16).SequenceEqual(_challenge))
            throw new AdbTransportException("FAST_DESCRIPTOR_OBSERVATION_NOT_BOUND");
        AdbDescriptorReadStamp stamp = new(BinaryPrimitives.ReadUInt64LittleEndian(raw[24..]),
            BinaryPrimitives.ReadUInt64LittleEndian(raw[32..]), BinaryPrimitives.ReadInt64LittleEndian(raw[40..]),
            BinaryPrimitives.ReadInt64LittleEndian(raw[48..]), BinaryPrimitives.ReadUInt64LittleEndian(raw[56..]),
            BinaryPrimitives.ReadInt64LittleEndian(raw[64..]), BinaryPrimitives.ReadUInt64LittleEndian(raw[72..]));
        if (!stamp.IsValid) throw new AdbTransportException("FAST_DESCRIPTOR_OBSERVATION_CHANGED");
        return stamp;
    }

    private static void ThrowNormalized(Exception failure, CancellationToken lifetime, CancellationToken caller)
    {
        if (failure is OperationCanceledException && !lifetime.IsCancellationRequested && !caller.IsCancellationRequested)
            throw new AdbTransportException("FAST_DESCRIPTOR_INACTIVITY_TIMEOUT");
        if (failure is IOException and not AdbTransportException or SocketException)
            throw new AdbTransportException("FAST_DESCRIPTOR_WIRE_INCOMPLETE");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _closed, 1) == 0) _wire.Dispose();
        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
