using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed record BatchFileConflict(int EntryIndex, string OriginalRelativePath, string AlternateRelativePath);

/// <summary>A read-only observation with deterministic, unreserved suggestions. It grants no write authority.</summary>
public sealed class BatchConflictReview
{
    internal BatchConflictReview(BatchTransferPlan batch, BatchFileConflict[] conflicts)
    {
        Batch = batch;
        Conflicts = Array.AsReadOnly(conflicts);
    }

    internal BatchTransferPlan Batch { get; }
    public IReadOnlyList<BatchFileConflict> Conflicts { get; }
}

public sealed partial class BatchTransferCoordinator
{
    private const int MaximumConflictChoices = 256;
    private const int MaximumAlternateNumber = 1000;

    public async ValueTask<BatchConflictReview> ReviewFileConflictsAsync(BatchTransferPlan batch,
        IProgress<BatchTransferProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        TransferPlan plan = batch.Plan;
        DeviceIdentity device = (plan.Source.Device ?? plan.Destination.Device)
            ?? throw new DomainException("No bound device in plan.");
        DestinationNameReview destination = new(_transport, plan, device);
        HashSet<string> reserved = plan.Entries.Select(static entry => entry.DestinationRelativePath.ComparisonKey)
            .ToHashSet(StringComparer.Ordinal);
        List<BatchFileConflict> conflicts = [];
        for (int index = 0; index < plan.Entries.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TransferEntry entry = plan.Entries[index];
            if (entry.Kind != TransferEntryKind.File) continue;
            string relative = entry.DestinationRelativePath.Value;
            progress?.Report(new("ReviewConflicts", index + 1, plan.Entries.Count, entry.SourcePath, null));
            if (await destination.KindAsync(relative, cancellationToken).ConfigureAwait(false) != AndroidDirectoryEntryKind.File)
                continue;
            FileEvidence existing = plan.Direction == TransferDirection.AndroidToWindows
                ? await _reader.ReadAsync(WindowsPath(plan.Destination.Root, relative), cancellationToken).ConfigureAwait(false)
                : await _transport.ReadEvidenceAsync(plan.JobId, device, AndroidPath(plan.Destination.Root, relative), cancellationToken).ConfigureAwait(false);
            if (Matches(existing, batch.SourceEvidence[entry.SourcePath])) continue;
            if (conflicts.Count >= MaximumConflictChoices) throw new DomainException("CONFLICT_REVIEW_LIMIT");

            string parent = ParentOf(relative);
            string file = FilePart(relative);
            // Leading-dot files without another dot are names, not extensions.
            int dot = file.LastIndexOf('.');
            string stem = dot > 0 ? file[..dot] : file;
            string extension = dot > 0 ? file[dot..] : string.Empty;
            bool found = false;
            for (int number = 2; number <= MaximumAlternateNumber; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string leaf = FormattableString.Invariant($"{stem} ({number}){extension}");
                ValidatedRelativePath candidate = WindowsPathPolicy.ValidateRelativePath(
                    parent.Length == 0 ? leaf : parent + Path.DirectorySeparatorChar + leaf);
                if (reserved.Contains(candidate.ComparisonKey)
                    || await destination.KindAsync(candidate.Value, cancellationToken, anyAlias: true).ConfigureAwait(false) is not null)
                    continue;
                reserved.Add(candidate.ComparisonKey);
                conflicts.Add(new(index, relative, candidate.Value));
                found = true;
                break;
            }
            if (!found) throw new DomainException("CONFLICT_ALTERNATE_NAME_UNAVAILABLE");
        }
        return new(batch, conflicts.ToArray());
    }

    public static BatchTransferPlan WithKeepBothChoices(BatchConflictReview review, IReadOnlyCollection<int> keepBothEntries)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(keepBothEntries);
        BatchTransferPlan original = review.Batch;
        if (keepBothEntries.Count == 0) return original;
        if (keepBothEntries.Count > review.Conflicts.Count) throw new DomainException("Unreviewed conflict selection.");
        Dictionary<int, BatchFileConflict> choices = review.Conflicts.ToDictionary(static conflict => conflict.EntryIndex);
        Dictionary<int, ValidatedRelativePath> renamed = new();
        foreach (int index in keepBothEntries)
        {
            if (!choices.TryGetValue(index, out BatchFileConflict? conflict)
                || !renamed.TryAdd(index, WindowsPathPolicy.ValidateRelativePath(conflict.AlternateRelativePath)))
                throw new DomainException("Unreviewed or repeated conflict selection.");
        }

        TransferPlan old = original.Plan;
        TransferPlan approved = TransferPlan.Create(JobId.New(), old.Direction, old.Mode, old.VerificationPolicy,
            old.Source, old.Destination, old.Capabilities, old.Entries.Select((entry, index) => renamed.TryGetValue(index, out var path)
                ? new TransferEntry(entry.SourcePath, path, entry.Kind, entry.Length) : entry), old.AndroidPublicationPolicy);
        return new(approved, original.AndroidSelection, original.WindowsSelection, original.SourceEvidence);
    }

    private static string ParentOf(string relative)
    {
        int index = relative.LastIndexOf(Path.DirectorySeparatorChar);
        return index < 0 ? string.Empty : relative[..index];
    }

    private static string FilePart(string relative) => relative[(relative.LastIndexOf(Path.DirectorySeparatorChar) + 1)..];

    private sealed class DestinationNameReview(IAndroidTransport transport, TransferPlan plan, DeviceIdentity device)
    {
        private const int MaximumRetainedAndroidListings = 2;
        private readonly Dictionary<string, DirectoryNames> _listings = new(StringComparer.Ordinal);
        private readonly Queue<string> _recent = new();

        internal ValueTask<AndroidDirectoryEntryKind?> KindAsync(string relative, CancellationToken token, bool anyAlias = false) =>
            plan.Direction == TransferDirection.AndroidToWindows
                ? ValueTask.FromResult(WindowsKind(relative, token))
                : AndroidKindAsync(relative, token, anyAlias);

        private AndroidDirectoryEntryKind? WindowsKind(string relative, CancellationToken token)
        {
            EnsureLocalDirectory(plan.Destination.Root, create: false);
            string[] segments = relative.Split(Path.DirectorySeparatorChar);
            string current = plan.Destination.Root;
            for (int index = 0; index < segments.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                current = Path.Combine(current, segments[index]);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(current); }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
                AndroidDirectoryEntryKind kind = (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0
                    ? AndroidDirectoryEntryKind.Unsupported : attributes.HasFlag(FileAttributes.Directory)
                        ? AndroidDirectoryEntryKind.Directory : AndroidDirectoryEntryKind.File;
                if (index == segments.Length - 1) return kind;
                if (kind != AndroidDirectoryEntryKind.Directory) throw new DomainException("CONFLICT_REVIEW_PARENT_BLOCKED");
            }
            throw new DomainException("Empty destination mapping.");
        }

        private async ValueTask<AndroidDirectoryEntryKind?> AndroidKindAsync(string relative, CancellationToken token, bool anyAlias)
        {
            string[] segments = relative.Split(Path.DirectorySeparatorChar);
            CanonicalAndroidPath parent = CanonicalAndroidPath.Parse(plan.Destination.Root);
            for (int index = 0; index < segments.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                string segment = segments[index];
                CanonicalAndroidPath path = AndroidPath(parent.Canonical, segment);
                DirectoryNames names = await ReadAndroidNamesAsync(parent, token).ConfigureAwait(false);
                bool leaf = index == segments.Length - 1;
                if (leaf && anyAlias && names.Aliases.Contains(PortableNameKey(segment))) return AndroidDirectoryEntryKind.Unsupported;
                if (!names.Exact.TryGetValue(path.Canonical, out AndroidDirectoryEntryKind kind)) return null;
                if (leaf) return kind;
                if (kind != AndroidDirectoryEntryKind.Directory) throw new DomainException("CONFLICT_REVIEW_PARENT_BLOCKED");
                parent = path;
            }
            throw new DomainException("Empty destination mapping.");
        }

        private async ValueTask<DirectoryNames> ReadAndroidNamesAsync(CanonicalAndroidPath parent, CancellationToken token)
        {
            if (_listings.TryGetValue(parent.Canonical, out var names)) return names;
            IReadOnlyList<AndroidDirectoryEntry> rows = await transport.InventoryAsync(plan.JobId, device, parent, token).ConfigureAwait(false);
            if (rows.Count > 100_000) throw new InvalidDataException("CONFLICT_REVIEW_INVENTORY_TOO_LARGE");
            names = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
            foreach (AndroidDirectoryEntry row in rows)
            {
                token.ThrowIfCancellationRequested();
                string path = row.Path.Canonical;
                if (!Enum.IsDefined(row.Kind) || path[..path.LastIndexOf('/')] != parent.Canonical
                    || !names.Exact.TryAdd(path, row.Kind))
                    throw new InvalidDataException("CONFLICT_REVIEW_INVENTORY_INVALID");
                names.Aliases.Add(PortableNameKey(Basename(path)));
            }
            if (_listings.Count >= MaximumRetainedAndroidListings) _listings.Remove(_recent.Dequeue());
            _recent.Enqueue(parent.Canonical);
            _listings.Add(parent.Canonical, names);
            return names;
        }

        private static string PortableNameKey(string segment) => segment.Normalize().ToUpperInvariant();

        private sealed record DirectoryNames(Dictionary<string, AndroidDirectoryEntryKind> Exact, HashSet<string> Aliases);
    }
}
