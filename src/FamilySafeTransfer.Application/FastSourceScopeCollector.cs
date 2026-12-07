using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Reports complete, fresh direct-child inventories and file metadata from the same live USB lease.</summary>
public interface IFastAuditSourceReader
{
    public ValueTask RequireLeaseAsync(FastDownloadAdmission admission, CancellationToken token);
    public ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token);
    public ValueTask<AndroidFileStamp> ReadStampAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath root, CanonicalAndroidPath file, CancellationToken token);
}

/// <summary>A selected reader already bound to one live download and its exact decision object.</summary>
public interface IFastSelectedDownloadSource : IFastAuditSourceReader
{
    public ValueTask RequireExecutionAsync(FastDownloadPlanningSnapshot snapshot, FastCopyNameApproval approval, CancellationToken token);
    public ValueTask<IFastDownloadPayload> OpenPayloadAsync(AndroidDownloadPayloadRequest request,
        FastCopyNameApproval approval, CancellationToken token);
}

/// <summary>Reobserves the selected tree around fresh file stamps. Never reads content or grants publication authority.</summary>
public static class FastSourceScopeCollector
{
    private const int MaximumListingRows = 100_000;
    private const int MaximumListingPathCharacters = 4 * 1024 * 1024;

    public static async ValueTask<IReadOnlyList<FastAuditSourceEntry>> CollectAsync(FastDownloadAdmission admission,
        FastDownloadPlanningSnapshot initial, IFastAuditSourceReader reader, CancellationToken leaseRevoked, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(reader);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(leaseRevoked, cancellationToken);
        CancellationToken token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        TransferPlan plan = initial.Plan;
        admission.RequireObservedPlan(plan);

        string root = admission.SourceRoot.Canonical;
        var children = new Dictionary<string, Dictionary<string, AndroidDirectoryEntryKind>>(StringComparer.Ordinal)
        {
            [root] = new(StringComparer.Ordinal)
        };
        int plannedFiles = 0;
        foreach (TransferEntry entry in plan.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Kind == TransferEntryKind.Directory)
            {
                children.Add(entry.SourcePath, new(StringComparer.Ordinal));
                continue;
            }
            plannedFiles++;
            if (!initial.SourceStamps.TryGetValue(entry.SourcePath, out var stamp)
                || stamp is null || stamp.Length != entry.Length)
                throw new DomainException("FAST_SOURCE_AUDIT_INITIAL_STAMP_NOT_BOUND");
        }
        if (initial.SourceStamps.Count != plannedFiles)
            throw new DomainException("FAST_SOURCE_AUDIT_INITIAL_STAMP_NOT_BOUND");

        var planned = new List<(CanonicalAndroidPath Path, AndroidDirectoryEntryKind Kind)>(plan.Entries.Count);
        foreach (TransferEntry entry in plan.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.SourcePath;
            var kind = entry.Kind == TransferEntryKind.Directory ? AndroidDirectoryEntryKind.Directory : AndroidDirectoryEntryKind.File;
            children[Parent(path)].Add(path, kind);
            planned.Add((CanonicalAndroidPath.Parse(path), kind));
        }
        var directories = children.OrderBy(static pair => pair.Key.Length)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => (Path: CanonicalAndroidPath.Parse(pair.Key), Expected: pair.Value)).ToArray();
        long remainingCharacters = MaximumListingPathCharacters;

        await RequireTreeAsync().ConfigureAwait(false);
        var result = new List<FastAuditSourceEntry>(planned.Count);
        foreach (var item in planned)
        {
            AndroidFileStamp? current = null;
            if (item.Kind == AndroidDirectoryEntryKind.File)
            {
                await RequireLeaseAsync().ConfigureAwait(false);
                current = await reader.ReadStampAsync(plan.JobId, admission.Device, admission.SourceRoot, item.Path, token).ConfigureAwait(false);
                await RequireLeaseAsync().ConfigureAwait(false);
                if (current != initial.SourceStamps[item.Path.Canonical])
                    throw new DomainException("FAST_SOURCE_AUDIT_FILE_STAMP_CHANGED");
            }
            result.Add(new(item.Path, item.Kind, current));
        }
        await RequireTreeAsync().ConfigureAwait(false);
        FastSourceScopeAudit.RequireExact(admission, initial, result);
        await RequireLeaseAsync().ConfigureAwait(false);
        return result.AsReadOnly();

        async ValueTask RequireLeaseAsync()
        {
            token.ThrowIfCancellationRequested();
            await reader.RequireLeaseAsync(admission, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        async ValueTask RequireTreeAsync()
        {
            foreach (var directory in directories)
            {
                await RequireLeaseAsync().ConfigureAwait(false);
                var rows = await reader.InventoryAsync(plan.JobId, admission.Device, directory.Path, token).ConfigureAwait(false);
                await RequireLeaseAsync().ConfigureAwait(false);
                if (rows is null) throw new DomainException("FAST_SOURCE_COLLECTOR_LISTING_INVALID");
                int count = rows.Count;
                if (count is < 0 or > MaximumListingRows)
                    throw new DomainException("FAST_SOURCE_COLLECTOR_LISTING_LIMIT");
                string parent = directory.Path.Canonical;
                bool isRoot = parent == root;
                if (!isRoot && count != directory.Expected.Count)
                    throw new DomainException("FAST_SOURCE_COLLECTOR_CHILDREN_CHANGED");

                var seen = new HashSet<string>(StringComparer.Ordinal);
                int matched = 0;
                for (int index = 0; index < count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    AndroidDirectoryEntry row = rows[index];
                    if (row is null || row.Path is null || !Enum.IsDefined(row.Kind))
                        throw new DomainException("FAST_SOURCE_COLLECTOR_LISTING_INVALID");
                    string path = row.Path.Canonical;
                    remainingCharacters -= path.Length;
                    if (remainingCharacters < 0 || path.Length > TransferManifest.MaximumPathCharacters)
                        throw new DomainException("FAST_SOURCE_COLLECTOR_LISTING_LIMIT");
                    if (Parent(path) != parent || !seen.Add(path))
                        throw new DomainException("FAST_SOURCE_COLLECTOR_LISTING_INVALID");
                    if (!directory.Expected.TryGetValue(path, out var kind))
                    {
                        if (!isRoot) throw new DomainException("FAST_SOURCE_COLLECTOR_CHILDREN_CHANGED");
                        continue; // Unselected siblings are not traversed or stamped.
                    }
                    if (row.Kind != kind) throw new DomainException("FAST_SOURCE_COLLECTOR_CHILDREN_CHANGED");
                    matched++;
                }
                if (matched != directory.Expected.Count)
                    throw new DomainException("FAST_SOURCE_COLLECTOR_CHILDREN_CHANGED");
            }
        }
    }

    private static string Parent(string path) => path[..path.LastIndexOf('/')];
}
