using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Presentation projection. The storage reader must have independently witnessed the guarded snapshot.</summary>
public static class BatchReportHistory
{
    public static BatchTransferReport? Project(SavedJobReference selection, ReconciliationSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.State != ReconciliationJournalState.ContentBound || snapshot.Manifest is not { } manifest
            || manifest.Digest != selection.ManifestDigest || snapshot.Plan.JobId != selection.JobId
            || snapshot.ManifestOrigin != SavedManifestOrigin.WindowsAccountBound || snapshot.Plan.Digest != selection.PlanDigest)
            throw new TransferJournalException("BATCH_REPORT_HISTORY_SELECTION_CHANGED");
        if (snapshot.Audit?.Conclusion is not { } conclusion) return null;
        if (snapshot.Audit is not { ActionEvidenceRequired: true, Report: { } audit } || snapshot.Actions is null || snapshot.Counts is null)
            throw new TransferJournalException("BATCH_REPORT_HISTORY_COMPLETE_EVIDENCE_REQUIRED");

        IReadOnlyList<TransferEntry> entries = manifest.Plan.Entries;
        Dictionary<int, ReconciliationFileLedger> files = snapshot.Files.ToDictionary(static file => file.EntryIndex);
        List<JobAuditPipelineItem> pipeline = new(files.Count);
        BatchReportEntry[] rows = new BatchReportEntry[entries.Count];
        int copied = 0, existing = 0, directories = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            TransferEntry entry = entries[i];
            string key = entry.DestinationRelativePath.ComparisonKey;
            JobAuditEntry observation = audit.Entries[key];
            BatchReportEntryOutcome outcome;
            string? method = null;
            FileEvidence? checkedEvidence = null;
            if (entry.Kind == TransferEntryKind.Directory)
            {
                outcome = BatchReportBuilder.FinalMismatch(BatchReportEntryOutcome.DirectoryPrepared, observation.Status);
                if (outcome == BatchReportEntryOutcome.DirectoryPrepared) directories++;
            }
            else
            {
                ReconciliationFileLedger ledger = files[i];
                TransferCheckpoint? checkpoint = ledger.Checkpoint;
                PublicationObservation? publication = checkpoint?.State == TransferItemState.Verified ? ledger.Publication : null;
                bool publishedAndRead = publication is { Result.Outcome: CommitOutcome.Published, Readback.MatchesExpected: true };
                pipeline.Add(new(key, checkpoint?.State, checkpoint?.Version ?? 0, checkpoint?.ActiveIntentId,
                    checkpoint?.UpdatedUtc, publication?.IntentDigest, publication?.Readback?.Digest, publishedAndRead));
                outcome = BatchReportBuilder.FileOutcome(checkpoint?.State);
                if (outcome is BatchReportEntryOutcome.CopiedAndChecked or BatchReportEntryOutcome.ExistingAndChecked)
                {
                    if (checkpoint is not { Version: > 0, ActiveIntentId: null }) outcome = BatchReportEntryOutcome.Incomplete;
                    else if (outcome == BatchReportEntryOutcome.CopiedAndChecked && !publishedAndRead) outcome = BatchReportEntryOutcome.Incomplete;
                    outcome = BatchReportBuilder.FinalMismatch(outcome, observation.Status);
                }
                if (outcome is BatchReportEntryOutcome.CopiedAndChecked or BatchReportEntryOutcome.ExistingAndChecked)
                {
                    checkedEvidence = observation.Files[1];
                    if (outcome == BatchReportEntryOutcome.CopiedAndChecked)
                    {
                        copied++;
                        method = manifest.Plan.Direction == TransferDirection.AndroidToWindows ? "WindowsNoReplace" : manifest.Plan.AndroidPublicationPolicy.ToString();
                    }
                    else { existing++; method = "ExistingReadback"; }
                }
            }
            rows[i] = new(i + 1, entry.Kind, entry.SourcePath, entry.DestinationRelativePath.Value, entry.Length, outcome,
                null, checkedEvidence?.Length, checkedEvidence?.Digest.Value, method, observation.Status);
        }
        if (JobAuditConclusion.Calculate(conclusion.AuditId, audit, pipeline, snapshot.Counts, conclusion.CompletedUtc) != conclusion
            || copied != conclusion.CopiedFiles || existing != conclusion.ExistingFiles || directories != conclusion.MatchedDirectories)
            throw new TransferJournalException("BATCH_REPORT_HISTORY_EVIDENCE_NOT_RECONCILED");
        // Historical audit rows cannot establish timing, byte counters, or the current contents of either endpoint.
        return new(manifest, conclusion.Outcome, conclusion.EvidenceCode, conclusion, null, null, audit.Scope, null, rows, historical: true);
    }
}
