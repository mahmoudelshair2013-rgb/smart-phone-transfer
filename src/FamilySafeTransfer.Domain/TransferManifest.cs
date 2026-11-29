using System.Buffers;
using System.Buffers.Text;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FamilySafeTransfer.Domain;

/// <summary>Immutable content anchors bound to a particular job and metadata plan; not a verified result.</summary>
public sealed class TransferManifest
{
    private static readonly UTF8Encoding CanonicalEncoding = new(false, true);
    public const int CurrentSchemaVersion = 1;
    public const int MaximumEntries = 1_000_000;
    public const int MaximumEvidenceMethodLength = 256;
    public const int MaximumPathCharacters = 32767;

    private TransferManifest(TransferPlan plan, IReadOnlyDictionary<string, FileEvidence> evidence, string digest)
    {
        Plan = plan;
        SourceEvidence = evidence;
        Digest = digest;
    }

    public int SchemaVersion => CurrentSchemaVersion;
    public TransferPlan Plan { get; }
    public IReadOnlyDictionary<string, FileEvidence> SourceEvidence { get; }
    public string Digest { get; }

    public static TransferManifest Create(TransferPlan plan, IReadOnlyDictionary<string, FileEvidence> sourceEvidence)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(sourceEvidence);
        if (plan.JobId.Value == Guid.Empty || plan.Entries.Count > MaximumEntries || sourceEvidence.Count > MaximumEntries
            || plan.Mode != OperationMode.Copy || plan.VerificationPolicy != VerificationPolicy.StrictSha256
            || !plan.Capabilities.SupportsStrictSha256)
            throw new DomainException("A content manifest requires a bounded, identified strict-copy plan.");

        Dictionary<string, FileEvidence> copied = new(sourceEvidence, StringComparer.Ordinal);
        int files = 0;
        foreach (TransferEntry entry in plan.Entries)
        {
            if (!Enum.IsDefined(entry.Kind)) throw new DomainException("Unknown manifest entry kind.");
            EnsureSourceWithinRoot(plan.Source, entry.SourcePath);
            if (entry.Kind != TransferEntryKind.File) continue;
            files++;
            if (!copied.TryGetValue(entry.SourcePath, out FileEvidence? evidence) || evidence is null
                || evidence.Length != entry.Length || evidence.Digest.Value is not { Length: 64 }
                || evidence.Digest.Value.Any(static c => !Uri.IsHexDigit(c))
                || evidence.Method.Length > MaximumEvidenceMethodLength || evidence.Method.Any(char.IsControl))
                throw new DomainException("Every planned file requires valid matching source content evidence.");
        }
        if (copied.Count != files) throw new DomainException("Source evidence does not exactly cover planned files.");

        try
        {
            using IncrementalHash canonical = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Append(canonical, "SmartPhoneTransfer/ContentManifest/v1");
            Append(canonical, plan.JobId.ToString());
            Append(canonical, plan.SchemaVersion.ToString(CultureInfo.InvariantCulture));
            Append(canonical, plan.Digest);
            Append(canonical, plan.Direction.ToString());
            Append(canonical, plan.Mode.ToString());
            Append(canonical, plan.VerificationPolicy.ToString());
            Append(canonical, plan.AndroidPublicationPolicy.ToString());
            AppendEndpoint(canonical, plan.Source);
            AppendEndpoint(canonical, plan.Destination);
            Append(canonical, plan.Capabilities.ProfileVersion);
            Append(canonical, plan.Capabilities.SupportsExact64BitStat ? "1" : "0");
            Append(canonical, plan.Capabilities.SupportsStrictSha256 ? "1" : "0");
            Append(canonical, plan.Capabilities.SupportsBinaryReadback ? "1" : "0");
            Append(canonical, plan.Capabilities.SupportsNoClobberCommit ? "1" : "0");
            Append(canonical, plan.Capabilities.SupportsFreeSpaceQuery ? "1" : "0");
            foreach (TransferEntry entry in plan.Entries.OrderBy(static e => e.DestinationRelativePath.ComparisonKey, StringComparer.Ordinal))
            {
                // Bind the actual strings too: legacy metadata hashing used replacement UTF-8.
                Append(canonical, entry.SourcePath);
                Append(canonical, entry.DestinationRelativePath.Value);
                if (entry.Kind != TransferEntryKind.File) continue;
                FileEvidence evidence = copied[entry.SourcePath];
                Append(canonical, evidence.Length.ToString(CultureInfo.InvariantCulture));
                Append(canonical, evidence.Digest.Value);
                Append(canonical, evidence.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                Append(canonical, evidence.Method);
            }
            return new(plan, new ReadOnlyDictionary<string, FileEvidence>(copied),
                Convert.ToHexStringLower(canonical.GetHashAndReset()));
        }
        catch (EncoderFallbackException)
        {
            throw new DomainException("Manifest fields must contain valid Unicode without replacement encoding.");
        }
    }

    private static void EnsureSourceWithinRoot(Endpoint source, string path)
    {
        if (path.Length > MaximumPathCharacters) throw new DomainException("Manifest source path exceeds its supported bound.");
        if (source.Kind == EndpointKind.Android)
        {
            CanonicalAndroidPath root = CanonicalAndroidPath.Parse(source.Root);
            CanonicalAndroidPath candidate = CanonicalAndroidPath.Parse(path);
            if (candidate.Canonical != path || candidate == root || !root.Contains(candidate))
                throw new DomainException("Manifest Android source is outside the approved root.");
            return;
        }

        if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)
            || source.Root.StartsWith("\\\\", StringComparison.Ordinal))
            throw new DomainException("Manifest Windows source must be local and fully qualified.");
        string canonical = Path.GetFullPath(path);
        string prefix = Path.GetFullPath(source.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!string.Equals(canonical, path, StringComparison.Ordinal)
            || !canonical.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("Manifest Windows source is outside the approved root.");
    }

    private static void Append(IncrementalHash hash, string value)
    {
        if (value.Length > MaximumPathCharacters) throw new DomainException("Manifest field exceeds its supported bound.");
        int byteCount = CanonicalEncoding.GetByteCount(value);
        Span<byte> prefix = stackalloc byte[16];
        if (!Utf8Formatter.TryFormat(byteCount, prefix, out int digits))
            throw new DomainException("Manifest field length is not representable.");
        hash.AppendData(prefix[..digits]);
        hash.AppendData(":"u8);
        byte[]? rented = null;
        Span<byte> buffer = byteCount <= 1024 ? stackalloc byte[1024]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            int encoded = CanonicalEncoding.GetBytes(value.AsSpan(), buffer);
            hash.AppendData(buffer[..encoded]);
        }
        finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
        hash.AppendData("|"u8);
    }

    private static void AppendEndpoint(IncrementalHash hash, Endpoint endpoint)
    {
        Append(hash, endpoint.Kind.ToString());
        Append(hash, endpoint.Root);
        Append(hash, endpoint.Device?.Serial ?? string.Empty);
        Append(hash, endpoint.Device?.TransportId ?? string.Empty);
        Append(hash, endpoint.Device?.Model ?? string.Empty);
        Append(hash, endpoint.Device?.AndroidVersion ?? string.Empty);
    }
}
