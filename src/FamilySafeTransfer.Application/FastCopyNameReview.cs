using System.Globalization;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum FastCopyNameAction { Copy = 1, Skip = 2, KeepBoth = 3 }

public sealed record FastCopyNameProposal(int EntryIndex, string OriginalRelativePath, string? AlternateRelativePath);
public sealed record FastCopyNameChoice(int EntryIndex, FastCopyNameAction Action);
public sealed record FastCopyNameDecision(int EntryIndex, FastCopyNameAction Action,
    string OriginalRelativePath, string? FinalRelativePath);

/// <summary>The decisions retain their exact review, plan and lease binding; not a live write grant.</summary>
public sealed class FastCopyNameApproval
{
    internal FastCopyNameApproval(FastCopyNameReview review, FastCopyNameDecision[] decisions)
    {
        Review = review;
        Decisions = Array.AsReadOnly(decisions);
    }

    public FastCopyNameReview Review { get; }
    public IReadOnlyList<FastCopyNameDecision> Decisions { get; }
}

/// <summary>Read-only planning and explicit choices. Observed names are not a reservation, a device lease,
/// evidence of matching content, or permission to write. The executor must re-establish the destination scope.</summary>
public sealed class FastCopyNameReview
{
    public const int MaximumEntries = 100;
    public const int MaximumObservedNames = 4096;

    private FastCopyNameReview(FastDownloadAdmission admission, TransferPlan plan, FastCopyNameProposal[] conflicts)
    {
        Admission = admission;
        Plan = plan;
        Conflicts = Array.AsReadOnly(conflicts);
    }

    public FastDownloadAdmission Admission { get; }
    public TransferPlan Plan { get; }
    public IReadOnlyList<FastCopyNameProposal> Conflicts { get; }

    public static FastCopyNameReview Observe(FastDownloadAdmission admission, TransferPlan plan,
        IReadOnlySet<string> occupiedComparisonKeys, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(occupiedComparisonKeys);
        token.ThrowIfCancellationRequested();
        admission.RequireObservedPlan(plan);
        if (plan.Entries.Count > MaximumEntries || occupiedComparisonKeys.Count > MaximumObservedNames)
            throw new DomainException("FAST_DESCRIPTOR_REVIEW_NAME_LIMIT");

        // Freeze the observation using the same ordinal policy as WindowsPathPolicy comparison keys.
        // Names from a different review cannot change the proposals after this point.
        var occupied = occupiedComparisonKeys.ToHashSet(StringComparer.Ordinal);
        var reserved = plan.Entries.Select(static entry => entry.DestinationRelativePath.ComparisonKey).ToHashSet(StringComparer.Ordinal);
        reserved.UnionWith(occupied);
        List<FastCopyNameProposal> conflicts = [];
        for (int index = 0; index < plan.Entries.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var entry = plan.Entries[index];
            var original = entry.DestinationRelativePath;
            if (entry.Kind != TransferEntryKind.File || !occupied.Contains(original.ComparisonKey)) continue;

            string leaf = Path.GetFileName(original.Value);
            string? parent = Path.GetDirectoryName(original.Value);
            int dot = leaf.LastIndexOf('.');
            string stem = dot > 0 ? leaf[..dot] : leaf;
            string extension = dot > 0 ? leaf[dot..] : string.Empty;
            string? alternate = null;
            for (int ordinal = 2; ordinal <= 1000; ordinal++)
            {
                token.ThrowIfCancellationRequested();
                string next = stem + " (" + ordinal.ToString(CultureInfo.InvariantCulture) + ")" + extension;
                if (next.Length > 255) break;
                var candidate = WindowsPathPolicy.ValidateRelativePath(string.IsNullOrEmpty(parent) ? next : Path.Combine(parent, next));
                if (!reserved.Add(candidate.ComparisonKey)) continue;
                alternate = candidate.Value;
                break;
            }
            conflicts.Add(new(index, original.Value, alternate));
        }
        token.ThrowIfCancellationRequested();
        return new(admission, plan, conflicts.ToArray());
    }

    public FastCopyNameApproval Approve(IReadOnlyCollection<FastCopyNameChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        if (choices.Count != Conflicts.Count) throw new DomainException("FAST_DESCRIPTOR_REVIEW_EXACT_CHOICES_REQUIRED");
        var proposals = Conflicts.ToDictionary(static item => item.EntryIndex);
        var selected = new Dictionary<int, FastCopyNameAction>();
        foreach (var choice in choices)
        {
            if (choice is null || !proposals.TryGetValue(choice.EntryIndex, out var proposal)
                || choice.Action is not (FastCopyNameAction.Skip or FastCopyNameAction.KeepBoth)
                || choice.Action == FastCopyNameAction.KeepBoth && proposal.AlternateRelativePath is null
                || !selected.TryAdd(choice.EntryIndex, choice.Action))
                throw new DomainException("FAST_DESCRIPTOR_REVIEW_INVALID_CHOICE");
        }
        if (selected.Count != Conflicts.Count) throw new DomainException("FAST_DESCRIPTOR_REVIEW_EXACT_CHOICES_REQUIRED");

        var entries = Plan.Entries;
        FastCopyNameDecision[] decisions = new FastCopyNameDecision[entries.Count];
        for (int index = 0; index < entries.Count; index++)
        {
            string original = entries[index].DestinationRelativePath.Value;
            FastCopyNameAction action = selected.GetValueOrDefault(index, FastCopyNameAction.Copy);
            string? final = action switch
            {
                FastCopyNameAction.Copy => original,
                FastCopyNameAction.Skip => null,
                _ => proposals[index].AlternateRelativePath!,
            };
            decisions[index] = new(index, action, original, final);
        }
        return new(this, decisions);
    }

    /// <summary>Fills the undecided rows of this review only. Earlier individual choices take priority.</summary>
    public FastCopyNameApproval ApproveRemaining(IReadOnlyCollection<FastCopyNameChoice> individualChoices,
        FastCopyNameAction remainingAction)
    {
        ArgumentNullException.ThrowIfNull(individualChoices);
        if (remainingAction is not (FastCopyNameAction.Skip or FastCopyNameAction.KeepBoth)
            || individualChoices.Count > Conflicts.Count)
            throw new DomainException("FAST_DESCRIPTOR_REVIEW_INVALID_REMAINING_CHOICE");
        var reviewed = Conflicts.Select(static conflict => conflict.EntryIndex).ToHashSet();
        var choices = new Dictionary<int, FastCopyNameChoice>();
        foreach (var choice in individualChoices)
            if (choice is null || !reviewed.Contains(choice.EntryIndex) || !choices.TryAdd(choice.EntryIndex, choice))
                throw new DomainException("FAST_DESCRIPTOR_REVIEW_INVALID_CHOICE");
        foreach (int index in reviewed)
            choices.TryAdd(index, new(index, remainingAction));
        return Approve(choices.Values);
    }
}
