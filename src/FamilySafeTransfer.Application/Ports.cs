using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed record StageHandle(JobId JobId, EndpointKind Endpoint, string OpaquePath, string OwnershipToken);

public sealed record CommitRequest(
    JobId JobId,
    TransferDirection Direction,
    StageHandle Stage,
    string ApprovedFinalPath,
    Sha256Digest ExpectedDigest,
    long ExpectedLength);

public sealed record CommitResult(CommitOutcome Outcome, string EvidenceCode, string? Detail = null);

public sealed record JournalIntent(
    Guid IntentId,
    JobId JobId,
    string ItemId,
    TransferItemState FromState,
    TransferItemState TargetState,
    DateTimeOffset RecordedUtc);

public sealed record TransferCheckpoint(
    JobId JobId,
    string ItemId,
    TransferItemState State,
    long Version,
    DateTimeOffset UpdatedUtc,
    Guid? ActiveIntentId);

public enum AndroidDirectoryEntryKind
{
    File = 1,
    Directory = 2,
    Unsupported = 3,
}

public sealed record AndroidDirectoryEntry(
    CanonicalAndroidPath Path,
    AndroidDirectoryEntryKind Kind);

public interface ITransferFailureEvidence
{
    public string EvidenceCode { get; }
}

public interface ISafeCommitService
{
    public ValueTask<CommitResult> PublishNoClobberAsync(CommitRequest request, CancellationToken cancellationToken);
}

public interface IWindowsStageAllocator
{
    public ValueTask<StageHandle> CreateAsync(
        JobId jobId,
        string approvedFinalPath,
        CancellationToken cancellationToken);
}

public interface IReservedWindowsStageAllocator : IWindowsStageAllocator
{
    public ValueTask<StageHandle> CreateReservedAsync(StageCreationRequest request, CancellationToken cancellationToken);
}

/// <summary>Retains the actual approved parent path for a Windows destination operation.</summary>
public interface IWindowsDestinationScopeGuard
{
    public IDisposable HoldDestinationDirectory(string approvedDirectory);
}

/// <summary>A live allocation and publication capability, never reconstructed from saved job metadata.</summary>
public interface IRetainedWindowsStage : IAsyncDisposable
{
    public StageHandle Stage { get; }
    public long WrittenBytes { get; }
    public ValueTask<FileEvidence> ReceiveAsync(Stream payload, Func<CancellationToken, ValueTask> requireReceipt, CancellationToken cancellationToken);
    public ValueTask<CommitResult> PublishAsync(PublicationRequest request, CancellationToken cancellationToken);
}

public interface IRetainedWindowsStageFactory
{
    public ValueTask<IRetainedWindowsStage> CreateRetainedAsync(StageCreationRequest request, CancellationToken cancellationToken);
}

/// <summary>Download-only input to a qualified payload reader. No Windows destination is disclosed.</summary>
public sealed record AndroidDownloadPayloadRequest(JobId JobId, DeviceIdentity Device, CanonicalAndroidPath Root,
    CanonicalAndroidPath File, long ExpectedLength);

public interface IAndroidDownloadPayloadReader
{
    public ValueTask<IAndroidDownloadPayload> OpenAsync(AndroidDownloadPayloadRequest request, CancellationToken cancellationToken);
}

public interface IAndroidDownloadPayload : IAsyncDisposable
{
    public Stream Content { get; }
    public ValueTask RequireReceiptAsync(CancellationToken cancellationToken);
}

public interface IWindowsDestinationSpaceReader
{
    public ValueTask<DestinationSpaceObservation> ReadDestinationSpaceAsync(TransferManifest manifest, CancellationToken cancellationToken);
}

public interface IPlannedAndroidPreflight
{
    public ValueTask<DestinationSpaceObservation> PreflightAsync(TransferManifest manifest, CancellationToken cancellationToken);
}

/// <summary>A fresh named-probe intent must already be durable before any Android preflight effect.</summary>
public interface IRecordedAndroidPreflight
{
    public ValueTask<DestinationSpaceObservation> PreflightAsync(JobActionRequest request, CancellationToken cancellationToken);
}

public interface IWindowsFileEvidenceReader
{
    public ValueTask<FileEvidence> ReadAsync(
        string path,
        CancellationToken cancellationToken);
}

public interface ITransferJournal
{
    public ValueTask<JournalIntent> RecordIntentAsync(
        JobId jobId,
        string itemId,
        TransferItemState targetState,
        CancellationToken cancellationToken);

    public ValueTask<TransferCheckpoint> RecordOutcomeAsync(
        JournalIntent intent,
        CancellationToken cancellationToken);

    public ValueTask<TransferCheckpoint?> ReadCheckpointAsync(
        JobId jobId,
        string itemId,
        CancellationToken cancellationToken);

    public ValueTask<IReadOnlyList<JournalIntent>> ReadUnresolvedIntentsAsync(
        JobId jobId,
        CancellationToken cancellationToken);
}

/// <summary>One protected writer for two independently committed checkpoint transactions with no external effect
/// between them. An unconfirmed pair is not retried; external effects still use their own intent/outcome barriers.</summary>
public interface IConsecutiveCheckpointJournal
{
    public ValueTask<TransferCheckpoint> RecordConsecutiveCheckpointAsync(JobId jobId, string itemId,
        TransferItemState targetState, CancellationToken cancellationToken);
}

public interface IReadOnlyAndroidTransport
{
    public ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath root,
        CancellationToken cancellationToken);

    public ValueTask<FileEvidence> ReadEvidenceAsync(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath path,
        CancellationToken cancellationToken);
}

public interface IAndroidTransport : IReadOnlyAndroidTransport
{
    public ValueTask PullToOwnedStageAsync(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath source,
        StageHandle localStage,
        CancellationToken cancellationToken);

    public ValueTask PushToOwnedStageAsync(
        JobId jobId,
        DeviceIdentity device,
        string localSource,
        StageHandle androidStage,
        CancellationToken cancellationToken);

}

/// <summary>Optional read-only descriptor observation. It does not imply writer exclusion or retained protection.</summary>
public interface IAndroidDescriptorEvidenceReader
{
    public ValueTask<ReconciliationObservation> ReadDescriptorEvidenceAsync(ReconciliationTarget target, CancellationToken cancellationToken);
}

public interface IAndroidDestination
{
    public ValueTask PreflightAsync(JobId jobId, DeviceIdentity device, CanonicalAndroidPath root,
        long requiredBytes, AndroidPublicationPolicy publicationPolicy, CancellationToken cancellationToken);

    public ValueTask EnsureDirectoryAsync(JobId jobId, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken cancellationToken);

    public ValueTask<StageHandle> CreateStageAsync(JobId jobId, DeviceIdentity device, CanonicalAndroidPath finalPath, CancellationToken cancellationToken);

    public ValueTask<CommitResult> PublishAsync(JobId jobId, DeviceIdentity device, StageHandle stage, CanonicalAndroidPath finalPath, FileEvidence expected, CancellationToken cancellationToken);

    public ValueTask ReleaseVerifiedStageAsync(JobId jobId, DeviceIdentity device, StageHandle stage,
        CanonicalAndroidPath finalPath, FileEvidence expected, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public interface ITransferManifestJournal
{
    public ValueTask StorePlanAsync(TransferPlan plan, CancellationToken cancellationToken);

    public ValueTask StoreStageAsync(JobId jobId, string itemId, StageHandle stage, CancellationToken cancellationToken);
}

public interface IReservedAndroidDestination : IAndroidDestination
{
    public ValueTask<StageHandle> CreateReservedStageAsync(DeviceIdentity device,
        StageCreationRequest request, CancellationToken cancellationToken);
}

/// <summary>Persists and validates content anchors before a batch can mutate its destination.</summary>
public interface IContentBoundManifestJournal : ITransferManifestJournal
{
    public ValueTask StoreContentManifestAsync(TransferManifest manifest, CancellationToken cancellationToken);

    // A validated expected plan is required. This is not an arbitrary journal-to-executable-plan loader.
    public ValueTask<TransferManifest?> ReadContentManifestAsync(TransferPlan expectedPlan, CancellationToken cancellationToken);
}

public interface IStageCreationJournal : IContentBoundManifestJournal
{
    public ValueTask BeginStageCreationAsync(StageCreationRequest request, CancellationToken cancellationToken);

    public ValueTask ConfirmStageCreationAsync(StageCreationRequest request, StageHandle observedStage,
        CancellationToken cancellationToken);

    // Observations cannot be passed back as allocation requests. Reconciliation/replay is not implemented here.
    public ValueTask<StageCreationObservation?> ReadStageCreationAsync(TransferManifest expectedManifest,
        int entryIndex, CancellationToken cancellationToken);
}

public interface IPublicationJournal : IStageCreationJournal
{
    public ValueTask BeginPublicationAsync(PublicationRequest request, CancellationToken cancellationToken);

    public ValueTask RecordPublicationOutcomeAsync(PublicationRequest request, CommitResult result,
        CancellationToken cancellationToken);

    public ValueTask RecordPublicationReadbackAsync(PublicationRequest request, FileEvidence sourceAtFinal,
        FileEvidence finalDestination, CancellationToken cancellationToken);

    // Historical observation, not an executable recovery request or final job audit.
    public ValueTask<PublicationObservation?> ReadPublicationAsync(TransferManifest expectedManifest,
        int entryIndex, CancellationToken cancellationToken);
}

public interface IJobAuditJournal : IPublicationJournal
{
    public ValueTask BeginJobAuditAsync(JobAuditRequest request, CancellationToken cancellationToken);

    public ValueTask<JobAuditConclusion> CompleteJobAuditAsync(JobAuditRequest request, JobAuditReport report,
        CancellationToken cancellationToken);

    public ValueTask<JobAuditObservation?> ReadJobAuditAsync(TransferManifest expectedManifest, CancellationToken cancellationToken);
}

public interface IJobActionJournal
{
    public ValueTask BeginJobActionScopeAsync(JobAuditRequest request, CancellationToken cancellationToken);
    public ValueTask BeginJobActionAsync(JobActionRequest request, CancellationToken cancellationToken);
    public ValueTask ConfirmJobActionAsync(JobActionRequest request, JobActionObservation confirmation, CancellationToken cancellationToken);
    public ValueTask<JobActionScopeObservation?> ReadJobActionScopeAsync(TransferManifest manifest, CancellationToken cancellationToken);
}

public interface IJobActionBoundAndroidDestination
{
    public void BindJobActions(TransferManifest manifest, IJobActionJournal journal);
}

/// <summary>Read-only logical snapshot; never initializes, migrates or grants replay authority.</summary>
public interface IReadOnlyReconciliationJournal
{
    public ValueTask<ReconciliationSnapshot> ReadReconciliationSnapshotAsync(TransferPlan expectedPlan,
        CancellationToken cancellationToken);
}

/// <summary>Bounded local metadata discovery, with no executable resume or mutation surface.</summary>
public interface IReadOnlySavedJobJournal : IReadOnlyReconciliationJournal
{
    public ValueTask<SavedJobCatalog> ReadSavedJobCatalogAsync(int pageSize, CancellationToken cancellationToken);
    public ValueTask<SavedJobCandidate> ReadSavedJobCandidateAsync(SavedJobReference selection, CancellationToken cancellationToken);
}

public interface IReadOnlyReconciliationProbe
{
    public ValueTask<ReconciliationObservation> InspectAsync(ReconciliationTarget target, CancellationToken cancellationToken);
}

public interface IReadOnlySourceScopeInspector
{
    public ValueTask<SourceScopeInspection> InspectAsync(TransferManifest manifest, CancellationToken cancellationToken);
}

public sealed class TransferJournalException : IOException, ITransferFailureEvidence
{
    public TransferJournalException(string evidenceCode, Exception? innerException = null)
        : base(evidenceCode, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceCode);
        EvidenceCode = evidenceCode;
    }

    public string EvidenceCode { get; }
}
