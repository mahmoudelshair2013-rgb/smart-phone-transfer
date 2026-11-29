using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum FileObjectIdentityState { Unavailable = 1, WindowsHandleBoundRead = 2, AndroidDescriptorBoundRead = 3 }

/// <summary>Historical read-window evidence; never a live handle, namespace lock or recovery/deletion permission.</summary>
public sealed class FileObjectIdentityEvidence
{
    public const int CurrentSchemaVersion = 2;

    private FileObjectIdentityEvidence(ReconciliationTarget target, FileEvidence file, FileObjectIdentityState state,
        string code, string? volume, string? fileId, DateTimeOffset? started, DateTimeOffset? completed)
    {
        ArgumentNullException.ThrowIfNull(target); PublicationEvidence.ValidateFile(file);
        PublicationEvidence.ValidateCommitResult(new(CommitOutcome.Uncertain, code));
        if (!Enum.IsDefined(state)) throw new DomainException("Unknown file-object identity state.");
        if (state is FileObjectIdentityState.WindowsHandleBoundRead or FileObjectIdentityState.AndroidDescriptorBoundRead)
        {
            bool windows = state == FileObjectIdentityState.WindowsHandleBoundRead;
            if (target.Endpoint.Kind != (windows ? EndpointKind.Windows : EndpointKind.Android)
                || code != (windows ? "WINDOWS_HANDLE_BOUND_READ" : "ANDROID_DESCRIPTOR_BOUND_READ")
                || !Hex(volume, 16) || !Hex(fileId, windows ? 32 : 16) || volume!.All(static c => c == '0') || fileId!.All(static c => c == '0')
                || started is null || completed is null || started.Value.Offset != TimeSpan.Zero || completed.Value.Offset != TimeSpan.Zero
                || completed.Value < started.Value || file.ObservedAtUtc < started.Value || file.ObservedAtUtc > completed.Value)
                throw new DomainException("Invalid handle-bound identity/read-window evidence.");
        }
        else if (volume is not null || fileId is not null || started is not null || completed is not null
            || code is "WINDOWS_HANDLE_BOUND_READ" or "ANDROID_DESCRIPTOR_BOUND_READ")
            throw new DomainException("Unavailable identity cannot invent native identity or a protected read window.");
        TargetDigest = target.Digest; Endpoint = target.Endpoint.Kind; File = file; State = state; EvidenceCode = code;
        VolumeId = volume?.ToLowerInvariant(); FileId = fileId?.ToLowerInvariant(); ReadWindowStartedUtc = started; ReadWindowEndedUtc = completed;
        using JobAuditHash hash = new("SmartPhoneTransfer/FileObjectIdentityEvidence/v2");
        hash.Add(TargetDigest); hash.Add((int)Endpoint); hash.Add((int)state); hash.Add(code); hash.Add(file);
        hash.Add(VolumeId ?? string.Empty); hash.Add(FileId ?? string.Empty);
        hash.Add(started?.ToString("O") ?? string.Empty); hash.Add(completed?.ToString("O") ?? string.Empty);
        Digest = hash.Finish();
    }

    private static bool Hex(string? value, int length) => value is not null && value.Length == length && value.All(Uri.IsHexDigit);
    public string TargetDigest { get; }
    public EndpointKind Endpoint { get; }
    public FileEvidence File { get; }
    public FileObjectIdentityState State { get; }
    public string EvidenceCode { get; }
    public string? VolumeId { get; }
    public string? FileId { get; }
    public DateTimeOffset? ReadWindowStartedUtc { get; }
    public DateTimeOffset? ReadWindowEndedUtc { get; }
    public string Digest { get; }
    public bool WriteAndDeleteSharingExcludedDuringRead => State == FileObjectIdentityState.WindowsHandleBoundRead;
    public bool NamespaceContinuityProven => false;
    public bool LiveProtectionRetainedByReport => false;
    public bool MutationAuthorized => false;
    public bool Matches(ReconciliationTarget target, FileEvidence file) => TargetDigest == target.Digest && Endpoint == target.Endpoint.Kind && File == file;

    public static FileObjectIdentityEvidence Unavailable(ReconciliationTarget target, FileEvidence file, string code) =>
        new(target, file, FileObjectIdentityState.Unavailable, code, null, null, null, null);
    public static FileObjectIdentityEvidence WindowsRead(ReconciliationTarget target, FileEvidence file, string volumeId,
        string fileId, DateTimeOffset startedUtc, DateTimeOffset endedUtc) =>
        new(target, file, FileObjectIdentityState.WindowsHandleBoundRead, "WINDOWS_HANDLE_BOUND_READ", volumeId, fileId, startedUtc, endedUtc);
    public static FileObjectIdentityEvidence AndroidRead(ReconciliationTarget target, FileEvidence file, string deviceId,
        string inodeId, DateTimeOffset startedUtc, DateTimeOffset endedUtc) =>
        new(target, file, FileObjectIdentityState.AndroidDescriptorBoundRead, "ANDROID_DESCRIPTOR_BOUND_READ", deviceId, inodeId, startedUtc, endedUtc);
}

public sealed record FileIdentityObservationCounts(int ObservedFiles, int WindowsHandleBoundReads, int UnavailableIdentities, int AndroidDescriptorBoundReads = 0);
