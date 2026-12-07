using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>Two create-new, flushed local observations. Not a saved authorization or recovery reader.</summary>
public sealed class WindowsSelectedReaderInstallJournal : IFastSelectedReaderInstallJournal, IDisposable
{
    private readonly string _root;
    private readonly WindowsAncestorReadLease _lease;
    private readonly object _gate = new();
    private FileStream? _pending, _readback;
    private FastSelectedReaderInstallIntent? _intent;
    private bool _started, _confirming, _closed;

    public WindowsSelectedReaderInstallJournal(string existingEvidenceDirectory)
    {
        _root = Endpoint.ForWindows(existingEvidenceDirectory).Root;
        _lease = WindowsTransferDestinationScope.Open(_root, stopOnUnconfirmedScope: null);
    }

    /// <summary>Creates only the two fixed app-owned directory names through held local parents.</summary>
    public static WindowsSelectedReaderInstallJournal OpenDefaultJobs()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        using var existing = WindowsTransferDestinationScope.Open(local, stopOnUnconfirmedScope: null);
        string state = Path.Combine(local, "SmartPhoneTransfer");
        string jobs = Path.Combine(state, "Jobs");
        using var app = OpenChild(existing.ParentHandle, state);
        existing.RequirePath(app, state);
        using var child = OpenChild(app, jobs);
        existing.RequirePath(child, jobs);
        return new(jobs);

        static Microsoft.Win32.SafeHandles.SafeFileHandle OpenChild(Microsoft.Win32.SafeHandles.SafeFileHandle parent, string path)
        {
            string leaf = Path.GetFileName(path);
            return Directory.Exists(path) ? WindowsNativePublication.HoldExistingTreeDirectory(parent, leaf)
                : WindowsNativePublication.CreateTreeDirectory(parent, leaf);
        }
    }

    public void Begin(FastSelectedReaderInstallIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_started) throw new TransferJournalException("FAST_SELECTED_INSTALL_JOURNAL_ALREADY_STARTED");
            _started = true;
            if (Within(_root, intent.Destination) || Within(intent.Destination, _root))
                throw new TransferJournalException("FAST_SELECTED_INSTALL_JOURNAL_OVERLAPS_DESTINATION");
            _ = _lease.ValidateAndCapture();
            try
            {
                _ = File.GetAttributes(ReadbackPath(intent));
                throw new TransferJournalException("FAST_SELECTED_INSTALL_READBACK_ALREADY_EXISTS");
            }
            catch (FileNotFoundException) { }

            string path = PendingPath(intent);
            _pending = CreateNew(path);
            FlushRecord(_pending, path, new
            {
                Schema = "SmartPhoneTransfer/FastSelectedReaderInstall/v1", State = "intent", Job = intent.Job.ToString(),
                IntentDigest = intent.Digest, intent.Abi, intent.Bytes, BinarySha256 = intent.Sha256,
            });
            _intent = intent;
        }
    }

    public void ConfirmReadback(FastSelectedReaderInstallIntent intent, string executableName, string objectBinding)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_intent is null || !ReferenceEquals(_intent, intent) || _confirming
                || !FastSelectedReaderInstallIntent.IsReaderName(executableName) || objectBinding is not { Length: 64 }
                || objectBinding.Any(static c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new TransferJournalException("FAST_SELECTED_INSTALL_READBACK_NOT_BOUND");
            _confirming = true;
            _ = _lease.ValidateAndCapture();
            _lease.RequirePath(_pending!.SafeFileHandle, PendingPath(intent));
            string path = ReadbackPath(intent);
            _readback = CreateNew(path);
            FlushRecord(_readback, path, new
            {
                Schema = "SmartPhoneTransfer/FastSelectedReaderInstall/v1", State = "readback-confirmed",
                Job = intent.Job.ToString(), IntentDigest = intent.Digest, Executable = executableName, ObjectBinding = objectBinding,
            });
        }
    }

    private static FileStream CreateNew(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);

    private void FlushRecord<T>(FileStream stream, string expectedPath, T value)
    {
        _lease.RequirePath(stream.SafeFileHandle, expectedPath);
        var reader = new WindowsHandleInformationReader();
        var existing = reader.Read(stream.SafeFileHandle);
        const FileAttributes forbidden = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        if (existing.Identity is null || (existing.Attributes & forbidden) != 0)
            throw new TransferJournalException("FAST_SELECTED_INSTALL_JOURNAL_FILE_UNCONFIRMED");
        stream.Write(JsonSerializer.SerializeToUtf8Bytes(value));
        stream.Flush(flushToDisk: true);
        var final = reader.Read(stream.SafeFileHandle);
        if (final.Identity != existing.Identity || (final.Attributes & forbidden) != 0)
            throw new TransferJournalException("FAST_SELECTED_INSTALL_JOURNAL_FILE_CHANGED");
        _lease.RequirePath(stream.SafeFileHandle, expectedPath);
        _ = _lease.ValidateAndCapture();
    }

    private string PendingPath(FastSelectedReaderInstallIntent intent) => Path.Combine(_root, $"{intent.Job}.fast-reader-intent.json");
    private string ReadbackPath(FastSelectedReaderInstallIntent intent) => Path.Combine(_root, $"{intent.Job}.fast-reader-readback.json");

    private static bool Within(string root, string path) =>
        string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            try { _readback?.Dispose(); }
            finally
            {
                try { _pending?.Dispose(); }
                finally { _lease.Dispose(); }
            }
        }
    }
}
