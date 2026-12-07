#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

public sealed class G4DescriptorWindowsNameReviewLab
{
    private readonly FastDescriptorConflictReviewLab _review;
    private readonly IReadOnlyList<WindowsDirectoryAnchor> _destination;

    internal G4DescriptorWindowsNameReviewLab(FastDescriptorConflictReviewLab review, IReadOnlyList<WindowsDirectoryAnchor> destination)
    { _review = review; _destination = destination; }

    public IReadOnlyList<FastDescriptorNameProposalLab> Conflicts => _review.Conflicts;

    public G4DescriptorWindowsNameApprovalLab Approve(IReadOnlyCollection<FastDescriptorNameChoiceLab> choices) =>
        new(_review.Approve(choices), _destination);
}

/// <summary>In-memory decision and exact Windows ancestry observed in the review. Not a reservation or resume token.</summary>
public sealed class G4DescriptorWindowsNameApprovalLab
{
    internal G4DescriptorWindowsNameApprovalLab(FastDescriptorConflictPlanLab plan, IReadOnlyList<WindowsDirectoryAnchor> destination)
    { Plan = plan; Destination = destination; }

    public FastDescriptorConflictPlanLab Plan { get; }
    internal IReadOnlyList<WindowsDirectoryAnchor> Destination { get; }
}

public static partial class G4DescriptorFlatBatchWindowsLab
{
    public static G4DescriptorWindowsNameReviewLab ReviewDestinationNames(FastDescriptorPlanningSnapshotLab approved,
        CancellationToken token, Action? stopOnUnconfirmedScope = null)
    {
        ArgumentNullException.ThrowIfNull(approved);
        token.ThrowIfCancellationRequested();
        RequireFixture(approved.Admission, approved.Snapshot.Plan);
        string root = approved.Admission.WindowsRoot;
        using var destination = WindowsTransferDestinationScope.Open(root, stopOnUnconfirmedScope);
        var occupied = ReadDestinationNameKeys(root, token);
        var exactChain = destination.ValidateAndCapture();
        return new(FastDescriptorConflictReviewLab.Observe(approved, occupied, token), exactChain);
    }

    public static ValueTask<G4DescriptorFlatBatchReceiptLab> CopyWithReviewedNamesAsync(G4DescriptorWindowsNameApprovalLab approval,
        string jobsRoot, IFastDescriptorBatchSourceLab source, CancellationToken token, Action? stopOnUnconfirmedScope = null)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return CopyCoreAsync(approval.Plan.Initial, jobsRoot, source, requireEmptyDestination: false, token, stopOnUnconfirmedScope, approval);
    }

    private static void RequireReviewedNamesStillCurrent(G4DescriptorWindowsNameApprovalLab approval, WindowsAncestorReadLease destination,
        CancellationToken token, Action? stopOnUnconfirmedScope)
    {
        if (!destination.ValidateAndCapture().SequenceEqual(approval.Destination))
        {
            stopOnUnconfirmedScope?.Invoke();
            throw new IOException("FAST_DESCRIPTOR_REVIEW_DESTINATION_CHANGED");
        }
        var occupied = ReadDestinationNameKeys(approval.Plan.Initial.Admission.WindowsRoot, token);
        foreach (var row in approval.Plan.Decisions)
        {
            token.ThrowIfCancellationRequested();
            bool originalWasOccupied = row.Action != FastDescriptorConflictActionLab.Copy;
            if (occupied.Contains(Key(row.OriginalRelativePath)) != originalWasOccupied
                || row.FinalRelativePath is { } final && occupied.Contains(Key(final)))
                throw new IOException("FAST_DESCRIPTOR_REVIEW_DESTINATION_CHANGED");
        }
        _ = destination.ValidateAndCapture();
        token.ThrowIfCancellationRequested();
        // Existing entries aren't opened and aren't claimed as content matches. A new
        // claim after this observation is still refused at native no-replace publication.
        static string Key(string leaf) => WindowsPathPolicy.ValidateRelativePath(leaf).ComparisonKey;
    }
}
#endif
