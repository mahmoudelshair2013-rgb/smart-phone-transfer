using FamilySafeTransfer.Application;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>Holds ordinary existing ancestors root-to-parent. This does not snapshot children or survive disposal/restart.</summary>
internal sealed class WindowsAncestorReadLease : IDisposable
{
    private sealed record HeldDirectory(string Path, SafeFileHandle Handle, WindowsHandleInformation Opened);
    private readonly List<HeldDirectory> _held = [];
    private readonly IWindowsHandleInformationReader _reader;
    private readonly IWindowsOpenedPathReader _paths;

    private WindowsAncestorReadLease(IWindowsHandleInformationReader reader, IWindowsOpenedPathReader paths) { _reader = reader; _paths = paths; }
    internal SafeFileHandle ParentHandle => _held.Count > 0 ? _held[^1].Handle : throw new IOException("WINDOWS_PARENT_NOT_RETAINED");
    internal static WindowsAncestorReadLease Open(ReconciliationTarget target, IWindowsHandleInformationReader reader, IWindowsOpenedPathReader paths) =>
        OpenPaths(FileNamespaceEvidence.RequiredWindowsAncestors(target), reader, paths);

    internal static WindowsAncestorReadLease OpenDirectoryChain(string approvedDirectory, bool transferWrites)
    {
        var chain = new Stack<string>();
        for (DirectoryInfo? directory = new(approvedDirectory); directory is not null; directory = directory.Parent)
        {
            if (chain.Count == FileNamespaceEvidence.MaximumAncestorCount) throw new IOException("WINDOWS_ANCESTOR_CHAIN_LIMIT");
            chain.Push(directory.FullName);
        }
        return OpenPaths(chain, new WindowsHandleInformationReader(), new WindowsOpenedPathReader(), transferWrites);
    }
#if FST_G4_JOURNAL_LAB
    internal static WindowsAncestorReadLease OpenExactUploadParentsLab(string checkedFile) =>
        OpenDirectoryChain(Path.GetDirectoryName(checkedFile)!, transferWrites: false);
#endif

    private static WindowsAncestorReadLease OpenPaths(IEnumerable<string> pathsToHold, IWindowsHandleInformationReader reader,
        IWindowsOpenedPathReader paths, bool transferWrites = false)
    {
        WindowsAncestorReadLease lease = new(reader, paths);
        try
        {
            foreach (string path in pathsToHold)
            {
                SafeFileHandle handle = transferWrites ? WindowsReadPathNative.OpenTransferDirectory(path)
                    : WindowsReadPathNative.OpenExisting(path, directory: true);
                try
                {
                    WindowsHandleInformation opened = reader.Read(handle); RequireDirectory(opened); lease.RequirePath(handle, path);
                    lease._held.Add(new(path, handle, opened));
                }
                catch { handle.Dispose(); throw; }
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    internal IReadOnlyList<WindowsDirectoryAnchor> ValidateAndCapture()
    {
        List<WindowsDirectoryAnchor> anchors = new(_held.Count);
        foreach (HeldDirectory held in _held)
        {
            WindowsHandleInformation current = _reader.Read(held.Handle); RequireDirectory(current);
            if (current.Identity != held.Opened.Identity) throw new IOException("WINDOWS_ANCESTOR_ID_CHANGED_OR_UNAVAILABLE");
            RequirePath(held.Handle, held.Path);
            WindowsFileObjectId id = current.Identity!; anchors.Add(new(held.Path, id.VolumeHex, id.FileIdHex));
        }
        return anchors.AsReadOnly();
    }
    internal void RequirePath(SafeFileHandle handle, string expected)
    {
        if (!string.Equals(_paths.Read(handle), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("WINDOWS_OPEN_HANDLE_PATH_DIFFERS");
    }
    private static void RequireDirectory(WindowsHandleInformation information)
    {
        if (information is null || !information.Attributes.HasFlag(FileAttributes.Directory)
            || (information.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
            throw new IOException("WINDOWS_ANCESTOR_HANDLE_TYPE_UNSUPPORTED");
        if (information.Identity is null) throw new IOException("WINDOWS_ANCESTOR_ID_UNAVAILABLE");
    }
    public void Dispose()
    {
        for (int index = _held.Count - 1; index >= 0; index--) _held[index].Handle.Dispose();
        _held.Clear();
    }
}
