#if FST_G4_JOURNAL_LAB
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

public sealed class G4DescriptorSelectedTreeReceiptLab
{
    internal G4DescriptorSelectedTreeReceiptLab(JobId job, FastLengthOnlyJobReceipt receipt, int reusedDirectories)
    { Job = job; Files = receipt.Files; Directories = receipt.DirectoriesObserved; ReusedDirectories = reusedDirectories; Bytes = receipt.Bytes; Assurance = receipt.Assurance; SkippedFiles = receipt.SkippedFiles; }

    public JobId Job { get; }
    public int Files { get; }
    public int Directories { get; }
    public int ReusedDirectories { get; }
    public int CreatedDirectories => Directories - ReusedDirectories;
    public long Bytes { get; }
    public int SkippedFiles { get; }
    public string Assurance { get; }
}

/// <summary>Bounded synthetic tree into fixed NTFS. Existing directories may be held on the explicit populated route only.</summary>
public static partial class G4DescriptorSelectedTreeWindowsLab
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static ValueTask<G4DescriptorSelectedTreeReceiptLab> CopyAsync(FastDescriptorPlanningSnapshotLab approved,
        string jobsRoot, IFastDescriptorBatchSourceLab source, CancellationToken token, Action? stopOnUnconfirmedScope = null) =>
        CopyCoreAsync(approved, jobsRoot, source, token, stopOnUnconfirmedScope, populated: false);

    public static ValueTask<G4DescriptorSelectedTreeReceiptLab> CopyIntoPopulatedDestinationAsync(FastDescriptorPlanningSnapshotLab approved,
        string jobsRoot, IFastDescriptorBatchSourceLab source, CancellationToken token, Action? stopOnUnconfirmedScope = null) =>
        CopyCoreAsync(approved, jobsRoot, source, token, stopOnUnconfirmedScope, populated: true);

    private static async ValueTask<G4DescriptorSelectedTreeReceiptLab> CopyCoreAsync(FastDescriptorPlanningSnapshotLab approved,
        string jobsRoot, IFastDescriptorBatchSourceLab source, CancellationToken token, Action? stopOnUnconfirmedScope, bool populated,
        G4DescriptorTreeNameApprovalLab? approval = null)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(source);
        CancellationToken revoked = source.Revoked;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, revoked);
        CancellationToken active = lifetime.Token;
        active.ThrowIfCancellationRequested();
        RequireFixture(approved);
        var admission = approved.Admission;
        var snapshot = approved.Snapshot;
        var plan = snapshot.Plan;
        string root = admission.WindowsRoot;
        var choices = approval?.Plan;
        if (choices is { CopiedFiles: 0 }) throw new DomainException("FAST_DESCRIPTOR_TREE_REVIEW_NOTHING_TO_COPY");
        approved.ClaimFlatBatchExecution();
        using var destination = WindowsTransferDestinationScope.Open(root, stopOnUnconfirmedScope);
        if (!populated && Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("FAST_DESCRIPTOR_TREE_DESTINATION_NOT_EMPTY");
        var held = new Dictionary<string, (SafeFileHandle Handle, WindowsFileObjectId Identity)>(StringComparer.Ordinal);
        Dictionary<int, WindowsFileObjectId>? reused = populated ? [] : null;
        var volume = new WindowsHandleInformationReader().Read(destination.ParentHandle).Identity
            ?? throw new IOException("FAST_DESCRIPTOR_TREE_DESTINATION_ID_UNAVAILABLE");
        var tree = new PlannedTree(plan);
        int[] files = Enumerable.Range(0, plan.Entries.Count).Where(index => plan.Entries[index].Kind == TransferEntryKind.File
            && choices?.Decisions[index].Action != FastDescriptorConflictActionLab.Skip).ToArray();
        var first = MakeRequest(files[0]);
        try
        {
            if (populated) Inspect(capture: true, active);
            await RequireCurrentAsync(active).ConfigureAwait(false);
            // Recheck the entire approved selection before any directory or data effect.
            _ = await FastSourceScopeCollector.CollectAsync(admission, snapshot, source, revoked, active).ConfigureAwait(false);
            if (populated) Inspect(capture: false, active);
            await RequireCurrentAsync(active).ConfigureAwait(false);

            FastLengthOnlyJobReceipt result;
            await using (var ledger = await SqliteLengthOnlyStageLedger.CreateNewForTreePublicationLabAsync(jobsRoot, first, active, reused).ConfigureAwait(false))
            {
                foreach (int index in tree.Directories)
                {
                    string relative = plan.Entries[index].DestinationRelativePath.Value;
                    string directory = Path.Combine(root, relative);
                    string? parent = Path.GetDirectoryName(relative);
                    await RequireCurrentAsync(active).ConfigureAwait(false);
                    await ledger.BeginTreeDirectoryAsync(index, active).ConfigureAwait(false);
                    await RequireCurrentAsync(active).ConfigureAwait(false);
                    if (reused is not null && reused.TryGetValue(index, out var retained))
                    {
                        await ledger.ObserveTreeDirectoryAsync(index, retained, active).ConfigureAwait(false);
                        continue;
                    }
                    var parentHandle = string.IsNullOrEmpty(parent) ? destination.ParentHandle : held[parent].Handle;
                    SafeFileHandle? created = null;
                    try
                    {
                        created = WindowsNativePublication.CreateTreeDirectory(parentHandle, Path.GetFileName(relative));
                        var identity = RequireDirectory(destination, created, directory);
                        if (identity.VolumeSerial != volume.VolumeSerial) throw new IOException("FAST_DESCRIPTOR_TREE_DIRECTORY_VOLUME_CHANGED");
                        held.Add(relative, (created, identity));
                        created = null; // Keep the create-new object held through file publication and final audit.
                        await RequireCurrentAsync(active).ConfigureAwait(false);
                        await ledger.ObserveTreeDirectoryAsync(index, identity, active).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException or OperationCanceledException)
                    {
                        stopOnUnconfirmedScope?.Invoke();
                        throw;
                    }
                    finally { created?.Dispose(); }
                }

                foreach (int index in files)
                {
                    active.ThrowIfCancellationRequested();
                    var request = index == files[0] ? first : MakeRequest(index);
                    await G4DescriptorSingleFileWindowsLab.ReceiveAndPublishAsync(request, ledger, source.OpenPayloadAsync,
                        RequireCurrentAsync, revoked, active, stopOnUnconfirmedScope).ConfigureAwait(false);
                }

                result = await ledger.CompleteLengthOnlyJobAsync(snapshot, async ct =>
                {
                    var observed = await FastSourceScopeCollector.CollectAsync(admission, snapshot, source, revoked, ct).ConfigureAwait(false);
                    RequireDestinationTree(ct);
                    return observed;
                }, RequireCurrentAsync, active).ConfigureAwait(false);
            }
            _ = destination.ValidateAndCapture();
            active.ThrowIfCancellationRequested();
            if (result.Files != files.Length || result.DirectoriesObserved != tree.Directories.Length
                || result.Bytes != (choices?.CopyBytes ?? plan.TotalBytes) || result.SkippedFiles != (choices?.SkippedFiles ?? 0))
                throw new IOException("FAST_DESCRIPTOR_TREE_CONCLUSION_UNCONFIRMED");
            return new(plan.JobId, result, reused?.Count ?? 0);
        }
        finally
        {
            foreach (var item in held.Values.Reverse()) item.Handle.Dispose();
        }

        async ValueTask RequireCurrentAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            await source.RequireCurrentAsync(approved, ct).ConfigureAwait(false);
            try
            {
                _ = destination.ValidateAndCapture();
                foreach (var (relative, item) in held)
                {
                    ct.ThrowIfCancellationRequested();
                    if (RequireDirectory(destination, item.Handle, Path.Combine(root, relative)) != item.Identity)
                        throw new IOException("FAST_DESCRIPTOR_TREE_DIRECTORY_ID_CHANGED");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException)
            {
                stopOnUnconfirmedScope?.Invoke();
                throw;
            }
            ct.ThrowIfCancellationRequested();
        }

        LengthOnlyWindowsStageRequest MakeRequest(int index) => choices is null
            ? LengthOnlyWindowsStageRequest.Create(admission, snapshot, index)
            : LengthOnlyWindowsStageRequest.CreateForConflictPlanLab(choices, index);

        void Inspect(bool capture, CancellationToken ct)
        {
            var observed = ObservePopulated(tree, destination, volume, held, reused!, capture, ct, stopOnUnconfirmedScope);
            if (approval is null)
            {
                if (observed.OccupiedOriginals.Count != 0) throw new IOException("FAST_DESCRIPTOR_TREE_PLANNED_FILE_NAME_OCCUPIED");
                return;
            }
            if (!destination.ValidateAndCapture().SequenceEqual(approval.RootChain)
                || !Matches(reused!, approval.ReusedDirectories))
            {
                stopOnUnconfirmedScope?.Invoke();
                throw new IOException("FAST_DESCRIPTOR_TREE_REVIEW_SCOPE_CHANGED");
            }
            if (!Matches(observed.OccupiedOriginals, approval.OccupiedOriginals) || choices!.Decisions.Any(decision =>
                decision.Action == FastDescriptorConflictActionLab.KeepBoth && observed.OccupiedKeys.Contains(Key(decision.FinalRelativePath!))))
                throw new IOException("FAST_DESCRIPTOR_TREE_REVIEW_NAMES_CHANGED");
        }

        void RequireDestinationTree(CancellationToken ct)
        {
            int namesLeft = 4096, charactersLeft = 512 * 1024;
            foreach (int parentIndex in tree.Directories.Prepend(-1))
            {
                ct.ThrowIfCancellationRequested();
                string parent = parentIndex < 0 ? "" : plan.Entries[parentIndex].DestinationRelativePath.Value;
                string path = Path.Combine(root, parent);
                HashSet<string> expected = new(StringComparer.Ordinal);
                foreach (int index in tree.Children[parent])
                {
                    string? final = choices is null ? plan.Entries[index].DestinationRelativePath.Value : choices.Decisions[index].FinalRelativePath;
                    if (final is not null) expected.Add(Path.GetFileName(final));
                    if (approval is not null && approval.OccupiedOriginals.TryGetValue(index, out string? original)) expected.Add(original);
                }
                if (populated && (parentIndex < 0 || reused!.ContainsKey(parentIndex)))
                {
                    var actual = ReadNameKeys(path, ref namesLeft, ref charactersLeft, ct);
                    if (expected.Any(leaf => !actual.TryGetValue(Key(leaf), out string? existing) || existing != leaf))
                        throw new IOException("FAST_DESCRIPTOR_TREE_DESTINATION_CHANGED");
                    continue; // Other preexisting names are not opened or treated as job outputs.
                }
                foreach (string child in Directory.EnumerateFileSystemEntries(path, "*", TreeEnumeration))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!expected.Remove(Path.GetFileName(child))) throw new IOException("FAST_DESCRIPTOR_TREE_DESTINATION_CHANGED");
                }
                if (expected.Count != 0) throw new IOException("FAST_DESCRIPTOR_TREE_DESTINATION_CHANGED");
            }
        }
    }

    private static readonly EnumerationOptions TreeEnumeration = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    private static string Key(string leaf) => WindowsPathPolicy.ValidateRelativePath(leaf).ComparisonKey;

    private static Dictionary<string, string> ReadNameKeys(string path, ref int namesLeft, ref int charactersLeft, CancellationToken token)
    {
        Dictionary<string, string> actual = new(StringComparer.Ordinal);
        foreach (string child in Directory.EnumerateFileSystemEntries(path, "*", TreeEnumeration))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(child);
            charactersLeft -= name.Length;
            if (--namesLeft < 0 || charactersLeft < 0) throw new IOException("FAST_DESCRIPTOR_TREE_LISTING_LIMIT");
            if (!actual.TryAdd(Key(name), name)) throw new IOException("FAST_DESCRIPTOR_TREE_AMBIGUOUS_DESTINATION_NAMES");
        }
        return actual;
    }

    private static void RequireFixture(FastDescriptorPlanningSnapshotLab approved)
    {
        const string prefix = "/storage/emulated/0/SmartPhoneTransfer-FastRead-";
        var admission = approved.Admission;
        var plan = approved.Snapshot.Plan;
        string root = admission.SourceRoot.Canonical;
        if (!root.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(root.AsSpan(prefix.Length), "N", out Guid fixture)
            || fixture == Guid.Empty || root != prefix + fixture.ToString("N")
            || admission.Device.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)
            || plan.Entries.Count is < 2 or > G4DescriptorFlatBatchWindowsLab.MaximumFiles
            || plan.TotalBytes > G4DescriptorFlatBatchWindowsLab.MaximumBatchBytes
            || !plan.Entries.Any(static entry => entry.Kind == TransferEntryKind.File)
            || !plan.Entries.Any(static entry => entry.Kind == TransferEntryKind.Directory))
            throw new DomainException("FAST_DESCRIPTOR_TREE_PLAN_REFUSED");
        admission.RequireObservedPlan(plan);
        foreach (var entry in plan.Entries)
        {
            var segments = entry.SourcePath[(root.Length + 1)..].Split('/');
            try
            {
                if (segments.Length > (entry.Kind == TransferEntryKind.Directory ? 14 : 15)
                    || entry.Length > G4DescriptorFlatBatchWindowsLab.MaximumFileBytes
                    || StrictUtf8.GetByteCount(entry.SourcePath) > 1024
                    || segments.Any(segment => StrictUtf8.GetByteCount(segment) > 255))
                    throw new DomainException("FAST_DESCRIPTOR_TREE_PLAN_REFUSED");
            }
            catch (EncoderFallbackException) { throw new DomainException("FAST_DESCRIPTOR_TREE_PLAN_REFUSED"); }
        }
    }
}
#endif
