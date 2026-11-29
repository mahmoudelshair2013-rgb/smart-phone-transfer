#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Names only. A collision grants no content-match or replacement authority.</summary>
public sealed class FastNameReviewLab
{
    internal FastNameReviewLab(FastDownloadPlanningSnapshot snapshot, BatchFileConflict[] names)
    {
        Snapshot = snapshot;
        Conflicts = Array.AsReadOnly(names);
    }

    internal FastDownloadPlanningSnapshot Snapshot { get; }
    public IReadOnlyList<BatchFileConflict> Conflicts { get; }
}

public sealed partial class BatchTransferCoordinator
{
    public async ValueTask<FastNameReviewLab> ReviewFastNamesLabAsync(FastDownloadPlanningSnapshot snapshot, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        TransferPlan plan = snapshot.Plan;
        if (plan.Direction != TransferDirection.AndroidToWindows || plan.VerificationPolicy != VerificationPolicy.ExplicitSizeOnlyUnverified
            || plan.Source.Device is not { } device) throw new DomainException("FAST_LAB_NAME_REVIEW_SCOPE");
        DestinationNameReview destination = new(_transport, plan, device);
        HashSet<string> reserved = plan.Entries.Select(static row => row.DestinationRelativePath.ComparisonKey).ToHashSet(StringComparer.Ordinal);
        List<BatchFileConflict> names = [];
        for (int index = 0; index < plan.Entries.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            TransferEntry entry = plan.Entries[index];
            if (entry.Kind != TransferEntryKind.File) continue;
            string relative = entry.DestinationRelativePath.Value;
            AndroidDirectoryEntryKind? kind = await destination.KindAsync(relative, token).ConfigureAwait(false);
            if (kind is null) continue;
            if (kind != AndroidDirectoryEntryKind.File) throw new DomainException("FAST_LAB_NAME_BLOCKED_BY_UNSUPPORTED_OBJECT");
            if (names.Count == MaximumConflictChoices) throw new DomainException("CONFLICT_REVIEW_LIMIT");
            string parent = ParentOf(relative);
            string leaf = FilePart(relative);
            int dot = leaf.LastIndexOf('.');
            string stem = dot > 0 ? leaf[..dot] : leaf;
            string extension = dot > 0 ? leaf[dot..] : string.Empty;
            ValidatedRelativePath? chosen = null;
            for (int number = 2; number <= MaximumAlternateNumber; number++)
            {
                token.ThrowIfCancellationRequested();
                string alternate = FormattableString.Invariant($"{stem} ({number}){extension}");
                var candidate = WindowsPathPolicy.ValidateRelativePath(parent.Length == 0 ? alternate : Path.Combine(parent, alternate));
                if (reserved.Contains(candidate.ComparisonKey) || await destination.KindAsync(candidate.Value, token).ConfigureAwait(false) is not null) continue;
                reserved.Add(candidate.ComparisonKey);
                chosen = candidate;
                break;
            }
            if (chosen is null) throw new DomainException("CONFLICT_ALTERNATE_NAME_UNAVAILABLE");
            names.Add(new(index, relative, chosen.Value));
        }
        return new(snapshot, names.ToArray());
    }

    public static FastDownloadPlanningSnapshot WithFastKeepBothChoicesLab(FastNameReviewLab review, IReadOnlyCollection<int> keepBothEntries)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(keepBothEntries);
        var snapshot = review.Snapshot;
        if (keepBothEntries.Count == 0) return snapshot;
        var candidates = review.Conflicts.ToDictionary(static row => row.EntryIndex);
        Dictionary<int, ValidatedRelativePath> chosen = [];
        foreach (int index in keepBothEntries)
            if (!candidates.TryGetValue(index, out var conflict) || !chosen.TryAdd(index, WindowsPathPolicy.ValidateRelativePath(conflict.AlternateRelativePath)))
                throw new DomainException("FAST_LAB_UNREVIEWED_OR_REPEATED_NAME");
        TransferPlan original = snapshot.Plan;
        TransferPlan replacement = TransferPlan.Create(original.JobId, original.Direction, original.Mode, original.VerificationPolicy,
            original.Source, original.Destination, original.Capabilities, original.Entries.Select((row, index) =>
                chosen.TryGetValue(index, out var relative) ? new TransferEntry(row.SourcePath, relative, row.Kind, row.Length) : row), original.AndroidPublicationPolicy);
        return snapshot.ReplaceBeforeExecutionLab(replacement);
    }
}
#endif
