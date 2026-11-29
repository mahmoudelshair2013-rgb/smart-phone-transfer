#if FST_G4_JOURNAL_LAB
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

internal static partial class WindowsFastDownloadNativeLab
{
    private const uint OpenReparsePoint = 0x00200000;
    private const uint Overlapped = 0x40000000;
    internal static readonly WindowsHandleInformationReader IdentityReader = new();
    internal static readonly WindowsOpenedPathReader PathReader = new();

    internal static FileStream CreateStage(string path)
    {
        // Keep read/write + DELETE on the *created object*. Share only reads. The payload producer never receives this handle or its name.
        SafeFileHandle handle = RequireOpen(OpenFile(Extended(path), 0xc0010000, 1, 0, 1,
            OpenReparsePoint | Overlapped | 0x80, 0));
        try { return new(handle, FileAccess.ReadWrite, 0, isAsync: true); }
        catch { handle.Dispose(); throw; }
    }

    internal static (WindowsFileObjectId Identity, long Length) ReadLeaf(string path)
    {
        // Allow a retained stage writer (after rename); that handle denies other writes and deletion until the receipt is complete.
        using SafeFileHandle handle = RequireOpen(OpenFile(Extended(path), 0x80000000, 7, 0, 3,
            OpenReparsePoint | Overlapped, 0));
        return (RequireIdentity(handle, path, directory: false), RandomAccess.GetLength(handle));
    }

    internal static SafeFileHandle OpenDirectoryAnchor(string path)
    {
        // Keep LIST_DIRECTORY/READ_ATTRIBUTES and deny deletion/rename. Share directory writes so the
        // Windows rename implementation can open the target parent with add-file access (Win32 32 otherwise).
        return RequireOpen(OpenFile(Extended(path), 0x81, 3, 0, 3, OpenReparsePoint | 0x02000000, 0));
    }

    internal static WindowsFileObjectId RequireIdentity(SafeFileHandle handle, string path, bool directory)
    {
        WindowsHandleInformation info = IdentityReader.Read(handle);
        if (info.Identity is not { } identity
            || info.Attributes.HasFlag(FileAttributes.Directory) != directory
            || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0
            || !string.Equals(PathReader.Read(handle), path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("FAST_LAB_OBJECT_OR_PATH_UNCONFIRMED");
        return identity;
    }

    internal static void CreateFreshDirectory(string path)
    {
        if (!CreateDirectory(Extended(path), 0)) throw new IOException("FAST_LAB_DIRECTORY_CREATION_UNCONFIRMED",
            unchecked((int)(0x80070000U | (uint)Marshal.GetLastPInvokeError())));
    }

    internal static uint? RenameNoReplace(SafeFileHandle stage, string finalPath)
    {
        // FILE_RENAME_INFO: zeroed ReplaceIfExists/RootDirectory, full same-parent path, length in bytes, and NUL storage.
        string target = Extended(finalPath);
        int lengthOffset = 2 * nint.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        byte[] info = new byte[checked(nameOffset + (target.Length + 1) * sizeof(char))];
        ReadOnlySpan<byte> name = MemoryMarshal.AsBytes(target.AsSpan());
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(lengthOffset), name.Length);
        name.CopyTo(info.AsSpan(nameOffset));
        if (SetInformation(stage, 3, info, (uint)info.Length)) return null;
        return (uint)Marshal.GetLastPInvokeError();
    }

    internal static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        // A missing parent (held by this caller) is ambiguous, not permission to create a leaf elsewhere.
    }

    internal static long ReadAllocationUnit(string driveRoot)
    {
        if (!GetDiskFreeSpace(driveRoot, out uint sectors, out uint bytes, out _, out _) || sectors == 0 || bytes == 0)
            throw new IOException("FAST_LAB_ALLOCATION_UNIT_UNKNOWN");
        return checked((long)sectors * bytes);
    }

    private static string Extended(string path) => "\\\\?\\" + path;

    private static SafeFileHandle RequireOpen(SafeFileHandle handle)
    {
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException("FAST_LAB_OPEN_FAILED", unchecked((int)(0x80070000U | (uint)error)));
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle OpenFile(string path, uint access, uint sharing, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectory(string path, nint security);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformation(SafeFileHandle handle, int informationClass, byte[] information, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpace(string root, out uint sectors, out uint bytes, out uint freeClusters, out uint clusters);
}

internal sealed class WindowsFastLabDirectoryLease : IDisposable
{
    private readonly List<(string Path, SafeFileHandle Handle, WindowsFileObjectId Identity)> _held = [];
    // A borrowed root belongs to the enclosing job and outlives each child; a child never disposes it.
    private readonly WindowsFastLabDirectoryLease? _rootAnchor;

    private WindowsFastLabDirectoryLease(WindowsFastLabDirectoryLease? rootAnchor) => _rootAnchor = rootAnchor;

    internal WindowsFileObjectId Identity => _held.Count != 0 ? _held[^1].Identity : _rootAnchor!.Identity;

    internal static WindowsFastLabDirectoryLease Open(string path, IReadOnlyDictionary<string, WindowsFileObjectId>? expected = null,
        WindowsFastLabDirectoryLease? rootAnchor = null)
    {
        if (rootAnchor is not null && (rootAnchor._rootAnchor is not null || rootAnchor._held.Count == 0))
            throw new IOException("FAST_LAB_ROOT_ANCHOR_UNCONFIRMED");
        WindowsFastLabDirectoryLease lease = new(rootAnchor);
        try
        {
            Stack<string> chain = new();
            string? anchorPath = rootAnchor?._held[^1].Path;
            DirectoryInfo? directory = new(path);
            for (; directory is not null && !string.Equals(directory.FullName, anchorPath, StringComparison.OrdinalIgnoreCase); directory = directory.Parent)
                chain.Push(directory.FullName);
            if (rootAnchor is not null)
            {
                if (directory is null) throw new IOException("FAST_LAB_PATH_OUTSIDE_RETAINED_ROOT");
                rootAnchor.ValidateAsRoot(expected);
            }
            foreach (string name in chain)
            {
                SafeFileHandle handle = WindowsFastDownloadNativeLab.OpenDirectoryAnchor(name);
                try
                {
                    WindowsFileObjectId id = WindowsFastDownloadNativeLab.RequireIdentity(handle, name, directory: true);
                    if (expected is not null && expected.TryGetValue(name, out var anchor) && anchor != id)
                        throw new IOException("FAST_LAB_DIRECTORY_CHANGED");
                    lease._held.Add((name, handle, id));
                }
                catch { handle.Dispose(); throw; }
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal void Validate()
    {
        _rootAnchor?.ValidateAsRoot(expected: null);
        ValidateHeld(expected: null);
    }

    private void ValidateAsRoot(IReadOnlyDictionary<string, WindowsFileObjectId>? expected)
    {
        if (_held.Count == 0) throw new IOException("FAST_LAB_ROOT_ANCHOR_UNCONFIRMED");
        ValidateHeld(expected);
    }

    private void ValidateHeld(IReadOnlyDictionary<string, WindowsFileObjectId>? expected)
    {
        foreach (var row in _held)
            if (WindowsFastDownloadNativeLab.RequireIdentity(row.Handle, row.Path, directory: true) != row.Identity
                || (expected is not null && expected.TryGetValue(row.Path, out var anchor) && anchor != row.Identity))
                throw new IOException("FAST_LAB_DIRECTORY_CHANGED");
    }

    public void Dispose()
    {
        for (int index = _held.Count - 1; index >= 0; index--) _held[index].Handle.Dispose();
        _held.Clear();
    }
}
#endif
