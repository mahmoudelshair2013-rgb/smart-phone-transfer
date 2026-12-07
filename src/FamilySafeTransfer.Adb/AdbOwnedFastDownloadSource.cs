using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Composes a server-owned read-only source for an already approved inventory.
/// Point stamps and the later Sync command use separate Android descriptors. This is not
/// byte verification or a proof that the namespace cannot change between those opens.</summary>
internal sealed class AdbOwnedFastDownloadSource : IOwnedFastDownloadSource
{
    private readonly FastDownloadAdmission _admission;
    private readonly FastDownloadPlanningSnapshot _snapshot;
    private readonly AdbFastUsbLeaseObserver _usb;
    private readonly Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> _run;
    private readonly Func<CancellationToken, ValueTask<Stream>> _connectOwned;
    private readonly CancellationToken _leaseRevoked;
    private readonly CancellationToken _serverRevoked;

    private AdbOwnedFastDownloadSource(FastDownloadAdmission admission, FastDownloadPlanningSnapshot snapshot,
        AdbFastUsbLeaseObserver usb, Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> run,
        Func<CancellationToken, ValueTask<Stream>> connectOwned, CancellationToken leaseRevoked, CancellationToken serverRevoked)
    {
        _admission = admission; _snapshot = snapshot; _usb = usb; _run = run;
        _connectOwned = connectOwned; _leaseRevoked = leaseRevoked; _serverRevoked = serverRevoked;
    }

    internal static AdbScopedFastDownloadSource Bind(FastDownloadAdmission admission, FastDownloadPlanningSnapshot snapshot,
        Func<Guid?> currentLease, TrustedAdbBundle bundle, AdbPrivateServer server, CancellationToken leaseRevoked)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(snapshot);
        admission.RequireObservedPlan(snapshot.Plan);
        leaseRevoked.ThrowIfCancellationRequested();
        AdbFastUsbLeaseObserver usb = AdbFastUsbLeaseObserver.Bind(admission, currentLease, bundle, server);
        usb.RequireCurrent(leaseRevoked);
        var runner = new AdbProcessRunner(bundle, server);
        return Compose(admission, snapshot, usb, runner.ExecuteAsync,
            token => AdbFastOwnedLoopbackConnector.OpenAsync(server, admission, currentLease, token), leaseRevoked, server.IsolationBlockedToken);
    }

    // Return the checked source, not a caller-visible bare lane. The injected dependencies
    // permit a bounded offline test; Bind supplies the actual fixed process and loopback owner.
    internal static AdbScopedFastDownloadSource Compose(FastDownloadAdmission admission, FastDownloadPlanningSnapshot snapshot,
        AdbFastUsbLeaseObserver usb, Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> run,
        Func<CancellationToken, ValueTask<Stream>> connectOwned, CancellationToken leaseRevoked, CancellationToken serverRevoked)
    {
        ArgumentNullException.ThrowIfNull(usb);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(connectOwned);
        usb.RequireAdmission(admission);
        var owner = new AdbOwnedFastDownloadSource(admission, snapshot, usb, run, connectOwned, leaseRevoked, serverRevoked);
        return new(admission, snapshot, owner, leaseRevoked, owner.CollectSourceAsync);
    }

    private async ValueTask<IReadOnlyList<FastAuditSourceEntry>> CollectSourceAsync(CancellationToken token)
    {
        using var live = Link(token);
        var result = await FastSourceScopeCollector.CollectAsync(_admission, _snapshot, new AuditReader(this),
            _leaseRevoked, live.Token).ConfigureAwait(false);
        live.Token.ThrowIfCancellationRequested();
        return result;
    }

    public async ValueTask<FastDownloadUsbObservation> ObserveUsbAsync(CancellationToken token)
    {
        using var live = Link(token);
        return await _usb.ObserveAsync(live.Token).ConfigureAwait(false);
    }

    public async ValueTask<AndroidFileStamp> ReadStampAsync(AndroidDownloadPayloadRequest file, CancellationToken token)
    {
        RequireExactFile(file);
        using var live = Link(token);
        CancellationToken bound = live.Token;
        _usb.RequireCurrent(bound);
        AdbInvocation command = AdbInvocation.ReadOwnedFastSourceStamp(file);
        AdbExecutionResult result = await _run(command, bound).ConfigureAwait(false);
        _usb.RequireCurrent(bound);
        if (!result.IsSuccess || result.CommandKind != AdbCommandKind.ReadOwnedFastSourceStamp || result.StandardError.Length != 0)
            throw new AdbTransportException("FAST_OWNER_STAMP_UNCONFIRMED");
        return AdbFastSourceStamp.Parse(result.StandardOutput);
    }

    public async ValueTask<IFastDownloadPayload> OpenPayloadAsync(AndroidDownloadPayloadRequest file, CancellationToken token)
    {
        RequireExactFile(file);
        var live = Link(token);
        IFastDownloadPayload? payload = null;
        bool handedOff = false;
        try
        {
            CancellationToken bound = live.Token;
            _usb.RequireCurrent(bound);
            payload = await AdbReadOnlySyncPayload.OpenAsync(_connectOwned, _admission.Device, _admission.SourceRoot,
                file.File, file.ExpectedLength, static _ => { }, bound).ConfigureAwait(false);
            _usb.RequireCurrent(bound);
            var tracked = new LeaseBoundPayload(payload, _usb, live);
            handedOff = true;
            return tracked;
        }
        finally
        {
            if (!handedOff)
            {
                try { if (payload is not null) await payload.DisposeAsync().ConfigureAwait(false); }
                finally { live.Dispose(); }
            }
        }
    }

    private void RequireExactFile(AndroidDownloadPayloadRequest file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.JobId != _snapshot.Plan.JobId || file.Device != _admission.Device || file.Root.Canonical != _admission.SourceRoot.Canonical
            || !_snapshot.SourceStamps.TryGetValue(file.File.Canonical, out AndroidFileStamp? stamp) || stamp.Length != file.ExpectedLength)
            throw new AdbTransportException("FAST_OWNER_FILE_NOT_BOUND");
    }

    private CancellationTokenSource Link(CancellationToken token) =>
        CancellationTokenSource.CreateLinkedTokenSource(token, _leaseRevoked, _serverRevoked);

    private sealed class AuditReader(AdbOwnedFastDownloadSource owner) : IFastAuditSourceReader
    {
        private readonly HashSet<string> _directories = owner._snapshot.Plan.Entries
            .Where(static entry => entry.Kind == TransferEntryKind.Directory)
            .Select(static entry => entry.SourcePath).Append(owner._admission.SourceRoot.Canonical).ToHashSet(StringComparer.Ordinal);

        public ValueTask RequireLeaseAsync(FastDownloadAdmission admission, CancellationToken token)
        {
            owner._usb.RequireAdmission(admission);
            owner._usb.RequireCurrent(token);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
            CanonicalAndroidPath directory, CancellationToken token)
        {
            RequireJob(job, device);
            if (!_directories.Contains(directory.Canonical))
                throw new AdbTransportException("FAST_OWNER_AUDIT_DIRECTORY_NOT_BOUND");
            using var live = owner.Link(token);
            owner._usb.RequireCurrent(live.Token);
            AdbExecutionResult result = await owner._run(AdbInvocation.ListDirectory(device, directory), live.Token).ConfigureAwait(false);
            owner._usb.RequireCurrent(live.Token);
            if (!result.IsSuccess || result.CommandKind != AdbCommandKind.ListDirectory || result.StandardError.Length != 0)
                throw new AdbTransportException("FAST_OWNER_AUDIT_LIST_UNCONFIRMED");
            return AdbDirectoryListParser.Parse(directory, result.StandardOutput);
        }

        public ValueTask<AndroidFileStamp> ReadStampAsync(JobId job, DeviceIdentity device,
            CanonicalAndroidPath root, CanonicalAndroidPath file, CancellationToken token)
        {
            RequireJob(job, device);
            if (root.Canonical != owner._admission.SourceRoot.Canonical
                || !owner._snapshot.SourceStamps.TryGetValue(file.Canonical, out AndroidFileStamp? expected) || expected is null)
                throw new AdbTransportException("FAST_OWNER_FILE_NOT_BOUND");
            return owner.ReadStampAsync(new(job, device, root, file, expected.Length), token);
        }

        private void RequireJob(JobId job, DeviceIdentity device)
        {
            if (job != owner._snapshot.Plan.JobId || device != owner._admission.Device)
                throw new AdbTransportException("FAST_OWNER_AUDIT_JOB_NOT_BOUND");
        }
    }

    private sealed class LeaseBoundPayload(IFastDownloadPayload payload, AdbFastUsbLeaseObserver usb,
        CancellationTokenSource live) : IFastDownloadPayload
    {
        private readonly CancellationToken _bound = live.Token;
        private int _closed;

        public Stream Content
        {
            get { ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this); usb.RequireCurrent(_bound); return payload.Content; }
        }

        public async ValueTask RequireCompleteAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            using var completing = CancellationTokenSource.CreateLinkedTokenSource(_bound, cancellationToken);
            CancellationToken token = completing.Token;
            usb.RequireCurrent(token);
            await payload.RequireCompleteAsync(token).ConfigureAwait(false);
            usb.RequireCurrent(token);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { await payload.DisposeAsync().ConfigureAwait(false); }
            finally { live.Dispose(); }
        }
    }
}
