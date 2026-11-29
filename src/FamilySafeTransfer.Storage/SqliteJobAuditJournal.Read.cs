using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    private static async ValueTask<JobAuditObservation?> ReadJobAuditCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, JobAuditDefinition definition, CancellationToken token)
    {
        Guid auditId;
        Guid? previous;
        long revision;
        string intent;
        DateTimeOffset started;
        bool actionsRequired;
        await using (SqliteCommand head = connection.CreateCommand())
        {
            head.Transaction = transaction;
            head.CommandText = """
                SELECT CASE WHEN length(CAST(h.audit_id AS BLOB))=32 THEN h.audit_id END,h.revision,a.revision,a.schema_version,
                    a.manifest_digest=$manifest COLLATE BINARY,
                    CASE WHEN length(CAST(a.intent_digest AS BLOB))=64 THEN a.intent_digest END,
                    CASE WHEN length(CAST(a.started_utc AS BLOB))<=48 THEN a.started_utc END,
                    CASE WHEN length(CAST(a.previous_audit_id AS BLOB))=32 THEN a.previous_audit_id END,a.previous_audit_id IS NULL,
                    (SELECT count(*) FROM transfer_job_audits_v1 WHERE job_id=$job),
                    (SELECT max(revision) FROM transfer_job_audits_v1 WHERE job_id=$job)
                FROM transfer_job_audit_heads_v1 h LEFT JOIN transfer_job_audits_v1 a
                    ON h.job_id=a.job_id AND h.audit_id=a.audit_id WHERE h.job_id=$job;
                """;
            head.Parameters.AddWithValue("$job", definition.Manifest.Plan.JobId.ToString());
            head.Parameters.AddWithValue("$manifest", definition.Manifest.Digest);
            await using SqliteDataReader read = await head.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await read.ReadAsync(token).ConfigureAwait(false))
            {
                await read.DisposeAsync().ConfigureAwait(false);
                if (await CountAuditRowsAsync(connection, transaction, definition.Manifest.Plan.JobId, null, token).ConfigureAwait(false) != 0)
                    throw new TransferJournalException("JOB_AUDIT_HEAD_MISSING");
                return null;
            }
            if (read.IsDBNull(0) || read.IsDBNull(2) || read.IsDBNull(5) || read.IsDBNull(6)
                || read.GetInt32(3) is not (1 or JobAuditRequest.CurrentSchemaVersion) || read.GetInt32(4) != 1)
                throw new TransferJournalException("JOB_AUDIT_HEAD_INVALID");
            actionsRequired = read.GetInt32(3) == JobAuditRequest.CurrentSchemaVersion;
            auditId = Guid.ParseExact(read.GetString(0), "N");
            revision = read.GetInt64(1);
            if (revision <= 0 || read.GetInt64(2) != revision || read.GetInt64(9) != revision || read.GetInt64(10) != revision
                || (!read.GetBoolean(8) && read.IsDBNull(7)))
                throw new TransferJournalException("JOB_AUDIT_HEAD_IS_NOT_LATEST");
            previous = read.GetBoolean(8) ? null : Guid.ParseExact(read.GetString(7), "N");
            if ((revision == 1) != (previous is null)) throw new TransferJournalException("JOB_AUDIT_HISTORY_INVALID");
            intent = read.GetString(5);
            started = PublicationEvidenceJson.ParseTimestamp(read.GetString(6));
        }
        if (intent != JobAuditRequest.ComputeDigest(definition, auditId, actionsRequired))
            throw new TransferJournalException("JOB_AUDIT_INTENT_CHANGED");
        await RequireFullAuditManifestAsync(connection, transaction, definition.Manifest, token).ConfigureAwait(false);
        if (previous is not null)
        {
            await using SqliteCommand parent = connection.CreateCommand();
            parent.Transaction = transaction;
            parent.CommandText = "SELECT revision FROM transfer_job_audits_v1 WHERE job_id=$job AND audit_id=$audit;";
            parent.Parameters.AddWithValue("$job", definition.Manifest.Plan.JobId.ToString());
            parent.Parameters.AddWithValue("$audit", previous.Value.ToString("N"));
            if (await parent.ExecuteScalarAsync(token).ConfigureAwait(false) is not long value || value != revision - 1)
                throw new TransferJournalException("JOB_AUDIT_HISTORY_INVALID");
        }

        StoredJobAuditResult? stored = await ReadStoredAuditResultAsync(connection, transaction,
            definition.Manifest.Plan.JobId, auditId, token).ConfigureAwait(false);
        if (stored is null)
        {
            if (await CountAuditRowsAsync(connection, transaction, definition.Manifest.Plan.JobId, auditId, token).ConfigureAwait(false) != 0)
                throw new TransferJournalException("JOB_AUDIT_PARTIAL_ROWS_WITHOUT_CONCLUSION");
            return new(auditId, revision, definition.Manifest.Digest, intent, started, null, null, actionsRequired);
        }
        JobAuditScope scope = JobAuditScope.Restore(definition, intent, stored.ScopeObservedDigest, stored.ScopeFiles,
            stored.ScopeDirectories, stored.ScopeUnsupported, stored.ScopeComplete, stored.ScopeCode);
        if (scope.Digest != stored.ScopeDigest) throw new TransferJournalException("JOB_AUDIT_SCOPE_CHANGED");
        IReadOnlyList<JobAuditEntry> entries = await ReadAuditEntriesAsync(connection, transaction, definition,
            auditId, intent, token).ConfigureAwait(false);
        JobAuditReport report = JobAuditReport.Restore(definition, intent, entries, scope, stored.HadPipelineFailures);
        if (report.Digest != stored.ReportDigest) throw new TransferJournalException("JOB_AUDIT_REPORT_CHANGED");
        (IReadOnlyList<JobAuditPipelineItem> pipeline, JobAuditPipelineCounts counts) =
            await ReadAuditPipelineAsync(connection, transaction, report, token).ConfigureAwait(false);
        JobAuditConclusion conclusion = JobAuditConclusion.Calculate(auditId, report, pipeline, counts, stored.CompletedUtc);
        if (conclusion.PipelineDigest != stored.PipelineDigest || conclusion.Digest != stored.ConclusionDigest
            || conclusion.Outcome != stored.Outcome || conclusion.CopiedFiles != stored.CopiedFiles
            || conclusion.ExistingFiles != stored.ExistingFiles || conclusion.MatchedDirectories != stored.MatchedDirectories
            || conclusion.FailedEntries != stored.FailedEntries || conclusion.ScopeExact != stored.ScopeExact)
            throw new TransferJournalException("JOB_AUDIT_CONCLUSION_CHANGED");
        if (actionsRequired)
        {
            JobActionScopeObservation actions = await ReadJobActionScopeCoreAsync(connection, transaction, definition.Manifest, token).ConfigureAwait(false)
                ?? throw new TransferJournalException("JOB_ACTION_REQUIRED_SCOPE_MISSING");
            if (actions.AuditConclusionDigest != conclusion.Digest) throw new TransferJournalException("JOB_ACTION_REQUIRED_CONCLUSION_MISSING");
        }
        return new(auditId, revision, definition.Manifest.Digest, intent, started, report, conclusion, actionsRequired);
    }

    private static async ValueTask<IReadOnlyList<JobAuditEntry>> ReadAuditEntriesAsync(SqliteConnection connection,
        SqliteTransaction transaction, JobAuditDefinition definition, Guid auditId, string intent, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CASE WHEN length(CAST(entry_key AS BLOB))<=$key_bytes THEN entry_key END,status,evidence_count,
                CASE WHEN length(CAST(evidence_json AS BLOB))<=$json_bytes THEN evidence_json END,
                CASE WHEN length(CAST(entry_digest AS BLOB))=64 THEN entry_digest END
            FROM transfer_job_audit_entries_v1 WHERE job_id=$job AND audit_id=$audit LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$job", definition.Manifest.Plan.JobId.ToString());
        command.Parameters.AddWithValue("$audit", auditId.ToString("N"));
        command.Parameters.AddWithValue("$key_bytes", TransferManifest.MaximumPathCharacters * 4);
        command.Parameters.AddWithValue("$json_bytes", PublicationEvidenceJson.MaximumBytes);
        command.Parameters.AddWithValue("$limit", definition.Manifest.Plan.Entries.Count + 1);
        List<JobAuditEntry> entries = [];
        await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await read.ReadAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count >= definition.Manifest.Plan.Entries.Count || read.IsDBNull(0) || read.IsDBNull(3) || read.IsDBNull(4)
                || read.GetInt32(2) is < 0 or > 2)
                throw new TransferJournalException("JOB_AUDIT_ENTRY_INVALID");
            JobAuditEntry entry = JobAuditEntry.Restore(definition, intent, definition.IndexForKey(read.GetString(0)),
                (JobAuditEntryStatus)read.GetInt32(1), PublicationEvidenceJson.Decode(read.GetString(3), read.GetInt32(2)));
            if (entry.Digest != read.GetString(4)) throw new TransferJournalException("JOB_AUDIT_ENTRY_CHANGED");
            entries.Add(entry);
        }
        return entries;
    }

    private static async ValueTask<StoredJobAuditResult?> ReadStoredAuditResultAsync(SqliteConnection connection,
        SqliteTransaction transaction, JobId job, Guid audit, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT had_pipeline_failures,
                CASE WHEN length(CAST(scope_observed_digest AS BLOB))=64 THEN scope_observed_digest END,
                scope_files,scope_directories,scope_unsupported,scope_complete,
                CASE WHEN length(CAST(scope_code AS BLOB))<=128 THEN scope_code END,
                CASE WHEN length(CAST(scope_digest AS BLOB))=64 THEN scope_digest END,
                CASE WHEN length(CAST(report_digest AS BLOB))=64 THEN report_digest END,
                CASE WHEN length(CAST(pipeline_digest AS BLOB))=64 THEN pipeline_digest END,
                outcome,copied_files,existing_files,matched_directories,failed_entries,scope_exact,
                CASE WHEN length(CAST(conclusion_digest AS BLOB))=64 THEN conclusion_digest END,
                CASE WHEN length(CAST(completed_utc AS BLOB))<=48 THEN completed_utc END
            FROM transfer_job_audit_results_v1 WHERE job_id=$job AND audit_id=$audit;
            """;
        command.Parameters.AddWithValue("$job", job.ToString());
        command.Parameters.AddWithValue("$audit", audit.ToString("N"));
        await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await read.ReadAsync(token).ConfigureAwait(false)) return null;
        if (new[] { 1, 6, 7, 8, 9, 16, 17 }.Any(read.IsDBNull)) throw new TransferJournalException("JOB_AUDIT_RESULT_INVALID");
        return new(ReadAuditBoolean(read, 0), read.GetString(1), read.GetInt32(2), read.GetInt32(3), read.GetInt32(4),
            ReadAuditBoolean(read, 5), read.GetString(6), read.GetString(7), read.GetString(8), read.GetString(9),
            (JobOutcome)read.GetInt32(10), read.GetInt32(11), read.GetInt32(12), read.GetInt32(13), read.GetInt32(14),
            ReadAuditBoolean(read, 15), read.GetString(16), PublicationEvidenceJson.ParseTimestamp(read.GetString(17)));
    }

    private static bool ReadAuditBoolean(SqliteDataReader read, int ordinal) => read.GetInt32(ordinal) switch
    { 0 => false, 1 => true, _ => throw new TransferJournalException("JOB_AUDIT_BOOLEAN_INVALID") };

    private static async ValueTask<long> CountAuditRowsAsync(SqliteConnection connection, SqliteTransaction transaction,
        JobId job, Guid? audit, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = audit is null ? "SELECT count(*) FROM transfer_job_audits_v1 WHERE job_id=$job;"
            : "SELECT count(*) FROM transfer_job_audit_entries_v1 WHERE job_id=$job AND audit_id=$audit;";
        command.Parameters.AddWithValue("$job", job.ToString());
        if (audit is not null) command.Parameters.AddWithValue("$audit", audit.Value.ToString("N"));
        return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false) ?? throw new TransferJournalException("JOB_AUDIT_COUNT_UNAVAILABLE"));
    }

    private sealed record StoredJobAuditResult(bool HadPipelineFailures, string ScopeObservedDigest, int ScopeFiles,
        int ScopeDirectories, int ScopeUnsupported, bool ScopeComplete, string ScopeCode, string ScopeDigest,
        string ReportDigest, string PipelineDigest, JobOutcome Outcome, int CopiedFiles, int ExistingFiles,
        int MatchedDirectories, int FailedEntries, bool ScopeExact, string ConclusionDigest, DateTimeOffset CompletedUtc);
}
