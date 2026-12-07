using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Binds a length-only download request to an existing lease generation and exact selection.
/// This performs no I/O: a valid binding is not proof of USB authorization, a protected destination or a completed copy.</summary>
public sealed class FastDownloadAdmission
{
    public const int MaximumEntries = 4096;
    public const int MaximumMappingCharacters = 512 * 1024;

    private readonly AndroidDirectoryEntry[] _selected;

    private FastDownloadAdmission(DeviceIdentity device, Guid leaseGeneration, CanonicalAndroidPath sourceRoot,
        AndroidDirectoryEntry[] selected, string windowsRoot)
    {
        Device = device;
        LeaseGeneration = leaseGeneration;
        SourceRoot = sourceRoot;
        WindowsRoot = windowsRoot;
        _selected = selected;
        Selected = Array.AsReadOnly(_selected);
    }

    public DeviceIdentity Device { get; }
    public Guid LeaseGeneration { get; }
    public CanonicalAndroidPath SourceRoot { get; }
    public string WindowsRoot { get; }
    public IReadOnlyList<AndroidDirectoryEntry> Selected { get; }

    public static FastDownloadAdmission Capture(DeviceIdentity device, Guid leaseGeneration, CanonicalAndroidPath sourceRoot,
        IReadOnlyList<AndroidDirectoryEntry> selection, string windowsRoot)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        if (leaseGeneration == Guid.Empty || device.TransportId.Length > 20 || device.TransportId[0] == '0'
            || device.TransportId.Any(static character => !char.IsAsciiDigit(character))
            || !ulong.TryParse(device.TransportId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            throw new DomainException("FAST_ADMISSION_LEASE_NOT_BOUND");
        return new(device, leaseGeneration, sourceRoot, NormalizeSelection(sourceRoot, selection), NormalizeWindowsRoot(windowsRoot));
    }

    public void RequireCurrent(DeviceIdentity device, Guid leaseGeneration, CanonicalAndroidPath sourceRoot,
        IReadOnlyList<AndroidDirectoryEntry> selection, string windowsRoot)
    {
        if (Device != device || LeaseGeneration != leaseGeneration || SourceRoot.Canonical != sourceRoot.Canonical
            || WindowsRoot != NormalizeWindowsRoot(windowsRoot) || !_selected.SequenceEqual(NormalizeSelection(sourceRoot, selection)))
            throw new DomainException("FAST_ADMISSION_SELECTION_OR_LEASE_CHANGED");
    }

    /// <summary>Checks the initial, unrenamed inventory, before any later name-conflict choices.</summary>
    public void RequireObservedPlan(TransferPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Mode != OperationMode.Copy || plan.Direction != TransferDirection.AndroidToWindows
            || plan.VerificationPolicy != VerificationPolicy.ExplicitSizeOnlyUnverified
            || plan.Source != Endpoint.ForAndroid(SourceRoot, Device) || plan.Destination != Endpoint.ForWindows(WindowsRoot)
            || plan.Entries.Count is 0 or > MaximumEntries)
            throw new DomainException("FAST_ADMISSION_PLAN_NOT_BOUND");

        Dictionary<string, TransferEntryKind> entries = new(StringComparer.Ordinal);
        HashSet<string> destinationNames = new(StringComparer.Ordinal);
        long mappingCharacters = 0;
        string sourcePrefix = SourceRoot.Canonical + '/';
        foreach (TransferEntry entry in plan.Entries)
        {
            string path = entry.SourcePath;
            if (!path.StartsWith(sourcePrefix, StringComparison.Ordinal)
                || CanonicalAndroidPath.Parse(path).Canonical != path)
                throw new DomainException("FAST_ADMISSION_PLAN_PATH_OUTSIDE_SOURCE");
            ValidatedRelativePath relative = WindowsPathPolicy.ValidateRelativePath(path[sourcePrefix.Length..]);
            mappingCharacters += relative.Value.Length;
            if (relative != entry.DestinationRelativePath || !entries.TryAdd(path, entry.Kind)
                || !destinationNames.Add(relative.ComparisonKey) || mappingCharacters > MaximumMappingCharacters)
                throw new DomainException("FAST_ADMISSION_PLAN_MAPPING_NOT_BOUND");
        }

        var selected = _selected.ToDictionary(static item => item.Path.Canonical, static item => ExpectedKind(item.Kind), StringComparer.Ordinal);
        foreach ((string path, TransferEntryKind kind) in selected)
            if (!entries.TryGetValue(path, out TransferEntryKind observed) || observed != kind)
                throw new DomainException("FAST_ADMISSION_PLAN_SELECTION_MISSING");

        foreach (string path in entries.Keys)
        {
            string parent = path[..path.LastIndexOf('/')];
            if (parent == SourceRoot.Canonical ? !selected.ContainsKey(path)
                : !entries.TryGetValue(parent, out TransferEntryKind parentKind) || parentKind != TransferEntryKind.Directory)
                throw new DomainException("FAST_ADMISSION_PLAN_EXPANSION_NOT_BOUND");
        }
    }

    private static AndroidDirectoryEntry[] NormalizeSelection(CanonicalAndroidPath root, IReadOnlyList<AndroidDirectoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count is 0 or > MaximumEntries) throw new DomainException("FAST_ADMISSION_SELECTION_LIMIT");
        AndroidDirectoryEntry[] selected = new AndroidDirectoryEntry[entries.Count];
        HashSet<string> names = new(StringComparer.Ordinal);
        long mappingCharacters = 0;
        for (int index = 0; index < selected.Length; index++)
        {
            AndroidDirectoryEntry entry = entries[index];
            string path = entry.Path.Canonical;
            if (path[..path.LastIndexOf('/')] != root.Canonical)
                throw new DomainException("FAST_ADMISSION_SELECTION_NOT_DIRECT_CHILD");
            _ = ExpectedKind(entry.Kind);
            var name = WindowsPathPolicy.ValidateRelativePath(path[(root.Canonical.Length + 1)..]);
            mappingCharacters += name.Value.Length;
            if (!names.Add(name.ComparisonKey) || mappingCharacters > MaximumMappingCharacters)
                throw new DomainException("FAST_ADMISSION_SELECTION_NAME_AMBIGUOUS");
            selected[index] = new(CanonicalAndroidPath.Parse(path), entry.Kind);
        }
        Array.Sort(selected, static (left, right) => string.CompareOrdinal(left.Path.Canonical, right.Path.Canonical));
        return selected;
    }

    private static TransferEntryKind ExpectedKind(AndroidDirectoryEntryKind kind) => kind switch
    {
        AndroidDirectoryEntryKind.File => TransferEntryKind.File,
        AndroidDirectoryEntryKind.Directory => TransferEntryKind.Directory,
        _ => throw new DomainException("FAST_ADMISSION_SOURCE_KIND_UNSUPPORTED"),
    };

    private static string NormalizeWindowsRoot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/'))
            throw new DomainException("FAST_ADMISSION_EXPECTED_WINDOWS_DIRECTORY");
        // Reject traversal, alias syntax and empty components before generic path normalization.
        string child = path[3..].Replace('/', '\\');
        if (child.EndsWith('\\')) child = child[..^1];
        _ = WindowsPathPolicy.ValidateRelativePath(child);
        return Endpoint.ForWindows(char.ToUpperInvariant(path[0]) + @":\" + child).Root;
    }
}
