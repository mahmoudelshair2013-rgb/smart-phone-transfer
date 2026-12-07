using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>An observation within the selected source scope, not a content comparison or live USB proof.</summary>
public sealed record FastAuditSourceEntry(CanonicalAndroidPath Path, AndroidDirectoryEntryKind Kind, AndroidFileStamp? Stamp);

/// <summary>
/// Compares a complete selected-scope observation with the initial unrenamed size-only plan.
/// A collector must independently obtain fresh, complete observations under the active lease.
/// Matching stamps do not establish byte equality, a snapshot, publication, replay or deletion authority.
/// </summary>
public static class FastSourceScopeAudit
{
    public static void RequireExact(FastDownloadAdmission admission, FastDownloadPlanningSnapshot initial,
        IReadOnlyList<FastAuditSourceEntry> observed)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(observed);
        admission.RequireObservedPlan(initial.Plan);
        if (observed.Count != initial.Plan.Entries.Count || observed.Count > FastDownloadAdmission.MaximumEntries)
            throw new DomainException("FAST_SOURCE_AUDIT_SCOPE_COUNT_CHANGED");

        Dictionary<string, TransferEntry> expected = initial.Plan.Entries.ToDictionary(
            static entry => entry.SourcePath, StringComparer.Ordinal);
        int plannedFiles = 0;
        foreach (TransferEntry entry in initial.Plan.Entries)
        {
            if (entry.Kind != TransferEntryKind.File) continue;
            plannedFiles++;
            if (!initial.SourceStamps.TryGetValue(entry.SourcePath, out AndroidFileStamp? stamp)
                || stamp is null || stamp.Length != entry.Length)
                throw new DomainException("FAST_SOURCE_AUDIT_INITIAL_STAMP_NOT_BOUND");
        }
        if (initial.SourceStamps.Count != plannedFiles)
            throw new DomainException("FAST_SOURCE_AUDIT_INITIAL_STAMP_NOT_BOUND");

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (FastAuditSourceEntry row in observed)
        {
            if (row is null || row.Path is null || !seen.Add(row.Path.Canonical)
                || !expected.TryGetValue(row.Path.Canonical, out TransferEntry? entry))
                throw new DomainException("FAST_SOURCE_AUDIT_SOURCE_PATH_CHANGED");

            if (entry.Kind == TransferEntryKind.Directory)
            {
                if (row.Kind != AndroidDirectoryEntryKind.Directory || row.Stamp is not null)
                    throw new DomainException("FAST_SOURCE_AUDIT_DIRECTORY_CHANGED");
            }
            else if (row.Kind != AndroidDirectoryEntryKind.File || row.Stamp is null
                || row.Stamp.Length != entry.Length || row.Stamp != initial.SourceStamps[entry.SourcePath])
                throw new DomainException("FAST_SOURCE_AUDIT_FILE_STAMP_CHANGED");
        }
    }
}
