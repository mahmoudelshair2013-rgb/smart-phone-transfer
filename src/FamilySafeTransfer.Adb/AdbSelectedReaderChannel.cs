using System.Globalization;
using System.Net.Sockets;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Resolve a pinned helper for a specific job. The owned deployment operation binds this location after readback.</summary>
internal sealed class FastSelectedReaderLocation
{
    internal FastSelectedReaderLocation(FastDownloadAdmission admission, FastDownloadPlanningSnapshot plan, string abi, string name,
        string objectBinding)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(plan);
        admission.RequireObservedPlan(plan.Plan);
        if (plan.Plan.JobId.Value == Guid.Empty || !FastSelectedReaderInstallIntent.IsReaderName(name)
            || !IsLowerDigest(objectBinding))
            throw new AdbTransportException("FAST_SELECTED_READER_LOCATION_REFUSED");
        (Bytes, Sha256) = ForAbi(abi);
        Admission = admission;
        Plan = plan;
        ObjectBinding = objectBinding;
        Path = $"/data/local/tmp/.fst-selected-read-{plan.Plan.JobId}/{name}";
    }

    internal static (int Bytes, string Sha256) ForAbi(string abi) => abi switch
        {
            "arm64-v8a" => (9112, "e45ebb70e9e4110e955d44e8ef9fc2dcfbae735d7f1aff476524466941b4e9b9"),
            "armeabi-v7a" => (10972, "9a40f866001dad77db96a064c5c30598c9561aa8d8828b423c686d39a3e39102"),
            "x86_64" => (9472, "071e4fe60bcab555001b1dc61dbae7fd218dd554edd2ebdcb501d4dc4804e409"),
            _ => throw new AdbTransportException("FAST_SELECTED_READER_ABI_REFUSED"),
        };

    internal static bool IsLowerDigest(string? value) => value is { Length: 64 }
        && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal FastDownloadAdmission Admission { get; }
    internal FastDownloadPlanningSnapshot Plan { get; }
    internal string Path { get; }
    internal int Bytes { get; }
    internal string Sha256 { get; }
    internal string ObjectBinding { get; }
}

/// <summary>Read-only channel for an already present selected-reader candidate and a live owned USB lease.
/// No helper deployment, authorization prompt, Windows effects or Desktop call site is part of this channel.</summary>
internal sealed class AdbSelectedReaderChannel : IFastSelectedDownloadSource
{
    internal const string VerifyBoundObject = "obj=$(/system/bin/toybox stat -L -c '%d:%i' /proc/self/fd/0 <&3) || exit 91; " +
        "actual=$(printf '%s|%s' \"$db\" \"$obj\" | /system/bin/toybox sha256sum) || exit 91; " +
        "[ \"${actual%% *}\" = \"$5\" ] || exit 91; ";
    internal const string VerifyAndRun = "case \"$6:$#\" in " +
        "--observe-selected-directory:9|--observe-selected-file:10|--stream-selected-file:10) ;; *) exit 81 ;; esac; " +
        AdbDescriptorWireCommands.VerifyExecutable + VerifyBoundObject + "shift 5; exec /proc/self/fd/3 \"$@\" </dev/null";
    internal static readonly string ServicePrefix =
        "shell,v2,raw:/system/bin/sh -c '" + VerifyAndRun.Replace("'", "'\\''", StringComparison.Ordinal) + "' fst-selected-read ";
    private static readonly TimeSpan ControlDeadline = TimeSpan.FromSeconds(15);
    private static readonly string StampBudget = new('0', 112);
    private readonly FastSelectedReaderLocation _helper;
    private readonly FastCopyNameApproval? _boundApproval;
    private readonly FastSelectedReaderScope _scope;
    private readonly AdbFastUsbLeaseObserver _observer;
    private readonly Func<CancellationToken, ValueTask<Stream>> _connectOwned;
    private readonly CancellationToken _leaseRevoked, _serverRevoked;
    private readonly Dictionary<string, AdbDescriptorDirectoryReceipt.DirectoryIdentity> _directories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _spent = new(StringComparer.Ordinal);
    private int _busy, _retired;

    private AdbSelectedReaderChannel(FastSelectedReaderLocation helper, FastSelectedReaderScope scope,
        AdbFastUsbLeaseObserver observer, Func<CancellationToken, ValueTask<Stream>> connectOwned,
        CancellationToken leaseRevoked, CancellationToken serverRevoked, FastCopyNameApproval? boundApproval)
    {
        _helper = helper; _scope = scope; _observer = observer; _connectOwned = connectOwned;
        _leaseRevoked = leaseRevoked; _serverRevoked = serverRevoked;
        _boundApproval = boundApproval;
    }

    internal static AdbSelectedReaderChannel Compose(FastSelectedReaderLocation helper, Func<Guid?> currentLease,
        AdbFastUsbLeaseObserver observer, Func<CancellationToken, ValueTask<Stream>> connectOwned,
        CancellationToken leaseRevoked, CancellationToken serverRevoked, CancellationToken token, FastCopyNameApproval? boundApproval = null)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(observer);
        ArgumentNullException.ThrowIfNull(connectOwned);
        token.ThrowIfCancellationRequested();
        leaseRevoked.ThrowIfCancellationRequested();
        serverRevoked.ThrowIfCancellationRequested();
        observer.RequireAdmission(helper.Admission);
        observer.RequireCurrent(token);
        var scope = FastSelectedReaderScope.Bind(helper.Admission, helper.Plan, currentLease, leaseRevoked, token);
        if (boundApproval is not null && (!ReferenceEquals(boundApproval.Review.Admission, helper.Admission)
            || !ReferenceEquals(boundApproval.Review.Plan, helper.Plan.Plan)))
            throw Refused("FAST_SELECTED_READER_REVIEW_NOT_BOUND");
        return new(helper, scope, observer, connectOwned, leaseRevoked, serverRevoked, boundApproval);
    }

    ValueTask IFastSelectedDownloadSource.RequireExecutionAsync(FastDownloadPlanningSnapshot snapshot,
        FastCopyNameApproval approval, CancellationToken token)
    {
        if (!ReferenceEquals(snapshot, _helper.Plan) || _boundApproval is null || !ReferenceEquals(approval, _boundApproval))
            throw Refused("FAST_SELECTED_READER_REVIEW_NOT_BOUND");
        return RequireAuditLeaseAsync(_helper.Admission, token);
    }

    ValueTask IFastAuditSourceReader.RequireLeaseAsync(FastDownloadAdmission admission, CancellationToken token) =>
        RequireAuditLeaseAsync(admission, token);

    ValueTask<IReadOnlyList<AndroidDirectoryEntry>> IFastAuditSourceReader.InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token) => InventoryAsync(job, device, directory, token);

    ValueTask<AndroidFileStamp> IFastAuditSourceReader.ReadStampAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root,
        CanonicalAndroidPath file, CancellationToken token)
    {
        if (!_helper.Plan.SourceStamps.TryGetValue(file.Canonical, out var stamp))
            throw Refused("FAST_SELECTED_READER_FILE_NOT_BOUND");
        return ObserveFileAsync(new(job, device, root, file, stamp.Length), token);
    }

    ValueTask<IFastDownloadPayload> IFastSelectedDownloadSource.OpenPayloadAsync(AndroidDownloadPayloadRequest request,
        FastCopyNameApproval approval, CancellationToken token) =>
        _boundApproval is not null ? OpenPayloadAsync(request, approval, token)
            : throw Refused("FAST_SELECTED_READER_REVIEW_NOT_BOUND");

    private async ValueTask RequireAuditLeaseAsync(FastDownloadAdmission admission, CancellationToken token)
    {
        if (!ReferenceEquals(admission, _helper.Admission)) throw Refused("FAST_SELECTED_READER_LEASE_NOT_BOUND");
        EnsureNotRevoked(token);
        if (Volatile.Read(ref _retired) != 0) throw Refused("FAST_SELECTED_READER_CHANNEL_RETIRED");
        try
        {
            using var live = Link(token);
            live.CancelAfter(ControlDeadline);
            await RequireUsbAsync(live.Token).ConfigureAwait(false);
            EnsureNotRevoked(live.Token);
            if (Volatile.Read(ref _retired) != 0) throw Refused("FAST_SELECTED_READER_CHANNEL_RETIRED");
        }
        catch (Exception error) { throw Retire(error, token); }
    }

    internal void RequireInstallablePlanFrames(FastCopyNameApproval approval, CancellationToken token)
    {
        var plan = _helper.Plan.Plan;
        var admission = _helper.Admission;
        DirectoryFits(admission.SourceRoot);
        for (int index = 0; index < plan.Entries.Count; index++)
        {
            var row = plan.Entries[index];
            var path = CanonicalAndroidPath.Parse(row.SourcePath);
            if (row.Kind == TransferEntryKind.Directory) { DirectoryFits(path); continue; }
            var input = new AndroidDownloadPayloadRequest(plan.JobId, admission.Device, admission.SourceRoot, path, row.Length);
            _ = MakeService("--observe-selected-file", _scope.ObserveFile(input, token), "0000000000000000", Guid.Empty);
            if (approval.Decisions[index].Action != FastCopyNameAction.Skip)
                _ = MakeService("--stream-selected-file", _scope.ReadFile(input, approval, token), StampBudget, Guid.Empty);
        }
        void DirectoryFits(CanonicalAndroidPath path) => _ = MakeService("--observe-selected-directory",
            _scope.Directory(plan.JobId, admission.Device, path, token), null, Guid.Empty);
    }

    internal async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token)
    {
        var address = _scope.Directory(job, device, directory, token);
        Guid nonce = Guid.NewGuid();
        string service = MakeService("--observe-selected-directory", address, null, nonce);
        Enter(token);
        try
        {
            using var live = Link(token);
            live.CancelAfter(ControlDeadline);
            AdbDescriptorDirectoryReceipt receipt;
            await using (Stream wire = await OpenServiceAsync(service, live.Token).ConfigureAwait(false))
                receipt = await AdbDescriptorReadWire.ReadDirectoryAsync(wire, directory, nonce, live.Token).ConfigureAwait(false);
            await RequireUsbAsync(live.Token).ConfigureAwait(false);
            if (_directories.TryGetValue(directory.Canonical, out var prior) && prior != receipt.Identity)
                throw Refused("FAST_SELECTED_READER_DIRECTORY_CHANGED");
            _directories[directory.Canonical] = receipt.Identity;
            return receipt.Children;
        }
        catch (Exception error) { throw Retire(error, token); }
        finally { Leave(); }
    }

    internal async ValueTask<AndroidFileStamp> ObserveFileAsync(AndroidDownloadPayloadRequest request, CancellationToken token)
    {
        var address = _scope.ObserveFile(request, token);
        Guid nonce = Guid.NewGuid();
        string service = MakeService("--observe-selected-file", address, request.ExpectedLength.ToString("x16", CultureInfo.InvariantCulture), nonce);
        Enter(token);
        try
        {
            using var live = Link(token);
            live.CancelAfter(ControlDeadline);
            _ = await ReadSameStampAsync(request, service, nonce, live.Token).ConfigureAwait(false);
            return _helper.Plan.SourceStamps[request.File.Canonical];
        }
        catch (Exception error) { throw Retire(error, token); }
        finally { Leave(); }
    }

    internal async ValueTask<IFastDownloadPayload> OpenPayloadAsync(AndroidDownloadPayloadRequest request,
        FastCopyNameApproval approval, CancellationToken token)
    {
        if (_boundApproval is not null && !ReferenceEquals(approval, _boundApproval))
            throw Refused("FAST_SELECTED_READER_REVIEW_NOT_BOUND");
        var address = _scope.ReadFile(request, approval, token);
        Guid observation = Guid.NewGuid(), reading = Guid.NewGuid();
        string metadata = MakeService("--observe-selected-file", address, request.ExpectedLength.ToString("x16", CultureInfo.InvariantCulture), observation);
        // The stamp token is fixed length. Reject an over-budget pair before opening even the metadata service.
        _ = MakeService("--stream-selected-file", address, StampBudget, reading);
        Enter(token);
        CancellationTokenSource? live = null;
        IFastDownloadPayload? payload = null;
        bool transferred = false;
        try
        {
            if (!_spent.Add(request.File.Canonical)) throw Refused("FAST_SELECTED_READER_PAYLOAD_ALREADY_SPENT");
            live = Link(token);
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(live.Token);
            opening.CancelAfter(ControlDeadline);
            var stamp = await ReadSameStampAsync(request, metadata, observation, opening.Token).ConfigureAwait(false);
            string service = MakeService("--stream-selected-file", address, stamp.ToCommandToken(), reading);
            Stream wire = await OpenServiceAsync(service, opening.Token).ConfigureAwait(false);
            payload = await AdbDescriptorReadWire.OpenAsync(wire, stamp, reading, live.Token, opening: opening.Token).ConfigureAwait(false);
            await RequireUsbAsync(opening.Token).ConfigureAwait(false);
            var wrapped = new Payload(this, payload, live);
            transferred = true;
            return wrapped;
        }
        catch (Exception error) { throw Retire(error, token); }
        finally
        {
            if (!transferred)
            {
                try { if (payload is not null) await payload.DisposeAsync().ConfigureAwait(false); }
                finally { live?.Dispose(); Leave(); }
            }
        }
    }

    private async ValueTask<AdbDescriptorReadStamp> ReadSameStampAsync(AndroidDownloadPayloadRequest request, string service,
        Guid nonce, CancellationToken token)
    {
        AdbDescriptorReadStamp observed;
        await using (Stream wire = await OpenServiceAsync(service, token).ConfigureAwait(false))
            observed = await AdbDescriptorReadWire.ObserveAsync(wire, request.ExpectedLength, nonce, token).ConfigureAwait(false);
        await RequireUsbAsync(token).ConfigureAwait(false);
        if (!observed.MatchesPlanningStamp(_helper.Plan.SourceStamps[request.File.Canonical]))
            throw Refused("FAST_SELECTED_READER_SOURCE_CHANGED");
        return observed;
    }

    private async ValueTask<Stream> OpenServiceAsync(string service, CancellationToken token)
    {
        await RequireUsbAsync(token).ConfigureAwait(false);
        Stream wire = await _connectOwned(token).ConfigureAwait(false);
        try
        {
            _observer.RequireCurrent(token);
            if (!wire.CanRead || !wire.CanWrite) throw Refused("FAST_SELECTED_READER_WIRE_NOT_DUPLEX");
            await AdbDescriptorWireCommands.SendAsync(wire, "host:transport-id:" + _helper.Admission.Device.TransportId, token).ConfigureAwait(false);
            _observer.RequireCurrent(token);
            await AdbDescriptorWireCommands.SendAsync(wire, service, token).ConfigureAwait(false);
            _observer.RequireCurrent(token);
            return wire;
        }
        catch { await wire.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async ValueTask RequireUsbAsync(CancellationToken token)
    {
        var seen = await _observer.ObserveAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!seen.AuthorizedUsb || seen.Device != _helper.Admission.Device || seen.LeaseGeneration != _helper.Admission.LeaseGeneration)
            throw Refused("FAST_SELECTED_READER_USB_NOT_CONFIRMED");
    }

    private string MakeService(string command, FastSelectedReaderAddress address, string? extra, Guid challenge)
    {
        string fixedArgs = FormattableString.Invariant(
            $"{_helper.Path} {_helper.Bytes} {_helper.Bytes + 1} {_helper.Sha256} {_helper.ObjectBinding} {command} {address.RootHex} {address.TargetHex}");
        string service = ServicePrefix + fixedArgs + (extra is null ? "" : " " + extra) + " " + challenge.ToString("N");
        AdbDescriptorWireCommands.RequireFrameable(service);
        return service;
    }

    private CancellationTokenSource Link(CancellationToken caller) =>
        CancellationTokenSource.CreateLinkedTokenSource(caller, _leaseRevoked, _serverRevoked);

    private void Enter(CancellationToken token)
    {
        EnsureNotRevoked(token);
        if (Volatile.Read(ref _retired) != 0) throw Refused("FAST_SELECTED_READER_CHANNEL_RETIRED");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw Refused("FAST_SELECTED_READER_CHANNEL_BUSY");
        if (Volatile.Read(ref _retired) != 0) { Leave(); throw Refused("FAST_SELECTED_READER_CHANNEL_RETIRED"); }
    }

    private void EnsureNotRevoked(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _leaseRevoked.ThrowIfCancellationRequested();
        _serverRevoked.ThrowIfCancellationRequested();
    }

    private void Leave() => Volatile.Write(ref _busy, 0);

    private Exception Retire(Exception error, CancellationToken caller)
    {
        Volatile.Write(ref _retired, 1);
        if (error is OperationCanceledException && !caller.IsCancellationRequested &&
            !_leaseRevoked.IsCancellationRequested && !_serverRevoked.IsCancellationRequested)
            return Refused("FAST_SELECTED_READER_CONTROL_TIMEOUT");
        if (error is IOException and not AdbTransportException or SocketException)
            return Refused("FAST_SELECTED_READER_WIRE_LOST");
        return error;
    }

    private static AdbTransportException Refused(string code) => new(code);

    private sealed class Payload(AdbSelectedReaderChannel owner, IFastDownloadPayload payload, CancellationTokenSource lifetime)
        : IFastDownloadPayload
    {
        private readonly CancellationToken _bound = lifetime.Token;
        private int _disposed, _completionAttempted, _completed;
        public Stream Content
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                owner._observer.RequireCurrent(_bound);
                return payload.Content;
            }
        }

        public async ValueTask RequireCompleteAsync(CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Interlocked.Exchange(ref _completionAttempted, 1) != 0) throw Refused("FAST_SELECTED_READER_COMPLETION_ALREADY_SPENT");
            using var control = CancellationTokenSource.CreateLinkedTokenSource(_bound, token);
            control.CancelAfter(ControlDeadline);
            try
            {
                await payload.RequireCompleteAsync(control.Token).ConfigureAwait(false);
                await owner.RequireUsbAsync(control.Token).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                Volatile.Write(ref _completed, 1);
            }
            catch (Exception error) { throw owner.Retire(error, token); }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (Volatile.Read(ref _completed) == 0) Volatile.Write(ref owner._retired, 1);
            try { await payload.DisposeAsync().ConfigureAwait(false); }
            finally { lifetime.Dispose(); owner.Leave(); }
        }
    }
}
