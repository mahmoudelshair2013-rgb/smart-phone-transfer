using System.Runtime.InteropServices;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

public static partial class WindowsDestinationSpace
{
    internal static LengthOnlyWindowsSpaceBudget RequireInitialFastSpace(FastDownloadAdmission admission, TransferPlan plan,
        string ledgerDirectory, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(plan);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The Fast space observation requires Windows.");
        using var payload = WindowsTransferDestinationScope.Open(admission.WindowsRoot, null);
        using var ledger = WindowsTransferDestinationScope.Open(ledgerDirectory, null);
        var payloadSample = ReadFastVolume(admission.WindowsRoot, payload, token);
        var ledgerSample = ReadFastVolume(ledgerDirectory, ledger, token);
        var budget = LengthOnlyWindowsSpaceBudget.Create(admission, plan, payloadSample.AllocationUnitBytes!.Value,
            ledgerSample.AllocationUnitBytes!.Value);
        budget.RequireSufficient(payloadSample, ledgerSample, DateTimeOffset.UtcNow);
        _ = payload.ValidateAndCapture();
        _ = ledger.ValidateAndCapture();
        token.ThrowIfCancellationRequested();
        return budget;
    }

    private static LengthOnlyVolumeSpaceSample ReadFastVolume(string directory, WindowsAncestorReadLease lease, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _ = lease.ValidateAndCapture();
        var nativeIdentity = new WindowsHandleInformationReader().Read(lease.ParentHandle).Identity
            ?? throw new IOException("FAST_SPACE_VOLUME_ID_UNAVAILABLE");
        string root = Path.GetPathRoot(directory) ?? throw new DomainException("FAST_SPACE_VOLUME_ROOT_MISSING");
        DriveInfo drive = new(root);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new DomainException("FAST_SPACE_FIXED_NTFS_REQUIRED");
        if (!Native.GetDiskFreeSpace(root, out uint sectors, out uint bytes, out _, out _))
            throw new IOException("FAST_SPACE_ALLOCATION_UNIT_UNAVAILABLE");
        ulong unit = (ulong)sectors * bytes;
        if (unit is 0 or > long.MaxValue) throw new DomainException("FAST_SPACE_ALLOCATION_UNIT_UNSUPPORTED");
        long available = drive.AvailableFreeSpace;
        _ = lease.ValidateAndCapture();
        token.ThrowIfCancellationRequested();
        return new(nativeIdentity.VolumeSerial, available, (long)unit, DateTimeOffset.UtcNow);
    }

    public static DestinationSpaceObservation Read(TransferManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!OperatingSystem.IsWindows() || manifest.Plan.Destination.Kind != EndpointKind.Windows)
            throw new DomainException("WINDOWS_SPACE_ENDPOINT_REQUIRED");
        string root = Path.GetPathRoot(manifest.Plan.Destination.Root) ?? throw new DomainException("WINDOWS_SPACE_ROOT_MISSING");
        DriveInfo drive = new(root);
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)) throw new DomainException("WINDOWS_SPACE_DRIVE_UNSUPPORTED");
        if (!Native.GetDiskFreeSpace(root, out uint sectors, out uint bytes, out _, out _)) throw new IOException("WINDOWS_ALLOCATION_UNIT_UNKNOWN");
        ulong unit = (ulong)sectors * bytes;
        if (unit > long.MaxValue) throw new DomainException("WINDOWS_ALLOCATION_UNIT_UNSUPPORTED");
        PeakSpaceBudget budget = PeakSpaceBudget.Create(manifest, (long)unit);
        return new(budget, drive.AvailableFreeSpace, DateTimeOffset.UtcNow);
    }
    private static partial class Native
    {
        [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetDiskFreeSpace(string root, out uint sectors, out uint bytes, out uint freeClusters, out uint totalClusters);
    }
}
