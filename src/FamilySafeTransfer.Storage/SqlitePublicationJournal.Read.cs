using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    private static async ValueTask<PublicationObservation?> ReadPublicationCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, TransferManifest manifest, int entryIndex, CancellationToken token)
    {
        string itemId = StageCreationRequest.ItemIdFor(manifest, entryIndex);
        string final = StageCreationRequest.FinalPathFor(manifest, entryIndex);
        StageHandle stage;
        FileEvidence[] before;
        string digest;
        DateTimeOffset intentUtc;
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT schema_version,
                    manifest_digest=$manifest COLLATE BINARY AND mapping_key=$mapping COLLATE BINARY AND final_path=$final COLLATE BINARY,
                    CASE WHEN length(CAST(stage_path AS BLOB))<=$path_bytes THEN stage_path END,
                    CASE WHEN length(CAST(ownership_token AS BLOB))=32 THEN ownership_token END,
                    CASE WHEN length(CAST(preconditions_json AS BLOB))<=$json_bytes THEN preconditions_json END,
                    CASE WHEN length(CAST(intent_digest AS BLOB))=64 THEN intent_digest END,
                    CASE WHEN length(CAST(intent_utc AS BLOB))<=48 THEN intent_utc END
                FROM transfer_publications_v1 WHERE job_id=$job AND item_id=$item;
                """;
            command.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString());
            command.Parameters.AddWithValue("$item", itemId);
            command.Parameters.AddWithValue("$manifest", manifest.Digest);
            command.Parameters.AddWithValue("$mapping", manifest.Plan.Entries[entryIndex].DestinationRelativePath.ComparisonKey);
            command.Parameters.AddWithValue("$final", final);
            command.Parameters.AddWithValue("$path_bytes", TransferManifest.MaximumPathCharacters * 4);
            command.Parameters.AddWithValue("$json_bytes", PublicationEvidenceJson.MaximumBytes);
            await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await read.ReadAsync(token).ConfigureAwait(false)) return null;
            if (read.GetInt32(0) != PublicationRequest.CurrentSchemaVersion || read.GetInt32(1) != 1
                || Enumerable.Range(2, 5).Any(read.IsDBNull))
                throw new TransferJournalException("PUBLICATION_INTENT_BINDING_MISMATCH");
            stage = new(manifest.Plan.JobId, manifest.Plan.Destination.Kind, read.GetString(2), read.GetString(3));
            before = PublicationEvidenceJson.Decode(read.GetString(4), 3);
            digest = read.GetString(5);
            intentUtc = PublicationEvidenceJson.ParseTimestamp(read.GetString(6));
        }
        StageCreationObservation? creation = await ReadStageCreationCoreAsync(connection, transaction, manifest, entryIndex, token).ConfigureAwait(false);
        if (creation is null || creation.State != StageCreationState.CreationConfirmed || creation.Stage != stage
            || PublicationEvidence.IntentDigest(manifest, entryIndex, stage, before[0], before[1], before[2]) != digest)
            throw new TransferJournalException("PUBLICATION_INTENT_EVIDENCE_MISMATCH");

        PublicationObservedResult? result = await ReadPublicationResultAsync(connection, transaction, manifest.Plan.JobId, itemId, token).ConfigureAwait(false);
        PublicationFinalReadback? readback = await ReadPublicationReadbackAsync(connection, transaction,
            manifest.Plan.JobId, itemId, digest, before[0], token).ConfigureAwait(false);
        if (readback is not null && result?.Outcome != CommitOutcome.Published)
            throw new TransferJournalException("PUBLICATION_READBACK_WITHOUT_PUBLISHED_RESULT");
        return new(itemId, manifest.Digest, digest, stage, final, before[0], before[1], before[2], intentUtc, result, readback);
    }

    private static async ValueTask<PublicationObservedResult?> ReadPublicationResultAsync(SqliteConnection connection,
        SqliteTransaction transaction, JobId job, string itemId, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT outcome, CASE WHEN length(CAST(evidence_code AS BLOB))<=$code_bytes THEN evidence_code END,
                CASE WHEN length(CAST(observed_utc AS BLOB))<=48 THEN observed_utc END
            FROM transfer_publication_results_v1 WHERE job_id=$job AND item_id=$item;
            """;
        command.Parameters.AddWithValue("$job", job.ToString());
        command.Parameters.AddWithValue("$item", itemId);
        command.Parameters.AddWithValue("$code_bytes", PublicationEvidence.MaximumCodeLength);
        await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await read.ReadAsync(token).ConfigureAwait(false)) return null;
        if (read.IsDBNull(1) || read.IsDBNull(2)) throw new TransferJournalException("PUBLICATION_RESULT_INVALID_RECORD");
        CommitResult result = new((CommitOutcome)read.GetInt32(0), read.GetString(1));
        PublicationEvidence.ValidateCommitResult(result);
        return new(result.Outcome, result.EvidenceCode, PublicationEvidenceJson.ParseTimestamp(read.GetString(2)));
    }

    private static async ValueTask<PublicationFinalReadback?> ReadPublicationReadbackAsync(SqliteConnection connection,
        SqliteTransaction transaction, JobId job, string itemId, string intentDigest, FileEvidence expected, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CASE WHEN length(CAST(evidence_json AS BLOB))<=$json_bytes THEN evidence_json END,
                CASE WHEN length(CAST(evidence_digest AS BLOB))=64 THEN evidence_digest END, matches_expected,
                CASE WHEN length(CAST(observed_utc AS BLOB))<=48 THEN observed_utc END
            FROM transfer_publication_readbacks_v1 WHERE job_id=$job AND item_id=$item;
            """;
        command.Parameters.AddWithValue("$job", job.ToString());
        command.Parameters.AddWithValue("$item", itemId);
        command.Parameters.AddWithValue("$json_bytes", PublicationEvidenceJson.MaximumBytes);
        await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await read.ReadAsync(token).ConfigureAwait(false)) return null;
        if (read.IsDBNull(0) || read.IsDBNull(1) || read.IsDBNull(3))
            throw new TransferJournalException("PUBLICATION_READBACK_INVALID_RECORD");
        FileEvidence[] evidence = PublicationEvidenceJson.Decode(read.GetString(0), 2);
        string digest = PublicationEvidence.ReadbackDigest(intentDigest, evidence[0], evidence[1]);
        bool matches = PublicationEvidence.Matches(expected, evidence[0]) && PublicationEvidence.Matches(expected, evidence[1]);
        int recordedMatch = read.GetInt32(2);
        if (read.GetString(1) != digest || recordedMatch is not (0 or 1) || (recordedMatch == 1) != matches)
            throw new TransferJournalException("PUBLICATION_READBACK_EVIDENCE_MISMATCH");
        return new(evidence[0], evidence[1], digest, matches, PublicationEvidenceJson.ParseTimestamp(read.GetString(3)));
    }

    private static async ValueTask EnsurePublicationTablesAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken token)
    {
        await EnsureStageCreationTablesAsync(connection, transaction, token).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS transfer_publications_v1 (
                job_id TEXT NOT NULL, item_id TEXT NOT NULL, schema_version INTEGER NOT NULL,
                manifest_digest TEXT NOT NULL, mapping_key TEXT NOT NULL, final_path TEXT NOT NULL,
                stage_path TEXT NOT NULL, ownership_token TEXT NOT NULL, preconditions_json TEXT NOT NULL,
                intent_digest TEXT NOT NULL, intent_utc TEXT NOT NULL,
                PRIMARY KEY(job_id,item_id), UNIQUE(job_id,mapping_key),
                FOREIGN KEY(job_id,item_id) REFERENCES transfer_stage_creations_v1(job_id,item_id)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_publication_results_v1 (
                job_id TEXT NOT NULL, item_id TEXT NOT NULL, outcome INTEGER NOT NULL CHECK(outcome BETWEEN 1 AND 4),
                evidence_code TEXT NOT NULL, observed_utc TEXT NOT NULL, PRIMARY KEY(job_id,item_id),
                FOREIGN KEY(job_id,item_id) REFERENCES transfer_publications_v1(job_id,item_id)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_publication_readbacks_v1 (
                job_id TEXT NOT NULL, item_id TEXT NOT NULL, evidence_json TEXT NOT NULL, evidence_digest TEXT NOT NULL,
                matches_expected INTEGER NOT NULL CHECK(matches_expected IN (0,1)), observed_utc TEXT NOT NULL,
                PRIMARY KEY(job_id,item_id), FOREIGN KEY(job_id,item_id) REFERENCES transfer_publications_v1(job_id,item_id)
            ) STRICT;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
