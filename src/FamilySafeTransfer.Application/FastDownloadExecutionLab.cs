#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>A transport must separately confirm complete payload reception and its original, still-authorized session.</summary>
public interface IFastDownloadExecutionSource : IAndroidTransport, IAndroidSourceStampReader
{
    public ValueTask RequireSessionAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CancellationToken token);

    public ValueTask<IFastDownloadPayload> OpenPayloadAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath root, CanonicalAndroidPath file, long expectedLength, CancellationToken token);
}

public interface IFastDownloadPayload : IAsyncDisposable
{
    public Stream Content { get; }
    public ValueTask RequireCompleteAsync(CancellationToken token);
}

public enum FastDownloadCollisionChoice { Stop = 1, SkipWithoutComparing = 2 }
public enum FastDownloadLabOutcome { CompletedWithoutContentCheck = 1, CompletedWithSkips = 2, NeedsAttention = 3, Cancelled = 4 }
public enum FastDownloadLabItemState { NotStarted = 0, DirectoryReady = 1, CopiedLengthChecked = 2, SkippedExistingUncompared = 3, Unconfirmed = 4 }
public enum FastDownloadLabPhase { Copying, Checking, FinalReview }

public sealed record FastDownloadLabProgress(FastDownloadLabPhase Phase, int HandledFiles, int PlannedFiles,
    string? CurrentFile, long? StagedBytes, long? PlannedBytes);

public sealed record FastDownloadLabItem(string DestinationRelativePath, TransferEntryKind Kind,
    FastDownloadLabItemState State, long? CheckedLength);

public sealed record FastDownloadLabReport(JobId Job, FastDownloadLabOutcome Outcome, string Reason,
    IReadOnlyList<FastDownloadLabItem> Items)
{
    public const string ContentAssurance = "LENGTH_ONLY_CONTENT_NOT_VERIFIED";
}
#endif
