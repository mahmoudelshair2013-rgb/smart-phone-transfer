using System.Buffers.Binary;
using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>Retains the main journal/ancestors and observed ordinary sidecar names for this read window.
/// Sidecar writes remain shared; absent/pre-capture names, content/authenticity and restart continuity are not protected.</summary>
public sealed partial class WindowsJournalReadLease : IDisposable
{
    private sealed record HeldObject(string Path, bool Directory, SafeFileHandle Handle, WindowsHandleInformation Opened);
    private static readonly string[] SidecarSuffixes = ["-wal", "-shm", "-journal"];
    private readonly List<HeldObject> _held = [];
    private readonly HashSet<string> _sidecars = new(StringComparer.Ordinal);
    private readonly IWindowsHandleInformationReader _information;
    private readonly IWindowsOpenedPathReader _paths;
    private readonly bool _writer;
    private HeldObject? _main;
    private HeldObject? _parent;
    private bool _disposed;
#if FST_G4_JOURNAL_LAB
    private bool _typedMissingSidecarsLab;

    internal void EnableTypedMissingSidecarsLab()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_writer) throw new InvalidOperationException("JOURNAL_WRITER_WINDOW_REQUIRED");
        _typedMissingSidecarsLab = true;
    }
#endif

    private WindowsJournalReadLease(string databasePath, IWindowsHandleInformationReader information, IWindowsOpenedPathReader paths,
        bool writer = false)
    { DatabasePath = databasePath; _information = information; _paths = paths; _writer = writer; }
    public string DatabasePath { get; }
    public bool MutationAuthorized => false;
    public bool Authenticated => false;

    public static WindowsJournalReadLease? OpenExistingDatabase(string ownedDataDirectory,
        IWindowsHandleInformationReader? informationReader = null, IWindowsOpenedPathReader? openedPathReader = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<string> chain = DatabaseChain(ownedDataDirectory);
        WindowsJournalReadLease lease = new(chain[^1], informationReader ?? new WindowsHandleInformationReader(), openedPathReader ?? new WindowsOpenedPathReader());
        try
        {
            for (int index = 0; index < chain.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested(); bool directory = index < chain.Count - 1;
                SafeFileHandle handle;
                // Only the actual path open can establish missing; a later metadata/validation failure is unreadable.
                try { handle = WindowsReadPathNative.OpenExisting(chain[index], directory); }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                { lease.Dispose(); return null; }
                lease.Hold(chain[index], directory, handle);
            }
            lease.Validate(); cancellationToken.ThrowIfCancellationRequested(); return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    // A separate writer-compatible window: the main name and ancestors are retained without delete
    // sharing; unlike the read window it deliberately does not pin WAL/SHM names SQLite may remove.
    internal static WindowsJournalReadLease OpenWriterDatabase(string ownedDataDirectory,
        IWindowsHandleInformationReader information, IWindowsOpenedPathReader paths, bool mayCreate,
        CancellationToken token, out bool created) => OpenWriterDatabaseCore(ownedDataDirectory, information, paths,
        mayCreate, requireNew: false, SqliteTransferJournal.DatabaseFileName, token, out created);

    internal static WindowsJournalReadLease CreateNewFastStageDatabase(string ownedDataDirectory, CancellationToken token) =>
        OpenWriterDatabaseCore(ownedDataDirectory, new WindowsHandleInformationReader(), new WindowsOpenedPathReader(),
            mayCreate: true, requireNew: true, SqliteLengthOnlyStageLedger.DatabaseFileName, token, out _);

    private static WindowsJournalReadLease OpenWriterDatabaseCore(string ownedDataDirectory, IWindowsHandleInformationReader information,
        IWindowsOpenedPathReader paths, bool mayCreate, bool requireNew, string fileName, CancellationToken token, out bool created)
    {
        token.ThrowIfCancellationRequested();
        List<string> chain = DatabaseChain(ownedDataDirectory, fileName);
        if (new DriveInfo(chain[0]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new TransferJournalException("JOURNAL_WRITE_PATH_UNSUPPORTED");
        WindowsJournalReadLease lease = new(chain[^1], information, paths, writer: true);
        created = false;
        try
        {
            for (int index = 0; index < chain.Count - 1; index++)
            {
                token.ThrowIfCancellationRequested();
                string path = chain[index];
                SafeFileHandle handle;
                try { handle = WindowsReadPathNative.OpenExisting(path, directory: true); }
                catch (Exception exception) when (mayCreate && index != 0 && IsAbsent(exception))
                {
                    // Open and validate each existing parent first; do not recurse through an unexamined reparse point.
                    Directory.CreateDirectory(path);
                    handle = WindowsReadPathNative.OpenExisting(path, directory: true);
                }
                lease.Hold(path, directory: true, handle);
            }
            token.ThrowIfCancellationRequested();
            SafeFileHandle file;
            try { file = WindowsReadPathNative.OpenExistingJournalSharedFile(lease.DatabasePath); }
            catch (Exception exception) when (mayCreate && IsAbsent(exception))
            {
                lease.CheckWriterSidecars(newDatabase: true);
                token.ThrowIfCancellationRequested();
                file = WindowsReadPathNative.CreateNewJournalFile(lease.DatabasePath);
                created = true;
            }
            lease.Hold(lease.DatabasePath, directory: false, file);
            if (requireNew && !created) throw new TransferJournalException("FAST_STAGE_JOURNAL_ALREADY_EXISTS");
            lease.Validate();
            if (!created) RequireWalFileHeader(file);
            lease.CheckWriterSidecars(newDatabase: created);
            token.ThrowIfCancellationRequested();
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private static List<string> DatabaseChain(string directory, string fileName = SqliteTransferJournal.DatabaseFileName)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Journal namespace protection requires Windows.");
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith("\\\\", StringComparison.Ordinal) || directory.Any(char.IsControl))
            throw new DomainException("JOURNAL_READ_PATH_UNSUPPORTED");
        string database = WindowsCommitPathPolicy.ValidateFinalPath(Path.Combine(directory, fileName));
        if (database.Length > TransferManifest.MaximumPathCharacters || database.Length < 4 || !char.IsAsciiLetter(database[0])
            || database[1] != ':' || database[2] != '\\') throw new DomainException("JOURNAL_READ_PATH_UNSUPPORTED");
        List<string> chain = [database[..3]];
        for (int index = 3; index < database.Length; index++)
            if (database[index] == '\\')
            {
                if (chain.Count == FileNamespaceEvidence.MaximumAncestorCount) throw new DomainException("JOURNAL_READ_DEPTH_LIMIT");
                chain.Add(database[..index]);
            }
        chain.Add(database);
        return chain;
    }

    internal void RevalidateWriterAdmission(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_writer || _main is not { } main) throw new InvalidOperationException("JOURNAL_WRITER_WINDOW_REQUIRED");
#if FST_G4_JOURNAL_LAB
        var timing = _fastPathTimingLab;
        long mark = timing?.Start() ?? 0;
#endif
        if (new DriveInfo(Path.GetPathRoot(DatabasePath)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new TransferJournalException("JOURNAL_WRITE_PATH_UNSUPPORTED");
#if FST_G4_JOURNAL_LAB
        timing?.Mark(FastJournalPathTimingLab.Part.DriveGate, ref mark);
#endif
        Validate();
#if FST_G4_JOURNAL_LAB
        timing?.Mark(FastJournalPathTimingLab.Part.HeldHandles, ref mark);
#endif
        RequireWalFileHeader(main.Handle);
#if FST_G4_JOURNAL_LAB
        timing?.Mark(FastJournalPathTimingLab.Part.WalHeader, ref mark);
#endif
        CheckWriterSidecars(newDatabase: false);
#if FST_G4_JOURNAL_LAB
        timing?.Mark(FastJournalPathTimingLab.Part.Sidecars, ref mark);
#endif
        token.ThrowIfCancellationRequested();
    }

    internal void RequireSingleLinkForFastStageJournal(bool freshEmptyRequired = false)
    {
        if (!_writer || _main is not { } main) throw new InvalidOperationException("JOURNAL_WRITER_WINDOW_REQUIRED");
#if FST_G4_JOURNAL_LAB
        var timing = _fastPathTimingLab;
        long mark = timing?.Start() ?? 0;
#endif
        if (WindowsNativePublication.RequireOrdinarySingleLink(main.Handle, DatabasePath) != main.Opened.Identity)
            throw new TransferJournalException("FAST_STAGE_JOURNAL_OBJECT_UNCONFIRMED");
        if (freshEmptyRequired && RandomAccess.GetLength(main.Handle) != 0)
            throw new TransferJournalException("FAST_STAGE_JOURNAL_NOT_EMPTY_ON_CREATE");
#if FST_G4_JOURNAL_LAB
        timing?.Mark(FastJournalPathTimingLab.Part.MainSingleLink, ref mark);
#endif
    }

    private void Hold(string path, bool directory, SafeFileHandle handle)
    {
        try
        {
            WindowsHandleInformation opened = _information.Read(handle);
            RequireOrdinary(opened, directory);
            RequirePath(handle, path);
            HeldObject value = new(path, directory, handle, opened);
            _held.Add(value);
            if (path == DatabasePath)
            {
                _main = value;
                _parent = _held[^2];
            }
        }
        catch { handle.Dispose(); throw; }
    }

    private static void RequireWalFileHeader(SafeFileHandle file)
    {
        // This is only a physical-mode gate before a writable SQLite open (which could recover a hot
        // rollback journal). Logical application headers can also be in WAL and are checked by SQLite.
        Span<byte> header = stackalloc byte[20];
        if (RandomAccess.Read(file, header, 0) != header.Length || !header[..16].SequenceEqual("SQLite format 3\0"u8))
            throw new TransferJournalException("JOURNAL_WRITE_FORMAT_UNSUPPORTED");
        if (header[18] != 2 || header[19] != 2) throw new TransferJournalException("JOURNAL_WRITE_MODE_UNSUPPORTED");
    }

    private void CheckWriterSidecars(bool newDatabase)
    {
        foreach (string suffix in SidecarSuffixes)
        {
            string path = DatabasePath + suffix;
            SafeFileHandle handle;
#if FST_G4_JOURNAL_LAB
            if (_typedMissingSidecarsLab)
            {
                var opened = WindowsReadPathNative.OpenJournalSidecarIfPresentLab(path);
                if (opened is null) continue;
                handle = opened;
            }
            else
#endif
            {
                try { handle = WindowsReadPathNative.OpenExistingJournalSharedFile(path); }
                catch (Exception exception) when (IsAbsent(exception)) { continue; }
            }
            using (handle)
            {
                if (newDatabase || suffix == "-journal") throw new TransferJournalException("JOURNAL_WRITE_AUXILIARY_REFUSED");
                RequireOrdinary(_information.Read(handle), directory: false);
                RequirePath(handle, path);
            }
        }
    }

    private static bool IsAbsent(Exception exception) => exception is FileNotFoundException or DirectoryNotFoundException;

    internal SavedManifestOrigin ReadManifestOrigin(TransferManifest manifest, ReadOnlySpan<byte> planJsonDigest)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = ManifestOriginPath(manifest.Plan.JobId);
        SafeFileHandle handle;
        try { handle = WindowsReadPathNative.OpenExisting(path, directory: false); }
        catch (Exception exception) when (IsAbsent(exception)) { return SavedManifestOrigin.Unproven; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("MANIFEST_ORIGIN_UNREADABLE", exception); }
        try
        {
            Hold(path, directory: false, handle); // No rename, delete or write sharing for the proof through this window.
            long length = RandomAccess.GetLength(handle);
            if (length is < 1 or > WindowsManifestProtection.MaximumProtectedBytes)
                throw new TransferJournalException("MANIFEST_ORIGIN_INVALID");
            byte[] protectedBytes = new byte[(int)length];
            if (RandomAccess.Read(handle, protectedBytes, 0) != protectedBytes.Length)
                throw new TransferJournalException("MANIFEST_ORIGIN_INVALID");
            WindowsManifestProtection.RequireMatch(protectedBytes, ManifestOriginBinding(manifest, planJsonDigest));
            return SavedManifestOrigin.WindowsAccountBound;
        }
        catch (TransferJournalException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("MANIFEST_ORIGIN_UNREADABLE", exception); }
    }

    internal void CreateManifestOrigin(TransferManifest manifest, ReadOnlySpan<byte> planJsonDigest)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_writer) throw new InvalidOperationException("Manifest origin needs the retained writer window.");
        string path = ManifestOriginPath(manifest.Plan.JobId);
        byte[] binding = ManifestOriginBinding(manifest, planJsonDigest);
        byte[] protectedBytes = WindowsManifestProtection.Protect(binding);
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.WriteThrough);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 80 or 183)
        { throw new TransferJournalException("MANIFEST_ORIGIN_NAME_OCCUPIED", exception); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("MANIFEST_ORIGIN_CREATE_FAILED", exception); }
        try
        {
            // Keep this exclusive handle until the owning writer has committed and closed SQLite.
            Hold(path, directory: false, handle);
            RandomAccess.Write(handle, protectedBytes, 0);
            RandomAccess.FlushToDisk(handle);
            Span<byte> persisted = stackalloc byte[protectedBytes.Length];
            if (RandomAccess.GetLength(handle) != protectedBytes.Length || RandomAccess.Read(handle, persisted, 0) != persisted.Length
                || !CryptographicOperations.FixedTimeEquals(persisted, protectedBytes))
                throw new TransferJournalException("MANIFEST_ORIGIN_READBACK_FAILED");
            WindowsManifestProtection.RequireMatch(persisted, binding);
            Validate();
        }
        catch (TransferJournalException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("MANIFEST_ORIGIN_WRITE_FAILED", exception); }
    }

    private string ManifestOriginPath(JobId job)
    {
        if (job.Value == Guid.Empty || _parent is not { Directory: true } parent)
            throw new TransferJournalException("MANIFEST_ORIGIN_PATH_UNAVAILABLE");
        string path = Path.Combine(parent.Path, $"transfer-manifest-origin.v1-{job}.bin");
        if (path.Length > TransferManifest.MaximumPathCharacters) throw new TransferJournalException("MANIFEST_ORIGIN_PATH_UNAVAILABLE");
        return path;
    }

    private byte[] ManifestOriginBinding(TransferManifest manifest, ReadOnlySpan<byte> planJsonDigest)
    {
        if (planJsonDigest.Length != 32 || _main?.Opened.Identity is not { } main || _parent?.Opened.Identity is not { } parent)
            throw new TransferJournalException("MANIFEST_ORIGIN_IDENTITY_UNAVAILABLE");
        Span<byte> fixedIds = stackalloc byte[64];
        AppendIdentity(fixedIds, parent); AppendIdentity(fixedIds[24..], main);
        if (!manifest.Plan.JobId.Value.TryWriteBytes(fixedIds[48..], bigEndian: true, out int count) || count != 16)
            throw new TransferJournalException("MANIFEST_ORIGIN_IDENTITY_UNAVAILABLE");
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("SmartPhoneTransfer/WindowsAccountManifestOrigin/v1\0"u8);
        hash.AppendData(fixedIds);
        hash.AppendData(Convert.FromHexString(manifest.Plan.Digest));
        hash.AppendData(Convert.FromHexString(manifest.Digest));
        hash.AppendData(planJsonDigest);
        return hash.GetHashAndReset();

        static void AppendIdentity(Span<byte> bytes, WindowsFileObjectId identity)
        {
            BinaryPrimitives.WriteUInt64BigEndian(bytes, identity.VolumeSerial);
            BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], identity.FileIdHigh);
            BinaryPrimitives.WriteUInt64BigEndian(bytes[16..], identity.FileIdLow);
        }
    }

    public void Validate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (HeldObject held in _held)
        {
#if FST_G4_JOURNAL_LAB
            var timing = _fastPathTimingLab;
            long mark = timing?.Start() ?? 0;
#endif
            WindowsHandleInformation current = _information.Read(held.Handle); RequireOrdinary(current, held.Directory);
            if (current.Identity != held.Opened.Identity) throw new IOException("JOURNAL_READ_OBJECT_ID_CHANGED");
#if FST_G4_JOURNAL_LAB
            timing?.Mark(FastJournalPathTimingLab.Part.HeldIdentity, ref mark);
#endif
            RequirePath(held.Handle, held.Path);
#if FST_G4_JOURNAL_LAB
            timing?.Mark(FastJournalPathTimingLab.Part.HeldOpenedPath, ref mark);
#endif
        }
        if (!_writer) CaptureObservedSidecars();
    }

    private void CaptureObservedSidecars()
    {
        // No creation, enumeration, content read or ownership claim. Absence cannot be locked by these handles.
        foreach (string suffix in SidecarSuffixes)
        {
            if (_sidecars.Contains(suffix)) continue;
            string path = DatabasePath + suffix;
            SafeFileHandle handle;
            try { handle = WindowsReadPathNative.OpenExistingJournalSharedFile(path); }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { continue; }
            try
            {
                WindowsHandleInformation opened = _information.Read(handle);
                RequireOrdinary(opened, directory: false); RequirePath(handle, path);
                _held.Add(new(path, false, handle, opened));
                _sidecars.Add(suffix);
            }
            catch { handle.Dispose(); throw; }
        }
    }
    private static void RequireOrdinary(WindowsHandleInformation information, bool directory)
    {
        if (information is null || information.Identity is null) throw new IOException("JOURNAL_READ_OBJECT_ID_UNAVAILABLE");
        if (information.Attributes.HasFlag(FileAttributes.Directory) != directory
            || (information.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
            throw new IOException("JOURNAL_READ_OPENED_TYPE_UNSUPPORTED");
    }
    private void RequirePath(SafeFileHandle handle, string path)
    {
        if (!string.Equals(_paths.Read(handle), path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("JOURNAL_READ_OPENED_PATH_CHANGED");
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        for (int index = _held.Count - 1; index >= 0; index--) _held[index].Handle.Dispose();
        _held.Clear();
        _sidecars.Clear();
    }
}
