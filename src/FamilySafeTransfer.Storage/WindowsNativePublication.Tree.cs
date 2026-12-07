using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

internal static partial class WindowsNativePublication
{
    // One relative leaf, no reparse traversal. Both returned handles deny deletion sharing.
    internal static SafeFileHandle CreateTreeDirectory(SafeFileHandle parent, string leaf) => OpenTreeDirectory(parent, leaf, create: true);

    internal static SafeFileHandle HoldExistingTreeDirectory(SafeFileHandle parent, string leaf) => OpenTreeDirectory(parent, leaf, create: false);

    private static unsafe SafeFileHandle OpenTreeDirectory(SafeFileHandle parent, string leaf, bool create)
    {
        RequireLeaf(leaf);
        const uint caseInsensitive = 0x40, dontReparse = 0x1000;
        const uint directory = 1, synchronousNonAlert = 0x20, writeThrough = 2, createNew = 2, openExisting = 1;
        const uint synchronizeAndListTraverseAttributes = 0x001000a1, directoryAttribute = 0x10;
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
                    ObjectName = (nint)(&name), Attributes = caseInsensitive | dontReparse,
                };
                int status = CreateFileRelative(out SafeFileHandle handle, synchronizeAndListTraverseAttributes, &attributes,
                    out IoStatusBlock io, 0, directoryAttribute, (uint)(FileShare.Read | FileShare.Write),
                    create ? createNew : openExisting, directory | synchronousNonAlert | (create ? writeThrough : 0), 0, 0);
                if (status == 0 && !handle.IsInvalid && io.Information == (create ? 2u : 1u)) return handle;
                handle.Dispose();
                int error = status == 0 ? 13 : unchecked((int)StatusToWin32(status));
                throw new IOException(create ? "FAST_DESCRIPTOR_TREE_CREATE_UNCONFIRMED" : "FAST_DESCRIPTOR_TREE_EXISTING_DIRECTORY_UNCONFIRMED",
                    unchecked((int)(0x80070000U | (uint)error)));
            }
        }
        finally { if (borrowed) parent.DangerousRelease(); }
    }
}
