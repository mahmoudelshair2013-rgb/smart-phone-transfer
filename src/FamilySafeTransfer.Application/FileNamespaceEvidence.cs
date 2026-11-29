using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum FileNamespaceProtectionState { Unavailable = 1, WindowsAncestorHandlesReadWindow = 2 }

public sealed record WindowsDirectoryAnchor
{
    public WindowsDirectoryAnchor(string path, string volumeId, string fileId)
    {
        if (string.IsNullOrEmpty(path) || !ValidId(volumeId, 16) || !ValidId(fileId, 32))
            throw new DomainException("Invalid Windows directory anchor.");
        Path = path; VolumeId = volumeId.ToLowerInvariant(); FileId = fileId.ToLowerInvariant();
    }
    private static bool ValidId(string? value, int length) => value is not null && value.Length == length
        && value.All(Uri.IsHexDigit) && value.Any(static c => c != '0');
    public string Path { get; }
    public string VolumeId { get; }
    public string FileId { get; }
}

/// <summary>Historical, exact-path read-window evidence; not a retained namespace lock or cross-observation continuity proof.</summary>
public sealed class FileNamespaceEvidence
{
    public const int CurrentSchemaVersion = 1;
    public const int MaximumAncestorCount = 256;

    private FileNamespaceEvidence(ReconciliationTarget target, FileEvidence file, FileNamespaceProtectionState state, string code,
        IEnumerable<WindowsDirectoryAnchor> ancestors, DateTimeOffset? started, DateTimeOffset? completed)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(ancestors); PublicationEvidence.ValidateFile(file);
        PublicationEvidence.ValidateCommitResult(new(CommitOutcome.Uncertain, code));
        WindowsDirectoryAnchor[] captured = ancestors.Take(MaximumAncestorCount + 1).ToArray();
        if (!Enum.IsDefined(state)) throw new DomainException("Unknown namespace protection state.");
        if (state == FileNamespaceProtectionState.WindowsAncestorHandlesReadWindow)
        {
            IReadOnlyList<string> expected = RequiredWindowsAncestors(target);
            if (code != "WINDOWS_ANCESTOR_HANDLES_READ_WINDOW" || captured.Length != expected.Count
                || captured.Where((anchor, index) => anchor is null || anchor.Path != expected[index]).Any()
                || started is null || completed is null || started.Value.Offset != TimeSpan.Zero || completed.Value.Offset != TimeSpan.Zero
                || completed < started || file.ObservedAtUtc < started || file.ObservedAtUtc > completed)
                throw new DomainException("Incomplete or invalid Windows namespace read-window evidence.");
        }
        else if (captured.Length != 0 || started is not null || completed is not null || code == "WINDOWS_ANCESTOR_HANDLES_READ_WINDOW")
            throw new DomainException("Unavailable namespace evidence cannot invent protection.");
        TargetDigest = target.Digest; Endpoint = target.Endpoint.Kind; File = file; State = state; EvidenceCode = code;
        Ancestors = Array.AsReadOnly(captured); ReadWindowStartedUtc = started; ReadWindowEndedUtc = completed;
        using JobAuditHash hash = new("SmartPhoneTransfer/FileNamespaceEvidence/v1");
        hash.Add(TargetDigest); hash.Add((int)Endpoint); hash.Add(file); hash.Add((int)state); hash.Add(code); hash.Add(captured.Length);
        foreach (WindowsDirectoryAnchor anchor in captured) { hash.Add(anchor.Path); hash.Add(anchor.VolumeId); hash.Add(anchor.FileId); }
        hash.Add(started?.ToString("O") ?? string.Empty); hash.Add(completed?.ToString("O") ?? string.Empty); Digest = hash.Finish();
    }
    public string TargetDigest { get; }
    public EndpointKind Endpoint { get; }
    public FileEvidence File { get; }
    public FileNamespaceProtectionState State { get; }
    public string EvidenceCode { get; }
    public IReadOnlyList<WindowsDirectoryAnchor> Ancestors { get; }
    public DateTimeOffset? ReadWindowStartedUtc { get; }
    public DateTimeOffset? ReadWindowEndedUtc { get; }
    public string Digest { get; }
    public bool AncestorRenameDeleteSharingExcludedDuringRead => State == FileNamespaceProtectionState.WindowsAncestorHandlesReadWindow;
    public bool ReparsePointsOpenedWithoutFollowing => State == FileNamespaceProtectionState.WindowsAncestorHandlesReadWindow;
    public bool ContinuityAcrossObservationsProven => false;
    public bool LiveProtectionRetainedByReport => false;
    public bool MutationAuthorized => false;
    public bool Matches(ReconciliationTarget target, FileEvidence file) => TargetDigest == target.Digest && Endpoint == target.Endpoint.Kind && File == file;

    public static FileNamespaceEvidence Unavailable(ReconciliationTarget target, FileEvidence file, string code) =>
        new(target, file, FileNamespaceProtectionState.Unavailable, code, [], null, null);
    public static FileNamespaceEvidence WindowsRead(ReconciliationTarget target, FileEvidence file, IEnumerable<WindowsDirectoryAnchor> ancestors,
        DateTimeOffset startedUtc, DateTimeOffset endedUtc) => new(target, file, FileNamespaceProtectionState.WindowsAncestorHandlesReadWindow,
            "WINDOWS_ANCESTOR_HANDLES_READ_WINDOW", ancestors, startedUtc, endedUtc);

    public static IReadOnlyList<string> RequiredWindowsAncestors(ReconciliationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        string path = target.Path;
        if (target.Endpoint.Kind != EndpointKind.Windows || path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new DomainException("Namespace protection requires a local drive-qualified Windows file mapping.");
        List<string> result = [path[..3]];
        for (int index = 3; index < path.Length; index++)
            if (path[index] == '\\')
            {
                if (result.Count == MaximumAncestorCount) throw new DomainException("WINDOWS_NAMESPACE_DEPTH_LIMIT");
                result.Add(path[..index]);
            }
        return result.AsReadOnly();
    }
}

public sealed record FileNamespaceObservationCounts(int ObservedFiles, int WindowsProtectedReadWindows, int UnavailableProtection);
