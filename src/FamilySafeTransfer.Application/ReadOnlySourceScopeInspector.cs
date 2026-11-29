using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Bounded metadata traversal of the selected source scopes; never a content reader or recovery actor.</summary>
public sealed class ReadOnlySourceScopeInspector(IReadOnlyAndroidTransport android, SourceScopeLimits? limits = null) : IReadOnlySourceScopeInspector
{
    private readonly IReadOnlyAndroidTransport _android = android ?? throw new ArgumentNullException(nameof(android));
    private readonly SourceScopeLimits _limits = limits ?? new();
    private const int MaximumDirectoryEntries = 100_000;

    public async ValueTask<SourceScopeInspection> InspectAsync(TransferManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest); cancellationToken.ThrowIfCancellationRequested();
        JobAuditDefinition definition = new(manifest);
        TransferPlan plan = manifest.Plan;
        bool remote = plan.Source.Kind == EndpointKind.Android;
        List<AuditSourceEntry> observed = [];
        Queue<(string Path, AuditSourceKind? Kind, bool Traverse)> pending = new();
        HashSet<string> scheduled = new(StringComparer.Ordinal);
        long pathCharacters = 0;
        try
        {
            if (remote)
            {
                DeviceIdentity device = plan.Source.Device ?? throw new DomainException("Missing source device identity.");
                HashSet<string> requiredNodes = new(StringComparer.Ordinal);
                long requiredCharacters = 0;
                foreach (AuditSourceEntry root in definition.Roots)
                {
                    for (string path = root.Path; path != plan.Source.Root; path = path[..path.LastIndexOf('/')])
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!requiredNodes.Add(path)) break;
                        requiredCharacters += path.Length;
                        if (requiredNodes.Count > _limits.MaximumEntries || requiredCharacters > _limits.MaximumPathCharacters)
                            throw new ScopeScanException(SourceScopeIssue.ResourceLimit);
                    }
                }
                Dictionary<string, IReadOnlyDictionary<string, AndroidDirectoryEntry>> rootListings = new(StringComparer.Ordinal);
                foreach (AuditSourceEntry root in definition.Roots)
                {
                    string parent = plan.Source.Root;
                    string[] segments = root.Path[(parent.Length + 1)..].Split('/');
                    AndroidDirectoryEntry? found = null;
                    for (int index = 0; index < segments.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!rootListings.TryGetValue(parent, out IReadOnlyDictionary<string, AndroidDirectoryEntry>? selected))
                        {
                            IReadOnlyList<AndroidDirectoryEntry> listing = await ListAndroidAsync(plan, device, parent, cancellationToken).ConfigureAwait(false);
                            selected = listing.Where(entry => requiredNodes.Contains(entry.Path.Canonical))
                                .ToDictionary(static entry => entry.Path.Canonical, StringComparer.Ordinal);
                            rootListings.Add(parent, selected);
                        }
                        string expected = parent + '/' + segments[index];
                        selected.TryGetValue(expected, out found);
                        if (found is null) break;
                        if (index < segments.Length - 1 && found.Kind != AndroidDirectoryEntryKind.Directory)
                            throw new ScopeScanException(SourceScopeIssue.UnsupportedHierarchy);
                        parent = expected;
                    }
                    if (found is not null) Enqueue(found.Path.Canonical, Kind(found.Kind), root.Kind == AuditSourceKind.Directory);
                }
            }
            else
                foreach (AuditSourceEntry root in definition.Roots) Enqueue(root.Path, null, root.Kind == AuditSourceKind.Directory);

            while (pending.TryDequeue(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AuditSourceKind? kind = remote ? current.Kind : InspectWindowsType(current.Path, cancellationToken);
                if (kind is null) continue;
                AuditSourceEntry entry = new(current.Path, kind.Value);
                observed.Add(entry);
                if (kind == AuditSourceKind.Unsupported) throw new ScopeScanException(SourceScopeIssue.UnsupportedHierarchy);
                if (!current.Traverse || kind != AuditSourceKind.Directory) continue;
                if (remote)
                {
                    DeviceIdentity device = plan.Source.Device!;
                    foreach (AndroidDirectoryEntry child in await ListAndroidAsync(plan, device, entry.Path, cancellationToken).ConfigureAwait(false))
                        Enqueue(child.Path.Canonical, Kind(child.Kind), true);
                }
                else
                {
                    // Check the chain again immediately before enumeration; this does not establish stable identity/close TOCTOU.
                    if (InspectWindowsType(entry.Path, cancellationToken) != AuditSourceKind.Directory)
                        throw new ScopeScanException(SourceScopeIssue.UnsupportedHierarchy);
                    foreach (string child in Directory.EnumerateFileSystemEntries(entry.Path))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Enqueue(child, null, true);
                    }
                }
            }
            return SourceScopeInspection.Capture(manifest, observed, true, limits: _limits);
        }
        catch (OperationCanceledException) { throw; }
        catch (ScopeScanException exception) { return Partial(exception.Issue); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return Partial(SourceScopeIssue.ReadFailed); }
        catch (DomainException) { return Partial(SourceScopeIssue.InvalidListing); }

        SourceScopeInspection Partial(SourceScopeIssue issue) => SourceScopeInspection.Capture(manifest, observed, false, issue, _limits);
        void Enqueue(string path, AuditSourceKind? kind, bool traverse)
        {
            cancellationToken.ThrowIfCancellationRequested();
            definition.EnsureSelectedPath(path);
            if (scheduled.Count >= _limits.MaximumEntries || pathCharacters + path.Length > _limits.MaximumPathCharacters)
                throw new ScopeScanException(SourceScopeIssue.ResourceLimit);
            if (!scheduled.Add(definition.SourceKey(path))) throw new ScopeScanException(SourceScopeIssue.InvalidListing);
            pathCharacters += path.Length;
            pending.Enqueue((path, kind, traverse));
        }
    }

    private async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> ListAndroidAsync(TransferPlan plan, DeviceIdentity device,
        string parent, CancellationToken token)
    {
        IReadOnlyList<AndroidDirectoryEntry> listing = await _android.InventoryAsync(plan.JobId, device,
            CanonicalAndroidPath.Parse(parent), token).ConfigureAwait(false);
        if (listing.Count > MaximumDirectoryEntries) throw new ScopeScanException(SourceScopeIssue.ResourceLimit);
        HashSet<string> children = new(StringComparer.Ordinal);
        foreach (AndroidDirectoryEntry entry in listing)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.Path.Canonical;
            if (!Enum.IsDefined(entry.Kind) || path.Length > TransferManifest.MaximumPathCharacters || path.Any(char.IsControl)
                || path[..path.LastIndexOf('/')] != parent || !children.Add(path))
                throw new ScopeScanException(SourceScopeIssue.InvalidListing);
        }
        return listing;
    }

    private static AuditSourceKind? InspectWindowsType(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal))
            throw new ScopeScanException(SourceScopeIssue.UnsupportedHierarchy);
        List<string> chain = [path];
        for (DirectoryInfo? parent = Directory.GetParent(path); parent is not null; parent = parent.Parent) chain.Add(parent.FullName);
        chain.Reverse();
        try
        {
            FileAttributes attributes = default;
            for (int index = 0; index < chain.Count; index++)
            {
                token.ThrowIfCancellationRequested(); attributes = File.GetAttributes(chain[index]);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                {
                    if (index < chain.Count - 1) throw new ScopeScanException(SourceScopeIssue.UnsupportedHierarchy);
                    return AuditSourceKind.Unsupported;
                }
                if (index < chain.Count - 1 && !attributes.HasFlag(FileAttributes.Directory))
                    throw new ScopeScanException(SourceScopeIssue.UnsupportedHierarchy);
            }
            return attributes.HasFlag(FileAttributes.Directory) ? AuditSourceKind.Directory : AuditSourceKind.File;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static AuditSourceKind Kind(AndroidDirectoryEntryKind kind) => kind switch
    {
        AndroidDirectoryEntryKind.File => AuditSourceKind.File,
        AndroidDirectoryEntryKind.Directory => AuditSourceKind.Directory,
        AndroidDirectoryEntryKind.Unsupported => AuditSourceKind.Unsupported,
        _ => throw new ScopeScanException(SourceScopeIssue.InvalidListing),
    };
    private sealed class ScopeScanException(SourceScopeIssue issue) : IOException
    { internal SourceScopeIssue Issue { get; } = issue; }
}
