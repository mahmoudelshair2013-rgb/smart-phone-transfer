using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum NativeProbeArtifactPresence { Missing = 1, FileContentNotRead = 2, Directory = 3, Unsupported = 4, Unreadable = 5 }
public enum NativeProbeInspectionIssue { None = 0, ReadFailed = 1, CapabilityUnavailable = 2 }
public enum NativeProbeArtifactCoverage { NotApplicable = 1, NoExactNamesRecorded = 2, ExactNamesRecorded = 3 }

/// <summary>Exactly two historical possible paths, never a creation, cleanup or replay request.</summary>
public sealed class NativeProbeArtifactTarget
{
    private NativeProbeArtifactTarget(TransferManifest manifest, JobActionObservation action)
    {
        ArgumentNullException.ThrowIfNull(manifest); ArgumentNullException.ThrowIfNull(action);
        if (manifest.Plan.Destination.Kind != EndpointKind.Android || manifest.Plan.Destination.Device is null
            || action.Kind != JobActionKind.NamedProbePreflight || action.ManifestDigest != manifest.Digest
            || action.TargetPath != manifest.Plan.Destination.Root || action.ProbePaths.Count != 2)
            throw new DomainException("Native probe inspection requires exact recorded Android paths.");
        Manifest = manifest; Action = action; Paths = action.ProbePaths;
        using JobAuditHash hash = new("SmartPhoneTransfer/NativeProbeArtifactTarget/v1");
        hash.Add(manifest.Digest); hash.Add(action.Digest); foreach (string path in Paths) hash.Add(path);
        Digest = hash.Finish();
    }
    public TransferManifest Manifest { get; }
    public JobActionObservation Action { get; }
    public IReadOnlyList<string> Paths { get; }
    public string Digest { get; }
    public bool MutationAuthorized => false;
    public static NativeProbeArtifactTarget ForInspection(TransferManifest manifest, JobActionObservation action) => new(manifest, action);
}

/// <summary>Bounded metadata observations only: no content, ownership, historical success or snapshot proof.</summary>
public sealed class NativeProbeArtifactInspection
{
    private NativeProbeArtifactInspection(NativeProbeArtifactTarget target, NativeProbeArtifactPresence source,
        NativeProbeArtifactPresence final, NativeProbeInspectionIssue issue, DateTimeOffset started, DateTimeOffset completed)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enum.IsDefined(source) || !Enum.IsDefined(final) || !Enum.IsDefined(issue)
            || started == default || started.Offset != TimeSpan.Zero || completed.Offset != TimeSpan.Zero || completed < started
            || (issue != NativeProbeInspectionIssue.None && (source != NativeProbeArtifactPresence.Unreadable || final != NativeProbeArtifactPresence.Unreadable)))
            throw new DomainException("Invalid native probe artifact observation.");
        TargetDigest = target.Digest; ManifestDigest = target.Manifest.Digest; ActionDigest = target.Action.Digest;
        ActionId = target.Action.ActionId; RecordedActionConfirmed = target.Action.Confirmed; Paths = target.Paths;
        SourcePresence = source; FinalPresence = final; Issue = issue; StartedUtc = started; CompletedUtc = completed;
        using JobAuditHash hash = new("SmartPhoneTransfer/NativeProbeArtifactInspection/v1");
        hash.Add(TargetDigest); hash.Add((int)source); hash.Add((int)final); hash.Add((int)issue);
        hash.Add(started.ToString("O")); hash.Add(completed.ToString("O")); Digest = hash.Finish();
    }
    public string TargetDigest { get; }
    public string ManifestDigest { get; }
    public string ActionDigest { get; }
    public Guid ActionId { get; }
    public bool RecordedActionConfirmed { get; }
    public IReadOnlyList<string> Paths { get; }
    public NativeProbeArtifactPresence SourcePresence { get; }
    public NativeProbeArtifactPresence FinalPresence { get; }
    public NativeProbeInspectionIssue Issue { get; }
    public DateTimeOffset StartedUtc { get; }
    public DateTimeOffset CompletedUtc { get; }
    public string Digest { get; }
    public bool Complete => Issue == NativeProbeInspectionIssue.None
        && SourcePresence is not (NativeProbeArtifactPresence.Unreadable or NativeProbeArtifactPresence.Unsupported)
        && FinalPresence is not (NativeProbeArtifactPresence.Unreadable or NativeProbeArtifactPresence.Unsupported);
    public bool ContentRead => false;
    public bool OwnershipProven => false;
    public bool HistoricalProbeSuccessProven => false;
    public bool MutationAuthorized => false;
    public static NativeProbeArtifactInspection Capture(NativeProbeArtifactTarget target, NativeProbeArtifactPresence source,
        NativeProbeArtifactPresence final, NativeProbeInspectionIssue issue, DateTimeOffset started, DateTimeOffset completed) =>
        new(target, source, final, issue, started, completed);
    public static NativeProbeArtifactInspection Unavailable(NativeProbeArtifactTarget target, NativeProbeInspectionIssue issue,
        DateTimeOffset started) => issue == NativeProbeInspectionIssue.None ? throw new DomainException("Unavailable observations need a reason.")
            : new(target, NativeProbeArtifactPresence.Unreadable, NativeProbeArtifactPresence.Unreadable, issue, started, DateTimeOffset.UtcNow);
}

public interface IReadOnlyNativeProbeArtifactInspector
{
    public ValueTask<NativeProbeArtifactInspection> InspectAsync(NativeProbeArtifactTarget target, CancellationToken cancellationToken);
}
