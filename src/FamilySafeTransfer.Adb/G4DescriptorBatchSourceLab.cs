#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Uses the same private descriptor peer for every exact file in one laboratory selection.</summary>
internal sealed class G4DescriptorBatchSourceLab : IFastDescriptorBatchSourceLab
{
    private readonly FastDescriptorPlanningSnapshotLab _approved;
    private readonly IG4DescriptorSourcePeer _peer;
    private readonly IFastAuditSourceReader _audit;
    private readonly G4DescriptorSourceScope _scope;
    private readonly HashSet<string> _auditDirectories;
    private readonly G4DescriptorDirectoryChannelLab? _directoryChannel;
    private readonly HashSet<string> _opened = new(StringComparer.Ordinal);

    internal G4DescriptorBatchSourceLab(FastDescriptorPlanningSnapshotLab approved, Guid helperInstance,
        IG4DescriptorSourcePeer peer, IFastAuditSourceReader audit)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(audit);
        _approved = approved;
        _peer = peer;
        _audit = audit;
        FastDownloadAdmission admission = approved.Admission;
        _scope = new(approved.Snapshot.Plan.JobId, admission.Device, admission.LeaseGeneration, admission.SourceRoot.Canonical, helperInstance);
        G4DescriptorSourceChannelLab.RequireFixture(_scope);
        _auditDirectories = approved.Snapshot.Plan.Entries.Where(static entry => entry.Kind == TransferEntryKind.Directory)
            .Select(static entry => entry.SourcePath).Append(_scope.Root).ToHashSet(StringComparer.Ordinal);
        if (peer.Pin.ObservesDirectories) _directoryChannel = new(approved, _scope, peer);
        Revoked = peer.Revoked;
    }

    public CancellationToken Revoked { get; }

    public async ValueTask RequireCurrentAsync(FastDescriptorPlanningSnapshotLab approved, CancellationToken token)
    {
        if (!ReferenceEquals(approved, _approved)) throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_PLAN_CHANGED");
        RequireLive(token);
        var current = await _peer.ConfirmCurrentAsync(token).ConfigureAwait(false);
        RequireLive(token);
        if (current != _scope) throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_OWNER_CHANGED");
    }

    public ValueTask<IFastDownloadPayload> OpenPayloadAsync(AndroidDownloadPayloadRequest request, CancellationToken token)
    {
        RequireLive(token);
        var channel = G4DescriptorSourceChannelLab.Bind(_approved, request, _scope.HelperInstance, _peer);
        lock (_opened)
            if (!_opened.Add(request.File.Canonical)) throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_FILE_ALREADY_SPENT");
        return channel.OpenAsync(token);
    }

    public async ValueTask RequireLeaseAsync(FastDownloadAdmission admission, CancellationToken token)
    {
        if (!ReferenceEquals(admission, _approved.Admission)) throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_AUDIT_ADMISSION_CHANGED");
        await RequireCurrentAsync(_approved, token).ConfigureAwait(false);
        await _audit.RequireLeaseAsync(admission, token).ConfigureAwait(false);
        RequireLive(token);
    }

    public async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token)
    {
        RequireAuditAddress(job, device, token);
        if (!_auditDirectories.Contains(directory.Canonical))
            throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_AUDIT_DIRECTORY_REFUSED");
        if (_directoryChannel is not null)
            return await _directoryChannel.InventoryAsync(job, device, directory, token).ConfigureAwait(false);
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, Revoked);
        live.Token.ThrowIfCancellationRequested();
        var rows = await _audit.InventoryAsync(job, device, directory, live.Token).ConfigureAwait(false);
        live.Token.ThrowIfCancellationRequested();
        return rows;
    }

    public async ValueTask<AndroidFileStamp> ReadStampAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root,
        CanonicalAndroidPath file, CancellationToken token)
    {
        RequireAuditAddress(job, device, token);
        if (root.Canonical != _scope.Root) throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_AUDIT_ADDRESS_REFUSED");
        if (!_approved.Snapshot.SourceStamps.ContainsKey(file.Canonical)) throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_AUDIT_FILE_REFUSED");
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, Revoked);
        live.Token.ThrowIfCancellationRequested();
        var observed = await _audit.ReadStampAsync(job, device, root, file, live.Token).ConfigureAwait(false);
        live.Token.ThrowIfCancellationRequested();
        return observed;
    }

    private void RequireAuditAddress(JobId job, DeviceIdentity device, CancellationToken token)
    {
        RequireLive(token);
        if (job != _scope.Job || device != _scope.Device)
            throw new AdbTransportException("FAST_DESCRIPTOR_BATCH_AUDIT_ADDRESS_REFUSED");
    }

    private void RequireLive(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Revoked.ThrowIfCancellationRequested();
        _directoryChannel?.RequireUsable(token);
    }
}
#endif
