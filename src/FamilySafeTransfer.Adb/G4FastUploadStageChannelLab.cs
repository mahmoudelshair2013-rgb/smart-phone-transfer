#if FST_G4_JOURNAL_LAB
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

internal sealed record G4UploadUsbScope(JobId Job, DeviceIdentity Device, Guid Generation, CanonicalAndroidPath Root);
internal enum G4UploadStampKind { Directory, RegularFile }
internal sealed record G4UploadObjectStamp(G4UploadUsbScope Scope, CanonicalAndroidPath Path,
    G4UploadStampKind Kind, ulong Device, ulong Inode, long Length, uint LinkCount);
internal sealed record G4UploadWireLease(G4UploadUsbScope Scope, Stream Wire, CancellationToken Revoked);
internal enum G4UploadWirePurpose { ObserveIdentity, StreamPayload, PublishStage }

// The physical peer admits observation only after a confirmed install in this generation.
internal interface IG4UploadStagePeer
{
    public string ExecutableName { get; }
    public ValueTask<G4UploadUsbScope> ObserveCurrentAsync(CancellationToken token);
    public ValueTask<G4UploadWireLease> ConnectOwnedAsync(G4UploadWirePurpose purpose, CancellationToken token);
}

internal sealed class G4UploadStageAddress
{
    private const string RootPrefix = "/storage/emulated/0/SmartPhoneTransfer-FastUpload-";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal G4UploadStageAddress(G4UploadUsbScope scope, CanonicalAndroidPath parent, CanonicalAndroidPath stage)
    {
        ValidateScope(scope);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(stage);
        string path = stage.Canonical;
        int separator = path.LastIndexOf('/');
        string name = path[(separator + 1)..];
        string prefix = ".fst-stage-" + scope.Job + "-";
        if (separator <= 0 || path[..separator] != parent.Canonical || !scope.Root.Contains(stage)
            || !name.StartsWith(prefix, StringComparison.Ordinal) || name.Length != 81
            || !name.EndsWith(".part", StringComparison.Ordinal) || !IsToken(name.AsSpan(prefix.Length, 32)))
            throw new AdbTransportException("FAST_UPLOAD_STAGE_SCOPE_REFUSED");

        byte[] pathBytes;
        try { pathBytes = StrictUtf8.GetBytes(path); }
        catch (EncoderFallbackException) { throw new AdbTransportException("FAST_UPLOAD_STAGE_PATH_UTF8_REQUIRED"); }
        if (pathBytes.Length > 1024 || path.Split('/').Any(static part => StrictUtf8.GetByteCount(part) > 255))
            throw new AdbTransportException("FAST_UPLOAD_STAGE_PATH_LIMIT");

        Name = name;
        EncodedPath = Convert.ToBase64String(pathBytes);
    }

    internal string Name { get; }
    internal string EncodedPath { get; }

    internal static string RequireExecutablePath(G4UploadUsbScope scope, string executableName)
    {
        if (!G4ReceiverInstallIntent.IsExecutableName(executableName))
            throw new AdbTransportException("FAST_UPLOAD_HELPER_EXECUTABLE_NAME_REFUSED");
        return G4ReceiverInstallIntent.ExecutablePathFor(scope.Job, executableName);
    }

    internal static void ValidateScope(G4UploadUsbScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        string root = scope.Root.Canonical;
        if (scope.Job.Value == Guid.Empty || scope.Generation == Guid.Empty
            || scope.Device.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)
            || scope.Device.Serial.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            || !ulong.TryParse(scope.Device.TransportId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
            || id == 0 || id.ToString(CultureInfo.InvariantCulture) != scope.Device.TransportId
            || !root.StartsWith(RootPrefix, StringComparison.Ordinal) || !IsToken(root.AsSpan(RootPrefix.Length)))
            throw new AdbTransportException("FAST_UPLOAD_STAGE_SCOPE_REFUSED");
    }

    private static bool IsToken(ReadOnlySpan<char> token) =>
        Guid.TryParseExact(token, "N", out Guid id) && id != Guid.Empty && token.SequenceEqual(id.ToString("N"));
}

internal sealed class G4UploadStageAttempt
{
    private readonly byte[] _expectedReceipt;
    private int _consumed;
    private int _publicationClaimed;
    private G4UploadStageReceipt? _streamed;

    internal G4UploadStageAttempt(G4UploadUsbScope scope, G4UploadObjectStamp parent,
        G4UploadObjectStamp stage, long length, string executableName)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(stage);
        if (scope != parent.Scope || scope != stage.Scope
            || parent.Kind != G4UploadStampKind.Directory || stage.Kind != G4UploadStampKind.RegularFile
            || parent.Device != stage.Device || parent.Inode == 0 || stage.Inode == 0 || parent.Inode == stage.Inode
            || stage.Length != 0 || stage.LinkCount != 1 || length < 0)
            throw new AdbTransportException("FAST_UPLOAD_STAGE_SCOPE_REFUSED");
        var address = new G4UploadStageAddress(scope, parent.Path, stage.Path);
        Parent = parent;
        Stage = stage;
        Length = length;
        ExecutableName = executableName;
        string receiver = G4UploadStageAddress.RequireExecutablePath(scope, executableName);
        // Variable fields are constrained to validated names, GUIDs, Base64 and fixed-width hexadecimal.
        // No final path, arbitrary executable name, shell text, or command API is accepted.
        Service = FormattableString.Invariant(
            $"shell,v2,raw:exec {receiver} --stream-stage-lab {address.EncodedPath} {stage.Device:x16} {parent.Inode:x16} {stage.Inode:x16} {length:x16}");
        _expectedReceipt = FormatReceipt(address.Name, stage.Device, parent.Inode, stage.Inode, length);
    }

    internal G4UploadUsbScope Scope => Stage.Scope;
    internal G4UploadObjectStamp Parent { get; }
    internal G4UploadObjectStamp Stage { get; }
    internal long Length { get; }
    internal string ExecutableName { get; }
    internal string Service { get; }
    internal const int ReceiptLength = 120;
    internal bool MatchesReceipt(ReadOnlySpan<byte> bytes) => bytes.SequenceEqual(_expectedReceipt);

    internal void Consume()
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0)
            throw new AdbTransportException("FAST_UPLOAD_STAGE_ATTEMPT_CONSUMED");
    }

    internal void SetObservedStage(G4UploadStageReceipt receipt)
    {
        if (Volatile.Read(ref _consumed) != 1 || receipt != new G4UploadStageReceipt(Scope, Stage.Path, Stage.Inode, Length)
            || Interlocked.CompareExchange(ref _streamed, receipt, null) is not null)
            throw new AdbTransportException("FAST_UPLOAD_STAGE_RECEIPT_MISMATCH");
    }

    internal void ClaimPublication(G4UploadStageReceipt receipt)
    {
        if (!ReferenceEquals(Volatile.Read(ref _streamed), receipt))
            throw new AdbTransportException("FAST_UPLOAD_PUBLICATION_REQUIRES_LIVE_STAGE_RECEIPT");
        if (Interlocked.Exchange(ref _publicationClaimed, 1) != 0)
            throw new AdbTransportException("FAST_UPLOAD_PUBLICATION_ATTEMPT_CONSUMED");
    }

    internal byte[] ExpectedPublicationReceipt(ReadOnlySpan<byte> finalLeaf)
    {
        var bytes = new byte[ReceiptLength + finalLeaf.Length + 1];
        _expectedReceipt.CopyTo(bytes, 0);
        "FSTAP1\0"u8.CopyTo(bytes);
        finalLeaf.CopyTo(bytes.AsSpan(ReceiptLength));
        return bytes;
    }

    private static byte[] FormatReceipt(string name, ulong device, ulong parentInode, ulong stageInode, long length)
    {
        var receipt = new byte[ReceiptLength];
        "FSTAS1\0"u8.CopyTo(receipt);
        _ = Encoding.ASCII.GetBytes(name.AsSpan(), receipt.AsSpan(7, 81));
        BinaryPrimitives.WriteUInt64LittleEndian(receipt.AsSpan(88), device);
        BinaryPrimitives.WriteUInt64LittleEndian(receipt.AsSpan(96), parentInode);
        BinaryPrimitives.WriteUInt64LittleEndian(receipt.AsSpan(104), stageInode);
        BinaryPrimitives.WriteInt64LittleEndian(receipt.AsSpan(112), length);
        return receipt;
    }
}

internal sealed record G4UploadStageReceipt(G4UploadUsbScope Scope, CanonicalAndroidPath StagePath, ulong Inode, long Length);

/// <summary>One-use, scoped lab commands. The physical peer refuses both payload and publication.</summary>
internal static partial class G4FastUploadStageChannelLab
{
    private const int HeaderBytes = 5;
    private const int MaximumFrameData = 64 * 1024;
    private const byte Stdout = 1;
    private const byte Exit = 3;
    private const byte CloseStdin = 4;
    private const int ObservationBytes = 152;
    private static readonly TimeSpan DefaultInactivity = TimeSpan.FromMinutes(2);

    /// <summary>Read a challenge-bound identity pair for exactly one preallocated empty stage. No payload input.</summary>
    internal static ValueTask<G4UploadStageAttempt> ObserveAttemptAsync(G4UploadUsbScope scope, CanonicalAndroidPath parent,
        CanonicalAndroidPath stage, long length, IG4UploadStagePeer peer, CancellationToken token, TimeSpan? testInactivity = null)
    {
        token.ThrowIfCancellationRequested();
        if (length < 0) throw new AdbTransportException("FAST_UPLOAD_STAGE_SCOPE_REFUSED");
        var address = new G4UploadStageAddress(scope, parent, stage);
        ArgumentNullException.ThrowIfNull(peer);
        string executableName = peer.ExecutableName;
        string receiver = G4UploadStageAddress.RequireExecutablePath(scope, executableName);
        string challenge = Guid.NewGuid().ToString("N");
        string service = $"shell,v2,raw:exec {receiver} --observe-stage-lab {address.EncodedPath} {scope.Job} {challenge}";
        return WithLeaseAsync(scope, peer, G4UploadWirePurpose.ObserveIdentity, service, testInactivity ?? DefaultInactivity, async (wire, stop) =>
        {
            byte[] frame = await ReadPositiveExitAsync(wire, ObservationBytes, null, stop.Token).ConfigureAwait(false);
            return ParseObservation(frame, challenge, address.Name, scope, parent, stage, length, executableName);
        }, token);
    }

    internal static async ValueTask<G4UploadStageReceipt> ExecuteAsync(G4UploadStageAttempt attempt, Stream content,
        IG4UploadStagePeer peer, CancellationToken token, TimeSpan? testInactivity = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead) throw new AdbTransportException("FAST_UPLOAD_SOURCE_NOT_READABLE");
        ArgumentNullException.ThrowIfNull(peer);
        attempt.Consume();
        if (peer.ExecutableName != attempt.ExecutableName)
            throw new AdbTransportException("FAST_UPLOAD_STAGE_EXECUTABLE_CHANGED");
        TimeSpan inactivity = testInactivity ?? DefaultInactivity;
        var receipt = await WithLeaseAsync(attempt.Scope, peer, G4UploadWirePurpose.StreamPayload, attempt.Service, inactivity, async (wire, stop) =>
        {
            var closure = new StdinClosure();
            Task reader = ReadStageResultAsync(wire, attempt, closure, stop.Token);
            Task writer = SendContentAsync(wire, content, attempt.Length, closure, stop, inactivity);
            await CompleteDuplexAsync(reader, writer, stop).ConfigureAwait(false);
            return new G4UploadStageReceipt(attempt.Scope, attempt.Stage.Path, attempt.Stage.Inode, attempt.Length);
        }, token).ConfigureAwait(false);
        attempt.SetObservedStage(receipt);
        return receipt;
    }

    private static G4UploadStageAttempt ParseObservation(byte[] frame, string challenge, string name,
        G4UploadUsbScope scope, CanonicalAndroidPath parent, CanonicalAndroidPath stage, long length, string executableName)
    {
        if (!frame.AsSpan(0, 7).SequenceEqual("FSTAI1\0"u8)
            || !frame.AsSpan(7, 32).SequenceEqual(Encoding.ASCII.GetBytes(challenge))
            || !frame.AsSpan(39, 81).SequenceEqual(Encoding.ASCII.GetBytes(name))
            || BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(144)) != 0)
            throw new AdbTransportException("FAST_UPLOAD_IDENTITY_RECEIPT_MISMATCH");
        ulong device = BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(120));
        ulong parentInode = BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(128));
        ulong stageInode = BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(136));
        if (parentInode == 0 || stageInode == 0 || parentInode == stageInode)
            throw new AdbTransportException("FAST_UPLOAD_IDENTITY_RECEIPT_MISMATCH");
        return new(scope,
            new(scope, parent, G4UploadStampKind.Directory, device, parentInode, 0, 0),
            new(scope, stage, G4UploadStampKind.RegularFile, device, stageInode, 0, 1), length, executableName);
    }

    private static async ValueTask<T> WithLeaseAsync<T>(G4UploadUsbScope scope, IG4UploadStagePeer peer, G4UploadWirePurpose purpose,
        string service, TimeSpan inactivity, Func<Stream, CancellationTokenSource, ValueTask<T>> exchange, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(peer);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken revoked = default;
        CancellationToken active = stop.Token;
        stop.CancelAfter(inactivity);
        try
        {
            RequireScope(await peer.ObserveCurrentAsync(active).ConfigureAwait(false), scope);
            G4UploadWireLease lease = await peer.ConnectOwnedAsync(purpose, active).ConfigureAwait(false);
            await using Stream wire = lease.Wire;
            RequireScope(lease.Scope, scope);
            if (!wire.CanRead || !wire.CanWrite)
                throw new AdbTransportException("FAST_UPLOAD_WIRE_NOT_DUPLEX");
            revoked = lease.Revoked;
            using CancellationTokenRegistration registration = revoked.UnsafeRegister(
                static state => ((CancellationTokenSource)state!).Cancel(), stop);
            active.ThrowIfCancellationRequested();
            await RequestAsync(wire, "host:transport-id:" + scope.Device.TransportId, active).ConfigureAwait(false);
            await RequestAsync(wire, service, active).ConfigureAwait(false);
            stop.CancelAfter(inactivity);
            T result = await exchange(wire, stop).ConfigureAwait(false);
            RequireScope(await peer.ObserveCurrentAsync(active).ConfigureAwait(false), scope);
            active.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new AdbTransportException(revoked.IsCancellationRequested
                ? "FAST_UPLOAD_USB_SESSION_LOST" : "FAST_UPLOAD_STAGE_TIMEOUT");
        }
        catch (Exception ex) when ((ex is IOException && ex is not AdbTransportException) || ex is SocketException)
        {
            throw new AdbTransportException("FAST_UPLOAD_STAGE_IO_OR_FRAME_LOST");
        }
    }

    private static async Task CompleteDuplexAsync(Task reader, Task writer, CancellationTokenSource stop)
    {
        Task first = await Task.WhenAny(reader, writer).ConfigureAwait(false);
        Task other = ReferenceEquals(first, reader) ? writer : reader;
        try { await first.ConfigureAwait(false); }
        catch
        {
            stop.Cancel();
            try { await other.ConfigureAwait(false); }
            catch { /* Observe both tasks while retaining the originating failure. */ }
            throw;
        }
        await other.ConfigureAwait(false);
    }

    private static void RequireScope(G4UploadUsbScope observed, G4UploadUsbScope expected)
    {
        if (observed != expected)
            throw new AdbTransportException("FAST_UPLOAD_USB_SESSION_MISMATCH");
    }

    private static async ValueTask RequestAsync(Stream wire, string service, CancellationToken token)
    {
        byte[] request = Encoding.ASCII.GetBytes(service.Length.ToString("X4", CultureInfo.InvariantCulture) + service);
        await wire.WriteAsync(request.AsMemory(), token).ConfigureAwait(false);
        byte[] response = new byte[4];
        await wire.ReadExactlyAsync(response.AsMemory(), token).ConfigureAwait(false);
        if (!response.AsSpan().SequenceEqual("OKAY"u8))
            throw new AdbTransportException("FAST_UPLOAD_STAGE_SERVICE_REFUSED");
    }

    private static async Task SendContentAsync(Stream wire, Stream source, long remaining, StdinClosure closure,
        CancellationTokenSource stop, TimeSpan inactivity)
    {
        byte[] frame = new byte[HeaderBytes + MaximumFrameData];
        CancellationToken active = stop.Token;
        while (remaining > 0)
        {
            active.ThrowIfCancellationRequested();
            int count = await source.ReadAsync(frame.AsMemory(HeaderBytes, (int)Math.Min(remaining, MaximumFrameData)),
                active).ConfigureAwait(false);
            if (count <= 0 || count > remaining || count > MaximumFrameData)
                throw new AdbTransportException("FAST_UPLOAD_SOURCE_LENGTH_CHANGED");
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1, 4), count);
            await wire.WriteAsync(frame.AsMemory(0, HeaderBytes + count), active).ConfigureAwait(false);
            remaining -= count;
            stop.CancelAfter(inactivity);
        }
        if (await source.ReadAsync(frame.AsMemory(HeaderBytes, 1), active).ConfigureAwait(false) != 0)
            throw new AdbTransportException("FAST_UPLOAD_SOURCE_LENGTH_CHANGED");
        frame[0] = CloseStdin;
        frame.AsSpan(1, 4).Clear();
        active.ThrowIfCancellationRequested();
        closure.MarkSending();
        await wire.WriteAsync(frame.AsMemory(0, HeaderBytes), active).ConfigureAwait(false);
        stop.CancelAfter(inactivity);
    }

    private static async Task ReadStageResultAsync(Stream wire, G4UploadStageAttempt attempt, StdinClosure closure,
        CancellationToken token)
    {
        byte[] received = await ReadPositiveExitAsync(wire, G4UploadStageAttempt.ReceiptLength, closure, token).ConfigureAwait(false);
        if (!attempt.MatchesReceipt(received)) throw new AdbTransportException("FAST_UPLOAD_STAGE_RECEIPT_MISMATCH");
    }

    private static async Task<byte[]> ReadPositiveExitAsync(Stream wire, int expectedBytes, StdinClosure? closure,
        CancellationToken token, bool reportInstallerExit = false)
    {
        var header = new byte[HeaderBytes];
        var received = new byte[expectedBytes];
        int length = 0;
        while (true)
        {
            await wire.ReadExactlyAsync(header.AsMemory(), token).ConfigureAwait(false);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
            if (header[0] == Stdout && size > 0 && size <= (uint)(received.Length - length))
            {
                if (closure is { IsSending: false }) throw new AdbTransportException("FAST_UPLOAD_STAGE_PREMATURE_RECEIPT");
                await wire.ReadExactlyAsync(received.AsMemory(length, (int)size), token).ConfigureAwait(false);
                length += (int)size;
                continue;
            }
            if (header[0] != Exit || size != 1)
                throw new AdbTransportException("FAST_UPLOAD_STAGE_FRAME_REFUSED"); // Never capture remote diagnostics.
            await wire.ReadExactlyAsync(header.AsMemory(0, 1), token).ConfigureAwait(false);
            if (header[0] != 0)
                throw new AdbTransportException(reportInstallerExit && length == 0 && header[0] is >= 80 and <= 90
                    ? "FAST_UPLOAD_HELPER_INSTALL_REMOTE_EXIT_" + header[0].ToString(CultureInfo.InvariantCulture)
                    : "FAST_UPLOAD_STAGE_REMOTE_EXIT_FAILED");
            if (closure is { IsSending: false } || length != received.Length)
                throw new AdbTransportException("FAST_UPLOAD_STAGE_RECEIPT_MISMATCH");
            if (await wire.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new AdbTransportException("FAST_UPLOAD_STAGE_TRAILING_DATA");
            return received;
        }
    }

    private sealed class StdinClosure
    {
        private int _sending;
        internal bool IsSending => Volatile.Read(ref _sending) != 0;
        internal void MarkSending() => Volatile.Write(ref _sending, 1);
    }
}
#endif
