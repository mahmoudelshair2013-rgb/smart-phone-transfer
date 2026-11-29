using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum ReconciliationJournalState { MissingJournal = 1, MissingJob = 2, LegacyMetadataOnly = 3, IncompleteSchema = 4, ContentBound = 5 }

public sealed record ReconciliationFileLedger(int EntryIndex, TransferCheckpoint? Checkpoint,
    JournalIntent? PendingIntent, StageCreationObservation? Creation, PublicationObservation? Publication);

/// <summary>A consistent historical ledger observation, never a copy/resume/cleanup instruction.</summary>
public sealed class ReconciliationSnapshot
{
    private ReconciliationSnapshot(TransferPlan plan, ReconciliationJournalState state, TransferManifest? manifest,
        IReadOnlyList<ReconciliationFileLedger> files, JobAuditObservation? audit, JobAuditPipelineCounts? counts,
        JobActionScopeObservation? actions, SavedManifestOrigin manifestOrigin)
    {
        Plan = plan; State = state; Manifest = manifest; Files = files; Audit = audit; Counts = counts; Actions = actions;
        ManifestOrigin = manifestOrigin;
        using JobAuditHash hash = new("SmartPhoneTransfer/ReadOnlyReconciliationSnapshot/v3-manifest-origin");
        hash.Add(plan.JobId.ToString()); hash.Add(plan.Digest); hash.Add((int)state); hash.Add(manifest?.Digest ?? string.Empty);
        hash.Add((int)ManifestOrigin);
        hash.Add(audit is not null);
        if (audit is not null)
        {
            hash.Add(audit.AuditId.ToString("N")); hash.Add(audit.Revision); hash.Add(audit.IntentDigest);
            hash.Add(audit.StartedUtc.ToString("O")); hash.Add(audit.Report?.Digest ?? string.Empty);
            hash.Add(audit.Conclusion?.Digest ?? string.Empty);
            hash.Add(audit.ActionEvidenceRequired);
        }
        hash.Add(actions?.Digest ?? string.Empty);
        hash.Add(counts is not null);
        if (counts is not null)
            foreach (long count in new[] { counts.Checkpoints, counts.UnresolvedIntents, counts.Stages, counts.Creations,
                counts.Publications, counts.Results, counts.Readbacks }) hash.Add(count);
        foreach (ReconciliationFileLedger file in files.OrderBy(file => plan.Entries[file.EntryIndex].DestinationRelativePath.ComparisonKey, StringComparer.Ordinal))
        {
            hash.Add(plan.Entries[file.EntryIndex].DestinationRelativePath.ComparisonKey);
            hash.Add(file.Checkpoint is not null);
            if (file.Checkpoint is { } checkpoint)
            {
                hash.Add((int)checkpoint.State); hash.Add(checkpoint.Version); hash.Add(checkpoint.UpdatedUtc.ToString("O"));
                hash.Add(checkpoint.ActiveIntentId?.ToString("N") ?? string.Empty);
            }
            if (file.PendingIntent is { } pending)
            { hash.Add((int)pending.FromState); hash.Add((int)pending.TargetState); hash.Add(pending.RecordedUtc.ToString("O")); }
            hash.Add(file.Creation is not null);
            if (file.Creation is { } creation)
            {
                hash.Add(creation.Stage.OpaquePath); hash.Add(creation.Stage.OwnershipToken); hash.Add((int)creation.State);
                hash.Add(creation.IntentRecordedUtc.ToString("O")); hash.Add(creation.CreationConfirmedUtc?.ToString("O") ?? string.Empty);
            }
            hash.Add(file.Publication is not null);
            if (file.Publication is { } publication)
            {
                hash.Add(publication.IntentDigest); hash.Add(publication.IntentRecordedUtc.ToString("O"));
                hash.Add(publication.Result is not null);
                if (publication.Result is { } result)
                { hash.Add((int)result.Outcome); hash.Add(result.EvidenceCode); hash.Add(result.RecordedUtc.ToString("O")); }
                hash.Add(publication.Readback?.Digest ?? string.Empty);
                hash.Add(publication.Readback?.RecordedUtc.ToString("O") ?? string.Empty);
            }
        }
        Digest = hash.Finish();
    }

    public TransferPlan Plan { get; }
    public ReconciliationJournalState State { get; }
    public TransferManifest? Manifest { get; }
    public SavedManifestOrigin ManifestOrigin { get; }
    public IReadOnlyList<ReconciliationFileLedger> Files { get; }
    public JobAuditObservation? Audit { get; }
    public JobAuditPipelineCounts? Counts { get; }
    public JobActionScopeObservation? Actions { get; }
    public string Digest { get; }

    public static ReconciliationSnapshot Unavailable(TransferPlan plan, ReconciliationJournalState state)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!Enum.IsDefined(state) || state == ReconciliationJournalState.ContentBound) throw new DomainException("Unknown unavailable journal state.");
        return new(plan, state, null, Array.Empty<ReconciliationFileLedger>(), null, null, null, SavedManifestOrigin.Unproven);
    }

    public static ReconciliationSnapshot FromContent(TransferManifest manifest, IEnumerable<ReconciliationFileLedger> observations,
        JobAuditObservation? audit, JobAuditPipelineCounts counts, JobActionScopeObservation? actions = null,
        SavedManifestOrigin manifestOrigin = SavedManifestOrigin.Unproven)
    {
        ArgumentNullException.ThrowIfNull(manifest); ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(observations);
        if (!Enum.IsDefined(manifestOrigin)) throw new DomainException("Unknown reconciliation manifest origin.");
        Dictionary<int, ReconciliationFileLedger> files = [];
        HashSet<string> stages = new(manifest.Plan.Destination.Kind == EndpointKind.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (ReconciliationFileLedger file in observations)
        {
            if ((uint)file.EntryIndex >= (uint)manifest.Plan.Entries.Count || manifest.Plan.Entries[file.EntryIndex].Kind != TransferEntryKind.File
                || !files.TryAdd(file.EntryIndex, file)) throw new DomainException("Reconciliation file coverage is ambiguous.");
            ValidateFile(manifest, file);
            if (file.Creation is not null && !stages.Add(file.Creation.Stage.OpaquePath)) throw new DomainException("A stage was attributed to multiple items.");
        }
        if (files.Count != manifest.SourceEvidence.Count || counts.Checkpoints != files.Values.Count(file => file.Checkpoint is not null)
            || counts.UnresolvedIntents != files.Values.Count(file => file.PendingIntent is not null)
            || counts.Stages != files.Values.Count(file => file.Creation?.State == StageCreationState.CreationConfirmed)
            || counts.Creations != files.Values.Count(file => file.Creation is not null)
            || counts.Publications != files.Values.Count(file => file.Publication is not null)
            || counts.Results != files.Values.Count(file => file.Publication?.Result is not null)
            || counts.Readbacks != files.Values.Count(file => file.Publication?.Readback is not null))
            throw new TransferJournalException("RECONCILIATION_LEDGER_COVERAGE_MISMATCH");
        if (audit is not null && (audit.ManifestDigest != manifest.Digest || audit.AuditId == Guid.Empty || audit.Revision <= 0))
            throw new DomainException("Reconciliation audit identity differs from the manifest.");
        if (actions is not null && (actions.ManifestDigest != manifest.Digest || audit is null || actions.AuditId != audit.AuditId
            || actions.AuditConclusionDigest != audit.Conclusion?.Digest)) throw new DomainException("Reconciliation actions differ from the audit.");
        if (audit is { ActionEvidenceRequired: true, Conclusion: not null } && actions is null)
            throw new TransferJournalException("RECONCILIATION_REQUIRED_ACTIONS_MISSING");
        return new(manifest.Plan, ReconciliationJournalState.ContentBound, manifest, Array.AsReadOnly(files.Values.ToArray()), audit, counts, actions, manifestOrigin);
    }

    private static void ValidateFile(TransferManifest manifest, ReconciliationFileLedger file)
    {
        string item = StageCreationRequest.ItemIdFor(manifest, file.EntryIndex);
        if (file.Checkpoint is { } checkpoint && (checkpoint.JobId != manifest.Plan.JobId || checkpoint.ItemId != item
            || !Enum.IsDefined(checkpoint.State) || checkpoint.Version < 0 || checkpoint.UpdatedUtc.Offset != TimeSpan.Zero
            || (checkpoint.Version == 0 && checkpoint.ActiveIntentId is null))) throw new DomainException("Invalid reconciliation checkpoint.");
        if ((file.Checkpoint?.ActiveIntentId is not null) != (file.PendingIntent is not null)) throw new DomainException("Pending reconciliation intent is missing.");
        if (file.PendingIntent is { } pending)
        {
            if (pending.IntentId == Guid.Empty || pending.IntentId != file.Checkpoint?.ActiveIntentId || pending.JobId != manifest.Plan.JobId
                || pending.ItemId != item || pending.FromState != file.Checkpoint?.State || pending.RecordedUtc.Offset != TimeSpan.Zero)
                throw new DomainException("Reconciliation intent is not bound to its checkpoint.");
            TransferItemStateMachine.EnsureTransition(pending.FromState, pending.TargetState);
        }
        if (file.Creation is { } creation)
        {
            if (file.Checkpoint is null) throw new DomainException("A creation record has no item checkpoint.");
            StageCreationRequest.ValidateObservation(manifest, file.EntryIndex, creation.Stage);
            if (creation.ItemId != item || creation.ManifestDigest != manifest.Digest || creation.SourcePath != manifest.Plan.Entries[file.EntryIndex].SourcePath
                || creation.ApprovedFinalPath != StageCreationRequest.FinalPathFor(manifest, file.EntryIndex) || !Enum.IsDefined(creation.State)
                || (creation.State == StageCreationState.CreationConfirmed) != (creation.CreationConfirmedUtc is not null))
                throw new DomainException("Reconciliation stage binding differs from the manifest.");
        }
        if (file.Publication is { } publication)
        {
            if (file.Creation?.State != StageCreationState.CreationConfirmed || publication.Stage != file.Creation.Stage
                || publication.ItemId != item || publication.ManifestDigest != manifest.Digest
                || publication.ApprovedFinalPath != StageCreationRequest.FinalPathFor(manifest, file.EntryIndex)
                || PublicationEvidence.IntentDigest(manifest, file.EntryIndex, publication.Stage, publication.SourceBefore,
                    publication.Staged, publication.SourceAfter) != publication.IntentDigest) throw new DomainException("Invalid reconciliation publication binding.");
            if (publication.Result is { } result) PublicationEvidence.ValidateCommitResult(new(result.Outcome, result.EvidenceCode));
            if (publication.Readback is { } readback && (publication.Result?.Outcome != CommitOutcome.Published
                || PublicationEvidence.ReadbackDigest(publication.IntentDigest, readback.SourceAtFinal, readback.FinalDestination) != readback.Digest
                || readback.MatchesExpected != (PublicationEvidence.Matches(publication.SourceBefore, readback.SourceAtFinal)
                    && PublicationEvidence.Matches(publication.SourceBefore, readback.FinalDestination))))
                throw new DomainException("Invalid reconciliation publication readback.");
        }
    }
}
