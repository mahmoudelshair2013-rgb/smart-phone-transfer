using System.Buffers.Binary;
using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

public sealed partial class WindowsJournalReadLease
{
    private const string AuditWitnessDirectory = "AuditWitnesses.v1";
    internal enum AuditWitnessStage : byte { Begun = 1, Sealed = 2, Retired = 3 }

    // A sibling of the SQLite directory: restoring the database and its normal sidecars does not
    // restore this witness. It is not a monotonic counter against restoring the entire user state.
    internal void RequireAuditWitness(TransferManifest manifest, JobAuditObservation? observation, string? snapshotDigest,
        CancellationToken token, bool forCompletion = false)
    {
        token.ThrowIfCancellationRequested();
        HeldObject? directory = OpenWitnessDirectory(create: false);
        HeldObject? begin = OpenWitness(directory, manifest.Plan.JobId, AuditWitnessStage.Begun);
        HeldObject? seal = OpenWitness(directory, manifest.Plan.JobId, AuditWitnessStage.Sealed);
        HeldObject? retired = OpenWitness(directory, manifest.Plan.JobId, AuditWitnessStage.Retired);
        if (retired is not null)
        {
            if (observation is not { Conclusion: null, ActionEvidenceRequired: true, Revision: > 1 })
                throw new TransferJournalException("AUDIT_WITNESS_ROLLBACK_OR_CHANGED");
            RequireWitnessMatch(retired, directory!, manifest, observation, AuditWitnessStage.Retired, null);
            // This pending head is deliberately not executable or paired with the previous attempt's actions.
            throw new TransferJournalException("AUDIT_WITNESS_RETIRED");
        }
        if (begin is null)
        {
            if (seal is not null) throw new TransferJournalException("AUDIT_WITNESS_MISSING");
            if (observation?.Conclusion is not null) throw new TransferJournalException("AUDIT_WITNESS_UNSEALED_HISTORY");
            if (forCompletion) throw new TransferJournalException("AUDIT_WITNESS_MISSING");
            return; // Previously unwitnessed pending records are observations only; never seal them here.
        }
        if (observation is not { ActionEvidenceRequired: true, Revision: 1 })
            throw new TransferJournalException("AUDIT_WITNESS_ROLLBACK_OR_CHANGED");
        RequireWitnessMatch(begin, directory!, manifest, observation, AuditWitnessStage.Begun, null);
        if (observation.Conclusion is not null)
        {
            if (seal is null) throw new TransferJournalException("AUDIT_WITNESS_MISSING");
            RequireWitnessMatch(seal, directory!, manifest, observation, AuditWitnessStage.Sealed, snapshotDigest);
        }
        else if (seal is not null)
            throw new TransferJournalException("AUDIT_WITNESS_ROLLBACK_OR_CHANGED");
        Validate();
        token.ThrowIfCancellationRequested();
    }

    internal void CreateAuditWitness(TransferManifest manifest, JobAuditObservation observation, AuditWitnessStage stage,
        string? snapshotDigest, CancellationToken token)
    {
        if (!_writer) throw new InvalidOperationException("An audit witness requires the retained writer window.");
        token.ThrowIfCancellationRequested();
        HeldObject directory = OpenWitnessDirectory(create: true) ?? throw new TransferJournalException("AUDIT_WITNESS_PATH_UNAVAILABLE");
        string path = WitnessPath(directory, manifest.Plan.JobId, stage);
        byte[] binding = AuditWitnessBinding(directory, manifest, observation, stage, snapshotDigest);
        try
        {
            byte[] protectedBytes = WindowsManifestProtection.Protect(binding);
            // Never replace an old witness, bless an existing file, or repair/truncate a partial write.
            SafeFileHandle handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.WriteThrough);
            Hold(path, directory: false, handle);
            RandomAccess.Write(handle, protectedBytes, 0);
            RandomAccess.FlushToDisk(handle);
            RequireWitnessMatch(_held[^1], directory, manifest, observation, stage, snapshotDigest);
            Validate();
            token.ThrowIfCancellationRequested();
        }
        catch (TransferJournalException) { throw; }
        catch (IOException error) when ((error.HResult & 0xffff) is 80 or 183)
        { throw new TransferJournalException("AUDIT_WITNESS_NAME_OCCUPIED", error); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("AUDIT_WITNESS_WRITE_FAILED", error); }
    }

    private HeldObject? OpenWitnessDirectory(bool create)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string? commonRoot = Path.GetDirectoryName(_parent?.Path);
        if (commonRoot is null || !_held.Any(item => item.Directory && item.Path == commonRoot))
            throw new TransferJournalException("AUDIT_WITNESS_PATH_UNAVAILABLE");
        string path = Path.Combine(commonRoot, AuditWitnessDirectory);
        if (string.Equals(path, _parent!.Path, StringComparison.OrdinalIgnoreCase))
            throw new TransferJournalException("AUDIT_WITNESS_PATH_UNAVAILABLE");
        try
        {
            if (OpenWitnessObject(path, directory: true) is { } existing) return existing;
            if (!create) return null;
            Validate(); // Only a direct, fixed child of an already-held parent may be created.
            Directory.CreateDirectory(path);
            return OpenWitnessObject(path, directory: true) ?? throw new TransferJournalException("AUDIT_WITNESS_PATH_UNAVAILABLE");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("AUDIT_WITNESS_UNREADABLE", error); }
    }

    private HeldObject? OpenWitness(HeldObject? directory, JobId job, AuditWitnessStage stage)
    {
        if (directory is null) return null;
        try { return OpenWitnessObject(WitnessPath(directory, job, stage), directory: false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("AUDIT_WITNESS_UNREADABLE", error); }
    }

    private HeldObject? OpenWitnessObject(string path, bool directory)
    {
        if (_held.FirstOrDefault(item => item.Path == path) is { } alreadyHeld) return alreadyHeld;
        SafeFileHandle handle;
        try { handle = WindowsReadPathNative.OpenExisting(path, directory); }
        catch (Exception error) when (IsAbsent(error)) { return null; }
        Hold(path, directory, handle);
        return _held[^1];
    }

    private static string WitnessPath(HeldObject directory, JobId job, AuditWitnessStage stage)
    {
        string suffix = stage switch
        {
            AuditWitnessStage.Begun => "intent",
            AuditWitnessStage.Sealed => "result",
            AuditWitnessStage.Retired => "retired",
            _ => throw new ArgumentOutOfRangeException(nameof(stage)),
        };
        string path = Path.Combine(directory.Path, $"transfer-audit-witness.v1-{job}-{suffix}.bin");
        if (job.Value == Guid.Empty || path.Length > TransferManifest.MaximumPathCharacters)
            throw new TransferJournalException("AUDIT_WITNESS_PATH_UNAVAILABLE");
        return path;
    }

    private void RequireWitnessMatch(HeldObject witness, HeldObject directory, TransferManifest manifest,
        JobAuditObservation observation, AuditWitnessStage stage, string? snapshotDigest)
    {
        byte[] binding = AuditWitnessBinding(directory, manifest, observation, stage, snapshotDigest);
        try
        {
            long length = RandomAccess.GetLength(witness.Handle);
            if (length is < 1 or > WindowsManifestProtection.MaximumProtectedBytes)
                throw new TransferJournalException("AUDIT_WITNESS_INVALID");
            byte[] bytes = new byte[(int)length];
            if (RandomAccess.Read(witness.Handle, bytes, 0) != bytes.Length)
                throw new TransferJournalException("AUDIT_WITNESS_INVALID");
            try { WindowsManifestProtection.RequireMatch(bytes, binding); }
            catch (TransferJournalException error) { throw new TransferJournalException("AUDIT_WITNESS_ROLLBACK_OR_CHANGED", error); }
        }
        catch (TransferJournalException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("AUDIT_WITNESS_UNREADABLE", error); }
    }

    private byte[] AuditWitnessBinding(HeldObject directory, TransferManifest manifest, JobAuditObservation observation,
        AuditWitnessStage stage, string? snapshotDigest)
    {
        if (_main?.Opened.Identity is not { } main || _parent?.Opened.Identity is not { } parent
            || directory.Opened.Identity is not { } witnessDir || manifest.Digest != observation.ManifestDigest
            || !observation.ActionEvidenceRequired || observation.AuditId == Guid.Empty || observation.Revision < 1
            || (stage == AuditWitnessStage.Sealed) != (snapshotDigest is not null)
            || stage == AuditWitnessStage.Sealed && observation.Conclusion is null)
            throw new TransferJournalException("AUDIT_WITNESS_BINDING_UNAVAILABLE");
        Span<byte> fixedBytes = stackalloc byte[121];
        AddIdentity(fixedBytes, main); AddIdentity(fixedBytes[24..], parent); AddIdentity(fixedBytes[48..], witnessDir);
        if (!manifest.Plan.JobId.Value.TryWriteBytes(fixedBytes[72..88], bigEndian: true, out int jobBytes) || jobBytes != 16
            || !observation.AuditId.TryWriteBytes(fixedBytes[88..104], bigEndian: true, out int auditBytes) || auditBytes != 16)
            throw new TransferJournalException("AUDIT_WITNESS_BINDING_UNAVAILABLE");
        BinaryPrimitives.WriteInt64BigEndian(fixedBytes[104..112], observation.Revision);
        BinaryPrimitives.WriteInt64BigEndian(fixedBytes[112..120], observation.StartedUtc.UtcTicks);
        fixedBytes[120] = (byte)stage;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("SmartPhoneTransfer/IndependentJobAuditWitness/v1\0"u8);
        hash.AppendData(fixedBytes);
        hash.AppendData(Convert.FromHexString(manifest.Plan.Digest));
        hash.AppendData(Convert.FromHexString(manifest.Digest));
        hash.AppendData(Convert.FromHexString(observation.IntentDigest));
        if (snapshotDigest is not null) hash.AppendData(Convert.FromHexString(snapshotDigest));
        return hash.GetHashAndReset();

        static void AddIdentity(Span<byte> bytes, WindowsFileObjectId identity)
        {
            BinaryPrimitives.WriteUInt64BigEndian(bytes, identity.VolumeSerial);
            BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], identity.FileIdHigh);
            BinaryPrimitives.WriteUInt64BigEndian(bytes[16..], identity.FileIdLow);
        }
    }
}
