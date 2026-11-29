namespace FamilySafeTransfer.Domain;

public sealed record Endpoint
{
    private Endpoint(EndpointKind kind, string root, DeviceIdentity? device)
    {
        Kind = kind;
        Root = root;
        Device = device;
    }

    public EndpointKind Kind { get; }

    public string Root { get; }

    public DeviceIdentity? Device { get; }

    public static Endpoint ForAndroid(CanonicalAndroidPath root, DeviceIdentity device)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(device);
        return new Endpoint(EndpointKind.Android, root.Canonical, device);
    }

    public static Endpoint ForWindows(string absoluteRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absoluteRoot);
        if (!Path.IsPathFullyQualified(absoluteRoot))
        {
            throw new DomainException("The Windows endpoint root must be fully qualified.");
        }

        string normalized = Path.GetFullPath(absoluteRoot);
        return new Endpoint(EndpointKind.Windows, normalized, null);
    }
}

public sealed record CapabilityProfile(
    bool SupportsExact64BitStat,
    bool SupportsStrictSha256,
    bool SupportsBinaryReadback,
    bool SupportsNoClobberCommit,
    bool SupportsFreeSpaceQuery,
    string ProfileVersion)
{
    public static CapabilityProfile Unknown { get; } = new(
        SupportsExact64BitStat: false,
        SupportsStrictSha256: false,
        SupportsBinaryReadback: false,
        SupportsNoClobberCommit: false,
        SupportsFreeSpaceQuery: false,
        ProfileVersion: "unknown");
}

