#if FST_G4_JOURNAL_LAB
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>One create-new experimental log in an already approved, retained Windows directory.</summary>
public sealed class G4ReceiverInstallWindowsJournalLab : IG4ReceiverInstallJournal, IDisposable
{
    private readonly string _directory;
    private readonly WindowsFastLabDirectoryLease _anchor;
    private readonly object _gate = new();
    private FileStream? _file;
    private string? _intentDigest;
    private bool _started, _confirmationAttempted, _disposed;

    public G4ReceiverInstallWindowsJournalLab(string existingEvidenceDirectory)
    {
        _directory = Endpoint.ForWindows(existingEvidenceDirectory).Root;
        WindowsCommitPathPolicy.EnsureExistingLocalDirectoryChain(_directory);
        _anchor = WindowsFastLabDirectoryLease.Open(_directory);
    }

    public void Begin(G4ReceiverInstallIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new TransferJournalException("FAST_UPLOAD_HELPER_INSTALL_INTENT_ALREADY_ATTEMPTED");
            _started = true;
            if (Within(intent.LocalSourceRoot, _directory) || Within(_directory, intent.LocalSourceRoot))
                throw new TransferJournalException("FAST_UPLOAD_HELPER_INSTALL_EVIDENCE_OVERLAPS_SOURCE");
            _anchor.Validate();
            _file = new FileStream(Path.Combine(_directory, $"{intent.Session.Job}.receiver-install.jsonl"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            Add(new { Schema = "SmartPhoneTransfer/LabReceiverInstall/v3", State = "intent", Job = intent.Session.Job.ToString(),
                intent.PlanDigest, intent.TargetDirectory, intent.ExecutableTemplate, intent.Abi, intent.Bytes, intent.Sha256, IntentDigest = intent.Digest });
            _anchor.Validate();
            _intentDigest = intent.Digest;
        }
    }

    public void Confirm(G4ReceiverInstallIntent intent, G4ReceiverInstallProof proof)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(proof);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_file is null || _intentDigest is null || _confirmationAttempted
                || intent.Digest != _intentDigest || proof.IntentDigest != _intentDigest)
                throw new TransferJournalException("FAST_UPLOAD_HELPER_INSTALL_CONFIRMATION_UNBOUND");
            _confirmationAttempted = true;
            _anchor.Validate();
            Add(new { State = "helper-observed", IntentDigest = _intentDigest, proof.ExecutableName, ProofDigest = proof.Digest });
            _anchor.Validate();
        }
    }

    private void Add<T>(T record)
    {
        byte[] row = JsonSerializer.SerializeToUtf8Bytes(record);
        _file!.Write(row);
        _file.WriteByte((byte)'\n');
        _file.Flush(flushToDisk: true);
    }

    private static bool Within(string root, string path) =>
        string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _file?.Dispose(); }
            finally { _anchor.Dispose(); }
        }
    }
}
#endif
