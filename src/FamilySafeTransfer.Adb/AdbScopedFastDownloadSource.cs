using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Observed by an existing owner, not supplied by the phone or recovered from a job log.</summary>
internal sealed record FastDownloadUsbObservation(Guid LeaseGeneration, DeviceIdentity Device, bool AuthorizedUsb);

/// <summary>A read-only port. An implementation must prove its private USB/process binding on each observation.
/// There is deliberately no command, socket address, destination path, or Android write method here.</summary>
internal interface IOwnedFastDownloadSource
{
    public ValueTask<FastDownloadUsbObservation> ObserveUsbAsync(CancellationToken token);
    public ValueTask<AndroidFileStamp> ReadStampAsync(AndroidDownloadPayloadRequest file, CancellationToken token);
    public ValueTask<IFastDownloadPayload> OpenPayloadAsync(AndroidDownloadPayloadRequest file, CancellationToken token);
}

/// <summary>Checks one inventory's exact approved files and live source around an injected read-only receive.
/// This does not implement owner discovery, allow a connection, or publish any file.</summary>
internal sealed class AdbScopedFastDownloadSource
{
    private readonly FastDownloadAdmission _admission;
    private readonly IOwnedFastDownloadSource _owner;
    private readonly Func<CancellationToken, ValueTask<IReadOnlyList<FastAuditSourceEntry>>>? _collectSource;
    private readonly JobId _job;
    private readonly CancellationToken _leaseRevoked;
    private readonly Dictionary<string, AndroidFileStamp> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _opened = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private bool _busy;
    private bool _retired;

    internal AdbScopedFastDownloadSource(FastDownloadAdmission admission, FastDownloadPlanningSnapshot snapshot,
        IOwnedFastDownloadSource owner, CancellationToken leaseRevoked,
        Func<CancellationToken, ValueTask<IReadOnlyList<FastAuditSourceEntry>>>? collectSource = null)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(owner);
        admission.RequireObservedPlan(snapshot.Plan);
        _admission = admission;
        _owner = owner;
        _collectSource = collectSource;
        _leaseRevoked = leaseRevoked;
        _job = snapshot.Plan.JobId;
        long mappingCharacters = 0;
        foreach (TransferEntry entry in snapshot.Plan.Entries)
        {
            mappingCharacters += (long)entry.SourcePath.Length + entry.DestinationRelativePath.Value.Length;
            if (mappingCharacters > FastDownloadAdmission.MaximumMappingCharacters)
                throw new DomainException("FAST_SOURCE_PLAN_MAPPING_LIMIT");
            if (entry.Kind != TransferEntryKind.File) continue;
            if (!snapshot.SourceStamps.TryGetValue(entry.SourcePath, out AndroidFileStamp? stamp) || stamp.Length != entry.Length)
                throw new DomainException("FAST_SOURCE_PLAN_STAMP_NOT_BOUND");
            AdbReadOnlySyncPayload.ValidatePath(admission.SourceRoot, CanonicalAndroidPath.Parse(entry.SourcePath), entry.Length);
            _files.Add(entry.SourcePath, stamp);
        }
        if (_files.Count == 0 || _files.Count != snapshot.SourceStamps.Count)
            throw new DomainException("FAST_SOURCE_PLAN_STAMP_NOT_BOUND");
    }

    /// <summary>One final source observation after all scoped payload receipts closed successfully.</summary>
    internal async ValueTask<IReadOnlyList<FastAuditSourceEntry>> CollectSourceAsync(CancellationToken token)
    {
        lock (_gate)
        {
            if (_retired || _busy) throw new AdbTransportException("FAST_SOURCE_RETIRED_OR_BUSY");
            _retired = true; // No new payloads or repeated final audit, including on error.
            if (_collectSource is null || _opened.Count != _files.Count)
                throw new AdbTransportException("FAST_SOURCE_AUDIT_RECEIPTS_REQUIRED");
        }

        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, _leaseRevoked);
        await RequireLeaseAsync(live.Token).ConfigureAwait(false);
        IReadOnlyList<FastAuditSourceEntry> observed = await _collectSource(live.Token).ConfigureAwait(false);
        await RequireLeaseAsync(live.Token).ConfigureAwait(false);
        return observed;
    }

    internal async ValueTask<IFastDownloadPayload> OpenAsync(AndroidDownloadPayloadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AndroidFileStamp before = Begin(request);
        IFastDownloadPayload? payload = null;
        CancellationTokenSource? receiveLifetime = null;
        bool handedOff = false;
        try
        {
            receiveLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _leaseRevoked);
            CancellationToken jobToken = receiveLifetime.Token;
            await RequireMatchingSourceAsync(request, before, jobToken).ConfigureAwait(false);
            payload = await _owner.OpenPayloadAsync(request, jobToken).ConfigureAwait(false);
            await RequireLeaseAsync(jobToken).ConfigureAwait(false);
            var guarded = new ScopedPayload(this, request, before, payload, receiveLifetime);
            handedOff = true;
            return guarded;
        }
        finally
        {
            if (!handedOff)
            {
                try { if (payload is not null) await payload.DisposeAsync().ConfigureAwait(false); }
                finally { receiveLifetime?.Dispose(); Finish(healthy: false); }
            }
        }
    }

    private AndroidFileStamp Begin(AndroidDownloadPayloadRequest request)
    {
        lock (_gate)
        {
            if (_retired || _busy) throw new AdbTransportException("FAST_SOURCE_RETIRED_OR_BUSY");
            if (_job != request.JobId || _admission.Device != request.Device || _admission.SourceRoot.Canonical != request.Root.Canonical
                || !_files.TryGetValue(request.File.Canonical, out AndroidFileStamp? stamp)
                || stamp.Length != request.ExpectedLength || !_opened.Add(request.File.Canonical))
            {
                _retired = true;
                throw new AdbTransportException("FAST_SOURCE_REQUEST_NOT_BOUND");
            }
            _busy = true;
            return stamp;
        }
    }

    private async ValueTask RequireLeaseAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FastDownloadUsbObservation state = await _owner.ObserveUsbAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!state.AuthorizedUsb || state.LeaseGeneration != _admission.LeaseGeneration || state.Device != _admission.Device)
            throw new AdbTransportException("FAST_SOURCE_USB_LEASE_LOST");
    }

    private async ValueTask RequireMatchingSourceAsync(AndroidDownloadPayloadRequest request, AndroidFileStamp expected, CancellationToken token)
    {
        await RequireLeaseAsync(token).ConfigureAwait(false);
        AndroidFileStamp current = await _owner.ReadStampAsync(request, token).ConfigureAwait(false);
        await RequireLeaseAsync(token).ConfigureAwait(false);
        if (current != expected) throw new AdbTransportException("FAST_SOURCE_OBSERVATION_CHANGED");
    }

    private void Finish(bool healthy)
    {
        lock (_gate) { _retired |= !healthy; _busy = false; }
    }

    private sealed class ScopedPayload(AdbScopedFastDownloadSource source, AndroidDownloadPayloadRequest request,
        AndroidFileStamp expected, IFastDownloadPayload inner, CancellationTokenSource receiveLifetime) : IFastDownloadPayload
    {
        private const int Open = 0;
        private const int Checking = 1;
        private const int Complete = 2;
        private const int Failed = 3;
        private const int Disposed = 4;
        private readonly CancellationToken _jobToken = receiveLifetime.Token;
        private int _state;

        public Stream Content
        {
            get
            {
                _jobToken.ThrowIfCancellationRequested();
                return Volatile.Read(ref _state) == Open
                    ? inner.Content : throw new AdbTransportException("FAST_SOURCE_PAYLOAD_NOT_OPEN");
            }
        }

        public async ValueTask RequireCompleteAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _state, Checking, Open) != Open)
                throw new AdbTransportException("FAST_SOURCE_RECEIPT_NOT_OPEN");
            try
            {
                using var completing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _jobToken);
                CancellationToken token = completing.Token;
                await source.RequireLeaseAsync(token).ConfigureAwait(false);
                await inner.RequireCompleteAsync(token).ConfigureAwait(false);
                await source.RequireMatchingSourceAsync(request, expected, token).ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref _state, Complete, Checking) != Checking)
                    throw new AdbTransportException("FAST_SOURCE_RECEIPT_NOT_OPEN");
            }
            catch
            {
                _ = Interlocked.CompareExchange(ref _state, Failed, Checking);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            int previous = Interlocked.Exchange(ref _state, Disposed);
            if (previous == Disposed) return;
            bool closed = false;
            try { await inner.DisposeAsync().ConfigureAwait(false); closed = true; }
            finally
            {
                receiveLifetime.Dispose();
                source.Finish(healthy: closed && previous == Complete && !_jobToken.IsCancellationRequested);
            }
        }
    }
}
