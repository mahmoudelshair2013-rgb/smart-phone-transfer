#if FST_G4_JOURNAL_LAB
using System.Collections.ObjectModel;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>Read-only reviewed names and retained-directory identity observations, not a live reservation.</summary>
public sealed class G4DescriptorTreeNameReviewLab
{
    private readonly FastDescriptorConflictReviewLab _review;
    private readonly IReadOnlyList<WindowsDirectoryAnchor> _rootChain;
    private readonly IReadOnlyDictionary<int, WindowsFileObjectId> _reusedDirectories;
    private readonly IReadOnlyDictionary<int, string> _occupiedOriginals;

    internal G4DescriptorTreeNameReviewLab(FastDescriptorConflictReviewLab review, IReadOnlyList<WindowsDirectoryAnchor> rootChain,
        Dictionary<int, WindowsFileObjectId> reusedDirectories, Dictionary<int, string> occupiedOriginals)
    {
        _review = review;
        _rootChain = Array.AsReadOnly(rootChain.ToArray());
        _reusedDirectories = new ReadOnlyDictionary<int, WindowsFileObjectId>(new Dictionary<int, WindowsFileObjectId>(reusedDirectories));
        _occupiedOriginals = new ReadOnlyDictionary<int, string>(new Dictionary<int, string>(occupiedOriginals));
    }

    public IReadOnlyList<FastDescriptorNameProposalLab> Conflicts => _review.Conflicts;

    public G4DescriptorTreeNameApprovalLab Approve(IReadOnlyCollection<FastDescriptorNameChoiceLab> individualChoices) =>
        Bind(_review.Approve(individualChoices));

    public G4DescriptorTreeNameApprovalLab ApproveRemaining(IReadOnlyCollection<FastDescriptorNameChoiceLab> individualChoices,
        FastDescriptorConflictActionLab remainingAction) => Bind(_review.ApproveRemaining(individualChoices, remainingAction));

    private G4DescriptorTreeNameApprovalLab Bind(FastDescriptorConflictPlanLab plan) => new(plan, _rootChain, _reusedDirectories, _occupiedOriginals);
}

/// <summary>Single-plan approval held in memory. Does not grant permission to handle future conflicts.</summary>
public sealed class G4DescriptorTreeNameApprovalLab
{
    internal G4DescriptorTreeNameApprovalLab(FastDescriptorConflictPlanLab plan, IReadOnlyList<WindowsDirectoryAnchor> rootChain,
        IReadOnlyDictionary<int, WindowsFileObjectId> reusedDirectories, IReadOnlyDictionary<int, string> occupiedOriginals)
    {
        Plan = plan;
        RootChain = rootChain;
        ReusedDirectories = reusedDirectories;
        OccupiedOriginals = occupiedOriginals;
    }

    public FastDescriptorConflictPlanLab Plan { get; }
    internal IReadOnlyList<WindowsDirectoryAnchor> RootChain { get; }
    internal IReadOnlyDictionary<int, WindowsFileObjectId> ReusedDirectories { get; }
    internal IReadOnlyDictionary<int, string> OccupiedOriginals { get; }
}

public static partial class G4DescriptorSelectedTreeWindowsLab
{
    public static G4DescriptorTreeNameReviewLab ReviewDestinationNames(FastDescriptorPlanningSnapshotLab approved,
        CancellationToken token, Action? stopOnUnconfirmedScope = null)
    {
        ArgumentNullException.ThrowIfNull(approved);
        token.ThrowIfCancellationRequested();
        RequireFixture(approved);
        using var destination = WindowsTransferDestinationScope.Open(approved.Admission.WindowsRoot, stopOnUnconfirmedScope);
        var volume = new WindowsHandleInformationReader().Read(destination.ParentHandle).Identity
            ?? throw new IOException("FAST_DESCRIPTOR_TREE_DESTINATION_ID_UNAVAILABLE");
        var held = new Dictionary<string, (SafeFileHandle Handle, WindowsFileObjectId Identity)>(StringComparer.Ordinal);
        var reused = new Dictionary<int, WindowsFileObjectId>();
        try
        {
            var tree = new PlannedTree(approved.Snapshot.Plan);
            var observed = ObservePopulated(tree, destination, volume, held, reused, capture: true, token, stopOnUnconfirmedScope);
            var names = FastDescriptorConflictReviewLab.ObserveTree(approved, observed.OccupiedKeys, token);
            var after = ObservePopulated(tree, destination, volume, held, reused, capture: false, token, stopOnUnconfirmedScope);
            if (!Matches(observed.OccupiedOriginals, after.OccupiedOriginals) || names.Conflicts.Any(row =>
                row.AlternateRelativePath is { } alternate && after.OccupiedKeys.Contains(Key(alternate))))
                throw new IOException("FAST_DESCRIPTOR_TREE_REVIEW_NAMES_CHANGED");
            return new(names, destination.ValidateAndCapture(), reused, observed.OccupiedOriginals);
        }
        finally { foreach (var item in held.Values.Reverse()) item.Handle.Dispose(); }
    }

    public static ValueTask<G4DescriptorSelectedTreeReceiptLab> CopyWithReviewedNamesAsync(G4DescriptorTreeNameApprovalLab approval,
        string jobsRoot, IFastDescriptorBatchSourceLab source, CancellationToken token, Action? stopOnUnconfirmedScope = null)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return CopyCoreAsync(approval.Plan.Initial, jobsRoot, source, token, stopOnUnconfirmedScope, populated: true, approval);
    }

    private sealed class PlannedTree(TransferPlan plan)
    {
        internal TransferPlan Plan { get; } = plan;
        internal int[] Directories { get; } = Enumerable.Range(0, plan.Entries.Count)
            .Where(index => plan.Entries[index].Kind == TransferEntryKind.Directory)
            .OrderBy(index => plan.Entries[index].DestinationRelativePath.Value.Length).ToArray();
        internal ILookup<string, int> Children { get; } = Enumerable.Range(0, plan.Entries.Count)
            .ToLookup(index => Path.GetDirectoryName(plan.Entries[index].DestinationRelativePath.Value) ?? "", StringComparer.Ordinal);
    }

    private sealed record NameObservation(Dictionary<int, string> OccupiedOriginals, HashSet<string> OccupiedKeys);

    private static NameObservation ObservePopulated(PlannedTree tree, WindowsAncestorReadLease destination, WindowsFileObjectId volume,
        Dictionary<string, (SafeFileHandle Handle, WindowsFileObjectId Identity)> held, Dictionary<int, WindowsFileObjectId> approvedReuse,
        bool capture, CancellationToken token, Action? stopOnUnconfirmedScope)
    {
        string root = tree.Plan.Destination.Root;
        int namesLeft = 4096, charactersLeft = 512 * 1024;
        var originalFiles = new Dictionary<int, string>();
        var allKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (int parentIndex in tree.Directories.Prepend(-1))
        {
            token.ThrowIfCancellationRequested();
            if (parentIndex >= 0 && !approvedReuse.ContainsKey(parentIndex)) continue;
            string parent = parentIndex < 0 ? "" : tree.Plan.Entries[parentIndex].DestinationRelativePath.Value;
            var (parentHandle, parentIdentity) = parentIndex < 0 ? (destination.ParentHandle, volume) : held[parent];
            string parentPath = Path.Combine(root, parent);
            if (RequireDirectory(destination, parentHandle, parentPath) != parentIdentity)
                throw new IOException("FAST_DESCRIPTOR_TREE_DIRECTORY_ID_CHANGED");
            var actual = ReadNameKeys(parentPath, ref namesLeft, ref charactersLeft, token);
            foreach (string child in actual.Values) allKeys.Add(Key(Path.Combine(parent, child)));
            foreach (int index in tree.Children[parent])
            {
                token.ThrowIfCancellationRequested();
                var entry = tree.Plan.Entries[index];
                string relative = entry.DestinationRelativePath.Value, leaf = Path.GetFileName(relative);
                bool present = actual.TryGetValue(Key(leaf), out string? observed);
                if (entry.Kind == TransferEntryKind.File)
                {
                    if (present) originalFiles.Add(index, observed!);
                    continue;
                }
                if (!capture)
                {
                    if (present != approvedReuse.ContainsKey(index) || present && observed != leaf)
                        throw new IOException("FAST_DESCRIPTOR_TREE_DIRECTORY_SCOPE_CHANGED");
                    continue;
                }
                if (!present) continue;
                if (observed != leaf) throw new IOException("FAST_DESCRIPTOR_TREE_DIRECTORY_ALIAS_REFUSED");
                SafeFileHandle? occupant = null;
                try
                {
                    occupant = WindowsNativePublication.HoldExistingTreeDirectory(parentHandle, leaf);
                    var identity = RequireDirectory(destination, occupant, Path.Combine(root, relative));
                    if (identity.VolumeSerial != volume.VolumeSerial || identity == volume || approvedReuse.ContainsValue(identity))
                        throw new IOException("FAST_DESCRIPTOR_TREE_EXISTING_DIRECTORY_ID_REFUSED");
                    approvedReuse.Add(index, identity);
                    held.Add(relative, (occupant, identity));
                    occupant = null;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException)
                {
                    stopOnUnconfirmedScope?.Invoke();
                    throw;
                }
                finally { occupant?.Dispose(); }
            }
        }
        _ = destination.ValidateAndCapture();
        return new(originalFiles, allKeys);
    }

    private static WindowsFileObjectId RequireDirectory(WindowsAncestorReadLease destination, SafeFileHandle handle, string exact)
    {
        var info = new WindowsHandleInformationReader().Read(handle);
        const FileAttributes refused = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        if (!info.Attributes.HasFlag(FileAttributes.Directory) || (info.Attributes & refused) != 0 || info.Identity is null)
            throw new IOException("FAST_DESCRIPTOR_TREE_DIRECTORY_ID_UNCONFIRMED");
        destination.RequirePath(handle, exact);
        return info.Identity;
    }

    private static bool Matches<T>(IReadOnlyDictionary<int, T> actual, IReadOnlyDictionary<int, T> expected) =>
        actual.Count == expected.Count && actual.All(row => expected.TryGetValue(row.Key, out var value) && EqualityComparer<T>.Default.Equals(row.Value, value));
}
#endif
