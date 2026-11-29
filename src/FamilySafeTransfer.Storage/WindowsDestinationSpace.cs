using System.Runtime.InteropServices;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

public static partial class WindowsDestinationSpace
{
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
