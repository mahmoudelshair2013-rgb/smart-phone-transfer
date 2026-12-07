using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>Queries only an already open handle. Implementations are trusted dependencies, not arbitrary path APIs.</summary>
public interface IWindowsOpenedPathReader
{
    public string Read(SafeFileHandle handle);
}

public sealed partial class WindowsOpenedPathReader : IWindowsOpenedPathReader
{
    public string Read(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows path binding requires Windows.");
        if (handle.IsClosed || handle.IsInvalid) throw new IOException("WINDOWS_PATH_HANDLE_INVALID");
        char[] buffer = new char[512];
        uint length = Native.GetFinalPathName(handle, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length)
        {
            if (length > 32767) throw new IOException("WINDOWS_OPENED_PATH_LIMIT");
            buffer = new char[checked((int)length + 1)];
            length = Native.GetFinalPathName(handle, buffer, (uint)buffer.Length, 0);
        }
        if (length == 0 || length >= buffer.Length) throw new IOException("WINDOWS_OPENED_PATH_UNAVAILABLE");
        string result = new(buffer, 0, (int)length);
        if (!result.StartsWith("\\\\?\\", StringComparison.Ordinal) || result.Length < 7
            || !char.IsAsciiLetter(result[4]) || result[5] != ':' || result[6] != '\\')
            throw new IOException("WINDOWS_OPENED_PATH_UNSUPPORTED");
        return result[4..];
    }
    private static partial class Native
    {
        [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial uint GetFinalPathName(SafeFileHandle handle, [Out] char[] path, uint capacity, uint flags);
    }
}

internal static partial class WindowsReadPathNative
{
    internal static SafeFileHandle OpenExistingJournalSharedFile(string canonicalPath) =>
        RequireOpened(OpenJournalSharedHandle(canonicalPath));

    private static SafeFileHandle OpenJournalSharedHandle(string canonicalPath)
    {
        // Attribute-only access does not enforce the intended sharing guard. Request read-data + attributes;
        // The journal-only primitive shares read/write, not deletion, with SQLite. Callers supply only
        // the exact main name (writer admission) or its three derived sidecar names.
        const uint readDataAndAttributes = 0x81, shareReadWrite = 3, openExisting = 3;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        return Native.Open("\\\\?\\" + canonicalPath, readDataAndAttributes, shareReadWrite,
            nint.Zero, openExisting, openReparsePoint | backupSemantics, nint.Zero);
    }

#if FST_G4_JOURNAL_LAB
    // Same native open and failure mapping as the ordinary writer. Only definite missing is data instead of an exception.
    internal static SafeFileHandle? OpenJournalSidecarIfPresentLab(string canonicalPath)
    {
        SafeFileHandle handle = OpenJournalSharedHandle(canonicalPath);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError(); handle.Dispose();
        return error is 2 or 3 ? null : throw ProtectedOpenError(error);
    }
#endif

    internal static SafeFileHandle CreateNewJournalFile(string canonicalPath)
    {
        const uint readWrite = 0xc0000000, shareReadWrite = 3, createNew = 1, openReparsePoint = 0x00200000;
        return RequireOpened(Native.Open("\\\\?\\" + canonicalPath, readWrite, shareReadWrite,
            nint.Zero, createNew, openReparsePoint, nint.Zero));
    }

    internal static SafeFileHandle OpenTransferDirectory(string canonicalPath)
    {
        // Rename into a directory requires add-file access to it. Keep the actual
        // directory open without sharing deletion/rename, while allowing child writes.
        const uint listTraverseAndAttributes = 0xa1, shareReadWrite = 3, openExisting = 3;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        return RequireOpened(Native.Open("\\\\?\\" + canonicalPath, listTraverseAndAttributes, shareReadWrite,
            nint.Zero, openExisting, openReparsePoint | backupSemantics, nint.Zero));
    }

    internal static SafeFileHandle OpenExisting(string canonicalPath, bool directory)
    {
        // Inputs come only from the validated, exact mapping or its derived ancestor chain.
        // Directory read-data is FILE_LIST_DIRECTORY: enforce the existing no-write/no-delete sharing,
        // independently of child handles. The common primitive's shareRead-only policy is unchanged.
        const uint readDataAndAttributes = 0x81, genericRead = 0x80000000, shareRead = 1, openExisting = 3;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000, overlapped = 0x40000000, sequential = 0x08000000;
        SafeFileHandle handle = Native.Open("\\\\?\\" + canonicalPath, directory ? readDataAndAttributes : genericRead, shareRead,
            nint.Zero, openExisting, openReparsePoint | (directory ? backupSemantics : overlapped | sequential), nint.Zero);
        return RequireOpened(handle);
    }

    private static SafeFileHandle RequireOpened(SafeFileHandle handle)
    {
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError(); handle.Dispose();
        throw ProtectedOpenError(error);
    }

    private static Exception ProtectedOpenError(int error) => error switch
        {
            2 => new FileNotFoundException("WINDOWS_READ_OBJECT_MISSING"),
            3 => new DirectoryNotFoundException("WINDOWS_READ_PARENT_MISSING"),
            5 => new UnauthorizedAccessException("WINDOWS_READ_ACCESS_DENIED"),
            _ => new IOException("WINDOWS_PROTECTED_OPEN_FAILED")
        };
    private static partial class Native
    {
        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial SafeFileHandle Open(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    }
}

/// <summary>Current-user, non-interactive Windows protection for a fixed-size manifest binding only.</summary>
internal static unsafe partial class WindowsManifestProtection
{
    internal const int MaximumProtectedBytes = 8192;
    private const uint UiForbidden = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { internal uint Length; internal nint Data; }

    internal static byte[] Protect(ReadOnlySpan<byte> binding)
    {
        Blob output = default;
        try
        {
            fixed (byte* data = binding)
            {
                Blob input = new() { Length = (uint)binding.Length, Data = (nint)data };
                if (!ProtectData(ref input, nint.Zero, nint.Zero, nint.Zero, nint.Zero, UiForbidden, out output)
                    || output.Data == 0 || output.Length is 0 or > MaximumProtectedBytes)
                    throw new TransferJournalException("MANIFEST_ORIGIN_PROTECT_FAILED");
            }
            return new ReadOnlySpan<byte>((void*)output.Data, (int)output.Length).ToArray();
        }
        finally { if (output.Data != 0) _ = LocalFree(output.Data); }
    }

    internal static void RequireMatch(ReadOnlySpan<byte> protectedBytes, ReadOnlySpan<byte> expectedBinding)
    {
        Blob output = default;
        try
        {
            fixed (byte* data = protectedBytes)
            {
                Blob input = new() { Length = (uint)protectedBytes.Length, Data = (nint)data };
                if (!UnprotectData(ref input, nint.Zero, nint.Zero, nint.Zero, nint.Zero, UiForbidden, out output)
                    || output.Data == 0)
                    throw new TransferJournalException("MANIFEST_ORIGIN_INVALID");
            }
            // DPAPI's success alone is not a binding check, nor can its error code alone classify tampering.
            if (output.Length != expectedBinding.Length
                || !CryptographicOperations.FixedTimeEquals(new ReadOnlySpan<byte>((void*)output.Data, (int)output.Length), expectedBinding))
                throw new TransferJournalException("MANIFEST_ORIGIN_MISMATCH");
        }
        finally
        {
            if (output.Data != 0)
            {
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)output.Data, (int)Math.Min(output.Length, MaximumProtectedBytes)));
                _ = LocalFree(output.Data);
            }
        }
    }

    [LibraryImport("crypt32.dll", EntryPoint = "CryptProtectData")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProtectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);

    [LibraryImport("crypt32.dll", EntryPoint = "CryptUnprotectData")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnprotectData(ref Blob input, nint descriptionOut, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint LocalFree(nint memory);
}
