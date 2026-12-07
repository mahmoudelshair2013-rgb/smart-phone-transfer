#if FST_G4_JOURNAL_LAB
using System.Globalization;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>One completed laboratory batch; length and exact scope only, not SHA-256 or recovery authority.</summary>
public sealed class G4DescriptorFlatBatchReceiptLab
{
    internal G4DescriptorFlatBatchReceiptLab(JobId job, FastLengthOnlyJobReceipt receipt, FastDescriptorConflictPlanLab? decision)
    {
        Job = job; Files = receipt.Files; Bytes = receipt.Bytes; Assurance = receipt.Assurance;
        SkippedFiles = receipt.SkippedFiles; ConflictApprovalDigest = decision?.Digest;
    }

    public JobId Job { get; }
    public int Files { get; }
    public long Bytes { get; }
    public string Assurance { get; }
    public int SkippedFiles { get; }
    public string? ConflictApprovalDigest { get; }
}

/// <summary>Bounded flat synthetic batch only. No overwrite, destination subdirectories, retry or resume.</summary>
public static partial class G4DescriptorFlatBatchWindowsLab
{
    public const int MaximumFiles = 100;
    public const int MaximumFileBytes = 16 * 1024 * 1024;
    public const long MaximumBatchBytes = 128L * 1024 * 1024;

    public static string FixtureLeaf(int index) => (uint)index < MaximumFiles
        ? "batch-" + index.ToString("D3", CultureInfo.InvariantCulture) + ".bin"
        : throw new ArgumentOutOfRangeException(nameof(index));

    public static ValueTask<G4DescriptorFlatBatchReceiptLab> CopyAsync(FastDescriptorPlanningSnapshotLab approved,
        string jobsRoot, IFastDescriptorBatchSourceLab source, CancellationToken token, Action? stopOnUnconfirmedScope = null) =>
        CopyCoreAsync(approved, jobsRoot, source, requireEmptyDestination: true, token, stopOnUnconfirmedScope);

    /// <summary>Separate synthetic lane: unrelated destination entries may remain. A planned name
    /// already in use refuses the entire batch before any ledger or payload; it is not an existing match.
    /// This does not grant real-device, destination merge, rename or release authority.</summary>
    public static ValueTask<G4DescriptorFlatBatchReceiptLab> CopyWithUnrelatedDestinationEntriesAsync(
        FastDescriptorPlanningSnapshotLab approved, string jobsRoot, IFastDescriptorBatchSourceLab source,
        CancellationToken token, Action? stopOnUnconfirmedScope = null) =>
        CopyCoreAsync(approved, jobsRoot, source, requireEmptyDestination: false, token, stopOnUnconfirmedScope);

    private static async ValueTask<G4DescriptorFlatBatchReceiptLab> CopyCoreAsync(FastDescriptorPlanningSnapshotLab approved,
        string jobsRoot, IFastDescriptorBatchSourceLab source, bool requireEmptyDestination, CancellationToken token,
        Action? stopOnUnconfirmedScope, G4DescriptorWindowsNameApprovalLab? reviewed = null)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(source);
        CancellationToken revoked = source.Revoked;
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, revoked);
        CancellationToken active = live.Token;
        active.ThrowIfCancellationRequested();
        var admission = approved.Admission;
        var snapshot = approved.Snapshot;
        RequireFixture(admission, snapshot.Plan);
        FastDescriptorConflictPlanLab? decisions = reviewed?.Plan;
        if (decisions is { CopiedFiles: 0 }) throw new DomainException("FAST_DESCRIPTOR_REVIEW_NO_FILES_TO_COPY");
        approved.ClaimFlatBatchExecution();
        using var destination = WindowsTransferDestinationScope.Open(admission.WindowsRoot, stopOnUnconfirmedScope);
        if (reviewed is not null)
        {
            await RequireCurrentAsync(active).ConfigureAwait(false);
            RequireReviewedNamesStillCurrent(reviewed, destination, active, stopOnUnconfirmedScope);
        }
        else if (requireEmptyDestination)
        {
            if (Directory.EnumerateFileSystemEntries(admission.WindowsRoot).Any())
                throw new IOException("FAST_DESCRIPTOR_BATCH_DESTINATION_NOT_EMPTY");
        }
        else
        {
            await RequireCurrentAsync(active).ConfigureAwait(false);
            RequireUnclaimedDestinationNames(admission.WindowsRoot, snapshot.Plan, active);
            _ = destination.ValidateAndCapture();
        }

        await RequireCurrentAsync(active).ConfigureAwait(false);
        int planned = snapshot.Plan.Entries.Count;
        int firstIndex = decisions is null ? 0 : decisions.Decisions.First(static row => row.FinalRelativePath is not null).EntryIndex;
        var first = CreateRequest(firstIndex);
        FastLengthOnlyJobReceipt receipt;
        await using (var ledger = await SqliteLengthOnlyStageLedger.CreateNewForPublicationAsync(jobsRoot, first, active).ConfigureAwait(false))
        {
            for (int index = 0; index < planned; index++)
            {
                active.ThrowIfCancellationRequested();
                if (decisions?.Decisions[index].Action == FastDescriptorConflictActionLab.Skip) continue;
                var request = index == firstIndex ? first : CreateRequest(index);
                await G4DescriptorSingleFileWindowsLab.ReceiveAndPublishAsync(request, ledger, source.OpenPayloadAsync,
                    RequireCurrentAsync, revoked, active, stopOnUnconfirmedScope).ConfigureAwait(false);
            }

            receipt = await ledger.CompleteLengthOnlyJobAsync(snapshot,
                ct => FastSourceScopeCollector.CollectAsync(admission, snapshot, source, revoked, ct),
                RequireCurrentAsync, active).ConfigureAwait(false);
            if (receipt.Files != (decisions?.CopiedFiles ?? planned) || receipt.SkippedFiles != (decisions?.SkippedFiles ?? 0)
                || receipt.DirectoriesObserved != 0
                || receipt.Bytes != (decisions?.CopyBytes ?? snapshot.Plan.TotalBytes))
                throw new IOException("FAST_DESCRIPTOR_BATCH_CONCLUSION_UNCONFIRMED");
        }
        _ = destination.ValidateAndCapture();
        active.ThrowIfCancellationRequested();
        return new(snapshot.Plan.JobId, receipt, decisions);

        ValueTask RequireCurrentAsync(CancellationToken ct) => source.RequireCurrentAsync(approved, ct);
        LengthOnlyWindowsStageRequest CreateRequest(int index) => decisions is null
            ? LengthOnlyWindowsStageRequest.Create(admission, snapshot, index)
            : LengthOnlyWindowsStageRequest.CreateForConflictPlanLab(decisions, index);
    }

    private static void RequireUnclaimedDestinationNames(string root, TransferPlan plan, CancellationToken token)
    {
        var observed = ReadDestinationNameKeys(root, token);
        if (plan.Entries.Any(entry => observed.Contains(entry.DestinationRelativePath.ComparisonKey)))
            throw new IOException("FAST_DESCRIPTOR_BATCH_PLANNED_DESTINATION_OCCUPIED");
    }

    private static HashSet<string> ReadDestinationNameKeys(string root, CancellationToken token)
    {
        const int maximumObservedNames = 4096;
        const int maximumObservedCharacters = 512 * 1024;
        HashSet<string> names = new(StringComparer.Ordinal);
        EnumerationOptions options = new()
        {
            AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, ReturnSpecialDirectories = false,
        };
        int count = 0;
        int characters = 0;
        foreach (string path in Directory.EnumerateFileSystemEntries(root, "*", options))
        {
            token.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(path);
            characters += leaf.Length;
            if (++count > maximumObservedNames || characters > maximumObservedCharacters)
                throw new IOException("FAST_DESCRIPTOR_BATCH_DESTINATION_LISTING_LIMIT");
            // Check names only. Do not follow or open existing occupants, and do not
            // use metadata to infer equality. Unrepresentable names stop this lab lane.
            var existing = WindowsPathPolicy.ValidateRelativePath(leaf);
            names.Add(existing.ComparisonKey);
        }
        token.ThrowIfCancellationRequested();
        // This is a preflight, not a reservation. Each eventual publish still runs
        // its retained-object, native no-replace primitive against the exact final name.
        return names;
    }

    private static void RequireFixture(FastDownloadAdmission admission, TransferPlan plan)
    {
        const string prefix = "/storage/emulated/0/SmartPhoneTransfer-FastRead-";
        string root = admission.SourceRoot.Canonical;
        if (!root.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(root.AsSpan(prefix.Length), "N", out Guid fixture)
            || fixture == Guid.Empty || root != prefix + fixture.ToString("N") || plan.Entries.Count is < 2 or > MaximumFiles
            || plan.TotalBytes > MaximumBatchBytes || admission.Selected.Count != plan.Entries.Count
            || admission.Device.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
            throw new DomainException("FAST_DESCRIPTOR_BATCH_FIXTURE_REFUSED");
        for (int index = 0; index < plan.Entries.Count; index++)
        {
            TransferEntry entry = plan.Entries[index];
            string leaf = FixtureLeaf(index);
            if (entry.Kind != TransferEntryKind.File || entry.Length is < 0 or > MaximumFileBytes
                || entry.SourcePath != root + "/" + leaf || entry.DestinationRelativePath.Value != leaf)
                throw new DomainException("FAST_DESCRIPTOR_BATCH_FIXTURE_REFUSED");
        }
        admission.RequireObservedPlan(plan);
    }
}
#endif
