using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>One bounded Fast download review and execution attempt on fixed NTFS.
/// Holds the destination through publication; never authorizes replacement, content verification or recovery.</summary>
public sealed class WindowsFastSelectedDestinationReview
{
    private readonly FastDownloadPlanningSnapshot _snapshot;
    private readonly WindowsDirectoryAnchor[] _rootChain;
    private readonly Dictionary<int, string> _originalOccupants;
    private readonly Dictionary<int, WindowsFileObjectId> _reused;
    private int _used;

    private WindowsFastSelectedDestinationReview(FastDownloadPlanningSnapshot snapshot, FastCopyNameReview names,
        IReadOnlyList<WindowsDirectoryAnchor> rootChain, Dictionary<int, string> originalOccupants,
        IReadOnlyDictionary<int, WindowsFileObjectId> reused)
    {
        _snapshot = snapshot;
        Names = names;
        _rootChain = rootChain.ToArray();
        _originalOccupants = originalOccupants;
        _reused = new(reused);
    }

    public FastCopyNameReview Names { get; }

    public static WindowsFastSelectedDestinationReview Observe(FastDownloadAdmission admission, FastDownloadPlanningSnapshot snapshot,
        CancellationToken token, Action? stopOnUnconfirmedScope = null)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(snapshot);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        admission.RequireObservedPlan(snapshot.Plan);
        if (snapshot.Plan.Entries.Count > FastCopyNameReview.MaximumEntries
            || !snapshot.Plan.Entries.Any(static row => row.Kind == TransferEntryKind.File))
            throw new DomainException("FAST_SELECTED_WINDOWS_FILE_REQUIRED_OR_ENTRY_LIMIT");
        string root = admission.WindowsRoot;
        DriveInfo volume = new(Path.GetPathRoot(root)!);
        if (volume.DriveType != DriveType.Fixed || !string.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new DomainException("FAST_SELECTED_WINDOWS_FIXED_NTFS_REQUIRED");

        using var destination = WindowsTransferDestinationScope.Open(root, stopOnUnconfirmedScope);
        var chain = destination.ValidateAndCapture();
        using var tree = new WindowsSelectedDestinationTree(snapshot.Plan, destination);
        try
        {
            var occupied = tree.ObserveNames(captureDirectories: true, token);
            var names = FastCopyNameReview.Observe(admission, snapshot.Plan, occupied.OccupiedKeys, token);
            tree.RequireHeldDirectories();
            if (!destination.ValidateAndCapture().SequenceEqual(chain)) throw new IOException("FAST_SELECTED_WINDOWS_ROOT_CHANGED");
            return new(snapshot, names, chain, occupied.OriginalOccupants, tree.Reused);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            stopOnUnconfirmedScope?.Invoke();
            throw;
        }
    }

    public async ValueTask<WindowsFastSelectedCopyReceipt> CopyAsync(FastCopyNameApproval approval,
        string privateJobsRoot, IFastSelectedDownloadSource source, CancellationToken leaseRevoked, CancellationToken token,
        Action? stopOnUnconfirmedScope = null, WindowsFastSelectedCopyProgress? progress = null)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(source);
        if (!ReferenceEquals(approval.Review, Names)) throw new DomainException("FAST_SELECTED_WINDOWS_REVIEW_NOT_BOUND");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, leaseRevoked);
        CancellationToken active = lifetime.Token;
        active.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _used, 1) != 0) throw new DomainException("FAST_SELECTED_WINDOWS_REVIEW_ALREADY_SPENT");
        var copy = approval.Decisions.Where(row => row.FinalRelativePath is not null
            && Names.Plan.Entries[row.EntryIndex].Kind == TransferEntryKind.File).ToArray();
        if (copy.Length == 0) throw new DomainException("FAST_SELECTED_WINDOWS_NOTHING_TO_COPY");
        var admission = Names.Admission;
        using var destination = WindowsTransferDestinationScope.Open(admission.WindowsRoot, stopOnUnconfirmedScope);

        RequireRoot();
        using var tree = new WindowsSelectedDestinationTree(Names.Plan, destination);
        RequireOriginalMapping(captureDirectories: true);
        var requests = copy.Select(row => LengthOnlyWindowsStageRequest.CreateForSelectedNames(approval, _snapshot, row.EntryIndex)).ToArray();
        await RequireCurrentAsync(active).ConfigureAwait(false);
        _ = await FastSourceScopeCollector.CollectAsync(admission, _snapshot, source, leaseRevoked, active).ConfigureAwait(false);
        await RequireCurrentAsync(active).ConfigureAwait(false);
        RequireOriginalMapping(captureDirectories: false);

        FastLengthOnlyJobReceipt result;
        bool hasDirectories = tree.DirectoryIndices.Count != 0;
        await using (var ledger = await (hasDirectories
            ? SqliteLengthOnlyStageLedger.CreateNewForSelectedTreePublicationAsync(privateJobsRoot, requests[0], tree.Reused, active)
            : SqliteLengthOnlyStageLedger.CreateNewForPublicationAsync(privateJobsRoot, requests[0], active)).ConfigureAwait(false))
        {
            foreach (int index in tree.DirectoryIndices)
            {
                await RequireCurrentAsync(active).ConfigureAwait(false);
                await ledger.BeginTreeDirectoryAsync(index, active).ConfigureAwait(false);
                try
                {
                    await RequireCurrentAsync(active).ConfigureAwait(false);
                    WindowsFileObjectId identity = tree.RetainOrCreate(index);
                    await RequireCurrentAsync(active).ConfigureAwait(false);
                    await ledger.ObserveTreeDirectoryAsync(index, identity, active).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException
                    or OperationCanceledException)
                {
                    stopOnUnconfirmedScope?.Invoke();
                    throw;
                }
            }
            int published = 0;
            long publishedBytes = 0;
            foreach (var request in requests)
            {
                active.ThrowIfCancellationRequested();
                LengthOnlyReceiveProgress? receive = progress?.BeginFile(published, publishedBytes,
                    request.Entry.SourcePath, request.ExpectedLength);
                await using var stage = await WindowsLengthOnlyRetainedStage.CreateForPublicationAsync(request, ledger,
                    RequireCurrentAsync, leaseRevoked, active, stopOnUnconfirmedScope).ConfigureAwait(false);
                var input = new AndroidDownloadPayloadRequest(request.JobId, admission.Device, admission.SourceRoot,
                    CanonicalAndroidPath.Parse(request.Entry.SourcePath), request.ExpectedLength);
                WindowsLengthOnlyStageReceipt received;
                await using (var payload = await source.OpenPayloadAsync(input, approval, active).ConfigureAwait(false))
                    received = await stage.ReceiveAsync(payload, active, receive).ConfigureAwait(false);
                await stage.PublishAsync(received, active).ConfigureAwait(false);
                if (progress is not null)
                {
                    publishedBytes += received.ReceivedBytes;
                    progress.ObservePublished(++published, publishedBytes);
                }
            }

            progress?.BeginFinalReview(published, publishedBytes);
            result = await ledger.CompleteLengthOnlyJobAsync(_snapshot, async ct =>
            {
                var observed = await FastSourceScopeCollector.CollectAsync(admission, _snapshot, source, leaseRevoked, ct).ConfigureAwait(false);
                RequireRoot();
                tree.RequireFinalNames(approval, _originalOccupants, ct);
                RequireRoot();
                return observed;
            }, RequireCurrentAsync, active).ConfigureAwait(false);
        }
        await RequireCurrentAsync(active).ConfigureAwait(false);
        if (result.Files != requests.Length || result.SkippedFiles + result.Files + result.DirectoriesObserved != Names.Plan.Entries.Count
            || result.DirectoriesObserved != tree.DirectoryIndices.Count || result.Bytes != requests.Sum(static request => request.ExpectedLength))
            throw new IOException("FAST_SELECTED_WINDOWS_CONCLUSION_UNCONFIRMED");
        return new(Names.Plan.JobId, result.Files, result.SkippedFiles, result.Bytes, result.Assurance,
            result.DirectoriesObserved - _reused.Count, _reused.Count);

        async ValueTask RequireCurrentAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            await source.RequireExecutionAsync(_snapshot, approval, ct).ConfigureAwait(false);
            RequireRoot();
            ct.ThrowIfCancellationRequested();
        }

        void RequireRoot()
        {
            try
            {
                if (!destination.ValidateAndCapture().SequenceEqual(_rootChain)) throw new IOException("FAST_SELECTED_WINDOWS_ROOT_CHANGED");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException)
            {
                stopOnUnconfirmedScope?.Invoke();
                throw;
            }
        }

        void RequireOriginalMapping(bool captureDirectories)
        {
            WindowsSelectedDestinationTree.NameObservation current;
            try
            {
                current = tree.ObserveNames(captureDirectories, active);
                if (!Matches(tree.Reused, _reused)) throw new IOException("FAST_SELECTED_WINDOWS_REVIEW_DIRECTORY_CHANGED");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException)
            {
                stopOnUnconfirmedScope?.Invoke();
                throw;
            }
            if (!Matches(current.OriginalOccupants, _originalOccupants) || copy.Any(row => row.Action == FastCopyNameAction.KeepBoth
                && current.OccupiedKeys.Contains(WindowsSelectedDestinationTree.Key(row.FinalRelativePath!))))
                throw new IOException("FAST_SELECTED_WINDOWS_REVIEW_NAMES_CHANGED");
            RequireRoot();
        }
    }

    private static bool Matches<T>(IReadOnlyDictionary<int, T> actual, IReadOnlyDictionary<int, T> approved) =>
        actual.Count == approved.Count && actual.All(row => approved.TryGetValue(row.Key, out var exact)
            && EqualityComparer<T>.Default.Equals(row.Value, exact));
}

/// <summary>Passive single-job presentation snapshots. No callbacks on the transfer thread, and no authority.</summary>
public sealed class WindowsFastSelectedCopyProgress
{
    private sealed record Observation(int PublishedFiles, long PublishedBytes, string? SourcePath,
        long FileLength, LengthOnlyReceiveProgress? Receive, bool FinalReview);

    private Observation? _current;

    public WindowsFastSelectedCopySnapshot? Read()
    {
        Observation? value = Volatile.Read(ref _current);
        return value is null ? null : new(value.PublishedFiles, value.PublishedBytes, value.SourcePath, value.FileLength,
            value.Receive?.WrittenBytes ?? 0, value.FinalReview);
    }

    internal LengthOnlyReceiveProgress BeginFile(int files, long bytes, string path, long length)
    {
        LengthOnlyReceiveProgress receive = new();
        Volatile.Write(ref _current, new(files, bytes, path, length, receive, false));
        return receive;
    }

    internal void ObservePublished(int files, long bytes) => Volatile.Write(ref _current, new(files, bytes, null, 0, null, false));
    internal void BeginFinalReview(int files, long bytes) => Volatile.Write(ref _current, new(files, bytes, null, 0, null, true));
}

public readonly record struct WindowsFastSelectedCopySnapshot(int PublishedFiles, long PublishedBytes, string? SourcePath,
    long FileLength, long WrittenFileBytes, bool FinalReview);

/// <summary>A live Fast result. No SHA-256 content check or recovery/mutation authority is implied.</summary>
public sealed class WindowsFastSelectedCopyReceipt
{
    internal WindowsFastSelectedCopyReceipt(JobId job, int copied, int skipped, long bytes, string assurance,
        int createdDirectories, int reusedDirectories)
    {
        Job = job; Copied = copied; Skipped = skipped; Bytes = bytes; Assurance = assurance;
        CreatedDirectories = createdDirectories; ReusedDirectories = reusedDirectories;
    }

    public JobId Job { get; }
    public int Copied { get; }
    public int Skipped { get; }
    public long Bytes { get; }
    public string Assurance { get; }
    public int CreatedDirectories { get; }
    public int ReusedDirectories { get; }
}
