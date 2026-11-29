using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum AuditSourceKind { File = 1, Directory = 2, Unsupported = 3 }
public sealed record AuditSourceEntry(string Path, AuditSourceKind Kind);

/// <summary>Immutable metadata definition, not permission to replay, clean up or delete.</summary>
public sealed class JobAuditDefinition
{
    private readonly Dictionary<string, int> _indices;
    private readonly HashSet<string> _fileRoots;
    private readonly HashSet<string> _directoryRoots;

    public JobAuditDefinition(TransferManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Manifest = manifest;
        _indices = new(StringComparer.Ordinal);
        HashSet<string> directories = new(StringComparer.Ordinal);
        Dictionary<string, AuditSourceEntry> expected = new(StringComparer.Ordinal);
        for (int index = 0; index < manifest.Plan.Entries.Count; index++)
        {
            TransferEntry entry = manifest.Plan.Entries[index];
            string key = SourceKey(entry.SourcePath);
            if (!expected.TryAdd(key, new(entry.SourcePath, ToSourceKind(entry.Kind))))
                throw new DomainException("Audit plan has an ambiguous source identity.");
            _indices.Add(entry.DestinationRelativePath.ComparisonKey, index);
            if (entry.Kind == TransferEntryKind.Directory) directories.Add(key);
        }
        AuditSourceEntry[] roots = expected.Where(pair => !Ancestors(pair.Key).Any(directories.Contains))
            .Select(static pair => pair.Value).ToArray();
        Roots = Array.AsReadOnly(roots);
        _fileRoots = roots.Where(static entry => entry.Kind == AuditSourceKind.File).Select(entry => SourceKey(entry.Path)).ToHashSet(StringComparer.Ordinal);
        _directoryRoots = roots.Where(static entry => entry.Kind == AuditSourceKind.Directory).Select(entry => SourceKey(entry.Path)).ToHashSet(StringComparer.Ordinal);
        ExpectedScopeDigest = ScopeDigest(expected.Select(static pair => (pair.Key, pair.Value.Kind)));
        ExpectedFiles = expected.Count(static pair => pair.Value.Kind == AuditSourceKind.File);
        ExpectedDirectories = expected.Count - ExpectedFiles;
    }

    public TransferManifest Manifest { get; }
    public IReadOnlyList<AuditSourceEntry> Roots { get; }
    public string ExpectedScopeDigest { get; }
    public int ExpectedFiles { get; }
    public int ExpectedDirectories { get; }

    public int IndexForKey(string key) => _indices.TryGetValue(key, out int index)
        ? index : throw new DomainException("Audit evidence contains an unplanned mapping.");

    public string SourceKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > TransferManifest.MaximumPathCharacters || path.Any(char.IsControl))
            throw new DomainException("Audit source path is invalid.");
        Endpoint source = Manifest.Plan.Source;
        if (source.Kind == EndpointKind.Android)
        {
            CanonicalAndroidPath parsed = CanonicalAndroidPath.Parse(path);
            CanonicalAndroidPath root = CanonicalAndroidPath.Parse(source.Root);
            if (parsed.Canonical != path || parsed == root || !root.Contains(parsed))
                throw new DomainException("Audit source path escaped its approved root.");
            return path;
        }
        if (!System.IO.Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)
            || System.IO.Path.GetFullPath(path) != path
            || !path.StartsWith(source.Root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("Audit Windows source escaped its local root.");
        return path.ToUpperInvariant();
    }

    public void EnsureSelectedPath(string path)
    {
        string key = SourceKey(path);
        if (!_fileRoots.Contains(key) && !_directoryRoots.Contains(key) && !Ancestors(key).Any(_directoryRoots.Contains))
            throw new DomainException("Audit path is outside the immutable selected scopes.");
    }

    internal static string ScopeDigest(IEnumerable<(string Key, AuditSourceKind Kind)> entries)
    {
        using JobAuditHash hash = new("SmartPhoneTransfer/SourceScope/v1");
        foreach ((string key, AuditSourceKind kind) in entries.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        { hash.Add(key); hash.Add((int)kind); }
        return hash.Finish();
    }

    private IEnumerable<string> Ancestors(string path)
    {
        if (Manifest.Plan.Source.Kind == EndpointKind.Android)
        {
            for (int separator = path.LastIndexOf('/'); separator > 0; separator = path.LastIndexOf('/', separator - 1))
                yield return path[..separator];
        }
        else
        {
            for (string? parent = System.IO.Path.GetDirectoryName(path); parent is not null; parent = System.IO.Path.GetDirectoryName(parent))
                yield return parent;
        }
    }

    internal static AuditSourceKind ToSourceKind(TransferEntryKind kind) => kind switch
    {
        TransferEntryKind.File => AuditSourceKind.File,
        TransferEntryKind.Directory => AuditSourceKind.Directory,
        _ => throw new DomainException("Unknown planned audit entry kind."),
    };
}

public sealed class JobAuditRequest
{
    public const int CurrentSchemaVersion = 2;
    private JobAuditRequest(JobAuditDefinition definition, bool actionEvidenceRequired)
    {
        Definition = definition;
        AuditId = Guid.NewGuid();
        ActionEvidenceRequired = actionEvidenceRequired;
        Digest = ComputeDigest(definition, AuditId, actionEvidenceRequired);
    }
    public JobAuditDefinition Definition { get; }
    public Guid AuditId { get; }
    public string Digest { get; }
    public bool ActionEvidenceRequired { get; }
    public int SchemaVersion => ActionEvidenceRequired ? CurrentSchemaVersion : 1;
    public static JobAuditRequest Create(TransferManifest manifest, bool actionEvidenceRequired = false) => new(new(manifest), actionEvidenceRequired);

    // Pure binding validation is also used by the reader; it does not reconstruct a live request.
    public static string ComputeDigest(JobAuditDefinition definition, Guid auditId, bool actionEvidenceRequired = false)
    {
        if (auditId == Guid.Empty) throw new DomainException("Audit identity cannot be empty.");
        using JobAuditHash hash = new(actionEvidenceRequired ? "SmartPhoneTransfer/JobAuditIntent/v2-actions-required" : "SmartPhoneTransfer/JobAuditIntent/v1");
        hash.Add(definition.Manifest.Plan.JobId.ToString()); hash.Add(definition.Manifest.Digest);
        hash.Add(auditId.ToString("N")); hash.Add(definition.ExpectedScopeDigest);
        return hash.Finish();
    }
}

internal sealed class JobAuditHash : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    internal JobAuditHash(string domain) => Add(domain);
    internal void Add(long value) => Add(value.ToString(CultureInfo.InvariantCulture));
    internal void Add(bool value) => Add(value ? "1" : "0");
    internal void Add(string value)
    {
        if (value.Length > TransferManifest.MaximumPathCharacters) throw new DomainException("Audit binding field is too long.");
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(value); }
        catch (EncoderFallbackException) { throw new DomainException("Audit binding must be valid Unicode."); }
        _hash.AppendData(Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture)));
        _hash.AppendData(":"u8); _hash.AppendData(bytes); _hash.AppendData("|"u8);
    }
    internal void Add(FileEvidence file)
    {
        PublicationEvidence.ValidateFile(file);
        Add(file.Length); Add(file.Digest.Value); Add(file.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture)); Add(file.Method);
    }
    internal string Finish() => Convert.ToHexStringLower(_hash.GetHashAndReset());
    public void Dispose() => _hash.Dispose();
}
