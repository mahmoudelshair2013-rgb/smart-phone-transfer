using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

internal static class TestData
{
    internal static DeviceIdentity Device { get; } = new("SERIAL-12345678", "usb:1", "Synthetic Phone", "15");

    internal static Endpoint AndroidEndpoint => Endpoint.ForAndroid(CanonicalAndroidPath.Parse("/sdcard"), Device);

    internal static Endpoint WindowsEndpoint => Endpoint.ForWindows(@"D:\FamilySafeSyntheticDestination");

    internal static CapabilityProfile StrictCapabilities { get; } = new(
        SupportsExact64BitStat: true,
        SupportsStrictSha256: true,
        SupportsBinaryReadback: true,
        SupportsNoClobberCommit: true,
        SupportsFreeSpaceQuery: true,
        ProfileVersion: "synthetic-v1");

    internal static TransferEntry File(string source = "/storage/emulated/0/DCIM/photo.jpg", string destination = "DCIM/photo.jpg") =>
        new(source, WindowsPathPolicy.ValidateRelativePath(destination), TransferEntryKind.File, 42);
}

