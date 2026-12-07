#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>One live in-memory admission and its initial plan; no saved-plan adoption or rebinding API.</summary>
public sealed class FastDescriptorPlanningSnapshotLab
{
    private int _flatBatchClaimed;

    internal FastDescriptorPlanningSnapshotLab(FastDownloadAdmission admission, FastDownloadPlanningSnapshot snapshot)
    {
        Admission = admission;
        Snapshot = snapshot;
    }

    public FastDownloadAdmission Admission { get; }
    public FastDownloadPlanningSnapshot Snapshot { get; }

    /// <summary>Spends this in-memory lab batch attempt. An alternate jobs directory cannot replay it.</summary>
    public void ClaimFlatBatchExecution()
    {
        if (Interlocked.Exchange(ref _flatBatchClaimed, 1) != 0)
            throw new DomainException("FAST_DESCRIPTOR_BATCH_ALREADY_SPENT");
    }
}

/// <summary>One fixture-bound, read-only descriptor source. The exact live owner and its audit remain mandatory.</summary>
public interface IFastDescriptorBatchSourceLab : IFastAuditSourceReader
{
    public CancellationToken Revoked { get; }
    public ValueTask RequireCurrentAsync(FastDescriptorPlanningSnapshotLab approved, CancellationToken token);
    public ValueTask<IFastDownloadPayload> OpenPayloadAsync(AndroidDownloadPayloadRequest request, CancellationToken token);
}

public sealed partial class BatchTransferCoordinator
{
    public async ValueTask<FastDescriptorPlanningSnapshotLab> ObserveFastDescriptorPlanLabAsync(FastDownloadAdmission admission,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(admission);
        FastDownloadPlanningSnapshot initial = await ObserveFastDownloadPlanAsync(admission.Device, admission.SourceRoot,
            admission.WindowsRoot, admission.Selected, token).ConfigureAwait(false);
        admission.RequireObservedPlan(initial.Plan);
        token.ThrowIfCancellationRequested();
        return new(admission, initial);
    }
}
#endif
