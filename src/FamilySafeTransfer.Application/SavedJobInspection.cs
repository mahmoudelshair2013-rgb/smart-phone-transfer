using System.Threading;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum SavedJobCatalogState { MissingJournal = 1, MissingSchema = 2, IncompleteSchema = 3, Available = 4 }
public enum SavedJobAvailability { LegacyMetadataOnly = 1, ContentMetadataPresent = 2, UnsupportedContentVersion = 3 }
/// <summary>Immutable definition only; never authenticates action history, effects or live endpoints.</summary>
public enum SavedManifestOrigin { Unproven = 0, WindowsAccountBound = 1 }

/// <summary>A selection hint from untrusted local metadata, not a recovery instruction.</summary>
public sealed record SavedJobReference
{
    public SavedJobReference(JobId jobId, string planDigest, string manifestDigest)
    {
        if (jobId.Value == Guid.Empty) throw new DomainException("A saved job selection needs an identity.");
        JobId = jobId; PlanDigest = Digest(planDigest); ManifestDigest = Digest(manifestDigest);
    }
    public JobId JobId { get; }
    public string PlanDigest { get; }
    public string ManifestDigest { get; }
    internal static string Digest(string value)
    {
        if (value is not { Length: 64 } || value.Any(static c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new DomainException("A saved job binding needs a canonical SHA-256 digest.");
        return value;
    }
}

public sealed record SavedJobCatalogEntry
{
    public SavedJobCatalogEntry(JobId jobId, string planDigest, int? contentSchemaVersion,
        string? manifestDigest, int? fileCount, long? totalBytes)
    {
        if (jobId.Value == Guid.Empty || contentSchemaVersion is < 1
            || fileCount is < 0 or > TransferManifest.MaximumEntries || totalBytes is < 0
            || (contentSchemaVersion is null) != (manifestDigest is null)
            || (contentSchemaVersion is null) != (fileCount is null)
            || (contentSchemaVersion is null) != (totalBytes is null))
            throw new DomainException("Invalid saved job catalog metadata.");
        JobId = jobId; PlanDigest = SavedJobReference.Digest(planDigest); ContentSchemaVersion = contentSchemaVersion;
        ManifestDigest = manifestDigest is null ? null : SavedJobReference.Digest(manifestDigest);
        FileCount = fileCount; TotalBytes = totalBytes;
    }
    public JobId JobId { get; }
    public string PlanDigest { get; }
    public int? ContentSchemaVersion { get; }
    public string? ManifestDigest { get; }
    public int? FileCount { get; }
    public long? TotalBytes { get; }
    public SavedJobAvailability Availability => ContentSchemaVersion is null ? SavedJobAvailability.LegacyMetadataOnly
        : ContentSchemaVersion == TransferManifest.CurrentSchemaVersion ? SavedJobAvailability.ContentMetadataPresent
        : SavedJobAvailability.UnsupportedContentVersion;
    public SavedJobReference? Reference => Availability == SavedJobAvailability.ContentMetadataPresent
        ? new(JobId, PlanDigest, ManifestDigest!) : null;
}

public sealed class SavedJobCatalog
{
    public const int MaximumPageSize = 256;
    public SavedJobCatalog(SavedJobCatalogState state, long totalJobs, IEnumerable<SavedJobCatalogEntry> entries, int pageSize)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (!Enum.IsDefined(state) || pageSize is < 1 or > MaximumPageSize || totalJobs < 0)
            throw new DomainException("Invalid saved job catalog bounds.");
        SavedJobCatalogEntry[] rows = entries.Take(pageSize + 1).ToArray();
        if (rows.Length > pageSize || rows.Any(static row => row is null)
            || rows.Select(static row => row.JobId).Distinct().Count() != rows.Length
            || (state == SavedJobCatalogState.Available ? rows.Length != Math.Min(totalJobs, pageSize) : rows.Length != 0)
            || (state is SavedJobCatalogState.MissingJournal or SavedJobCatalogState.MissingSchema && totalJobs != 0))
            throw new DomainException("Saved job catalog coverage is inconsistent.");
        State = state; TotalJobs = totalJobs; Entries = Array.AsReadOnly(rows); OmittedJobs = totalJobs - rows.Length;
    }
    public SavedJobCatalogState State { get; }
    public long TotalJobs { get; }
    public IReadOnlyList<SavedJobCatalogEntry> Entries { get; }
    public long OmittedJobs { get; }
    public bool MutationAuthorized => false;
}

/// <summary>Validated historical content bindings for review. Self-consistency is not authentication.</summary>
public sealed class SavedJobCandidate
{
    private SavedJobCandidate(TransferManifest manifest, string canonicalPlanJsonDigest, SavedManifestOrigin manifestOrigin)
    {
        if (!Enum.IsDefined(manifestOrigin)) throw new DomainException("Unknown saved manifest origin.");
        Manifest = manifest; CanonicalPlanJsonDigest = SavedJobReference.Digest(canonicalPlanJsonDigest);
        ManifestOrigin = manifestOrigin;
        Reference = new(manifest.Plan.JobId, manifest.Plan.Digest, manifest.Digest);
        // Bind fields omitted by the older metadata-plan digest, including every capability and device detail.
        using JobAuditHash hash = new("SmartPhoneTransfer/SavedJobReadOnlyReview/v2-manifest-origin");
        hash.Add(Reference.JobId.ToString()); hash.Add(Reference.PlanDigest); hash.Add(Reference.ManifestDigest);
        hash.Add(CanonicalPlanJsonDigest); hash.Add((int)ManifestOrigin); ReviewDigest = hash.Finish();
    }
    internal TransferManifest Manifest { get; }
    public SavedJobReference Reference { get; }
    public string CanonicalPlanJsonDigest { get; }
    public SavedManifestOrigin ManifestOrigin { get; }
    public string ReviewDigest { get; }
    public Endpoint Source => Manifest.Plan.Source;
    public Endpoint Destination => Manifest.Plan.Destination;
    public TransferDirection Direction => Manifest.Plan.Direction;
    public AndroidPublicationPolicy PublicationPolicy => Manifest.Plan.AndroidPublicationPolicy;
    public CapabilityProfile Capabilities => Manifest.Plan.Capabilities;
    public IReadOnlyList<TransferEntry> Entries => Manifest.Plan.Entries;
    public long TotalBytes => Manifest.Plan.TotalBytes;
    public bool MutationAuthorized => false;
    public bool Authenticated => false;
    public static SavedJobCandidate ForReview(TransferManifest manifest, string canonicalPlanJsonDigest,
        SavedManifestOrigin manifestOrigin = SavedManifestOrigin.Unproven)
    { ArgumentNullException.ThrowIfNull(manifest); return new(manifest, canonicalPlanJsonDigest, manifestOrigin); }
}

/// <summary>Explicit in-memory, single-use permission for inspection, never for replay or mutation.</summary>
public sealed class SavedJobInspectionApproval
{
    private int _used;
    private SavedJobInspectionApproval(SavedJobCandidate candidate, DateTimeOffset approvedUtc)
    { Candidate = candidate; ApprovedUtc = approvedUtc; ApprovalId = Guid.NewGuid(); }
    internal SavedJobCandidate Candidate { get; }
    public Guid ApprovalId { get; }
    public string ReviewDigest => Candidate.ReviewDigest;
    public DateTimeOffset ApprovedUtc { get; }
    public bool MutationAuthorized => false;

    // The caller must obtain these expected roots/session/policy independently from its current user review.
    // Passing fields copied out of the journal is not evidence that that review occurred.
    public static SavedJobInspectionApproval Approve(SavedJobCandidate candidate, Endpoint expectedSource,
        Endpoint expectedDestination, DeviceIdentity selectedDevice, CapabilityProfile expectedCapabilities,
        AndroidPublicationPolicy expectedPublicationPolicy, DateTimeOffset approvedUtc)
    {
        ValidateContext(candidate, expectedSource, expectedDestination, selectedDevice, expectedCapabilities, expectedPublicationPolicy);
        if (approvedUtc.Offset != TimeSpan.Zero || approvedUtc == default)
            throw new DomainException("Saved job inspection approval needs an explicit UTC time.");
        return new(candidate, approvedUtc);
    }

    public static void ValidateContext(SavedJobCandidate candidate, Endpoint expectedSource, Endpoint expectedDestination,
        DeviceIdentity selectedDevice, CapabilityProfile expectedCapabilities, AndroidPublicationPolicy expectedPublicationPolicy)
    {
        ArgumentNullException.ThrowIfNull(candidate); ArgumentNullException.ThrowIfNull(expectedSource);
        ArgumentNullException.ThrowIfNull(expectedDestination); ArgumentNullException.ThrowIfNull(selectedDevice);
        ArgumentNullException.ThrowIfNull(expectedCapabilities);
        if (candidate.Source != expectedSource || candidate.Destination != expectedDestination
            || candidate.Capabilities != expectedCapabilities || candidate.PublicationPolicy != expectedPublicationPolicy
            || selectedDevice != (candidate.Source.Device ?? candidate.Destination.Device))
            throw new DomainException("Saved job inspection needs the exact independently reviewed endpoints, session and policy.");
    }

    internal void Consume(DeviceIdentity selectedDevice, DateTimeOffset now)
    {
        RequireFresh(selectedDevice, now);
        if (Interlocked.CompareExchange(ref _used, 1, 0) != 0)
            throw new DomainException("Saved job inspection approval has already been consumed.");
    }

    internal void RequireFresh(DeviceIdentity selectedDevice, DateTimeOffset now)
    {
        if (selectedDevice != (Candidate.Source.Device ?? Candidate.Destination.Device)
            || now.Offset != TimeSpan.Zero || ApprovedUtc > now || now - ApprovedUtc > TimeSpan.FromMinutes(10))
            throw new DomainException("Saved job inspection approval is stale or bound to another device/session.");
    }
}

/// <summary>Loads metadata first; device/file reads are unreachable without an explicit fresh approval.</summary>
public sealed class SavedJobInspectionService
{
    private readonly IReadOnlySavedJobJournal _journal;
    private readonly ReadOnlyReconciliationService _reconciliation;
    private readonly TimeProvider _time;
    public SavedJobInspectionService(IReadOnlySavedJobJournal journal, IReadOnlyReconciliationProbe probe,
        IReadOnlySourceScopeInspector scopeInspector, TimeProvider? timeProvider = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _reconciliation = new(journal, probe, scopeInspector); _time = timeProvider ?? TimeProvider.System;
    }
    public ValueTask<SavedJobCatalog> ReadCatalogAsync(int pageSize, CancellationToken token) => _journal.ReadSavedJobCatalogAsync(pageSize, token);
    public ValueTask<SavedJobCandidate> LoadForReviewAsync(SavedJobReference selection, CancellationToken token) => _journal.ReadSavedJobCandidateAsync(selection, token);

    public async ValueTask<ReadOnlyReconciliationReport> InspectAsync(SavedJobInspectionApproval approval,
        DeviceIdentity selectedDevice, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval); ArgumentNullException.ThrowIfNull(selectedDevice);
        token.ThrowIfCancellationRequested(); approval.Consume(selectedDevice, _time.GetUtcNow());
        SavedJobCandidate current = await _journal.ReadSavedJobCandidateAsync(approval.Candidate.Reference, token).ConfigureAwait(false);
        if (current.Reference != approval.Candidate.Reference || current.ReviewDigest != approval.ReviewDigest)
            throw new TransferJournalException("SAVED_JOB_CHANGED_AFTER_REVIEW");
        token.ThrowIfCancellationRequested(); approval.RequireFresh(selectedDevice, _time.GetUtcNow());
        return await _reconciliation.InspectReviewedAsync(current.Manifest, current.ManifestOrigin, selectedDevice, token).ConfigureAwait(false);
    }
}
