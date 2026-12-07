using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>Opens publication objects without following their leaf and renames the validated handle only.</summary>
internal static partial class WindowsNativePublication
{
    private const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x00010000;
    private const uint OpenExisting = 3, OpenReparsePoint = 0x00200000, Overlapped = 0x40000000;
    private const uint Sequential = 0x08000000, WriteThrough = 0x80000000;
    private const int FileStandardInfo = 1, FileRenameInformation = 10;
    private static readonly WindowsHandleInformationReader IdentityReader = new();
    private static readonly WindowsOpenedPathReader PathReader = new();

    internal static FileStream OpenStage(string canonicalPath, long lengthHint) =>
        OpenStream(canonicalPath, Read | Write | Delete, FileShare.Read, FileAccess.ReadWrite, lengthHint);

    internal static FileStream OpenReadback(string canonicalPath, long lengthHint) =>
        OpenStream(canonicalPath, Read, FileShare.ReadWrite | FileShare.Delete, FileAccess.Read, lengthHint);

    internal static FileStream CreateStageInParent(SafeFileHandle parent, string leaf, long lengthHint) =>
        CreateStageInParentCore(parent, leaf, lengthHint, Read | Write | Delete);

    internal static FileStream CreateReceiveOnlyStageInParent(SafeFileHandle parent, string leaf, long lengthHint) =>
        CreateStageInParentCore(parent, leaf, lengthHint, Read | Write);

    private static unsafe FileStream CreateStageInParentCore(SafeFileHandle parent, string leaf, long lengthHint, uint access)
    {
        RequireLeaf(leaf);
        const uint createNew = 2, nonDirectory = 0x40, noFollow = 0x00200000;
        const uint writeThrough = 2, sequential = 4, ordinaryAttribute = 0x80, caseInsensitive = 0x40;
        bool borrowed = false;
        try
        {
            parent.DangerousAddRef(ref borrowed);
            fixed (char* buffer = leaf)
            {
                ushort bytes = checked((ushort)(leaf.Length * sizeof(char)));
                UnicodeString name = new() { Length = bytes, MaximumLength = bytes, Buffer = (nint)buffer };
                ObjectAttributes attributes = new()
                {
                    Length = (uint)sizeof(ObjectAttributes), RootDirectory = parent.DangerousGetHandle(),
                    ObjectName = (nint)(&name), Attributes = caseInsensitive,
                };
                int status = CreateFileRelative(out SafeFileHandle handle, access, &attributes, out IoStatusBlock io,
                    0, ordinaryAttribute, (uint)FileShare.Read, createNew, nonDirectory | noFollow | writeThrough | sequential, 0, 0);
                if (status != 0 || handle.IsInvalid || io.Information != 2)
                {
                    handle.Dispose();
                    int error = status == 0 ? 13 : unchecked((int)StatusToWin32(status));
                    throw new IOException("WINDOWS_RETAINED_STAGE_CREATE_UNCONFIRMED", unchecked((int)(0x80070000U | (uint)error)));
                }
                try { return new FileStream(handle, FileAccess.ReadWrite, WindowsHashReadBuffer.ForLengthHint(lengthHint), isAsync: true); }
                catch { handle.Dispose(); throw; }
            }
        }
        finally { if (borrowed) parent.DangerousRelease(); }
    }

    private static FileStream OpenStream(string path, uint desiredAccess, FileShare share, FileAccess access, long lengthHint)
    {
        uint flags = OpenReparsePoint | Overlapped | Sequential | (access == FileAccess.ReadWrite ? WriteThrough : 0U);
        SafeFileHandle handle = OpenFile("\\\\?\\" + path, desiredAccess, (uint)share, 0, OpenExisting, flags, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException("WINDOWS_PUBLICATION_HANDLE_UNAVAILABLE", unchecked((int)(0x80070000U | (uint)error)));
        }
        try { return new FileStream(handle, access, WindowsHashReadBuffer.ForLengthHint(lengthHint), isAsync: true); }
        catch { handle.Dispose(); throw; }
    }

    internal static WindowsFileObjectId RequireOrdinarySingleLink(SafeFileHandle handle, string exactPath)
    {
        WindowsHandleInformation info = IdentityReader.Read(handle);
        const FileAttributes refused = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        if ((info.Attributes & refused) != 0 || info.Identity is not { } identity
            || !ReadStandard(handle, FileStandardInfo, out StandardInformation standard, (uint)Marshal.SizeOf<StandardInformation>())
            || standard.Links != 1 || standard.Directory != 0 || standard.DeletePending != 0
            || !string.Equals(PathReader.Read(handle), exactPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("WINDOWS_PUBLICATION_LEAF_UNCONFIRMED");
        return identity;
    }

    internal static int? RenameNoReplace(SafeFileHandle source, SafeFileHandle parent, string finalLeaf)
    {
        RequireLeaf(finalLeaf);

        // FILE_RENAME_INFORMATION: BOOLEAN left zero (no replace), one borrowed directory handle,
        // UTF-16 byte count and a single relative filename. Never re-open the source by name.
        int rootOffset = nint.Size, lengthOffset = 2 * nint.Size, nameOffset = lengthOffset + sizeof(uint);
        ReadOnlySpan<byte> name = MemoryMarshal.AsBytes(finalLeaf.AsSpan());
        int structureSize = (nameOffset + sizeof(char) + nint.Size - 1) & ~(nint.Size - 1);
        byte[] data = new byte[checked(structureSize + name.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(lengthOffset), name.Length);
        name.CopyTo(data.AsSpan(nameOffset));
        bool borrowed = false;
        try
        {
            parent.DangerousAddRef(ref borrowed);
            nint root = parent.DangerousGetHandle();
            MemoryMarshal.Write(data.AsSpan(rootOffset), in root);
            // NtSetInformationFile is synchronous even on a file opened for asynchronous I/O.
            int status = SetInformation(source, out _, data, (uint)data.Length, FileRenameInformation);
            return status == 0 ? null : unchecked((int)StatusToWin32(status));
        }
        finally { if (borrowed) parent.DangerousRelease(); }
    }

    private static void RequireLeaf(string leaf)
    {
        WindowsPathPolicy.ValidateSegment(leaf);
        if (!string.Equals(Path.GetFileName(leaf), leaf, StringComparison.Ordinal))
            throw new IOException("WINDOWS_PUBLICATION_REQUIRES_SINGLE_LEAF");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInformation
    {
        internal long AllocationSize;
        internal long EndOfFile;
        internal uint Links;
        internal byte DeletePending;
        internal byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal nint Status;
        internal nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal uint Length;
        internal nint RootDirectory;
        internal nint ObjectName;
        internal uint Attributes;
        internal nint SecurityDescriptor;
        internal nint SecurityQualityOfService;
    }

    [LibraryImport("ntdll.dll", EntryPoint = "NtCreateFile")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CreateFileRelative(out SafeFileHandle handle, uint access, ObjectAttributes* attributes,
        out IoStatusBlock status, nint allocationSize, uint fileAttributes, uint share, uint disposition, uint options, nint ea, uint eaLength);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle OpenFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadStandard(SafeFileHandle handle, int informationClass, out StandardInformation information, uint size);

    [LibraryImport("ntdll.dll", EntryPoint = "NtSetInformationFile")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetInformation(SafeFileHandle handle, out IoStatusBlock status, byte[] information, uint size, int informationClass);

    [LibraryImport("ntdll.dll", EntryPoint = "RtlNtStatusToDosError")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint StatusToWin32(int status);
}
