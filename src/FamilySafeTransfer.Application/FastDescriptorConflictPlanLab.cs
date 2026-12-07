#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum FastDescriptorConflictActionLab
{
    Copy = (int)FastCopyNameAction.Copy,
    Skip = (int)FastCopyNameAction.Skip,
    KeepBoth = (int)FastCopyNameAction.KeepBoth,
}

public sealed record FastDescriptorNameProposalLab(int EntryIndex, string OriginalRelativePath, string? AlternateRelativePath);
public sealed record FastDescriptorNameChoiceLab(int EntryIndex, FastDescriptorConflictActionLab Action);
public sealed record FastDescriptorNameDecisionLab(int EntryIndex, FastDescriptorConflictActionLab Action,
    string OriginalRelativePath, string? FinalRelativePath);

/// <summary>Read-only names; never content or a reservation. Callers must independently establish the observed destination scope.</summary>
public sealed class FastDescriptorConflictReviewLab
{
    private readonly FastCopyNameReview _names;

    private FastDescriptorConflictReviewLab(FastDescriptorPlanningSnapshotLab initial, FastCopyNameReview names, bool tree)
    {
        Initial = initial;
        _names = names;
        Conflicts = Array.AsReadOnly(names.Conflicts.Select(static row => new FastDescriptorNameProposalLab(
            row.EntryIndex, row.OriginalRelativePath, row.AlternateRelativePath)).ToArray());
        IsTree = tree;
    }

    public FastDescriptorPlanningSnapshotLab Initial { get; }
    public IReadOnlyList<FastDescriptorNameProposalLab> Conflicts { get; }
    public bool IsTree { get; }

    public static FastDescriptorConflictReviewLab Observe(FastDescriptorPlanningSnapshotLab initial,
        IReadOnlySet<string> occupiedComparisonKeys, CancellationToken token) => ObserveCore(initial, occupiedComparisonKeys, token, tree: false);

    public static FastDescriptorConflictReviewLab ObserveTree(FastDescriptorPlanningSnapshotLab initial,
        IReadOnlySet<string> occupiedComparisonKeys, CancellationToken token) => ObserveCore(initial, occupiedComparisonKeys, token, tree: true);

    private static FastDescriptorConflictReviewLab ObserveCore(FastDescriptorPlanningSnapshotLab initial,
        IReadOnlySet<string> occupiedComparisonKeys, CancellationToken token, bool tree)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(occupiedComparisonKeys);
        token.ThrowIfCancellationRequested();
        TransferPlan plan = initial.Snapshot.Plan;
        initial.Admission.RequireObservedPlan(plan);
        if (plan.Entries.Count is < 2 or > FastCopyNameReview.MaximumEntries || (tree
            ? !plan.Entries.Any(static entry => entry.Kind == TransferEntryKind.Directory) || !plan.Entries.Any(static entry => entry.Kind == TransferEntryKind.File)
            : plan.Entries.Any(static entry => entry.Kind != TransferEntryKind.File
                || entry.DestinationRelativePath.Value.Contains(Path.DirectorySeparatorChar))))
            throw new DomainException(tree ? "FAST_DESCRIPTOR_REVIEW_REQUIRES_A_SELECTED_TREE" : "FAST_DESCRIPTOR_REVIEW_REQUIRES_FLAT_FILES");
        return new(initial, FastCopyNameReview.Observe(initial.Admission, plan, occupiedComparisonKeys, token), tree);
    }

    public FastDescriptorConflictPlanLab Approve(IReadOnlyCollection<FastDescriptorNameChoiceLab> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        return Bind(_names.Approve(ConvertChoices(choices)));
    }

    /// <summary>Apply one explicit action to the remaining conflicts in this exact review, never future conflicts.</summary>
    public FastDescriptorConflictPlanLab ApproveRemaining(IReadOnlyCollection<FastDescriptorNameChoiceLab> individualChoices,
        FastDescriptorConflictActionLab remainingAction)
    {
        ArgumentNullException.ThrowIfNull(individualChoices);
        if (remainingAction is not (FastDescriptorConflictActionLab.Skip or FastDescriptorConflictActionLab.KeepBoth))
            throw new DomainException("FAST_DESCRIPTOR_REVIEW_INVALID_REMAINING_CHOICE");
        return Bind(_names.ApproveRemaining(ConvertChoices(individualChoices), (FastCopyNameAction)remainingAction));
    }

    private static FastCopyNameChoice[] ConvertChoices(IReadOnlyCollection<FastDescriptorNameChoiceLab> choices)
    {
        if (choices.Count > FastCopyNameReview.MaximumEntries)
            throw new DomainException("FAST_DESCRIPTOR_REVIEW_EXACT_CHOICES_REQUIRED");
        return choices.Select(static choice => choice is null ? null! : new FastCopyNameChoice(
            choice.EntryIndex, (FastCopyNameAction)choice.Action)).ToArray();
    }

    private FastDescriptorConflictPlanLab Bind(FastCopyNameApproval approved) =>
        new(Initial, approved.Decisions.Select(static row => new FastDescriptorNameDecisionLab(row.EntryIndex,
            (FastDescriptorConflictActionLab)row.Action, row.OriginalRelativePath, row.FinalRelativePath)).ToArray(), IsTree);
}

/// <summary>One exact immutable destination disposition per original entry; the source plan does not change.</summary>
public sealed class FastDescriptorConflictPlanLab
{
    internal FastDescriptorConflictPlanLab(FastDescriptorPlanningSnapshotLab initial, FastDescriptorNameDecisionLab[] decisions, bool tree)
    {
        Initial = initial;
        IsTree = tree;
        Decisions = Array.AsReadOnly(decisions.ToArray());
        using MemoryStream encoded = new();
        using (BinaryWriter writer = new(encoded, new UTF8Encoding(false, true), leaveOpen: true))
        {
            writer.Write(tree ? "SmartPhoneTransfer/FastDescriptorTreeNameDecisions/v1" : "SmartPhoneTransfer/FastDescriptorNameDecisions/v1");
            writer.Write(initial.Snapshot.Plan.JobId.ToString());
            writer.Write(initial.Snapshot.Plan.Digest);
            writer.Write(initial.Admission.LeaseGeneration.ToString("N"));
            writer.Write(Decisions.Count);
            foreach (var entry in Decisions)
            {
                writer.Write(entry.EntryIndex);
                writer.Write((int)entry.Action);
                writer.Write(entry.OriginalRelativePath);
                writer.Write(entry.FinalRelativePath is not null);
                if (entry.FinalRelativePath is { } final) writer.Write(final);
                if (initial.Snapshot.Plan.Entries[entry.EntryIndex].Kind != TransferEntryKind.File) continue;
                if (entry.Action == FastDescriptorConflictActionLab.Skip) SkippedFiles++;
                else
                {
                    CopiedFiles++;
                    CopyBytes = checked(CopyBytes + initial.Snapshot.Plan.Entries[entry.EntryIndex].Length);
                }
            }
        }
        Digest = Convert.ToHexStringLower(SHA256.HashData(encoded.GetBuffer().AsSpan(0, (int)encoded.Length)));
    }

    public FastDescriptorPlanningSnapshotLab Initial { get; }
    public bool IsTree { get; }
    public IReadOnlyList<FastDescriptorNameDecisionLab> Decisions { get; }
    public int CopiedFiles { get; }
    public int SkippedFiles { get; }
    public long CopyBytes { get; }
    public string Digest { get; }
}
#endif
