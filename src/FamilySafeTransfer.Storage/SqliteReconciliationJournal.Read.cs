using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    private static async ValueTask<(TransferCheckpoint?, JournalIntent?)> ReadReconciliationCheckpointAsync(SqliteConnection connection,
        SqliteTransaction transaction, TransferManifest manifest, int index, CancellationToken token)
    {
        string item = StageCreationRequest.ItemIdFor(manifest, index);
        TransferCheckpoint checkpoint;
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT state,version,CASE WHEN length(CAST(active_intent_id AS BLOB))=32 THEN active_intent_id END,
                    active_intent_id IS NULL,CASE WHEN length(CAST(updated_utc AS BLOB))<=48 THEN updated_utc END
                FROM transfer_checkpoints WHERE job_id=$job AND item_id=$item;
                """;
            command.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString()); command.Parameters.AddWithValue("$item", item);
            await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await read.ReadAsync(token).ConfigureAwait(false)) return (null, null);
            if ((!read.GetBoolean(3) && read.IsDBNull(2)) || read.IsDBNull(4)) throw new TransferJournalException("RECONCILIATION_CHECKPOINT_INVALID");
            checkpoint = new(manifest.Plan.JobId, item, ReadState(read.GetInt32(0)), read.GetInt64(1),
                PublicationEvidenceJson.ParseTimestamp(read.GetString(4)), read.GetBoolean(3) ? null : Guid.ParseExact(read.GetString(2), "N"));
        }
        if (checkpoint.ActiveIntentId is not { } active) return (checkpoint, null);
        await using SqliteCommand intent = connection.CreateCommand(); intent.Transaction = transaction;
        intent.CommandText = """
            SELECT job_id=$job COLLATE BINARY AND item_id=$item COLLATE BINARY,from_state,target_state,
                CASE WHEN length(CAST(recorded_utc AS BLOB))<=48 THEN recorded_utc END,
                (SELECT count(*) FROM journal_outcomes WHERE intent_id=$intent)
            FROM journal_intents WHERE intent_id=$intent;
            """;
        intent.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString()); intent.Parameters.AddWithValue("$item", item);
        intent.Parameters.AddWithValue("$intent", active.ToString("N"));
        await using SqliteDataReader row = await intent.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await row.ReadAsync(token).ConfigureAwait(false) || row.GetInt32(0) != 1 || row.IsDBNull(3) || row.GetInt64(4) != 0)
            throw new TransferJournalException("RECONCILIATION_PENDING_INTENT_INVALID");
        return (checkpoint, new(active, manifest.Plan.JobId, item, ReadState(row.GetInt32(1)), ReadState(row.GetInt32(2)),
            PublicationEvidenceJson.ParseTimestamp(row.GetString(3))));
    }

    private static async ValueTask<JobAuditPipelineCounts> ReadReconciliationCountsAsync(SqliteConnection connection,
        SqliteTransaction transaction, JobId job, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT (SELECT count(*) FROM transfer_checkpoints WHERE job_id=$job),
                (SELECT count(*) FROM journal_intents i LEFT JOIN journal_outcomes o ON i.intent_id=o.intent_id WHERE i.job_id=$job AND o.intent_id IS NULL),
                (SELECT count(*) FROM transfer_stages WHERE job_id=$job),
                (SELECT count(*) FROM transfer_stage_creations_v1 WHERE job_id=$job),
                (SELECT count(*) FROM transfer_publications_v1 WHERE job_id=$job),
                (SELECT count(*) FROM transfer_publication_results_v1 WHERE job_id=$job),
                (SELECT count(*) FROM transfer_publication_readbacks_v1 WHERE job_id=$job);
            """;
        command.Parameters.AddWithValue("$job", job.ToString());
        await using SqliteDataReader row = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await row.ReadAsync(token).ConfigureAwait(false)) throw new TransferJournalException("RECONCILIATION_COUNTS_UNAVAILABLE");
        return new(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), row.GetInt64(6));
    }
}
