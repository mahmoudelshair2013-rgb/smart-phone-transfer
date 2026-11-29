using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    public async ValueTask<ReconciliationSnapshot> ReadReconciliationSnapshotAsync(TransferPlan expectedPlan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedPlan); ThrowIfDisposed(); cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using GuardedJournalReadConnection? guarded = await OpenSavedJobReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            if (guarded is null) return ReconciliationSnapshot.Unavailable(expectedPlan, ReconciliationJournalState.MissingJournal);
            SqliteConnection connection = guarded.Connection;
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            HashSet<string> tables = await ReadJournalTablesAsync(connection, transaction, JournalReadPurpose.Reconciliation, cancellationToken).ConfigureAwait(false);
            if (!tables.Contains("transfer_plans")) return ReconciliationSnapshot.Unavailable(expectedPlan, ReconciliationJournalState.IncompleteSchema);
            string planJson = SerializePlan(expectedPlan);
            if (!await HasMatchingStoredPlanAsync(connection, transaction, expectedPlan, planJson, cancellationToken).ConfigureAwait(false))
                return ReconciliationSnapshot.Unavailable(expectedPlan, ReconciliationJournalState.MissingJob);
            int contentTables = new[] { "transfer_content_manifests_v1", "transfer_source_evidence_v1" }.Count(tables.Contains);
            if (contentTables < 2) return ReconciliationSnapshot.Unavailable(expectedPlan,
                contentTables == 0 ? ReconciliationJournalState.LegacyMetadataOnly : ReconciliationJournalState.IncompleteSchema);
            TransferManifest? manifest = await ReadContentCoreAsync(connection, transaction, expectedPlan, planJson, cancellationToken).ConfigureAwait(false);
            if (manifest is null)
            {
                await using SqliteCommand orphan = connection.CreateCommand();
                orphan.Transaction = transaction; orphan.CommandText = "SELECT count(*) FROM transfer_source_evidence_v1 WHERE job_id=$job;";
                orphan.Parameters.AddWithValue("$job", expectedPlan.JobId.ToString());
                if ((long)(await orphan.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! != 0)
                    throw new TransferJournalException("RECONCILIATION_ANCHORS_WITHOUT_MANIFEST");
                return ReconciliationSnapshot.Unavailable(expectedPlan, ReconciliationJournalState.LegacyMetadataOnly);
            }
            SavedManifestOrigin origin = guarded.PathLease.ReadManifestOrigin(manifest, HashCanonicalPlan(planJson));
            string[] required = ["journal_intents", "journal_outcomes", "transfer_checkpoints", "transfer_stages", "transfer_stage_creations_v1",
                "transfer_publications_v1", "transfer_publication_results_v1", "transfer_publication_readbacks_v1", "transfer_job_audits_v1",
                "transfer_job_audit_heads_v1", "transfer_job_audit_entries_v1", "transfer_job_audit_results_v1"];
            if (required.Any(table => !tables.Contains(table))) return ReconciliationSnapshot.Unavailable(expectedPlan, ReconciliationJournalState.IncompleteSchema);
            JobAuditObservation? audit = await ReadJobAuditCoreAsync(connection, transaction, new(manifest), cancellationToken).ConfigureAwait(false);
            if (_requireIndependentAuditWitness && audit?.Conclusion is null)
                guarded.PathLease.RequireAuditWitness(manifest, audit, null, cancellationToken);
            ReconciliationSnapshot snapshot = await ReadContentReconciliationAsync(connection, transaction, manifest, audit, origin, cancellationToken).ConfigureAwait(false);
            if (_requireIndependentAuditWitness && audit?.Conclusion is not null)
                guarded.PathLease.RequireAuditWitness(manifest, audit, snapshot.Digest, cancellationToken);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return snapshot;
        }
        catch (TransferJournalException) { throw; }
        catch (SqliteException exception) { throw new TransferJournalException("RECONCILIATION_READ_STORAGE_FAILED", exception); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("RECONCILIATION_JOURNAL_UNREADABLE", exception); }
        catch (Exception exception) when (IsInvalidManifestData(exception))
        { throw new TransferJournalException("RECONCILIATION_INVALID_EVIDENCE", exception); }
    }

    // The result sealer and the guarded reader use the same semantic digest, including the
    // latest audit, exact mapped-item evidence, action observations and their coverage counts.
    private static async ValueTask<ReconciliationSnapshot> ReadContentReconciliationAsync(SqliteConnection connection,
        SqliteTransaction transaction, TransferManifest manifest, JobAuditObservation? audit, SavedManifestOrigin origin, CancellationToken token)
    {
        List<ReconciliationFileLedger> files = [];
        for (int index = 0; index < manifest.Plan.Entries.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (manifest.Plan.Entries[index].Kind != TransferEntryKind.File) continue;
            (TransferCheckpoint? checkpoint, JournalIntent? pending) = await ReadReconciliationCheckpointAsync(connection, transaction, manifest, index, token).ConfigureAwait(false);
            StageCreationObservation? creation = await ReadStageCreationCoreAsync(connection, transaction, manifest, index, token).ConfigureAwait(false);
            PublicationObservation? publication = await ReadPublicationCoreAsync(connection, transaction, manifest, index, token).ConfigureAwait(false);
            files.Add(new(index, checkpoint, pending, creation, publication));
        }
        JobAuditPipelineCounts counts = await ReadReconciliationCountsAsync(connection, transaction, manifest.Plan.JobId, token).ConfigureAwait(false);
        JobActionScopeObservation? actions = await ReadJobActionScopeCoreAsync(connection, transaction, manifest, token).ConfigureAwait(false);
        return ReconciliationSnapshot.FromContent(manifest, files, audit, counts, actions, origin);
    }
}
