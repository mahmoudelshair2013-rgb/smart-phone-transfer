#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Independent exact synthetic names. Discovery must not turn a surprise entry into payload authority.</summary>
internal sealed class G4FastDownloadScopeLab
{
    private const string Prefix = "/storage/emulated/0/SmartPhoneTransfer-FastCopy-";
    private const string ExistingComparisonPrefix = "/storage/emulated/0/SmartPhoneTransfer-batch-test-";
    private readonly Dictionary<string, AndroidDirectoryEntryKind> _entries = new(StringComparer.Ordinal);
    private readonly ILookup<string, KeyValuePair<string, AndroidDirectoryEntryKind>> _directChildren;

    internal G4FastDownloadScopeLab(CanonicalAndroidPath root, IReadOnlyList<AndroidDirectoryEntry> expected)
        : this(root, expected, Prefix) { }

    internal static G4FastDownloadScopeLab FromExistingSyntheticComparison(CanonicalAndroidPath root,
        string independentlyAdmittedId, IReadOnlyList<AndroidDirectoryEntry> expected)
    {
        if (!Guid.TryParseExact(independentlyAdmittedId, "N", out Guid id) || id == Guid.Empty
            || id.ToString("N") != independentlyAdmittedId || ExistingComparisonPrefix + independentlyAdmittedId != root.Canonical)
            throw new DomainException("FAST_SYNC_EXISTING_COMPARISON_SCOPE_MISMATCH");
        return new(root, expected, ExistingComparisonPrefix);
    }

    private G4FastDownloadScopeLab(CanonicalAndroidPath root, IReadOnlyList<AndroidDirectoryEntry> expected, string prefix)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(expected);
        if (!root.Canonical.StartsWith(prefix, StringComparison.Ordinal) || root.Canonical.Length != prefix.Length + 32
            || !Guid.TryParseExact(root.Canonical.AsSpan(prefix.Length), "N", out Guid run) || run == Guid.Empty
            || expected.Count is 0 or > 4096)
            throw new DomainException("FAST_SYNC_EXACT_SYNTHETIC_SCOPE_REQUIRED");
        Root = root;
        foreach (AndroidDirectoryEntry entry in expected)
        {
            string path = entry.Path.Canonical;
            if (!root.Contains(entry.Path) || path == root.Canonical
                || entry.Kind is not (AndroidDirectoryEntryKind.File or AndroidDirectoryEntryKind.Directory)
                || !_entries.TryAdd(path, entry.Kind))
                throw new DomainException("FAST_SYNC_SYNTHETIC_MAPPING_INVALID");
            if (entry.Kind == AndroidDirectoryEntryKind.File) G4FastAdbReceiveLab.ValidatePath(root, entry.Path, 0);
        }
        if (_entries.Keys.Any(path => Parent(path) != root.Canonical && _entries.GetValueOrDefault(Parent(path)) != AndroidDirectoryEntryKind.Directory))
            throw new DomainException("FAST_SYNC_SYNTHETIC_PARENT_NOT_APPROVED");
        _directChildren = _entries.ToLookup(static pair => Parent(pair.Key), StringComparer.Ordinal);
    }

    internal CanonicalAndroidPath Root { get; }

    internal void RequireDirectory(CanonicalAndroidPath path)
    {
        if (path.Canonical != Root.Canonical && _entries.GetValueOrDefault(path.Canonical) != AndroidDirectoryEntryKind.Directory)
            throw new DomainException("FAST_SYNC_DIRECTORY_NOT_APPROVED");
    }

    internal void RequireFile(CanonicalAndroidPath path)
    {
        if (_entries.GetValueOrDefault(path.Canonical) != AndroidDirectoryEntryKind.File)
            throw new DomainException("FAST_SYNC_FILE_NOT_APPROVED");
    }

    internal IReadOnlyList<AndroidDirectoryEntry> RequireExactListing(CanonicalAndroidPath parent, IReadOnlyList<AndroidDirectoryEntry> actual)
    {
        var expected = _directChildren[parent.Canonical].ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        if (actual.Count != expected.Count || actual.Any(row => !expected.Remove(row.Path.Canonical, out var kind) || kind != row.Kind)
            || expected.Count != 0)
            throw new InvalidDataException("FAST_SYNC_SYNTHETIC_LIST_MISMATCH");
        return actual;
    }

    private static string Parent(string path) => path[..path.LastIndexOf('/')];
}
#endif
