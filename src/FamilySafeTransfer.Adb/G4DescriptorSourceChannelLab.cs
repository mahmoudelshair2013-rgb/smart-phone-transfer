#if FST_G4_JOURNAL_LAB
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

internal sealed record G4DescriptorSourceScope(JobId Job, DeviceIdentity Device, Guid Generation, string Root, Guid HelperInstance);

/// <summary>The peer binds the live private owner and the exact ABI pin. The fixed service checks the executable.</summary>
internal interface IG4DescriptorSourcePeer
{
    public CancellationToken Revoked { get; }
    public G4DescriptorHelperPinLab Pin { get; }
    public string ExecutableName { get; }
    public ValueTask<G4DescriptorSourceScope> ConfirmCurrentAsync(CancellationToken token);
    public ValueTask<Stream> ConnectOwnedAsync(CancellationToken token);
}

/// <summary>One metadata observation followed by one exact read. Not used by ordinary Desktop.</summary>
internal sealed class G4DescriptorSourceChannelLab
{
    private const string FixtureRootPrefix = "/storage/emulated/0/SmartPhoneTransfer-FastRead-";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TimeSpan OpenDeadline = TimeSpan.FromSeconds(15);
    private readonly G4DescriptorSourceScope _scope;
    private readonly string _hexPath;
    private readonly AndroidFileStamp _planned;
    private readonly IG4DescriptorSourcePeer _peer;
    private readonly G4DescriptorHelperPinLab _pin;
    private int _used;

    private G4DescriptorSourceChannelLab(G4DescriptorSourceScope scope, string hexPath, AndroidFileStamp planned, IG4DescriptorSourcePeer peer)
    {
        _scope = scope; _hexPath = hexPath; _planned = planned; _peer = peer; _pin = peer.Pin;
    }

    internal static G4DescriptorSourceChannelLab Bind(FastDescriptorPlanningSnapshotLab approved, AndroidDownloadPayloadRequest request,
        Guid helperInstance, IG4DescriptorSourcePeer peer)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(peer);
        FastDownloadAdmission admission = approved.Admission;
        FastDownloadPlanningSnapshot initial = approved.Snapshot;
        string root = admission.SourceRoot.Canonical;
        var scope = new G4DescriptorSourceScope(initial.Plan.JobId, admission.Device, admission.LeaseGeneration, root, helperInstance);
        RequireFixture(scope);
        if (request.JobId != initial.Plan.JobId || request.Device != admission.Device || request.Root.Canonical != root
            || !admission.SourceRoot.Contains(request.File) || request.File.Canonical == root
            || !initial.SourceStamps.TryGetValue(request.File.Canonical, out var stamp) || stamp is null || stamp.Length != request.ExpectedLength
            || !initial.Plan.Entries.Any(entry => entry.Kind == TransferEntryKind.File
                && entry.SourcePath == request.File.Canonical && entry.Length == request.ExpectedLength))
            throw new AdbTransportException("FAST_DESCRIPTOR_SCOPE_REFUSED");

        string encoded;
        try
        {
            byte[] path = StrictUtf8.GetBytes(request.File.Canonical);
            if (path.Length > 1024) throw new AdbTransportException("FAST_DESCRIPTOR_PATH_LIMIT");
            encoded = Convert.ToHexStringLower(path);
        }
        catch (EncoderFallbackException) { throw new AdbTransportException("FAST_DESCRIPTOR_PATH_UTF8_REQUIRED"); }
        return new(scope, encoded, stamp, peer);
    }

    internal static void RequireFixture(G4DescriptorSourceScope scope)
    {
        string root = scope.Root;
        if (scope.Job.Value == Guid.Empty || scope.Generation == Guid.Empty || scope.HelperInstance == Guid.Empty
            || !root.StartsWith(FixtureRootPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(root.AsSpan(FixtureRootPrefix.Length), "N", out Guid fixture) || fixture == Guid.Empty
            || !root.AsSpan(FixtureRootPrefix.Length).SequenceEqual(fixture.ToString("N"))
            || scope.Device.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
            throw new AdbTransportException("FAST_DESCRIPTOR_SCOPE_REFUSED");
    }

    internal async ValueTask<IFastDownloadPayload> OpenAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0) throw new AdbTransportException("FAST_DESCRIPTOR_ATTEMPT_CONSUMED");
        CancellationToken revoked = _peer.Revoked;
        CancellationTokenSource? lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, revoked);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(OpenDeadline);
        Stream? receiveWire = null;
        IFastDownloadPayload? receive = null;
        try
        {
            await RequireCurrentAsync(deadline.Token).ConfigureAwait(false);
            Guid observeChallenge = Guid.NewGuid();
            AdbDescriptorReadStamp observed;
            string observeService = Service("--observe-source-lab", _planned.Length.ToString("x16", CultureInfo.InvariantCulture), observeChallenge);
            await using (Stream metadataWire = await ConnectAsync(deadline.Token).ConfigureAwait(false))
            {
                await BeginServiceAsync(metadataWire, observeService, deadline.Token).ConfigureAwait(false);
                observed = await AdbDescriptorReadWire.ObserveAsync(metadataWire, _planned.Length, observeChallenge, deadline.Token).ConfigureAwait(false);
            }
            if (!observed.MatchesPlanningStamp(_planned)) throw new AdbTransportException("FAST_DESCRIPTOR_PLANNED_STAMP_CHANGED");
            await RequireCurrentAsync(deadline.Token).ConfigureAwait(false);
            Guid readChallenge = Guid.NewGuid();
            string readService = Service("--stream-source-lab", observed.ToCommandToken(), readChallenge);
            receiveWire = await ConnectAsync(deadline.Token).ConfigureAwait(false);
            await BeginServiceAsync(receiveWire, readService, deadline.Token).ConfigureAwait(false);
            Stream accepted = receiveWire;
            receiveWire = null;
            receive = await AdbDescriptorReadWire.OpenAsync(accepted, observed, readChallenge, lifetime.Token,
                opening: deadline.Token).ConfigureAwait(false);
            await RequireCurrentAsync(deadline.Token).ConfigureAwait(false);
            var bound = new BoundPayload(this, receive, lifetime);
            receive = null;
            lifetime = null;
            return bound;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !revoked.IsCancellationRequested)
        { throw new AdbTransportException("FAST_DESCRIPTOR_CHANNEL_OPEN_TIMEOUT"); }
        catch (Exception failure) when (failure is IOException and not AdbTransportException or SocketException)
        { throw new AdbTransportException("FAST_DESCRIPTOR_CHANNEL_LOST"); }
        finally
        {
            try
            {
                if (receive is not null) await receive.DisposeAsync().ConfigureAwait(false);
                if (receiveWire is not null) await receiveWire.DisposeAsync().ConfigureAwait(false);
            }
            finally { lifetime?.Dispose(); }
        }
    }

    internal const string VerifyHelper = AdbDescriptorWireCommands.VerifyExecutable;

    internal const string VerifyAndRun = "[ \"$#\" -eq 8 ] || exit 80; " +
        "case \"$5\" in --observe-source-lab|--stream-source-lab) ;; *) exit 81 ;; esac; " + VerifyHelper +
        "exec /proc/self/fd/3 \"$5\" \"$6\" \"$7\" \"$8\" </dev/null";

    internal static readonly string VerifiedServicePrefix =
        "shell,v2,raw:/system/bin/sh -c '" + VerifyAndRun.Replace("'", "'\\''", StringComparison.Ordinal) + "' fst-source-read ";

    private string Service(string command, string stampOrLength, Guid challenge)
    {
        string name = _peer.ExecutableName;
        if (!G4SourceReaderInstallIntent.IsExecutableName(name))
            throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_NAME_UNCONFIRMED");
        return VerifiedServicePrefix
            + FormattableString.Invariant($"/data/local/tmp/.fst-fast-read-{_scope.Job}/{name} {_pin.Bytes} {_pin.Bytes + 1} {_pin.Sha256} {command} {_hexPath} {stampOrLength} {challenge:N}");
    }

    private async ValueTask RequireCurrentAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actual = await _peer.ConfirmCurrentAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (actual != _scope) throw new AdbTransportException("FAST_DESCRIPTOR_OWNER_CHANGED");
    }

    private async ValueTask<Stream> ConnectAsync(CancellationToken token)
    {
        Stream wire = await _peer.ConnectOwnedAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!wire.CanRead || !wire.CanWrite) throw new AdbTransportException("FAST_DESCRIPTOR_WIRE_NOT_DUPLEX");
            return wire;
        }
        catch { await wire.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async ValueTask BeginServiceAsync(Stream wire, string service, CancellationToken token)
    {
        await SendAsync(wire, "host:transport-id:" + _scope.Device.TransportId, token).ConfigureAwait(false);
        await SendAsync(wire, service, token).ConfigureAwait(false);
    }

    internal static ValueTask SendAsync(Stream wire, string service, CancellationToken token) =>
        AdbDescriptorWireCommands.SendAsync(wire, service, token, allowFixedScriptLineFeeds: true);

    private sealed class BoundPayload(G4DescriptorSourceChannelLab owner, IFastDownloadPayload receive,
        CancellationTokenSource lifetime) : IFastDownloadPayload
    {
        private readonly CancellationToken _token = lifetime.Token;
        private int _disposed, _completionAttempted;

        public Stream Content
        {
            get { ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this); _token.ThrowIfCancellationRequested(); return receive.Content; }
        }

        public async ValueTask RequireCompleteAsync(CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Interlocked.Exchange(ref _completionAttempted, 1) != 0)
                throw new AdbTransportException("FAST_DESCRIPTOR_COMPLETION_CONSUMED");
            using var completion = CancellationTokenSource.CreateLinkedTokenSource(_token, token);
            completion.CancelAfter(OpenDeadline);
            await receive.RequireCompleteAsync(completion.Token).ConfigureAwait(false);
            await owner.RequireCurrentAsync(completion.Token).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { await receive.DisposeAsync().ConfigureAwait(false); }
            finally { lifetime.Dispose(); }
        }
    }
}
#endif
