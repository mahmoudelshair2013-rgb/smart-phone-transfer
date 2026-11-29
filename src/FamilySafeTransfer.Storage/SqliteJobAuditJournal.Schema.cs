using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    private static async ValueTask EnsureJobAuditTablesAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        await EnsurePublicationTablesAsync(connection, transaction, token).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS transfer_job_audits_v1 (
                job_id TEXT NOT NULL REFERENCES transfer_content_manifests_v1(job_id), audit_id TEXT NOT NULL,
                schema_version INTEGER NOT NULL, manifest_digest TEXT NOT NULL, intent_digest TEXT NOT NULL,
                revision INTEGER NOT NULL CHECK(revision>0), previous_audit_id TEXT, started_utc TEXT NOT NULL,
                PRIMARY KEY(job_id,audit_id), UNIQUE(job_id,revision),
                FOREIGN KEY(job_id,previous_audit_id) REFERENCES transfer_job_audits_v1(job_id,audit_id)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_job_audit_heads_v1 (
                job_id TEXT PRIMARY KEY NOT NULL, audit_id TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>0),
                FOREIGN KEY(job_id,audit_id) REFERENCES transfer_job_audits_v1(job_id,audit_id)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_job_audit_entries_v1 (
                job_id TEXT NOT NULL, audit_id TEXT NOT NULL, entry_key TEXT NOT NULL, status INTEGER NOT NULL,
                evidence_count INTEGER NOT NULL CHECK(evidence_count BETWEEN 0 AND 2), evidence_json TEXT NOT NULL,
                entry_digest TEXT NOT NULL, PRIMARY KEY(job_id,audit_id,entry_key),
                FOREIGN KEY(job_id,audit_id) REFERENCES transfer_job_audits_v1(job_id,audit_id)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_job_audit_results_v1 (
                job_id TEXT NOT NULL, audit_id TEXT NOT NULL, had_pipeline_failures INTEGER NOT NULL,
                scope_observed_digest TEXT NOT NULL, scope_files INTEGER NOT NULL, scope_directories INTEGER NOT NULL,
                scope_unsupported INTEGER NOT NULL, scope_complete INTEGER NOT NULL, scope_code TEXT NOT NULL,
                scope_digest TEXT NOT NULL, report_digest TEXT NOT NULL, pipeline_digest TEXT NOT NULL,
                outcome INTEGER NOT NULL, copied_files INTEGER NOT NULL, existing_files INTEGER NOT NULL,
                matched_directories INTEGER NOT NULL, failed_entries INTEGER NOT NULL, scope_exact INTEGER NOT NULL,
                conclusion_digest TEXT NOT NULL, completed_utc TEXT NOT NULL, PRIMARY KEY(job_id,audit_id),
                FOREIGN KEY(job_id,audit_id) REFERENCES transfer_job_audits_v1(job_id,audit_id)
            ) STRICT;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
