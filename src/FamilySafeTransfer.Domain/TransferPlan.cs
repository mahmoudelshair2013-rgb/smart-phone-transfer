using System.Security.Cryptography;
using System.Text;
using System.Buffers;
using System.Buffers.Text;

namespace FamilySafeTransfer.Domain;

public sealed class TransferPlan
{
    private readonly IReadOnlyList<TransferEntry> _readOnlyEntries;
    private readonly long _totalBytes;

    private TransferPlan(
        int schemaVersion,
        JobId jobId,
        TransferDirection direction,
        OperationMode mode,
        VerificationPolicy verificationPolicy,
        Endpoint source,
        Endpoint destination,
        CapabilityProfile capabilities,
        TransferEntry[] entries,
        AndroidPublicationPolicy androidPublicationPolicy,
        string digest)
    {
        SchemaVersion = schemaVersion;
        JobId = jobId;
        Direction = direction;
        Mode = mode;
        VerificationPolicy = verificationPolicy;
        Source = source;
        Destination = destination;
        Capabilities = capabilities;
        _readOnlyEntries = Array.AsReadOnly(entries);
        _totalBytes = entries.Where(static entry => entry.Kind == TransferEntryKind.File).Sum(static entry => entry.Length);
        AndroidPublicationPolicy = androidPublicationPolicy;
        Digest = digest;
    }

    public int SchemaVersion { get; }

    public JobId JobId { get; }

    public TransferDirection Direction { get; }

    public OperationMode Mode { get; }

    public VerificationPolicy VerificationPolicy { get; }

    public Endpoint Source { get; }

    public Endpoint Destination { get; }

    public CapabilityProfile Capabilities { get; }

    public IReadOnlyList<TransferEntry> Entries => _readOnlyEntries;

    public AndroidPublicationPolicy AndroidPublicationPolicy { get; }

    public string Digest { get; }

    public long TotalBytes => _totalBytes;

    public static TransferPlan Create(
        JobId jobId,
        TransferDirection direction,
        OperationMode mode,
        VerificationPolicy verificationPolicy,
        Endpoint source,
        Endpoint destination,
        CapabilityProfile capabilities,
        IEnumerable<TransferEntry> entries,
        AndroidPublicationPolicy androidPublicationPolicy = AndroidPublicationPolicy.AtomicNoReplace)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(entries);
        ValidateEndpointRoles(direction, source, destination);
        if (!Enum.IsDefined(androidPublicationPolicy)
            || (direction != TransferDirection.WindowsToAndroid && androidPublicationPolicy != AndroidPublicationPolicy.AtomicNoReplace))
        {
            throw new DomainException("Exclusive Android publication requires an explicit upload plan.");
        }

        TransferEntry[] materialized = entries.ToArray();
        if (materialized.Length == 0)
        {
            throw new DomainException("A transfer plan cannot represent an empty selection.");
        }

        EnsureUniqueMappings(materialized);
        const int schemaVersion = 2;
        string digest = ComputeDigest(
            schemaVersion,
            direction,
            mode,
            verificationPolicy,
            source,
            destination,
            capabilities,
            materialized,
            androidPublicationPolicy);

        return new TransferPlan(
            schemaVersion,
            jobId,
            direction,
            mode,
            verificationPolicy,
            source,
            destination,
            capabilities,
            materialized,
            androidPublicationPolicy,
            digest);
    }

    private static void ValidateEndpointRoles(TransferDirection direction, Endpoint source, Endpoint destination)
    {
        (EndpointKind ExpectedSource, EndpointKind ExpectedDestination) expected = direction switch
        {
            TransferDirection.AndroidToWindows => (EndpointKind.Android, EndpointKind.Windows),
            TransferDirection.WindowsToAndroid => (EndpointKind.Windows, EndpointKind.Android),
            _ => throw new DomainException("Unsupported transfer direction."),
        };

        if (source.Kind != expected.ExpectedSource || destination.Kind != expected.ExpectedDestination)
        {
            throw new DomainException("Endpoint roles do not match the immutable transfer direction.");
        }
    }

    private static void EnsureUniqueMappings(IEnumerable<TransferEntry> entries)
    {
        HashSet<string> destinations = new(StringComparer.Ordinal);
        HashSet<string> sources = new(StringComparer.Ordinal);
        foreach (TransferEntry entry in entries)
        {
            if (!destinations.Add(entry.DestinationRelativePath.ComparisonKey))
            {
                throw new DomainException("Two source entries map to the same destination identity.");
            }

            if (!sources.Add(entry.SourcePath))
            {
                throw new DomainException("A source entry is duplicated in the immutable plan.");
            }
        }
    }

    private static string ComputeDigest(
        int schemaVersion,
        TransferDirection direction,
        OperationMode mode,
        VerificationPolicy verificationPolicy,
        Endpoint source,
        Endpoint destination,
        CapabilityProfile capabilities,
        IEnumerable<TransferEntry> entries,
        AndroidPublicationPolicy androidPublicationPolicy)
    {
        using IncrementalHash canonical = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(canonical, schemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AppendField(canonical, direction.ToString());
        AppendField(canonical, mode.ToString());
        AppendField(canonical, verificationPolicy.ToString());
        AppendField(canonical, androidPublicationPolicy.ToString());
        AppendField(canonical, source.Kind.ToString());
        AppendField(canonical, source.Root);
        AppendField(canonical, source.Device?.Serial ?? string.Empty);
        AppendField(canonical, source.Device?.TransportId ?? string.Empty);
        AppendField(canonical, destination.Kind.ToString());
        AppendField(canonical, destination.Root);
        AppendField(canonical, destination.Device?.Serial ?? string.Empty);
        AppendField(canonical, destination.Device?.TransportId ?? string.Empty);
        AppendField(canonical, capabilities.ProfileVersion);
        AppendField(canonical, capabilities.SupportsStrictSha256 ? "1" : "0");
        AppendField(canonical, capabilities.SupportsNoClobberCommit ? "1" : "0");

        foreach (TransferEntry entry in entries.OrderBy(static entry => entry.DestinationRelativePath.ComparisonKey, StringComparer.Ordinal))
        {
            AppendField(canonical, entry.SourcePath);
            AppendField(canonical, entry.DestinationRelativePath.Value);
            AppendField(canonical, entry.Kind.ToString());
            AppendField(canonical, entry.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        byte[] digest = canonical.GetHashAndReset();
        return Convert.ToHexStringLower(digest);
    }

    private static void AppendField(IncrementalHash builder, string value)
    {
        Span<byte> prefix = stackalloc byte[16];
        if (!Utf8Formatter.TryFormat(value.Length, prefix, out int written))
            throw new DomainException("Plan field length is not representable.");
        builder.AppendData(prefix[..written]);
        builder.AppendData(":"u8);
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        Span<byte> bytes = byteCount <= 1024 ? stackalloc byte[1024]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            int encoded = Encoding.UTF8.GetBytes(value.AsSpan(), bytes);
            builder.AppendData(bytes[..encoded]);
        }
        finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
        builder.AppendData("|"u8);
    }
}

