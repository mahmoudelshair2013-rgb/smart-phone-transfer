using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum ReconciliationRole { Source = 1, Stage = 2, Final = 3 }
public enum ReconciliationObjectKind { Missing = 1, File = 2, Directory = 3, Unsupported = 4, Unreadable = 5 }
public enum ReconciledContentState { Missing = 1, MatchesAnchor = 2, DiffersFromAnchor = 3, DirectoryPresent = 4, WrongType = 5, Unsupported = 6, Unreadable = 7 }

/// <summary>Only an exact immutable plan mapping or its bound stage; never an arbitrary path API.</summary>
public sealed class ReconciliationTarget
{
    private ReconciliationTarget(TransferManifest manifest, int index, ReconciliationRole role, StageCreationObservation? creation)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if ((uint)index >= (uint)manifest.Plan.Entries.Count || !Enum.IsDefined(role)) throw new DomainException("Unknown reconciliation target.");
        Manifest = manifest; EntryIndex = index; Role = role;
        TransferEntry entry = manifest.Plan.Entries[index];
        Endpoint = role == ReconciliationRole.Source ? manifest.Plan.Source : manifest.Plan.Destination;
        ExpectedKind = entry.Kind;
        if (role == ReconciliationRole.Stage)
        {
            if (creation is null || creation.ManifestDigest != manifest.Digest || creation.ItemId != StageCreationRequest.ItemIdFor(manifest, index)
                || creation.SourcePath != entry.SourcePath || creation.ApprovedFinalPath != StageCreationRequest.FinalPathFor(manifest, index)
                || !Enum.IsDefined(creation.State)) throw new DomainException("Stage inspection requires exact historical item binding.");
            StageCreationRequest.ValidateObservation(manifest, index, creation.Stage);
            Path = creation.Stage.OpaquePath;
        }
        else
        {
            if (creation is not null) throw new DomainException("A source/final inspection cannot substitute a stage.");
            Path = role == ReconciliationRole.Source ? entry.SourcePath : Endpoint.Kind == EndpointKind.Android
                ? CanonicalAndroidPath.Parse(Endpoint.Root.TrimEnd('/') + '/' + entry.DestinationRelativePath.Value.Replace('\\', '/')).Canonical
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(Endpoint.Root, entry.DestinationRelativePath.Value));
        }
        if (Endpoint.Kind == EndpointKind.Windows && (!System.IO.Path.IsPathFullyQualified(Path) || Path.StartsWith("\\\\", StringComparison.Ordinal)
            || Path.Any(char.IsControl) || !Path.StartsWith(Endpoint.Root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))) throw new DomainException("Reconciliation target escaped the local Windows root.");
        if (Endpoint.Kind == EndpointKind.Android && !CanonicalAndroidPath.Parse(Endpoint.Root).Contains(CanonicalAndroidPath.Parse(Path)))
            throw new DomainException("Reconciliation target escaped the Android root.");
        using JobAuditHash hash = new("SmartPhoneTransfer/ReconciliationTarget/v1");
        hash.Add(manifest.Digest); hash.Add(entry.DestinationRelativePath.ComparisonKey); hash.Add((int)role); hash.Add(Path);
        Digest = hash.Finish();
    }

    public TransferManifest Manifest { get; }
    public int EntryIndex { get; }
    public ReconciliationRole Role { get; }
    public Endpoint Endpoint { get; }
    public TransferEntryKind ExpectedKind { get; }
    public string Path { get; }
    public string Digest { get; }
    public static ReconciliationTarget Create(TransferManifest manifest, int index, ReconciliationRole role, StageCreationObservation? creation = null) =>
        new(manifest, index, role, creation);
}

public sealed class ReconciliationObservation
{
    private ReconciliationObservation(ReconciliationTarget target, ReconciliationObjectKind kind, FileEvidence? file,
        FileObjectIdentityEvidence? identity, FileNamespaceEvidence? namespaceEvidence)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enum.IsDefined(kind) || (kind == ReconciliationObjectKind.File) != (file is not null))
            throw new DomainException("Invalid reconciliation observation shape.");
        if (file is not null)
        {
            PublicationEvidence.ValidateFile(file);
            identity ??= FileObjectIdentityEvidence.Unavailable(target, file, target.Endpoint.Kind == EndpointKind.Android
                ? "ANDROID_HANDLE_IDENTITY_NOT_AVAILABLE" : "WINDOWS_HANDLE_IDENTITY_NOT_CAPTURED");
            if (!identity.Matches(target, file)) throw new DomainException("Object identity differs from its exact target/content observation.");
            namespaceEvidence ??= FileNamespaceEvidence.Unavailable(target, file, target.Endpoint.Kind == EndpointKind.Android
                ? "ANDROID_NAMESPACE_PROTECTION_NOT_AVAILABLE" : "WINDOWS_NAMESPACE_PROTECTION_NOT_CAPTURED");
            if (!namespaceEvidence.Matches(target, file)) throw new DomainException("Namespace evidence differs from its exact target/content observation.");
        }
        else if (identity is not null || namespaceEvidence is not null) throw new DomainException("An unobserved file cannot claim identity or namespace protection.");
        TargetDigest = target.Digest; Kind = kind; File = file; Identity = identity; Namespace = namespaceEvidence; ObservedUtc = DateTimeOffset.UtcNow;
    }
    public string TargetDigest { get; }
    public ReconciliationObjectKind Kind { get; }
    public FileEvidence? File { get; }
    public FileObjectIdentityEvidence? Identity { get; }
    public FileNamespaceEvidence? Namespace { get; }
    public DateTimeOffset ObservedUtc { get; }
    public static ReconciliationObservation Capture(ReconciliationTarget target, ReconciliationObjectKind kind, FileEvidence? file = null,
        FileObjectIdentityEvidence? identity = null, FileNamespaceEvidence? namespaceEvidence = null) => new(target, kind, file, identity, namespaceEvidence);
}

public sealed record ReconciledObject(string Path, ReconciliationRole Role, ReconciliationObservation Observation, ReconciledContentState ContentState);

public sealed record ReconciledEntry(string MappingKey, TransferEntryKind Kind, ReconciledObject Source, ReconciledObject Final,
    ReconciledObject? Stage, TransferItemState? CheckpointState, bool HasUnresolvedCheckpointIntent,
    StageCreationState? CreationState, CommitOutcome? PublicationOutcome, bool PublicationIntentWithoutOutcome,
    bool PublicationReadbackMissing, bool BothStageAndFinalPresent, bool FinalPresentWithoutPublishedResult);

public enum ReadOnlyReconciliationStatus { ObservationsCompleted = 1, Incomplete = 2, JournalUnavailable = 3 }

/// <summary>Inspection observations, deliberately no JobOutcome/Verified or executable recovery request.</summary>
public sealed class ReadOnlyReconciliationReport
{
    internal ReadOnlyReconciliationReport(ReconciliationSnapshot before, ReconciliationSnapshot? after,
        IEnumerable<ReconciledEntry> entries, DateTimeOffset started, SourceScopeInspection? scopeBefore, SourceScopeInspection? scopeAfter,
        NativeProbeArtifactInspection? nativeArtifacts)
    {
        InspectionId = Guid.NewGuid(); JobId = before.Plan.JobId; PlanDigest = before.Plan.Digest;
        ManifestDigest = before.Manifest?.Digest; JournalState = before.State; LedgerBeforeDigest = before.Digest;
        HistoricalAuditId = before.Audit?.AuditId; HistoricalAuditConclusion = before.Audit?.Conclusion;
        HistoricalAuditIncomplete = before.Audit is not null && before.Audit.Conclusion is null;
        HistoricalActions = before.Actions;
        HistoricalActionEvidenceRequired = before.Audit?.ActionEvidenceRequired == true;
        JobActionObservation? nativeAction = before.Actions?.Actions.SingleOrDefault(static row => row.Kind == JobActionKind.NamedProbePreflight);
        if (nativeAction is null ? nativeArtifacts is not null : before.Manifest is null || nativeArtifacts?.TargetDigest
            != NativeProbeArtifactTarget.ForInspection(before.Manifest, nativeAction).Digest)
            throw new DomainException("Native probe observations differ from the historical action scope.");
        NativeProbeArtifacts = nativeArtifacts;
        NativeProbeCoverage = before.Plan.Destination.Kind != EndpointKind.Android ? NativeProbeArtifactCoverage.NotApplicable
            : nativeAction is null ? NativeProbeArtifactCoverage.NoExactNamesRecorded : NativeProbeArtifactCoverage.ExactNamesRecorded;
        LedgerAfterDigest = after?.Digest; Entries = Array.AsReadOnly(entries.ToArray());
        LedgerStable = after is not null && before.Digest == after.Digest;
        SourceScopeBefore = scopeBefore; SourceScopeAfter = scopeAfter;
        int observedFiles = 0, handleBound = 0, unavailable = 0, namespaceProtected = 0, androidDescriptors = 0;
        foreach (ReconciledEntry entry in Entries)
        {
            Count(entry.Source); Count(entry.Final); if (entry.Stage is not null) Count(entry.Stage);
        }
        IdentityObservations = new(observedFiles, handleBound, unavailable, androidDescriptors);
        NamespaceObservations = new(observedFiles, namespaceProtected, observedFiles - namespaceProtected);
        Status = before.State != ReconciliationJournalState.ContentBound ? ReadOnlyReconciliationStatus.JournalUnavailable
            : LedgerStable && SourceScopeStable && (nativeAction is null || nativeArtifacts!.Complete)
                && Entries.Count == before.Plan.Entries.Count && Entries.All(entry => Readable(entry.Source) && Readable(entry.Final)
                && (entry.Stage is null || Readable(entry.Stage))) ? ReadOnlyReconciliationStatus.ObservationsCompleted : ReadOnlyReconciliationStatus.Incomplete;
        StartedUtc = started; CompletedUtc = DateTimeOffset.UtcNow;
        void Count(ReconciledObject item)
        {
            if (item.Observation.Kind != ReconciliationObjectKind.File) return;
            observedFiles++;
            if (item.Observation.Identity?.State == FileObjectIdentityState.WindowsHandleBoundRead) handleBound++;
            else if (item.Observation.Identity?.State == FileObjectIdentityState.AndroidDescriptorBoundRead) androidDescriptors++;
            else unavailable++;
            if (item.Observation.Namespace?.State == FileNamespaceProtectionState.WindowsAncestorHandlesReadWindow) namespaceProtected++;
        }
    }
    private static bool Readable(ReconciledObject item) => item.ContentState is not (ReconciledContentState.Unreadable or ReconciledContentState.Unsupported);
    public Guid InspectionId { get; }
    public JobId JobId { get; }
    public string PlanDigest { get; }
    public string? ManifestDigest { get; }
    public ReconciliationJournalState JournalState { get; }
    public Guid? HistoricalAuditId { get; }
    public JobAuditConclusion? HistoricalAuditConclusion { get; }
    public bool HistoricalAuditIncomplete { get; }
    public JobActionScopeObservation? HistoricalActions { get; }
    public bool HistoricalActionEvidenceRequired { get; }
    public NativeProbeArtifactInspection? NativeProbeArtifacts { get; }
    public NativeProbeArtifactCoverage NativeProbeCoverage { get; }
    public string LedgerBeforeDigest { get; }
    public string? LedgerAfterDigest { get; }
    public bool LedgerStable { get; }
    public ReadOnlyReconciliationStatus Status { get; }
    public IReadOnlyList<ReconciledEntry> Entries { get; }
    public DateTimeOffset StartedUtc { get; }
    public DateTimeOffset CompletedUtc { get; }
    public bool MutationAuthorized => false;
    public bool StableObjectIdentityProven => false;
    public FileIdentityObservationCounts IdentityObservations { get; }
    public FileNamespaceObservationCounts NamespaceObservations { get; }
    public SourceScopeInspection? SourceScopeBefore { get; }
    public SourceScopeInspection? SourceScopeAfter { get; }
    public bool SourceScopeReenumerated => SourceScopeBefore is { Complete: true } && SourceScopeAfter is { Complete: true };
    public bool SourceScopeStable => SourceScopeReenumerated && SourceScopeBefore!.ObservedScopeDigest == SourceScopeAfter!.ObservedScopeDigest;
    public bool SourceScopeMatchesPlan => SourceScopeReenumerated && SourceScopeBefore!.Exact && SourceScopeAfter!.Exact;
}
