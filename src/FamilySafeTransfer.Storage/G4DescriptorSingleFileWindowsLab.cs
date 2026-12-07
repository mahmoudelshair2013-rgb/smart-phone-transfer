#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>A synthetic one-file acceptance lane, not product authority or content verification.</summary>
public static class G4DescriptorSingleFileWindowsLab
{
    public const string SourceLeaf = "seed.bin";
    public const int MaximumFixtureBytes = 128 * 1024;
    public const string CutLeaf = "cut.bin";
    public const int CutFixtureBytes = 16 * 1024 * 1024;
    public const int CutPrefixBytes = 2 * 1024 * 1024;

    public static ValueTask<string> CopyAsync(FastDescriptorPlanningSnapshotLab approved, string jobsRoot,
        Func<AndroidDownloadPayloadRequest, CancellationToken, ValueTask<IFastDownloadPayload>> open,
        IFastAuditSourceReader sourceAudit, Func<CancellationToken, ValueTask> requireCurrent, CancellationToken leaseRevoked,
        CancellationToken token, Action? stopOnUnconfirmedScope = null) =>
        CopyFixtureAsync(approved, jobsRoot, SourceLeaf, 1, MaximumFixtureBytes,
            open, sourceAudit, requireCurrent, leaseRevoked, token, stopOnUnconfirmedScope);

    public static ValueTask<string> CopyCutFixtureAsync(FastDescriptorPlanningSnapshotLab approved, string jobsRoot,
        Func<AndroidDownloadPayloadRequest, CancellationToken, ValueTask<IFastDownloadPayload>> open,
        IFastAuditSourceReader sourceAudit, Func<CancellationToken, ValueTask> requireCurrent, CancellationToken leaseRevoked,
        CancellationToken token, Action? stopOnUnconfirmedScope = null) =>
        CopyFixtureAsync(approved, jobsRoot, CutLeaf, CutFixtureBytes, CutFixtureBytes,
            open, sourceAudit, requireCurrent, leaseRevoked, token, stopOnUnconfirmedScope);

    private static async ValueTask<string> CopyFixtureAsync(FastDescriptorPlanningSnapshotLab approved, string jobsRoot,
        string leaf, int minimumLength, int maximumLength,
        Func<AndroidDownloadPayloadRequest, CancellationToken, ValueTask<IFastDownloadPayload>> open,
        IFastAuditSourceReader sourceAudit, Func<CancellationToken, ValueTask> requireCurrent, CancellationToken leaseRevoked,
        CancellationToken token, Action? stopOnUnconfirmedScope)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(sourceAudit);
        ArgumentNullException.ThrowIfNull(requireCurrent);
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, leaseRevoked);
        CancellationToken active = live.Token;
        active.ThrowIfCancellationRequested();
        var admission = approved.Admission;
        var snapshot = approved.Snapshot;
        string root = admission.SourceRoot.Canonical;
        const string prefix = "/storage/emulated/0/SmartPhoneTransfer-FastRead-";
        if (!root.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(root.AsSpan(prefix.Length), "N", out var fixture)
            || fixture == Guid.Empty || root != prefix + fixture.ToString("N") || snapshot.Plan.Entries.Count != 1
            || snapshot.Plan.Entries[0] is not { Kind: TransferEntryKind.File } entry
            || entry.Length < minimumLength || entry.Length > maximumLength
            || entry.SourcePath != root + "/" + leaf || entry.DestinationRelativePath.Value != leaf)
            throw new DomainException("FAST_DESCRIPTOR_SINGLE_FILE_REFUSED");
        var request = LengthOnlyWindowsStageRequest.Create(admission, snapshot, 0);
        using var destination = WindowsTransferDestinationScope.Open(admission.WindowsRoot, stopOnUnconfirmedScope);
        if (Directory.EnumerateFileSystemEntries(admission.WindowsRoot).Any())
            throw new IOException("FAST_DESCRIPTOR_SINGLE_FILE_DESTINATION_NOT_EMPTY");

        await requireCurrent(active).ConfigureAwait(false);
        await using var ledger = await SqliteLengthOnlyStageLedger.CreateNewForPublicationAsync(jobsRoot, request, active).ConfigureAwait(false);
        await ReceiveAndPublishAsync(request, ledger, open, requireCurrent, leaseRevoked, active, stopOnUnconfirmedScope).ConfigureAwait(false);
        var receipt = await ledger.CompleteLengthOnlyJobAsync(snapshot,
            ct => FastSourceScopeCollector.CollectAsync(admission, snapshot, sourceAudit, leaseRevoked, ct),
            requireCurrent, active).ConfigureAwait(false);
        _ = destination.ValidateAndCapture();
        active.ThrowIfCancellationRequested();
        if (receipt.Files != 1 || receipt.DirectoriesObserved != 0 || receipt.Bytes != entry.Length)
            throw new IOException("FAST_DESCRIPTOR_SINGLE_FILE_CONCLUSION_UNCONFIRMED");
        return receipt.Assurance;
    }

    internal static async ValueTask ReceiveAndPublishAsync(LengthOnlyWindowsStageRequest request, SqliteLengthOnlyStageLedger ledger,
        Func<AndroidDownloadPayloadRequest, CancellationToken, ValueTask<IFastDownloadPayload>> open,
        Func<CancellationToken, ValueTask> requireCurrent, CancellationToken leaseRevoked, CancellationToken token,
        Action? stopOnUnconfirmedScope)
    {
        await using var stage = await WindowsLengthOnlyRetainedStage.CreateForPublicationAsync(request, ledger,
            requireCurrent, leaseRevoked, token, stopOnUnconfirmedScope).ConfigureAwait(false);
        var admission = request.Admission;
        var payloadRequest = new AndroidDownloadPayloadRequest(request.JobId, admission.Device, admission.SourceRoot,
            CanonicalAndroidPath.Parse(request.Entry.SourcePath), request.ExpectedLength);
        WindowsLengthOnlyStageReceipt received;
        await using (var content = await open(payloadRequest, token).ConfigureAwait(false))
            received = await stage.ReceiveAsync(content, token).ConfigureAwait(false);
        await stage.PublishAsync(received, token).ConfigureAwait(false);
    }
}
#endif
