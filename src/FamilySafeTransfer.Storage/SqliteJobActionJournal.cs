using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal : IJobActionJournal
{
    private const string BoundedActionColumns = """
        CASE WHEN length(CAST(action_key AS BLOB))=64 THEN action_key END,
        CASE WHEN length(CAST(action_id AS BLOB))=32 THEN action_id END,kind,
        CASE WHEN length(CAST(mapping_key AS BLOB))<=131068 THEN mapping_key END,
        CASE WHEN length(CAST(ownership_token AS BLOB))=32 THEN ownership_token END,
        CASE WHEN length(CAST(asset_sha256 AS BLOB))=64 THEN asset_sha256 END,
        CASE WHEN length(CAST(started_utc AS BLOB))<=48 THEN started_utc END,
        CASE WHEN length(CAST(intent_digest AS BLOB))=64 THEN intent_digest END,
        CASE WHEN length(CAST(evidence_code AS BLOB))<=64 THEN evidence_code END,
        CASE WHEN length(CAST(evidence_digest AS BLOB))=64 THEN evidence_digest END,
        CASE WHEN length(CAST(completed_utc AS BLOB))<=48 THEN completed_utc END,
        mapping_key IS NULL,ownership_token IS NULL,asset_sha256 IS NULL,evidence_code IS NULL,evidence_digest IS NULL,completed_utc IS NULL
        """;
    public async ValueTask BeginJobActionScopeAsync(JobAuditRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.ActionEvidenceRequired) throw new DomainException("JOB_ACTION_V2_AUDIT_REQUIRED");
        await JobAuditTransactionAsync(true, async (connection, transaction, token) =>
        {
            await EnsureJobActionTablesAsync(connection, transaction, token).ConfigureAwait(false);
            JobAuditObservation audit = await RequireCurrentJobAuditAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (audit.Conclusion is not null) throw new TransferJournalException("JOB_ACTION_COMPLETED_AUDIT_REFUSED");
            await using SqliteCommand insert = connection.CreateCommand(); insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO transfer_action_scopes_v1(job_id,audit_id,manifest_digest) VALUES($job,$audit,$manifest);";
            AddJobAuditKey(insert, request); insert.Parameters.AddWithValue("$manifest", request.Definition.Manifest.Digest);
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            _ = await ReadJobActionScopeCoreAsync(connection, transaction, request.Definition.Manifest, token).ConfigureAwait(false)
                ?? throw new TransferJournalException("JOB_ACTION_SCOPE_NOT_STORED");
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask BeginJobActionAsync(JobActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await JobAuditTransactionAsync(true, async (connection, transaction, token) =>
        {
            await RequireOpenActionHeaderAsync(connection, transaction, request.Manifest, token).ConfigureAwait(false);
            if (await ReadExactJobActionAsync(connection, transaction, request, token).ConfigureAwait(false) is not null)
                throw new TransferJournalException("JOB_ACTION_REPLAY_REFUSED");
            await ValidateReleaseBindingAsync(connection, transaction, request.Manifest, JobActionObservation.Pending(request), token).ConfigureAwait(false);
            await using SqliteCommand insert = connection.CreateCommand(); insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO transfer_job_actions_v1(job_id,action_key,action_id,kind,mapping_key,ownership_token,asset_sha256,started_utc,intent_digest)
                VALUES($job,$key,$id,$kind,$mapping,$token,$asset,$utc,$digest);
                """;
            insert.Parameters.AddWithValue("$job", request.Manifest.Plan.JobId.ToString()); insert.Parameters.AddWithValue("$key", request.ActionKey);
            insert.Parameters.AddWithValue("$id", request.ActionId.ToString("N")); insert.Parameters.AddWithValue("$kind", (int)request.Kind);
            insert.Parameters.AddWithValue("$mapping", (object?)request.MappingKey ?? DBNull.Value);
            insert.Parameters.AddWithValue("$token", (object?)request.OwnershipToken ?? DBNull.Value);
            insert.Parameters.AddWithValue("$asset", (object?)request.AssetSha256 ?? DBNull.Value);
            insert.Parameters.AddWithValue("$utc", FormatTimestamp(request.StartedUtc)); insert.Parameters.AddWithValue("$digest", request.Digest);
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            JobActionObservation? saved = await ReadExactJobActionAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (saved?.Digest != JobActionObservation.Pending(request).Digest)
                throw new TransferJournalException("JOB_ACTION_INTENT_NOT_CONFIRMED");
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ConfirmJobActionAsync(JobActionRequest request, JobActionObservation confirmation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(confirmation);
        if (!confirmation.Confirmed || confirmation.IntentDigest != request.Digest || confirmation.ManifestDigest != request.Manifest.Digest)
            throw new DomainException("Job action confirmation differs from its request.");
        await JobAuditTransactionAsync(true, async (connection, transaction, token) =>
        {
            await RequireOpenActionHeaderAsync(connection, transaction, request.Manifest, token).ConfigureAwait(false);
            JobActionObservation stored = await ReadExactJobActionAsync(connection, transaction, request, token).ConfigureAwait(false)
                ?? throw new TransferJournalException("JOB_ACTION_INTENT_REQUIRED");
            if (stored.IntentDigest != request.Digest || stored.Confirmed) throw new TransferJournalException("JOB_ACTION_CONFIRMATION_REPLAY_REFUSED");
            await using SqliteCommand update = connection.CreateCommand(); update.Transaction = transaction;
            update.CommandText = """
                UPDATE transfer_job_actions_v1 SET evidence_code=$code,evidence_digest=$evidence,completed_utc=$utc
                WHERE job_id=$job AND action_key=$key AND intent_digest=$intent AND completed_utc IS NULL;
                """;
            update.Parameters.AddWithValue("$job", request.Manifest.Plan.JobId.ToString()); update.Parameters.AddWithValue("$key", request.ActionKey);
            update.Parameters.AddWithValue("$intent", request.Digest); update.Parameters.AddWithValue("$code", confirmation.EvidenceCode!);
            update.Parameters.AddWithValue("$evidence", confirmation.EvidenceDigest!); update.Parameters.AddWithValue("$utc", FormatTimestamp(confirmation.CompletedUtc!.Value));
            if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw new TransferJournalException("JOB_ACTION_CONFIRMATION_CONCURRENT_CHANGE");
            JobActionObservation? saved = await ReadExactJobActionAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (saved?.Digest != confirmation.Digest)
                throw new TransferJournalException("JOB_ACTION_CONFIRMATION_NOT_STORED");
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<JobActionScopeObservation?> ReadJobActionScopeAsync(TransferManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return JobAuditTransactionAsync(false, (connection, transaction, token) => ReadJobActionScopeCoreAsync(connection, transaction, manifest, token), cancellationToken);
    }

    private static async ValueTask RequireOpenActionHeaderAsync(SqliteConnection connection, SqliteTransaction transaction,
        TransferManifest manifest, CancellationToken token)
    {
        // The immutable full manifest is validated at scope start and final audit. Do not rescan N actions for every new action.
        await using SqliteCommand header = connection.CreateCommand(); header.Transaction = transaction;
        header.CommandText = """
            SELECT s.audit_id,s.manifest_digest,s.audit_conclusion_digest,s.proof_digest,h.audit_id,m.manifest_digest,m.plan_digest,p.digest,
                EXISTS(SELECT 1 FROM transfer_job_audit_results_v1 r WHERE r.job_id=s.job_id AND r.audit_id=s.audit_id)
            FROM transfer_action_scopes_v1 s
            LEFT JOIN transfer_job_audit_heads_v1 h ON s.job_id=h.job_id
            LEFT JOIN transfer_content_manifests_v1 m ON s.job_id=m.job_id
            LEFT JOIN transfer_plans p ON s.job_id=p.job_id WHERE s.job_id=$job;
            """;
        header.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString());
        await using SqliteDataReader row = await header.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await row.ReadAsync(token).ConfigureAwait(false) || !Guid.TryParseExact(row.GetString(0), "N", out _)
            || row.GetString(1) != manifest.Digest || !row.IsDBNull(2) || !row.IsDBNull(3)
            || row.IsDBNull(4) || row.GetString(0) != row.GetString(4) || row.IsDBNull(5) || row.GetString(5) != manifest.Digest
            || row.IsDBNull(6) || row.GetString(6) != manifest.Plan.Digest || row.IsDBNull(7) || row.GetString(7) != manifest.Plan.Digest || row.GetBoolean(8))
            throw new TransferJournalException("JOB_ACTION_OPEN_SCOPE_REQUIRED");
    }

    private static async ValueTask<JobActionObservation?> ReadExactJobActionAsync(SqliteConnection connection, SqliteTransaction transaction,
        JobActionRequest request, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT " + BoundedActionColumns + " FROM transfer_job_actions_v1 WHERE job_id=$job AND action_key=$key;";
        command.Parameters.AddWithValue("$job", request.Manifest.Plan.JobId.ToString()); command.Parameters.AddWithValue("$key", request.ActionKey);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;
        return DecodeJobAction(request.Manifest, reader);
    }

    private static JobActionObservation DecodeJobAction(TransferManifest manifest, SqliteDataReader reader)
    {
        if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(6) || reader.IsDBNull(7)
            || reader.IsDBNull(3) != reader.GetBoolean(11) || reader.IsDBNull(4) != reader.GetBoolean(12)
            || reader.IsDBNull(5) != reader.GetBoolean(13) || reader.IsDBNull(8) != reader.GetBoolean(14)
            || reader.IsDBNull(9) != reader.GetBoolean(15) || reader.IsDBNull(10) != reader.GetBoolean(16)
            || !Guid.TryParseExact(reader.GetString(1), "N", out Guid actionId)) throw new TransferJournalException("JOB_ACTION_FIELD_BOUNDS_INVALID");
        JobActionObservation action = JobActionObservation.FromStored(manifest, (JobActionKind)reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            actionId, ParseTimestamp(reader.GetString(6)), reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : ParseTimestamp(reader.GetString(10)));
        if (action.ActionKey != reader.GetString(0) || action.IntentDigest != reader.GetString(7)) throw new TransferJournalException("JOB_ACTION_DIGEST_CHANGED");
        return action;
    }

    private static async ValueTask<JobActionScopeObservation?> ReadJobActionScopeCoreAsync(SqliteConnection connection, SqliteTransaction transaction,
        TransferManifest manifest, CancellationToken token)
    {
        await using (SqliteCommand exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('transfer_action_scopes_v1','transfer_job_actions_v1');";
            long tables = (long)(await exists.ExecuteScalarAsync(token).ConfigureAwait(false) ?? 0L);
            if (tables == 0) return null;
            if (tables != 2) throw new TransferJournalException("JOB_ACTION_SCHEMA_INCOMPLETE");
        }
        await RequireFullAuditManifestAsync(connection, transaction, manifest, token).ConfigureAwait(false);
        Guid auditId; string? conclusion; string? proof;
        await using (SqliteCommand header = connection.CreateCommand())
        {
            header.Transaction = transaction;
            header.CommandText = """
                SELECT CASE WHEN length(CAST(s.audit_id AS BLOB))=32 THEN s.audit_id END,
                    CASE WHEN length(CAST(s.manifest_digest AS BLOB))=64 THEN s.manifest_digest END,
                    CASE WHEN length(CAST(s.audit_conclusion_digest AS BLOB))=64 THEN s.audit_conclusion_digest END,
                    CASE WHEN length(CAST(s.proof_digest AS BLOB))=64 THEN s.proof_digest END,
                    CASE WHEN length(CAST(h.audit_id AS BLOB))=32 THEN h.audit_id END,
                    s.audit_conclusion_digest IS NULL,s.proof_digest IS NULL
                FROM transfer_action_scopes_v1 s LEFT JOIN transfer_job_audit_heads_v1 h ON s.job_id=h.job_id WHERE s.job_id=$job;
                """;
            header.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString());
            await using SqliteDataReader reader = await header.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                await using SqliteCommand orphans = connection.CreateCommand(); orphans.Transaction = transaction;
                orphans.CommandText = "SELECT count(*) FROM transfer_job_actions_v1 WHERE job_id=$job;"; orphans.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString());
                if ((long)(await orphans.ExecuteScalarAsync(token).ConfigureAwait(false) ?? 0L) != 0) throw new TransferJournalException("JOB_ACTION_ORPHANS_WITHOUT_SCOPE");
                return null;
            }
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || !Guid.TryParseExact(reader.GetString(0), "N", out auditId) || reader.GetString(1) != manifest.Digest
                || reader.IsDBNull(2) != reader.GetBoolean(5) || reader.IsDBNull(3) != reader.GetBoolean(6)
                || reader.IsDBNull(4) || reader.GetString(0) != reader.GetString(4)) throw new TransferJournalException("JOB_ACTION_SCOPE_BINDING_CHANGED");
            conclusion = reader.IsDBNull(2) ? null : reader.GetString(2); proof = reader.IsDBNull(3) ? null : reader.GetString(3);
            if ((conclusion is null) != (proof is null)) throw new TransferJournalException("JOB_ACTION_SCOPE_COMPLETION_INCOMPLETE");
        }
        List<JobActionObservation> actions = [];
        await using (SqliteCommand rows = connection.CreateCommand())
        {
            rows.Transaction = transaction;
            rows.CommandText = "SELECT " + BoundedActionColumns + " FROM transfer_job_actions_v1 WHERE job_id=$job ORDER BY action_key LIMIT $limit;";
            rows.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString()); rows.Parameters.AddWithValue("$limit", manifest.Plan.Entries.Count + 3);
            await using SqliteDataReader reader = await rows.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (actions.Count >= manifest.Plan.Entries.Count + 2)
                    throw new TransferJournalException("JOB_ACTION_COUNT_OR_ID_INVALID");
                actions.Add(DecodeJobAction(manifest, reader));
            }
        }
        foreach (JobActionObservation action in actions) await ValidateReleaseBindingAsync(connection, transaction, manifest, action, token).ConfigureAwait(false);
        JobActionScopeObservation result = new(manifest, auditId, actions, conclusion);
        if (proof is not null && proof != result.Digest) throw new TransferJournalException("JOB_ACTION_SCOPE_PROOF_CHANGED");
        if (conclusion is not null)
        {
            await using SqliteCommand audit = connection.CreateCommand(); audit.Transaction = transaction;
            audit.CommandText = "SELECT conclusion_digest FROM transfer_job_audit_results_v1 WHERE job_id=$job AND audit_id=$audit;";
            audit.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString()); audit.Parameters.AddWithValue("$audit", auditId.ToString("N"));
            if ((string?)await audit.ExecuteScalarAsync(token).ConfigureAwait(false) != conclusion) throw new TransferJournalException("JOB_ACTION_AUDIT_CONCLUSION_CHANGED");
        }
        return result;
    }

    private static async ValueTask ValidateReleaseBindingAsync(SqliteConnection connection, SqliteTransaction transaction,
        TransferManifest manifest, JobActionObservation action, CancellationToken token)
    {
        if (action.Kind != JobActionKind.ReleaseVerifiedStage) return;
        int index = action.EntryIndex;
        StageCreationObservation? creation = await ReadStageCreationCoreAsync(connection, transaction, manifest, index, token).ConfigureAwait(false);
        PublicationObservation? publication = await ReadPublicationCoreAsync(connection, transaction, manifest, index, token).ConfigureAwait(false);
        CheckpointRow? checkpoint = await ReadCheckpointRowAsync(connection, transaction, manifest.Plan.JobId, StageCreationRequest.ItemIdFor(manifest, index), token).ConfigureAwait(false);
        if (creation?.State != StageCreationState.CreationConfirmed || creation.Stage.OpaquePath != action.TargetPath
            || creation.Stage.OwnershipToken != action.OwnershipToken || publication?.Result?.Outcome != CommitOutcome.Published
            || publication.Readback?.MatchesExpected != true || checkpoint?.State != TransferItemState.Verified || checkpoint.ActiveIntentId is not null)
            throw new TransferJournalException("JOB_ACTION_RELEASE_EVIDENCE_REQUIRED");
    }

    private static async ValueTask CompleteActionScopeForAuditAsync(SqliteConnection connection, SqliteTransaction transaction,
        JobAuditRequest request, JobAuditConclusion conclusion, CancellationToken token)
    {
        TransferManifest manifest = request.Definition.Manifest;
        JobActionScopeObservation? scope = await ReadJobActionScopeCoreAsync(connection, transaction, manifest, token).ConfigureAwait(false);
        if (scope is null)
        {
            if (request.ActionEvidenceRequired) throw new TransferJournalException("JOB_ACTION_REQUIRED_SCOPE_MISSING");
            return; // Historical v1 observations remain historical; no silent promotion to the v2 action contract.
        }
        if (scope.AuditId != request.AuditId || scope.AuditConclusionDigest is not null || scope.Actions.Any(static row => !row.Confirmed))
            throw new TransferJournalException("JOB_ACTION_SCOPE_UNRESOLVED");
        // Kind 1 remains the historical aggregate contract; kind 5 records exact probe names.
        // A new Android batch requires kind 5 before reaching the transport. Do not upgrade old rows.
        if (scope.Actions.Count(static row => row.Kind is JobActionKind.DestinationPreflight or JobActionKind.NamedProbePreflight) != 1
            || scope.Actions.Count(static row => row.Kind == JobActionKind.NativeHelperReady) != (manifest.Plan.Destination.Kind == EndpointKind.Android ? 1 : 0))
            throw new TransferJournalException("JOB_ACTION_PREPARATION_COVERAGE_MISSING");
        HashSet<string> directories = manifest.Plan.Entries.Where(static entry => entry.Kind == TransferEntryKind.Directory)
            .Select(static entry => entry.DestinationRelativePath.ComparisonKey).ToHashSet(StringComparer.Ordinal);
        if (!directories.SetEquals(scope.Actions.Where(static row => row.Kind == JobActionKind.EnsureDirectory).Select(static row => row.MappingKey!)))
            throw new TransferJournalException("JOB_ACTION_DIRECTORY_COVERAGE_MISSING");
        int releases = scope.Actions.Count(static row => row.Kind == JobActionKind.ReleaseVerifiedStage);
        int required = manifest.Plan.Direction == TransferDirection.WindowsToAndroid && manifest.Plan.AndroidPublicationPolicy == AndroidPublicationPolicy.ExplicitExclusiveCreate
            ? conclusion.CopiedFiles : 0;
        if (releases != required) throw new TransferJournalException("JOB_ACTION_RELEASE_COVERAGE_MISSING");
        JobActionScopeObservation completed = new(manifest, request.AuditId, scope.Actions, conclusion.Digest);
        await using SqliteCommand update = connection.CreateCommand(); update.Transaction = transaction;
        update.CommandText = "UPDATE transfer_action_scopes_v1 SET audit_conclusion_digest=$conclusion,proof_digest=$proof WHERE job_id=$job AND audit_id=$audit AND proof_digest IS NULL;";
        AddJobAuditKey(update, request); update.Parameters.AddWithValue("$conclusion", conclusion.Digest); update.Parameters.AddWithValue("$proof", completed.Digest);
        if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw new TransferJournalException("JOB_ACTION_SCOPE_COMPLETION_CONCURRENT_CHANGE");
    }

    private static async ValueTask EnsureJobActionTablesAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        await using SqliteCommand create = connection.CreateCommand(); create.Transaction = transaction;
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS transfer_action_scopes_v1(
                job_id TEXT PRIMARY KEY NOT NULL REFERENCES transfer_plans(job_id),audit_id TEXT NOT NULL,manifest_digest TEXT NOT NULL,
                audit_conclusion_digest TEXT,proof_digest TEXT,CHECK((audit_conclusion_digest IS NULL)=(proof_digest IS NULL))) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_job_actions_v1(
                job_id TEXT NOT NULL REFERENCES transfer_action_scopes_v1(job_id),action_key TEXT NOT NULL,action_id TEXT NOT NULL,
                kind INTEGER NOT NULL,mapping_key TEXT,ownership_token TEXT,asset_sha256 TEXT,started_utc TEXT NOT NULL,intent_digest TEXT NOT NULL,
                evidence_code TEXT,evidence_digest TEXT,completed_utc TEXT,
                PRIMARY KEY(job_id,action_key),UNIQUE(job_id,action_id),
                CHECK((evidence_code IS NULL)=(evidence_digest IS NULL) AND (evidence_code IS NULL)=(completed_utc IS NULL))) STRICT;
            """;
        await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
