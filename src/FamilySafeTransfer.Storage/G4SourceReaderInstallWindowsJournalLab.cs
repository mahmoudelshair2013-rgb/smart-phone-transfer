#if FST_G4_JOURNAL_LAB
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>Write-through, create-new install log in a retained local evidence directory. No reopening or replay.</summary>
public sealed class G4SourceReaderInstallWindowsJournalLab : IG4SourceReaderInstallJournal, IDisposable
{
    private readonly string _path;
    private readonly WindowsFastLabDirectoryLease _anchor;
    private readonly object _gate = new();
    private FileStream? _stream;
    private G4SourceReaderInstallIntent? _intent;
    private bool _started, _confirming, _closed;

    public G4SourceReaderInstallWindowsJournalLab(string existingEvidenceDirectory)
    {
        _path = Endpoint.ForWindows(existingEvidenceDirectory).Root;
        WindowsCommitPathPolicy.EnsureExistingLocalDirectoryChain(_path);
        _anchor = WindowsFastLabDirectoryLease.Open(_path);
    }

    public void Begin(G4SourceReaderInstallIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_started) throw new TransferJournalException("FAST_DESCRIPTOR_INSTALL_JOURNAL_ALREADY_STARTED");
            _started = true;
            if (Within(intent.DestinationRoot, _path) || Within(_path, intent.DestinationRoot))
                throw new TransferJournalException("FAST_DESCRIPTOR_INSTALL_JOURNAL_OVERLAPS_DESTINATION");
            _anchor.Validate();
            _stream = new FileStream(Path.Combine(_path, $"{intent.Job}.source-reader-install.jsonl"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            Append(new { Schema = "SmartPhoneTransfer/DescriptorInstall/v1", State = "intent", Job = intent.Job.ToString(),
                intent.PlanDigest, intent.Abi, intent.Bytes, intent.Sha256, IntentDigest = intent.Digest });
            _anchor.Validate();
            _intent = intent;
        }
    }

    public void Confirm(G4SourceReaderInstallIntent intent, G4SourceReaderInstallProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_intent is null || !ReferenceEquals(_intent, intent) || proof.IntentDigest != intent.Digest || _confirming
                || !G4SourceReaderInstallIntent.IsExecutableName(proof.ExecutableName))
                throw new TransferJournalException("FAST_DESCRIPTOR_INSTALL_JOURNAL_CONFIRMATION_REFUSED");
            _confirming = true;
            _anchor.Validate();
            Append(new { State = "readback-confirmed", IntentDigest = intent.Digest, proof.ExecutableName });
            _anchor.Validate();
        }
    }

    private void Append<T>(T row)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(row);
        _stream!.Write(data);
        _stream.WriteByte((byte)'\n');
        _stream.Flush(flushToDisk: true);
    }

    private static bool Within(string root, string path) =>
        string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            try { _stream?.Dispose(); }
            finally { _anchor.Dispose(); }
        }
    }
}
#endif
