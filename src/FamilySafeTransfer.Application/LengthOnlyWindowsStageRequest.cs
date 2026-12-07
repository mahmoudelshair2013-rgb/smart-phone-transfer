using System.Security.Cryptography;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>
/// A fresh in-memory reservation for one length-only Windows download stage.
/// Binding an observation is not proof of a current lease, durable creation intent,
/// filesystem ownership, content equality, publication or recovery authority.
/// </summary>
public sealed class LengthOnlyWindowsStageRequest
{
    private int _allocationClaimed;

    private LengthOnlyWindowsStageRequest(FastDownloadAdmission admission, TransferPlan plan,
        int entryIndex, AndroidFileStamp sourceStamp, string approvedFinalPath, StageHandle stage)
    {
        Admission = admission;
        Plan = plan;
        EntryIndex = entryIndex;
        Entry = plan.Entries[entryIndex];
        SourceStamp = sourceStamp;
        ApprovedFinalPath = approvedFinalPath;
        Stage = stage;
    }

    public FastDownloadAdmission Admission { get; }
    public TransferPlan Plan { get; }
    public int EntryIndex { get; }
    public TransferEntry Entry { get; }
    public AndroidFileStamp SourceStamp { get; }
    public JobId JobId => Plan.JobId;
    public Guid LeaseGeneration => Admission.LeaseGeneration;
    public string PlanDigest => Plan.Digest;
    public string ApprovedFinalPath { get; }
    public long ExpectedLength => Entry.Length;
    public StageHandle Stage { get; }

    public FastCopyNameApproval? SelectedNameApproval { get; private set; }

    public static LengthOnlyWindowsStageRequest CreateForSelectedNames(FastCopyNameApproval approval,
        FastDownloadPlanningSnapshot snapshot, int fileEntryIndex)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!ReferenceEquals(approval.Review.Plan, snapshot.Plan)
            || (uint)fileEntryIndex >= (uint)approval.Decisions.Count
            || approval.Decisions[fileEntryIndex] is not { FinalRelativePath: { } final } decision
            || decision.EntryIndex != fileEntryIndex || decision.Action is not (FastCopyNameAction.Copy or FastCopyNameAction.KeepBoth)
            || Path.GetDirectoryName(final) != Path.GetDirectoryName(decision.OriginalRelativePath))
            throw new DomainException("FAST_SELECTED_STAGE_NOT_APPROVED");

        var request = CreateCore(approval.Review.Admission, snapshot, fileEntryIndex, final);
        if (approval.Decisions.Any(candidate => candidate.FinalRelativePath is { } relative &&
            string.Equals(Path.Combine(request.Admission.WindowsRoot, relative), request.Stage.OpaquePath, StringComparison.OrdinalIgnoreCase)))
            throw new DomainException("FAST_SELECTED_STAGE_ALIASES_APPROVED_FINAL");
        request.SelectedNameApproval = approval;
        return request;
    }

#if FST_G4_JOURNAL_LAB
    public FastDescriptorConflictPlanLab? ConflictPlanLab { get; private set; }

    public static LengthOnlyWindowsStageRequest CreateForConflictPlanLab(FastDescriptorConflictPlanLab approval, int fileEntryIndex)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if ((uint)fileEntryIndex >= (uint)approval.Decisions.Count
            || approval.Decisions[fileEntryIndex] is not { EntryIndex: var approvedIndex, FinalRelativePath: { } final }
            || approvedIndex != fileEntryIndex || Path.GetDirectoryName(final) != Path.GetDirectoryName(approval.Decisions[fileEntryIndex].OriginalRelativePath))
            throw new DomainException("FAST_DESCRIPTOR_REVIEW_STAGE_NOT_APPROVED");

        var request = CreateCore(approval.Initial.Admission, approval.Initial.Snapshot, fileEntryIndex, final);
        if (approval.Decisions.Any(candidate => candidate.FinalRelativePath is { } relative &&
            string.Equals(Path.Combine(request.Admission.WindowsRoot, relative), request.Stage.OpaquePath, StringComparison.OrdinalIgnoreCase)))
            throw new DomainException("FAST_DESCRIPTOR_REVIEW_STAGE_ALIASES_APPROVED_FINAL");
        request.ConflictPlanLab = approval;
        return request;
    }
#endif

    /// <summary>
    /// Binds only the initial, unrenamed observed plan. The owner must independently check
    /// the live lease and record the exact creation intent before attempting allocation.
    /// </summary>
    public static LengthOnlyWindowsStageRequest Create(FastDownloadAdmission admission,
        FastDownloadPlanningSnapshot snapshot, int fileEntryIndex) =>
        CreateCore(admission, snapshot, fileEntryIndex, alternateFinal: null);

    private static LengthOnlyWindowsStageRequest CreateCore(FastDownloadAdmission admission,
        FastDownloadPlanningSnapshot snapshot, int fileEntryIndex, string? alternateFinal)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(snapshot);
        TransferPlan plan = snapshot.Plan;
        admission.RequireObservedPlan(plan);
        if (plan.JobId.Value == Guid.Empty || (uint)fileEntryIndex >= (uint)plan.Entries.Count
            || plan.Entries[fileEntryIndex].Kind != TransferEntryKind.File)
            throw new DomainException("LENGTH_ONLY_STAGE_EXACT_FILE_REQUIRED");

        TransferEntry entry = plan.Entries[fileEntryIndex];
        if (!snapshot.SourceStamps.TryGetValue(entry.SourcePath, out AndroidFileStamp? observed)
            || observed is null || observed.Length != entry.Length)
            throw new DomainException("LENGTH_ONLY_STAGE_SOURCE_STAMP_NOT_BOUND");

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(admission.WindowsRoot));
        string relative = alternateFinal is null ? entry.DestinationRelativePath.Value : WindowsPathPolicy.ValidateRelativePath(alternateFinal).Value;
        string final = Path.GetFullPath(Path.Combine(root, relative));
        if (!final.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("LENGTH_ONLY_STAGE_FINAL_OUTSIDE_ROOT");
        string? parent = Path.GetDirectoryName(final);
        if (parent is null) throw new DomainException("LENGTH_ONLY_STAGE_PARENT_REQUIRED");
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string stagePath = Path.Combine(parent, $".fst-stage-{plan.JobId}-{token}.part");
        // No allocation or existence check occurs here; a collision must refuse this exact
        // reservation rather than substitute a path after its durable intent was recorded.
        if (plan.Entries.Any(candidate => string.Equals(
                Path.GetFullPath(Path.Combine(root, candidate.DestinationRelativePath.Value)),
                stagePath, StringComparison.OrdinalIgnoreCase)))
            throw new DomainException("LENGTH_ONLY_STAGE_ALIASES_PLANNED_DESTINATION");

        return new(admission, plan, fileEntryIndex, observed, final,
            new(plan.JobId, EndpointKind.Windows, stagePath, token));
    }

    /// <summary>
    /// Spends this object's single allocation attempt. This is not a durable intent,
    /// allocation confirmation or permission to recreate a stage after interruption.
    /// </summary>
    public void ClaimAllocation()
    {
        if (Interlocked.CompareExchange(ref _allocationClaimed, 1, 0) != 0)
            throw new DomainException("LENGTH_ONLY_STAGE_ALLOCATION_ALREADY_CLAIMED");
    }
}
