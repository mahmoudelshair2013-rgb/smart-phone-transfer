using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum SourceScopeIssue { None = 0, ReadFailed = 1, InvalidListing = 2, ResourceLimit = 3, UnsupportedHierarchy = 4 }
public enum SourceScopeChange { Added = 1, Missing = 2, TypeChanged = 3, NotObserved = 4 }
public sealed record SourceScopeDifference(string Path, SourceScopeChange Change, AuditSourceKind? ExpectedKind, AuditSourceKind? ObservedKind);

public sealed class SourceScopeLimits
{
    public SourceScopeLimits(int maximumEntries = TransferManifest.MaximumEntries, long maximumPathCharacters = 64L * 1024 * 1024,
        int maximumDifferences = 10_000)
    {
        if (maximumEntries is < 1 or > TransferManifest.MaximumEntries || maximumPathCharacters is < 1 or > 64L * 1024 * 1024
            || maximumDifferences is < 0 or > 100_000) throw new DomainException("Invalid source-scope resource limits.");
        MaximumEntries = maximumEntries; MaximumPathCharacters = maximumPathCharacters; MaximumDifferences = maximumDifferences;
    }
    public int MaximumEntries { get; }
    public long MaximumPathCharacters { get; }
    public int MaximumDifferences { get; }
}

/// <summary>Observed names/types and explicitly bounded differences, not content verification or stable object identity.</summary>
public sealed class SourceScopeInspection
{
    private SourceScopeInspection(TransferManifest manifest, IEnumerable<AuditSourceEntry> observations, bool complete,
        SourceScopeIssue issue, SourceScopeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(manifest); ArgumentNullException.ThrowIfNull(observations); ArgumentNullException.ThrowIfNull(limits);
        if (!Enum.IsDefined(issue) || complete != (issue == SourceScopeIssue.None)) throw new DomainException("Invalid scope completeness/reason pair.");
        JobAuditDefinition definition = new(manifest);
        Dictionary<string, AuditSourceEntry> expected = manifest.Plan.Entries.ToDictionary(entry => definition.SourceKey(entry.SourcePath),
            static entry => new AuditSourceEntry(entry.SourcePath, JobAuditDefinition.ToSourceKind(entry.Kind)), StringComparer.Ordinal);
        Dictionary<string, AuditSourceEntry> observed = new(StringComparer.Ordinal);
        long characters = 0;
        foreach (AuditSourceEntry entry in observations)
        {
            definition.EnsureSelectedPath(entry.Path);
            characters = checked(characters + entry.Path.Length);
            if (!Enum.IsDefined(entry.Kind) || observed.Count >= limits.MaximumEntries || characters > limits.MaximumPathCharacters
                || !observed.TryAdd(definition.SourceKey(entry.Path), entry)) throw new DomainException("Invalid, duplicated or oversized source-scope evidence.");
        }
        List<SourceScopeDifference> differences = [];
        int added = 0, missing = 0, changed = 0, unobserved = 0;
        foreach ((string key, AuditSourceEntry entry) in observed.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (!expected.TryGetValue(key, out AuditSourceEntry? planned))
            { added++; Add(new(entry.Path, SourceScopeChange.Added, null, entry.Kind)); }
            else if (planned.Kind != entry.Kind)
            { changed++; Add(new(entry.Path, SourceScopeChange.TypeChanged, planned.Kind, entry.Kind)); }
        }
        foreach ((string key, AuditSourceEntry entry) in expected.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (observed.ContainsKey(key)) continue;
            if (complete) { missing++; Add(new(entry.Path, SourceScopeChange.Missing, entry.Kind, null)); }
            else { unobserved++; Add(new(entry.Path, SourceScopeChange.NotObserved, entry.Kind, null)); }
        }
        int unsupported = observed.Values.Count(static entry => entry.Kind == AuditSourceKind.Unsupported);
        if (complete && unsupported != 0) throw new DomainException("Unsupported scope entries cannot establish complete traversal.");
        ManifestDigest = manifest.Digest; ExpectedScopeDigest = definition.ExpectedScopeDigest;
        ObservedScopeDigest = JobAuditDefinition.ScopeDigest(observed.Select(static pair => (pair.Key, pair.Value.Kind)));
        Complete = complete; Issue = issue; Limits = limits;
        ExpectedFiles = definition.ExpectedFiles; ExpectedDirectories = definition.ExpectedDirectories;
        ObservedFiles = observed.Values.Count(static entry => entry.Kind == AuditSourceKind.File);
        ObservedDirectories = observed.Values.Count(static entry => entry.Kind == AuditSourceKind.Directory); UnsupportedEntries = unsupported;
        Added = added; Missing = missing; TypeChanged = changed; NotObserved = unobserved;
        Differences = Array.AsReadOnly(differences.ToArray());
        Exact = complete && unsupported == 0 && TotalDifferences == 0 && ObservedScopeDigest == ExpectedScopeDigest;
        using JobAuditHash hash = new("SmartPhoneTransfer/ReadOnlySourceScope/v1");
        hash.Add(ManifestDigest); hash.Add(ExpectedScopeDigest); hash.Add(ObservedScopeDigest); hash.Add(complete); hash.Add((int)issue);
        foreach (long count in new long[] { ExpectedFiles, ExpectedDirectories, ObservedFiles, ObservedDirectories, UnsupportedEntries,
            Added, Missing, TypeChanged, NotObserved, limits.MaximumEntries, limits.MaximumPathCharacters, limits.MaximumDifferences }) hash.Add(count);
        foreach (SourceScopeDifference difference in differences)
        { hash.Add(difference.Path); hash.Add((int)difference.Change); hash.Add((int?)difference.ExpectedKind ?? 0); hash.Add((int?)difference.ObservedKind ?? 0); }
        Digest = hash.Finish();

        void Add(SourceScopeDifference difference) { if (differences.Count < limits.MaximumDifferences) differences.Add(difference); }
    }
    public string ManifestDigest { get; }
    public string ExpectedScopeDigest { get; }
    public string ObservedScopeDigest { get; }
    public string Digest { get; }
    public bool Complete { get; }
    public bool Exact { get; }
    public SourceScopeIssue Issue { get; }
    public SourceScopeLimits Limits { get; }
    public int ExpectedFiles { get; }
    public int ExpectedDirectories { get; }
    public int ObservedFiles { get; }
    public int ObservedDirectories { get; }
    public int UnsupportedEntries { get; }
    public int Added { get; }
    public int Missing { get; }
    public int TypeChanged { get; }
    public int NotObserved { get; }
    public int TotalDifferences => checked(Added + Missing + TypeChanged + NotObserved);
    public IReadOnlyList<SourceScopeDifference> Differences { get; }
    public bool DifferencesTruncated => TotalDifferences > Differences.Count;
    public int OmittedDifferences => TotalDifferences - Differences.Count;
    public static SourceScopeInspection Capture(TransferManifest manifest, IEnumerable<AuditSourceEntry> observations,
        bool complete, SourceScopeIssue issue = SourceScopeIssue.None, SourceScopeLimits? limits = null) => new(manifest, observations, complete, issue, limits ?? new());
}
