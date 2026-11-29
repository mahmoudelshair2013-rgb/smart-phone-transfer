using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    public async ValueTask BeginPublicationAsync(PublicationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PublicationTransactionAsync<bool>(true, async (connection, transaction, token) =>
        {
            await RequirePublicationCheckpointAsync(connection, transaction, request, TransferItemState.Committing, token).ConfigureAwait(false);
            StageCreationRequest creation = request.Creation;
            StageCreationObservation? stage = await ReadStageCreationCoreAsync(connection, transaction,
                creation.Manifest, creation.EntryIndex, token).ConfigureAwait(false);
            if (stage is null || stage.State != StageCreationState.CreationConfirmed || stage.Stage != creation.Stage)
                throw new TransferJournalException("PUBLICATION_CONFIRMED_STAGE_REQUIRED");
            if (await ReadPublicationCoreAsync(connection, transaction, creation.Manifest, creation.EntryIndex, token).ConfigureAwait(false) is not null)
                throw new TransferJournalException("PUBLICATION_INTENT_ALREADY_EXISTS_RECONCILIATION_REQUIRED");

            await using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO transfer_publications_v1(job_id,item_id,schema_version,manifest_digest,mapping_key,final_path,
                    stage_path,ownership_token,preconditions_json,intent_digest,intent_utc)
                VALUES($job,$item,$schema,$manifest,$mapping,$final,$path,$owner,$json,$digest,$utc);
                """;
            AddPublicationKey(insert, request);
            insert.Parameters.AddWithValue("$schema", PublicationRequest.CurrentSchemaVersion);
            insert.Parameters.AddWithValue("$manifest", creation.Manifest.Digest);
            insert.Parameters.AddWithValue("$mapping", creation.Entry.DestinationRelativePath.ComparisonKey);
            insert.Parameters.AddWithValue("$final", creation.ApprovedFinalPath);
            insert.Parameters.AddWithValue("$path", creation.Stage.OpaquePath);
            insert.Parameters.AddWithValue("$owner", creation.Stage.OwnershipToken);
            insert.Parameters.AddWithValue("$json", PublicationEvidenceJson.Encode(request.SourceBefore, request.Staged, request.SourceAfter));
            insert.Parameters.AddWithValue("$digest", request.Digest);
            insert.Parameters.AddWithValue("$utc", FormatTimestamp(DateTimeOffset.UtcNow));
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            PublicationObservation stored = await RequirePublicationAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (stored.Result is not null || stored.Readback is not null)
                throw new TransferJournalException("PUBLICATION_INTENT_NOT_STORED");
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RecordPublicationOutcomeAsync(PublicationRequest request, CommitResult result,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PublicationEvidence.ValidateCommitResult(result);
        await PublicationTransactionAsync<bool>(true, async (connection, transaction, token) =>
        {
            await RequirePublicationCheckpointAsync(connection, transaction, request, TransferItemState.Committing, token).ConfigureAwait(false);
            PublicationObservation current = await RequirePublicationAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (current.Readback is not null) throw new TransferJournalException("PUBLICATION_RESULT_SEQUENCE_CHANGED");
            if (current.Result is not null)
            {
                if (current.Result.Outcome != result.Outcome || current.Result.EvidenceCode != result.EvidenceCode)
                    throw new TransferJournalException("PUBLICATION_RESULT_CHANGED");
            }
            else
            {
                await using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO transfer_publication_results_v1(job_id,item_id,outcome,evidence_code,observed_utc)
                    VALUES($job,$item,$outcome,$code,$utc);
                    """;
                AddPublicationKey(insert, request);
                insert.Parameters.AddWithValue("$outcome", (int)result.Outcome);
                insert.Parameters.AddWithValue("$code", result.EvidenceCode);
                insert.Parameters.AddWithValue("$utc", FormatTimestamp(DateTimeOffset.UtcNow));
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            PublicationObservation stored = await RequirePublicationAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (stored.Result is null || stored.Result.Outcome != result.Outcome || stored.Result.EvidenceCode != result.EvidenceCode || stored.Readback is not null)
                throw new TransferJournalException("PUBLICATION_RESULT_NOT_STORED");
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RecordPublicationReadbackAsync(PublicationRequest request, FileEvidence sourceAtFinal,
        FileEvidence finalDestination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string digest = PublicationEvidence.ReadbackDigest(request.Digest, sourceAtFinal, finalDestination);
        bool matches = PublicationEvidence.Matches(request.SourceBefore, sourceAtFinal)
            && PublicationEvidence.Matches(request.SourceBefore, finalDestination);
        await PublicationTransactionAsync<bool>(true, async (connection, transaction, token) =>
        {
            await RequirePublicationCheckpointAsync(connection, transaction, request, TransferItemState.VerifyingFinal, token).ConfigureAwait(false);
            PublicationObservation current = await RequirePublicationAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (current.Result?.Outcome != CommitOutcome.Published)
                throw new TransferJournalException("PUBLICATION_SUCCESSFUL_RESULT_REQUIRED");
            if (current.Readback is not null)
            {
                if (current.Readback.Digest != digest) throw new TransferJournalException("PUBLICATION_READBACK_CHANGED");
            }
            else
            {
                await using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO transfer_publication_readbacks_v1(job_id,item_id,evidence_json,evidence_digest,matches_expected,observed_utc)
                    VALUES($job,$item,$json,$digest,$match,$utc);
                    """;
                AddPublicationKey(insert, request);
                insert.Parameters.AddWithValue("$json", PublicationEvidenceJson.Encode(sourceAtFinal, finalDestination));
                insert.Parameters.AddWithValue("$digest", digest);
                insert.Parameters.AddWithValue("$match", matches ? 1 : 0);
                insert.Parameters.AddWithValue("$utc", FormatTimestamp(DateTimeOffset.UtcNow));
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            PublicationObservation stored = await RequirePublicationAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (stored.Readback is null || stored.Readback.Digest != digest || stored.Readback.MatchesExpected != matches)
                throw new TransferJournalException("PUBLICATION_READBACK_NOT_STORED");
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<PublicationObservation?> ReadPublicationAsync(TransferManifest expectedManifest,
        int entryIndex, CancellationToken cancellationToken)
    {
        _ = StageCreationRequest.FinalPathFor(expectedManifest, entryIndex);
        return PublicationTransactionAsync(false, (connection, transaction, token) =>
            ReadPublicationCoreAsync(connection, transaction, expectedManifest, entryIndex, token), cancellationToken);
    }

    private async ValueTask<T> PublicationTransactionAsync<T>(bool write,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask<T>> operation, CancellationToken token)
    {
        ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        try
        {
            if (!write) return await ReadRecordedEvidenceAsync(JournalFamily.Publication, operation, default!, token).ConfigureAwait(false);
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            await using JournalWriteConnection writer = await OpenWriterAsync(token).ConfigureAwait(false);
            SqliteConnection connection = writer.Connection;
            using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, token).ConfigureAwait(false);
            await EnsurePublicationTablesAsync(connection, transaction, token).ConfigureAwait(false);
            T result = await operation(connection, transaction, token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            RecordPipelineLabCommit();
            return result;
        }
        catch (SqliteException exception) { throw new TransferJournalException("PUBLICATION_JOURNAL_STORAGE_FAILED", exception); }
        catch (Exception exception) when (IsInvalidManifestData(exception) || exception is JsonException)
        { throw new TransferJournalException("PUBLICATION_JOURNAL_INVALID_RECORD", exception); }
    }

    private static async ValueTask<PublicationObservation> RequirePublicationAsync(SqliteConnection connection,
        SqliteTransaction transaction, PublicationRequest request, CancellationToken token)
    {
        PublicationObservation observation = await ReadPublicationCoreAsync(connection, transaction,
            request.Creation.Manifest, request.Creation.EntryIndex, token).ConfigureAwait(false)
            ?? throw new TransferJournalException("PUBLICATION_INTENT_REQUIRED");
        if (observation.IntentDigest != request.Digest || observation.Stage != request.Creation.Stage)
            throw new TransferJournalException("PUBLICATION_REQUEST_BINDING_CHANGED");
        return observation;
    }

    private static async ValueTask RequirePublicationCheckpointAsync(SqliteConnection connection, SqliteTransaction transaction,
        PublicationRequest request, TransferItemState required, CancellationToken token)
    {
        CheckpointRow? checkpoint = await ReadCheckpointRowAsync(connection, transaction,
            request.Creation.Stage.JobId, request.Creation.ItemId, token).ConfigureAwait(false);
        if (checkpoint is null || checkpoint.State != required || checkpoint.ActiveIntentId is not null)
            throw new TransferJournalException("PUBLICATION_CHECKPOINT_NOT_READY");
    }

    private static void AddPublicationKey(SqliteCommand command, PublicationRequest request)
    {
        command.Parameters.AddWithValue("$job", request.Creation.Stage.JobId.ToString());
        command.Parameters.AddWithValue("$item", request.Creation.ItemId);
    }
}
