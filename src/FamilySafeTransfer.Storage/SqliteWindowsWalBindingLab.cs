#if FST_G4_JOURNAL_LAB
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using SQLitePCL;

namespace FamilySafeTransfer.Storage;

// The experiment admits one pinned native Windows SQLite asset, not a general VFS or public native API.
internal static unsafe class SqliteWindowsWalBindingLab
{
    private const string NativeName = "e_sqlite3.dll";
    private const string ExpectedNativeSha256 = "b7385d722c83fb52142a00477a726723745916d22a555711ee89834c1111fb2e";
    private const int SqliteVersion = 3_053_003;
    private const int FilePointer = 7, VfsPointer = 27, JournalPointer = 28, Win32GetHandle = 29, WriteTransaction = 2;
    // Public sqlite3_io_methods prefix, x64 C ABI: version/padding, nine function slots, then xFileControl.
    private const int FileControlOffset = 80;
    private const FileAttributes Unadmitted = FileAttributes.Directory | FileAttributes.ReparsePoint
        | FileAttributes.Offline | FileAttributes.Device;
    private static readonly Lazy<NativeWindowsSqlite> Native = new(ResolveNative);

    internal static long Measure(SqliteConnection connection, string expectedDatabase)
    {
        if (connection.Handle is not { IsInvalid: false, IsClosed: false } database)
            throw new TransferJournalException("G4_WAL_ENGINE_CONNECTION_UNAVAILABLE");
        NativeWindowsSqlite native = Native.Value;
        bool retained = false;
        database.DangerousAddRef(ref retained);
        try
        {
            // The caller owns this non-pooled connection and the current BEGIN IMMEDIATE; no concurrent use, awaits,
            // or callbacks may run while the native pointers are borrowed. SQLite remains owner of both handles.
            nint db = database.DangerousGetHandle();
            fixed (byte* main = "main\0"u8)
                if (native.TransactionState(db, main) != WriteTransaction)
                    throw new TransferJournalException("G4_WAL_ENGINE_WRITE_WINDOW_REQUIRED");

            if (native.Control(db, VfsPointer) != native.WindowsVfs)
                throw new TransferJournalException("G4_WAL_ENGINE_VFS_UNAVAILABLE");
            nint mainFile = native.Control(db, FilePointer);
            nint walFile = native.Control(db, JournalPointer);
            nint mainMethods = Marshal.ReadIntPtr(mainFile);
            nint walMethods = Marshal.ReadIntPtr(walFile);
            if (mainFile == walFile || mainMethods == 0 || walMethods != mainMethods
                || Marshal.ReadInt32(mainMethods) is not (>= 1 and <= 3))
                throw new TransferJournalException("G4_WAL_ENGINE_FILE_METHODS_UNAVAILABLE");
            nint callback = Marshal.ReadIntPtr(walMethods, FileControlOffset);
            if (callback == 0) throw new TransferJournalException("G4_WAL_ENGINE_FILE_METHODS_UNAVAILABLE");
            nint walHandle = 0;
            if (((delegate* unmanaged[Cdecl]<nint, int, nint*, int>)callback)(walFile, Win32GetHandle, &walHandle) != raw.SQLITE_OK
                || walHandle == 0 || walHandle == -1)
                throw new TransferJournalException("G4_WAL_ENGINE_FILE_CONTROL_UNAVAILABLE");

            using SafeFileHandle engineMain = new(native.Control(db, Win32GetHandle), ownsHandle: false);
            using SafeFileHandle engineWal = new(walHandle, ownsHandle: false);
            using SafeFileHandle namedMain = WindowsReadPathNative.OpenExistingJournalSharedFile(expectedDatabase);
            string walPath = expectedDatabase + "-wal";
            using SafeFileHandle namedWal = WindowsReadPathNative.OpenExistingJournalSharedFile(walPath);
            WindowsFileObjectId mainId = RequireSameFile(engineMain, namedMain, expectedDatabase);
            WindowsFileObjectId walId = RequireSameFile(engineWal, namedWal, walPath);
            if (mainId == walId || mainId.VolumeSerial != walId.VolumeSerial)
                throw new TransferJournalException("G4_WAL_ENGINE_SIDECAR_VOLUME_OR_ROLE_MISMATCH");

            long extent = RandomAccess.GetLength(engineWal);
            if (extent != RandomAccess.GetLength(namedWal))
                throw new TransferJournalException("G4_WAL_ENGINE_LENGTH_CHANGED");
            return extent;
        }
        finally { if (retained) database.DangerousRelease(); }
    }

    internal static WindowsFileObjectId RequireSameFile(SafeFileHandle engine, SafeFileHandle named, string expectedPath)
    {
        var identity = new WindowsHandleInformationReader();
        WindowsHandleInformation engineInfo = identity.Read(engine), namedInfo = identity.Read(named);
        if ((engineInfo.Attributes & Unadmitted) != 0 || (namedInfo.Attributes & Unadmitted) != 0
            || engineInfo.Identity is null || namedInfo.Identity is null)
            throw new TransferJournalException("G4_WAL_ENGINE_FILE_UNADMITTED");
        if (engineInfo.Identity != namedInfo.Identity)
            throw new TransferJournalException("G4_WAL_ENGINE_FILE_OBJECT_MISMATCH");
        var names = new WindowsOpenedPathReader();
        if (!string.Equals(names.Read(engine), expectedPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(names.Read(named), expectedPath, StringComparison.OrdinalIgnoreCase))
            throw new TransferJournalException("G4_WAL_ENGINE_FILE_NAME_MISMATCH");
        return engineInfo.Identity;
    }

    private static NativeWindowsSqlite ResolveNative()
    {
        static TransferJournalException Unsupported() => new("G4_WAL_ENGINE_NATIVE_ASSET_UNAVAILABLE");
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64
            || !string.Equals(raw.GetNativeLibraryName(), "e_sqlite3", StringComparison.Ordinal)
            || raw.sqlite3_libversion_number() != SqliteVersion) throw Unsupported();

        // Only use an already loaded, unambiguous provider module; never initiate DLL resolution or a fallback.
        string expected = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", NativeName);
        using Process process = Process.GetCurrentProcess();
        ProcessModule[] candidates = process.Modules.Cast<ProcessModule>()
            .Where(module => string.Equals(module.ModuleName, NativeName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length != 1 || !string.Equals(candidates[0].FileName, expected, StringComparison.OrdinalIgnoreCase))
            throw Unsupported();
        using (FileStream asset = File.OpenRead(expected))
            if (!Convert.ToHexStringLower(SHA256.HashData(asset)).Equals(ExpectedNativeSha256, StringComparison.Ordinal))
                throw Unsupported();
        nint image = candidates[0].BaseAddress;
        if (!NativeLibrary.TryGetExport(image, "sqlite3_file_control", out nint control)
            || !NativeLibrary.TryGetExport(image, "sqlite3_vfs_find", out nint find)
            || !NativeLibrary.TryGetExport(image, "sqlite3_txn_state", out nint state)) throw Unsupported();
        nint vfs;
        fixed (byte* name = "win32\0"u8) vfs = ((delegate* unmanaged[Cdecl]<byte*, nint>)find)(name);
        if (vfs == 0) throw Unsupported();
        return new(control, state, vfs);
    }

    private sealed class NativeWindowsSqlite(nint fileControl, nint transactionState, nint windowsVfs)
    {
        internal nint WindowsVfs { get; } = windowsVfs;

        internal int TransactionState(nint database, byte* schema) =>
            ((delegate* unmanaged[Cdecl]<nint, byte*, int>)transactionState)(database, schema);

        internal nint Control(nint database, int operation)
        {
            nint value = 0;
            if (((delegate* unmanaged[Cdecl]<nint, byte*, int, nint*, int>)fileControl)(database, null, operation, &value) != raw.SQLITE_OK
                || value == 0 || value == -1)
                throw new TransferJournalException("G4_WAL_ENGINE_FILE_CONTROL_UNAVAILABLE");
            return value;
        }
    }
}
#endif
