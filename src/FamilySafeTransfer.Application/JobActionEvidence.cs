using FamilySafeTransfer.Domain;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace FamilySafeTransfer.Application;

public enum JobActionKind
{
    DestinationPreflight = 1, EnsureDirectory = 2, NativeHelperReady = 3, ReleaseVerifiedStage = 4,
    NamedProbePreflight = 5,
}

/// <summary>A fresh job-bound action description, never reconstructed from a historical observation.</summary>
public sealed class JobActionRequest
{
    private static readonly ConditionalWeakTable<TransferManifest, Dictionary<string, int>> MappingIndexes = new();
    private JobActionRequest(TransferManifest manifest, JobActionKind kind, string? mapping, string? token, string? asset,
        Guid actionId, DateTimeOffset started)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!Enum.IsDefined(kind) || actionId == Guid.Empty || started.Offset != TimeSpan.Zero) throw new DomainException("Invalid job action identity.");
        int index = mapping is null ? -1 : FindMapping(manifest, mapping);
        if (kind == JobActionKind.DestinationPreflight && (mapping is not null || token is not null || asset is not null)
            || kind == JobActionKind.EnsureDirectory && (index < 0 || manifest.Plan.Entries[index].Kind != TransferEntryKind.Directory || token is not null || asset is not null)
            || kind == JobActionKind.NativeHelperReady && (manifest.Plan.Destination.Kind != EndpointKind.Android || mapping is not null || !Token(token) || !IsDigest(asset))
            || kind == JobActionKind.NamedProbePreflight && (manifest.Plan.Destination.Kind != EndpointKind.Android
                || mapping is not null || !Token(token) || asset is not null)
            || kind == JobActionKind.ReleaseVerifiedStage && (manifest.Plan.Direction != TransferDirection.WindowsToAndroid
                || manifest.Plan.AndroidPublicationPolicy != AndroidPublicationPolicy.ExplicitExclusiveCreate || index < 0
                || manifest.Plan.Entries[index].Kind != TransferEntryKind.File || !Token(token) || asset is not null))
            throw new DomainException("Invalid job action scope.");
        Manifest = manifest; Kind = kind; MappingKey = mapping; EntryIndex = index; OwnershipToken = token; AssetSha256 = asset;
        ActionId = actionId; StartedUtc = started;
        TargetPath = kind == JobActionKind.NativeHelperReady ? "/data/local/tmp/fst-helper-" + token + "/commit"
            : index < 0 ? manifest.Plan.Destination.Root : kind == JobActionKind.ReleaseVerifiedStage
                ? StagePath(manifest, index, token!) : DirectoryPath(manifest, index);
        if (kind == JobActionKind.NamedProbePreflight && ProbePaths.Any(static path => System.Text.Encoding.UTF8.GetByteCount(path) > 4095))
            throw new DomainException("Named Android probe path exceeds the native protocol bound.");
        using JobAuditHash key = new("SmartPhoneTransfer/JobActionKey/v1"); key.Add((int)kind); key.Add(mapping ?? string.Empty); ActionKey = key.Finish();
        using JobAuditHash hash = new("SmartPhoneTransfer/JobActionIntent/v1");
        hash.Add(manifest.Digest); hash.Add((int)kind); hash.Add(ActionKey); hash.Add(TargetPath); hash.Add(token ?? string.Empty);
        hash.Add(asset ?? string.Empty); hash.Add(actionId.ToString("N")); hash.Add(started.ToString("O")); Digest = hash.Finish();
    }
    private static string DirectoryPath(TransferManifest manifest, int index)
    {
        string relative = manifest.Plan.Entries[index].DestinationRelativePath.Value;
        Endpoint destination = manifest.Plan.Destination;
        return destination.Kind == EndpointKind.Android
            ? CanonicalAndroidPath.Parse(destination.Root.TrimEnd('/') + '/' + relative.Replace('\\', '/')).Canonical
            : Path.GetFullPath(Path.Combine(destination.Root, relative));
    }
    private static string StagePath(TransferManifest manifest, int index, string token)
    {
        string final = StageCreationRequest.FinalPathFor(manifest, index);
        return final[..(final.LastIndexOf('/') + 1)] + $".fst-stage-{manifest.Plan.JobId}-{token}.part";
    }
    internal static bool Token(string? value) => value is { Length: 32 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static int FindMapping(TransferManifest manifest, string key)
    {
        Dictionary<string, int> indexes = MappingIndexes.GetValue(manifest, static value => value.Plan.Entries
            .Select(static (entry, index) => (Key: entry.DestinationRelativePath.ComparisonKey, Index: index))
            .ToDictionary(static item => item.Key, static item => item.Index, StringComparer.Ordinal));
        if (indexes.TryGetValue(key, out int index)) return index;
        throw new DomainException("Unknown job action mapping.");
    }
    internal static JobActionRequest Restore(TransferManifest manifest, JobActionKind kind, string? mapping, string? token, string? asset, Guid id, DateTimeOffset started) =>
        new(manifest, kind, mapping, token, asset, id, started);
    public TransferManifest Manifest { get; }
    public JobActionKind Kind { get; }
    public string? MappingKey { get; }
    public int EntryIndex { get; }
    public string? OwnershipToken { get; }
    public string? AssetSha256 { get; }
    public Guid ActionId { get; }
    public DateTimeOffset StartedUtc { get; }
    public string ActionKey { get; }
    public string TargetPath { get; }
    // Descriptions, not cleanup/replay authority. Historical kind 1 has no invented probe names.
    public IReadOnlyList<string> ProbePaths => ProbePathsFor(Kind, TargetPath, OwnershipToken);
    internal static IReadOnlyList<string> ProbePathsFor(JobActionKind kind, string root, string? token) =>
        kind == JobActionKind.NamedProbePreflight
            ? Array.AsReadOnly(new[] { CanonicalAndroidPath.Parse(root.TrimEnd('/') + "/.fst-probe-" + token + "s").Canonical,
                CanonicalAndroidPath.Parse(root.TrimEnd('/') + "/.fst-probe-" + token + "f").Canonical })
            : Array.Empty<string>();
    public string Digest { get; }
    private static JobActionRequest Fresh(TransferManifest manifest, JobActionKind kind, string? mapping = null, string? token = null, string? asset = null) =>
        new(manifest, kind, mapping, token, asset, Guid.NewGuid(), DateTimeOffset.UtcNow);
    public static JobActionRequest Preflight(TransferManifest manifest) => Fresh(manifest, JobActionKind.DestinationPreflight);
    public static JobActionRequest NamedProbePreflight(TransferManifest manifest) => Fresh(manifest, JobActionKind.NamedProbePreflight,
        token: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
    public static JobActionRequest Directory(TransferManifest manifest, int index)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if ((uint)index >= (uint)manifest.Plan.Entries.Count) throw new DomainException("Unknown directory mapping.");
        return Fresh(manifest, JobActionKind.EnsureDirectory, manifest.Plan.Entries[index].DestinationRelativePath.ComparisonKey);
    }
    public static JobActionRequest Helper(TransferManifest manifest, string token, string assetSha256) => Fresh(manifest, JobActionKind.NativeHelperReady, token: token, asset: assetSha256);
    public static JobActionRequest Release(StageCreationRequest creation) => Fresh(creation.Manifest, JobActionKind.ReleaseVerifiedStage,
        creation.Manifest.Plan.Entries[creation.EntryIndex].DestinationRelativePath.ComparisonKey, creation.Stage.OwnershipToken);
}

/// <summary>Historical values only. No API turns this observation into a request or cleanup authority.</summary>
public sealed class JobActionObservation
{
    private JobActionObservation(JobActionRequest request, string? code, string? evidence, DateTimeOffset? completed)
    {
        if ((code is null) != (evidence is null) || (code is null) != (completed is null)) throw new DomainException("Incomplete action confirmation.");
        if (code is not null)
        {
            string required = request.Kind switch
            {
                JobActionKind.DestinationPreflight => "DESTINATION_PREFLIGHT_OBSERVED",
                JobActionKind.NamedProbePreflight => "NAMED_PROBE_PREFLIGHT_OBSERVED",
                JobActionKind.EnsureDirectory => "DIRECTORY_OBSERVED",
                JobActionKind.NativeHelperReady => "HELPER_CONTENT_AND_MODE_OBSERVED",
                JobActionKind.ReleaseVerifiedStage => "OWNED_STAGE_OBSERVED_ABSENT", _ => throw new DomainException("Unknown action.")
            };
            if (code != required || !JobActionRequest.IsDigest(evidence) || completed!.Value.Offset != TimeSpan.Zero || completed < request.StartedUtc)
                throw new DomainException("Invalid job action confirmation.");
        }
        ManifestDigest = request.Manifest.Digest; ActionId = request.ActionId; ActionKey = request.ActionKey; Kind = request.Kind;
        MappingKey = request.MappingKey; EntryIndex = request.EntryIndex; OwnershipToken = request.OwnershipToken; AssetSha256 = request.AssetSha256;
        TargetPath = request.TargetPath; IntentDigest = request.Digest; StartedUtc = request.StartedUtc;
        EvidenceCode = code; EvidenceDigest = evidence; CompletedUtc = completed;
        using JobAuditHash hash = new("SmartPhoneTransfer/JobActionObservation/v1");
        hash.Add(IntentDigest); hash.Add(code ?? string.Empty); hash.Add(evidence ?? string.Empty); hash.Add(completed?.ToString("O") ?? string.Empty); Digest = hash.Finish();
    }
    public string ManifestDigest { get; }
    public Guid ActionId { get; }
    public string ActionKey { get; }
    public JobActionKind Kind { get; }
    public string? MappingKey { get; }
    public int EntryIndex { get; }
    public string? OwnershipToken { get; }
    public string? AssetSha256 { get; }
    public string TargetPath { get; }
    public IReadOnlyList<string> ProbePaths => JobActionRequest.ProbePathsFor(Kind, TargetPath, OwnershipToken);
    public string IntentDigest { get; }
    public DateTimeOffset StartedUtc { get; }
    public string? EvidenceCode { get; }
    public string? EvidenceDigest { get; }
    public DateTimeOffset? CompletedUtc { get; }
    public string Digest { get; }
    public bool Confirmed => CompletedUtc is not null;
    public bool MutationAuthorized => false;
    public static JobActionObservation FromStored(TransferManifest manifest, JobActionKind kind, string? mapping, string? token, string? asset,
        Guid id, DateTimeOffset started, string? code, string? evidence, DateTimeOffset? completed) =>
        new(JobActionRequest.Restore(manifest, kind, mapping, token, asset, id, started), code, evidence, completed);
    public static JobActionObservation Pending(JobActionRequest request) => new(request, null, null, null);
    public static JobActionObservation Confirm(JobActionRequest request, string code, string evidence) => new(request, code, evidence, DateTimeOffset.UtcNow);
}

public sealed class JobActionScopeObservation
{
    public JobActionScopeObservation(TransferManifest manifest, Guid auditId, IEnumerable<JobActionObservation> actions, string? auditConclusionDigest)
    {
        ArgumentNullException.ThrowIfNull(manifest); ArgumentNullException.ThrowIfNull(actions);
        JobActionObservation[] rows = actions.Take(checked(manifest.Plan.Entries.Count + 3)).OrderBy(static row => row.ActionKey, StringComparer.Ordinal).ToArray();
        if (auditId == Guid.Empty || rows.Length > manifest.Plan.Entries.Count + 2 || rows.Select(static x => x.ActionKey).Distinct(StringComparer.Ordinal).Count() != rows.Length
            || rows.Any(x => x.ManifestDigest != manifest.Digest) || auditConclusionDigest is not null && !JobActionRequest.IsDigest(auditConclusionDigest))
            throw new DomainException("Invalid action scope.");
        ManifestDigest = manifest.Digest; AuditId = auditId; Actions = Array.AsReadOnly(rows); AuditConclusionDigest = auditConclusionDigest;
        using JobAuditHash hash = new("SmartPhoneTransfer/JobActionScope/v1"); hash.Add(ManifestDigest); hash.Add(auditId.ToString("N"));
        hash.Add(rows.Length); foreach (JobActionObservation row in rows) hash.Add(row.Digest); hash.Add(auditConclusionDigest ?? string.Empty); Digest = hash.Finish();
    }
    public string ManifestDigest { get; }
    public Guid AuditId { get; }
    public IReadOnlyList<JobActionObservation> Actions { get; }
    public string? AuditConclusionDigest { get; }
    public string Digest { get; }
    public bool MutationAuthorized => false;
}

public static class JobActionRunner
{
    public static async ValueTask<T> RunAsync<T>(IJobActionJournal journal, JobActionRequest request,
        Func<CancellationToken, ValueTask<T>> effectAndObservation, Func<T, (string Code, string Digest)> evidence, CancellationToken token)
    {
        try
        {
            await journal.BeginJobActionAsync(request, token).ConfigureAwait(false);
            T observed;
            try { observed = await effectAndObservation(token).ConfigureAwait(false); }
            catch (NamedDestinationProbeRefusalException refusal) when (refusal.Matches(request))
            {
                // Publish only a fixed reason from the probe itself. The action remains pending.
                throw new TransferJournalException(refusal.EvidenceCode, refusal);
            }
            (string code, string digest) = evidence(observed);
            JobActionObservation confirmation = JobActionObservation.Confirm(request, code, digest);
            await journal.ConfirmJobActionAsync(request, confirmation, token).ConfigureAwait(false);
            return observed;
        }
        catch (OperationCanceledException) { throw; }
        catch (TransferJournalException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or DomainException or System.Data.Common.DbException)
        { throw new TransferJournalException("JOB_ACTION_REQUIRES_RECONCILIATION", exception); }
    }
    public static string PostconditionDigest(JobActionRequest request, string observed)
    { using JobAuditHash hash = new("SmartPhoneTransfer/JobActionPostcondition/v1"); hash.Add(request.Digest); hash.Add(observed); return hash.Finish(); }
}
