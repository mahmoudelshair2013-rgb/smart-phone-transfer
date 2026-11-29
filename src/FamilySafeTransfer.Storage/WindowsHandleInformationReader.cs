using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

public sealed record WindowsFileObjectId
{
    public WindowsFileObjectId(ulong volumeSerial, ulong fileIdLow, ulong fileIdHigh)
    {
        if (volumeSerial == 0 || (fileIdLow == 0 && fileIdHigh == 0)) throw new DomainException("Native file identity is unavailable or uninitialized.");
        VolumeSerial = volumeSerial; FileIdLow = fileIdLow; FileIdHigh = fileIdHigh;
    }
    public ulong VolumeSerial { get; }
    public ulong FileIdLow { get; }
    public ulong FileIdHigh { get; }
    public string VolumeHex => VolumeSerial.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    public string FileIdHex
    {
        get
        {
            Span<byte> bytes = stackalloc byte[16]; BinaryPrimitives.WriteUInt64LittleEndian(bytes, FileIdLow);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], FileIdHigh); return Convert.ToHexStringLower(bytes);
        }
    }
}

public sealed record WindowsHandleInformation(FileAttributes Attributes, WindowsFileObjectId? Identity);

/// <summary>Reads native information from an already open read-only handle; no path lookup or mutation.</summary>
public interface IWindowsHandleInformationReader
{
    public WindowsHandleInformation Read(SafeFileHandle handle);
}

public sealed partial class WindowsHandleInformationReader : IWindowsHandleInformationReader
{
    public WindowsHandleInformation Read(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native Windows file identity requires Windows.");
        if (handle.IsClosed || handle.IsInvalid) throw new IOException("WINDOWS_IDENTITY_HANDLE_INVALID");
        if (!Native.ReadAttributes(handle, 9, out AttributeTagInformation attributes, (uint)Marshal.SizeOf<AttributeTagInformation>()))
            throw new IOException("WINDOWS_HANDLE_ATTRIBUTES_UNAVAILABLE");
        WindowsFileObjectId? identity = null;
        if (Native.ReadIdentity(handle, 18, out FileIdInformation id, (uint)Marshal.SizeOf<FileIdInformation>())
            && id.VolumeSerial != 0 && (id.FileIdLow != 0 || id.FileIdHigh != 0))
            identity = new(id.VolumeSerial, id.FileIdLow, id.FileIdHigh);
        return new((FileAttributes)attributes.Attributes, identity);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInformation { internal ulong VolumeSerial; internal ulong FileIdLow; internal ulong FileIdHigh; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInformation { internal uint Attributes; internal uint ReparseTag; }
    private static partial class Native
    {
        [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool ReadIdentity(SafeFileHandle handle, int informationClass, out FileIdInformation information, uint size);
        [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool ReadAttributes(SafeFileHandle handle, int informationClass, out AttributeTagInformation information, uint size);
    }
}
