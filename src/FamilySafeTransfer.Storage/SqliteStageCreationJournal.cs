using System.Globalization;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    public async ValueTask BeginStageCreationAsync(StageCreationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken).ConfigureAwait(false);
            SqliteConnection connection = writer.Connection;
            using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, cancellationToken).ConfigureAwait(false);
            await EnsureStageCreationTablesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await RequireContentHeaderAsync(connection, transaction, request.Manifest, cancellationToken).ConfigureAwait(false);
            await RequirePendingStageCheckpointAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
            if (await ReadStageCreationCoreAsync(connection, transaction, request.Manifest, request.EntryIndex, cancellationToken).ConfigureAwait(false) is not null)
                throw new TransferJournalException("STAGE_CREATION_INTENT_ALREADY_EXISTS_RECONCILIATION_REQUIRED");

            await using SqliteCommand legacy = connection.CreateCommand();
            legacy.Transaction = transaction;
            legacy.CommandText = "SELECT 1 FROM transfer_stages WHERE job_id=$job AND item_id=$item;";
            legacy.Parameters.AddWithValue("$job", request.Stage.JobId.ToString());
            legacy.Parameters.AddWithValue("$item", request.ItemId);
            if (await legacy.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new TransferJournalException("STAGE_CREATION_LEGACY_OWNERSHIP_REQUIRES_RECONCILIATION");

            await using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO transfer_stage_creations_v1(job_id,item_id,schema_version,manifest_digest,source_path,
                    mapping_key,final_path,endpoint,stage_path,ownership_token,state,intent_utc,confirmed_utc)
                VALUES($job,$item,$schema,$manifest,$source,$mapping,$final,$endpoint,$path,$token,1,$utc,NULL);
                """;
            AddStageCreationParameters(insert, request);
            insert.Parameters.AddWithValue("$schema", StageCreationRequest.CurrentSchemaVersion);
            insert.Parameters.AddWithValue("$utc", FormatTimestamp(DateTimeOffset.UtcNow));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            StageCreationObservation? stored = await ReadStageCreationCoreAsync(connection, transaction,
                request.Manifest, request.EntryIndex, cancellationToken).ConfigureAwait(false);
            if (stored is null || stored.Stage != request.Stage || stored.State != StageCreationState.IntentRecorded)
                throw new TransferJournalException("STAGE_CREATION_INTENT_NOT_STORED");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            RecordPipelineLabCommit();
        }
        catch (SqliteException exception) { throw new TransferJournalException("STAGE_CREATION_STORAGE_FAILED", exception); }
        catch (Exception exception) when (IsInvalidManifestData(exception))
        { throw new TransferJournalException("STAGE_CREATION_INVALID_RECORD", exception); }
    }

    public async ValueTask ConfirmStageCreationAsync(StageCreationRequest request, StageHandle observedStage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.EnsureMatches(observedStage);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken).ConfigureAwait(false);
            SqliteConnection connection = writer.Connection;
            using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, cancellationToken).ConfigureAwait(false);
            await EnsureStageCreationTablesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await RequirePendingStageCheckpointAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
            StageCreationObservation observation = await ReadStageCreationCoreAsync(connection, transaction,
                request.Manifest, request.EntryIndex, cancellationToken).ConfigureAwait(false)
                ?? throw new TransferJournalException("STAGE_CREATION_INTENT_REQUIRED");
            if (observation.Stage != request.Stage)
                throw new TransferJournalException("STAGE_CREATION_RESERVATION_CHANGED");
            if (observation.State == StageCreationState.IntentRecorded)
            {
                await using SqliteCommand confirm = connection.CreateCommand();
                confirm.Transaction = transaction;
                confirm.CommandText = """
                    INSERT INTO transfer_stages(job_id,item_id,endpoint,stage_path,ownership_token)
                    VALUES($job,$item,$endpoint,$path,$token);
                    UPDATE transfer_stage_creations_v1 SET state=2,confirmed_utc=$utc
                    WHERE job_id=$job AND item_id=$item AND state=1;
                    """;
                AddStageCreationParameters(confirm, request);
                confirm.Parameters.AddWithValue("$utc", FormatTimestamp(DateTimeOffset.UtcNow));
                if (await confirm.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 2)
                    throw new TransferJournalException("STAGE_CREATION_CONFIRMATION_NOT_STORED");
            }
            StageCreationObservation? stored = await ReadStageCreationCoreAsync(connection, transaction,
                request.Manifest, request.EntryIndex, cancellationToken).ConfigureAwait(false);
            if (stored is null || stored.Stage != request.Stage || stored.State != StageCreationState.CreationConfirmed)
                throw new TransferJournalException("STAGE_CREATION_CONFIRMATION_NOT_STORED");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            RecordPipelineLabCommit();
        }
        catch (SqliteException exception) { throw new TransferJournalException("STAGE_CREATION_STORAGE_FAILED", exception); }
        catch (Exception exception) when (IsInvalidManifestData(exception))
        { throw new TransferJournalException("STAGE_CREATION_INVALID_RECORD", exception); }
    }

    public async ValueTask<StageCreationObservation?> ReadStageCreationAsync(TransferManifest expectedManifest,
        int entryIndex, CancellationToken cancellationToken)
    {
        _ = StageCreationRequest.FinalPathFor(expectedManifest, entryIndex);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await ReadRecordedEvidenceAsync(JournalFamily.StageCreation, (connection, transaction, token) =>
                ReadStageCreationCoreAsync(connection, transaction, expectedManifest, entryIndex, token), null, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception) { throw new TransferJournalException("STAGE_CREATION_STORAGE_FAILED", exception); }
        catch (Exception exception) when (IsInvalidManifestData(exception))
        { throw new TransferJournalException("STAGE_CREATION_INVALID_RECORD", exception); }
    }

    private static async ValueTask<StageCreationObservation?> ReadStageCreationCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, TransferManifest expected, int entryIndex, CancellationToken token)
    {
        TransferEntry entry = expected.Plan.Entries[entryIndex];
        string final = StageCreationRequest.FinalPathFor(expected, entryIndex);
        string itemId = StageCreationRequest.ItemIdFor(expected, entryIndex);
        StageHandle stage;
        StageCreationState state;
        DateTimeOffset intentUtc;
        DateTimeOffset? confirmedUtc;
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT schema_version,
                       manifest_digest=$manifest COLLATE BINARY AND source_path=$source COLLATE BINARY
                         AND mapping_key=$mapping COLLATE BINARY AND final_path=$final COLLATE BINARY,
                       endpoint, CASE WHEN length(CAST(stage_path AS BLOB))<=$path_bytes THEN stage_path END,
                       CASE WHEN length(CAST(ownership_token AS BLOB))=32 THEN ownership_token END, state,
                       CASE WHEN length(CAST(intent_utc AS BLOB))<=48 THEN intent_utc END,
                       CASE WHEN length(CAST(confirmed_utc AS BLOB))<=48 THEN confirmed_utc END,
                       confirmed_utc IS NULL
                FROM transfer_stage_creations_v1 WHERE job_id=$job AND item_id=$item;
                """;
            command.Parameters.AddWithValue("$job", expected.Plan.JobId.ToString());
            command.Parameters.AddWithValue("$item", itemId);
            command.Parameters.AddWithValue("$manifest", expected.Digest);
            command.Parameters.AddWithValue("$source", entry.SourcePath);
            command.Parameters.AddWithValue("$mapping", entry.DestinationRelativePath.ComparisonKey);
            command.Parameters.AddWithValue("$final", final);
            command.Parameters.AddWithValue("$path_bytes", TransferManifest.MaximumPathCharacters * 4);
            await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await read.ReadAsync(token).ConfigureAwait(false)) return null;
            if (read.GetInt32(0) != StageCreationRequest.CurrentSchemaVersion || read.GetInt32(1) != 1
                || read.IsDBNull(3) || read.IsDBNull(4) || read.IsDBNull(6))
                throw new TransferJournalException("STAGE_CREATION_BINDING_MISMATCH");
            stage = new(expected.Plan.JobId, (EndpointKind)read.GetInt32(2), read.GetString(3), read.GetString(4));
            StageCreationRequest.ValidateObservation(expected, entryIndex, stage);
            state = (StageCreationState)read.GetInt32(5);
            if (!Enum.IsDefined(state) || (state == StageCreationState.IntentRecorded && !read.GetBoolean(8))
                || (state == StageCreationState.CreationConfirmed && (read.GetBoolean(8) || read.IsDBNull(7))))
                throw new TransferJournalException("STAGE_CREATION_INVALID_STATE");
            intentUtc = ParseStageCreationTimestamp(read.GetString(6));
            confirmedUtc = read.GetBoolean(8) ? null : ParseStageCreationTimestamp(read.GetString(7));
        }
        await RequireContentHeaderAsync(connection, transaction, expected, token).ConfigureAwait(false);
        {
            await using SqliteCommand ownership = connection.CreateCommand();
            ownership.Transaction = transaction;
            ownership.CommandText = """
                SELECT endpoint=$endpoint AND stage_path=$path COLLATE BINARY AND ownership_token=$token COLLATE BINARY
                FROM transfer_stages WHERE job_id=$job AND item_id=$item;
                """;
            ownership.Parameters.AddWithValue("$job", expected.Plan.JobId.ToString());
            ownership.Parameters.AddWithValue("$item", itemId);
            ownership.Parameters.AddWithValue("$endpoint", (int)stage.Endpoint);
            ownership.Parameters.AddWithValue("$path", stage.OpaquePath);
            ownership.Parameters.AddWithValue("$token", stage.OwnershipToken);
            object? recorded = await ownership.ExecuteScalarAsync(token).ConfigureAwait(false);
            if (state == StageCreationState.CreationConfirmed && (recorded is not long value || value != 1))
                throw new TransferJournalException("STAGE_CREATION_OWNERSHIP_MISMATCH");
            if (state == StageCreationState.IntentRecorded && recorded is not null)
                throw new TransferJournalException("STAGE_CREATION_OWNERSHIP_WITHOUT_CONFIRMATION");
        }
        return new(itemId, expected.Digest, entry.SourcePath, final, stage, state, intentUtc, confirmedUtc);
    }

    private static async ValueTask RequireContentHeaderAsync(SqliteConnection connection, SqliteTransaction transaction,
        TransferManifest expected, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT c.schema_version=$schema AND c.plan_digest=$plan COLLATE BINARY
                AND c.manifest_digest=$manifest COLLATE BINARY AND p.digest=$plan COLLATE BINARY
            FROM transfer_content_manifests_v1 c JOIN transfer_plans p ON c.job_id=p.job_id WHERE c.job_id=$job;
            """;
        command.Parameters.AddWithValue("$job", expected.Plan.JobId.ToString());
        command.Parameters.AddWithValue("$schema", expected.SchemaVersion);
        command.Parameters.AddWithValue("$plan", expected.Plan.Digest);
        command.Parameters.AddWithValue("$manifest", expected.Digest);
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not long value || value != 1)
            throw new TransferJournalException("STAGE_CREATION_CONTENT_MANIFEST_REQUIRED");
    }

    private static async ValueTask RequirePendingStageCheckpointAsync(SqliteConnection connection,
        SqliteTransaction transaction, StageCreationRequest request, CancellationToken token)
    {
        CheckpointRow? checkpoint = await ReadCheckpointRowAsync(connection, transaction, request.Stage.JobId, request.ItemId, token).ConfigureAwait(false);
        if (checkpoint is null || checkpoint.State != TransferItemState.Pending || checkpoint.ActiveIntentId is not null)
            throw new TransferJournalException("STAGE_CREATION_CHECKPOINT_NOT_PENDING");
    }

    private static DateTimeOffset ParseStageCreationTimestamp(string text)
    {
        if (!DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
            out DateTimeOffset parsed) || parsed.Offset != TimeSpan.Zero)
            throw new TransferJournalException("STAGE_CREATION_INVALID_TIMESTAMP");
        return parsed;
    }

    private static void AddStageCreationParameters(SqliteCommand command, StageCreationRequest request)
    {
        command.Parameters.AddWithValue("$job", request.Stage.JobId.ToString());
        command.Parameters.AddWithValue("$item", request.ItemId);
        command.Parameters.AddWithValue("$manifest", request.Manifest.Digest);
        command.Parameters.AddWithValue("$source", request.Entry.SourcePath);
        command.Parameters.AddWithValue("$mapping", request.Entry.DestinationRelativePath.ComparisonKey);
        command.Parameters.AddWithValue("$final", request.ApprovedFinalPath);
        command.Parameters.AddWithValue("$endpoint", (int)request.Stage.Endpoint);
        command.Parameters.AddWithValue("$path", request.Stage.OpaquePath);
        command.Parameters.AddWithValue("$token", request.Stage.OwnershipToken);
    }

    private static async ValueTask EnsureStageCreationTablesAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken token)
    {
        await EnsureContentTablesAsync(connection, transaction, token).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS transfer_stage_creations_v1 (
                job_id TEXT NOT NULL REFERENCES transfer_content_manifests_v1(job_id), item_id TEXT NOT NULL,
                schema_version INTEGER NOT NULL, manifest_digest TEXT NOT NULL, source_path TEXT NOT NULL,
                mapping_key TEXT NOT NULL, final_path TEXT NOT NULL, endpoint INTEGER NOT NULL,
                stage_path TEXT NOT NULL, ownership_token TEXT NOT NULL, state INTEGER NOT NULL CHECK(state IN (1,2)),
                intent_utc TEXT NOT NULL, confirmed_utc TEXT,
                PRIMARY KEY(job_id,item_id), UNIQUE(job_id,mapping_key), UNIQUE(job_id,source_path), UNIQUE(job_id,stage_path)
            ) STRICT;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
