using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    public async ValueTask BeginJobAuditAsync(JobAuditRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_requireIndependentAuditWitness && !request.ActionEvidenceRequired)
            throw new TransferJournalException("AUDIT_WITNESS_REQUIRED_AUDIT_FORMAT");
        bool freshJobRequired = await WriteJobAuditTransactionAsync<bool>(async (connection, transaction, lease, token) =>
        {
            TransferManifest manifest = request.Definition.Manifest;
            await RequireFullAuditManifestAsync(connection, transaction, manifest, token).ConfigureAwait(false);
            JobAuditObservation? previous = await ReadJobAuditCoreAsync(connection, transaction, request.Definition, token).ConfigureAwait(false);
            if (_requireIndependentAuditWitness)
                await RequireWitnessedObservationAsync(lease, connection, transaction, manifest, previous, token).ConfigureAwait(false);
            if (previous is not null && previous.Conclusion is null)
                throw new TransferJournalException("JOB_AUDIT_INCOMPLETE_RECONCILIATION_REQUIRED");
            long revision = checked((previous?.Revision ?? 0) + 1);
            await using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO transfer_job_audits_v1(job_id,audit_id,schema_version,manifest_digest,intent_digest,revision,previous_audit_id,started_utc)
                VALUES($job,$audit,$schema,$manifest,$intent,$revision,$previous,$utc);
                INSERT INTO transfer_job_audit_heads_v1(job_id,audit_id,revision) VALUES($job,$audit,$revision)
                ON CONFLICT(job_id) DO UPDATE SET audit_id=excluded.audit_id,revision=excluded.revision;
                """;
            AddJobAuditKey(insert, request);
            insert.Parameters.AddWithValue("$schema", request.SchemaVersion);
            insert.Parameters.AddWithValue("$manifest", request.Definition.Manifest.Digest);
            insert.Parameters.AddWithValue("$intent", request.Digest);
            insert.Parameters.AddWithValue("$revision", revision);
            insert.Parameters.AddWithValue("$previous", previous is null ? DBNull.Value : previous.AuditId.ToString("N"));
            insert.Parameters.AddWithValue("$utc", FormatTimestamp(DateTimeOffset.UtcNow));
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            JobAuditObservation current = await RequireCurrentJobAuditAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (current.Conclusion is not null || current.Report is not null || current.Revision != revision)
                throw new TransferJournalException("JOB_AUDIT_INTENT_NOT_STORED");
            if (_requireIndependentAuditWitness)
                lease.CreateAuditWitness(manifest, current, previous is null
                    ? WindowsJournalReadLease.AuditWitnessStage.Begun : WindowsJournalReadLease.AuditWitnessStage.Retired, null, token);
            return request.ActionEvidenceRequired && previous is not null;
        }, cancellationToken).ConfigureAwait(false);
        // Record the rejected attempt as the latest pending audit before returning. Never leave an older success as its outcome.
        if (freshJobRequired) throw new TransferJournalException("JOB_AUDIT_FRESH_JOB_REQUIRED");
    }

    public ValueTask<JobAuditConclusion> CompleteJobAuditAsync(JobAuditRequest request, JobAuditReport report,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(report);
        if (report.IntentDigest != request.Digest || report.Definition.Manifest.Digest != request.Definition.Manifest.Digest)
            throw new DomainException("Job audit report differs from its immutable request.");
        if (_requireIndependentAuditWitness && !request.ActionEvidenceRequired)
            throw new TransferJournalException("AUDIT_WITNESS_REQUIRED_AUDIT_FORMAT");
        return WriteJobAuditTransactionAsync(async (connection, transaction, lease, token) =>
        {
            TransferManifest manifest = request.Definition.Manifest;
            JobAuditObservation current = await RequireCurrentJobAuditAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (_requireIndependentAuditWitness)
                await RequireWitnessedObservationAsync(lease, connection, transaction, manifest, current, token, forCompletion: true).ConfigureAwait(false);
            if (current.Conclusion is not null)
            {
                if (current.Report?.Digest != report.Digest) throw new TransferJournalException("JOB_AUDIT_COMPLETION_CHANGED");
                _ = await ReadJobActionScopeCoreAsync(connection, transaction, request.Definition.Manifest, token).ConfigureAwait(false);
                return current.Conclusion;
            }
            (IReadOnlyList<JobAuditPipelineItem> pipeline, JobAuditPipelineCounts counts) =
                await ReadAuditPipelineAsync(connection, transaction, report, token).ConfigureAwait(false);
            JobAuditConclusion conclusion = JobAuditConclusion.Calculate(request.AuditId, report, pipeline, counts, DateTimeOffset.UtcNow);
            await CompleteActionScopeForAuditAsync(connection, transaction, request, conclusion, token).ConfigureAwait(false);

            await using SqliteCommand item = connection.CreateCommand();
            item.Transaction = transaction;
            item.CommandText = """
                INSERT INTO transfer_job_audit_entries_v1(job_id,audit_id,entry_key,status,evidence_count,evidence_json,entry_digest)
                VALUES($job,$audit,$key,$status,$count,$json,$digest);
                """;
            AddJobAuditKey(item, request);
            SqliteParameter key = item.Parameters.Add("$key", SqliteType.Text);
            SqliteParameter status = item.Parameters.Add("$status", SqliteType.Integer);
            SqliteParameter count = item.Parameters.Add("$count", SqliteType.Integer);
            SqliteParameter json = item.Parameters.Add("$json", SqliteType.Text);
            SqliteParameter digest = item.Parameters.Add("$digest", SqliteType.Text);
            item.Prepare();
            foreach (JobAuditEntry entry in report.Entries.Values)
            {
                token.ThrowIfCancellationRequested();
                key.Value = entry.EntryKey; status.Value = (int)entry.Status; count.Value = entry.Files.Count;
                json.Value = PublicationEvidenceJson.Encode(entry.Files.ToArray()); digest.Value = entry.Digest;
                await item.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            await using SqliteCommand result = connection.CreateCommand();
            result.Transaction = transaction;
            result.CommandText = """
                INSERT INTO transfer_job_audit_results_v1(job_id,audit_id,had_pipeline_failures,scope_observed_digest,scope_files,
                    scope_directories,scope_unsupported,scope_complete,scope_code,scope_digest,report_digest,pipeline_digest,
                    outcome,copied_files,existing_files,matched_directories,failed_entries,scope_exact,conclusion_digest,completed_utc)
                VALUES($job,$audit,$prior,$scope,$files,$directories,$unsupported,$complete,$code,$scope_digest,$report,$pipeline,
                    $outcome,$copied,$existing,$matched_directories,$failed,$exact,$conclusion,$utc);
                """;
            AddJobAuditKey(result, request);
            result.Parameters.AddWithValue("$prior", report.HadPipelineFailures ? 1 : 0);
            result.Parameters.AddWithValue("$scope", report.Scope.ObservedDigest);
            result.Parameters.AddWithValue("$files", report.Scope.Files);
            result.Parameters.AddWithValue("$directories", report.Scope.Directories);
            result.Parameters.AddWithValue("$unsupported", report.Scope.Unsupported);
            result.Parameters.AddWithValue("$complete", report.Scope.Complete ? 1 : 0);
            result.Parameters.AddWithValue("$code", report.Scope.EvidenceCode);
            result.Parameters.AddWithValue("$scope_digest", report.Scope.Digest);
            result.Parameters.AddWithValue("$report", report.Digest);
            result.Parameters.AddWithValue("$pipeline", conclusion.PipelineDigest);
            result.Parameters.AddWithValue("$outcome", (int)conclusion.Outcome);
            result.Parameters.AddWithValue("$copied", conclusion.CopiedFiles);
            result.Parameters.AddWithValue("$existing", conclusion.ExistingFiles);
            result.Parameters.AddWithValue("$matched_directories", conclusion.MatchedDirectories);
            result.Parameters.AddWithValue("$failed", conclusion.FailedEntries);
            result.Parameters.AddWithValue("$exact", conclusion.ScopeExact ? 1 : 0);
            result.Parameters.AddWithValue("$conclusion", conclusion.Digest);
            result.Parameters.AddWithValue("$utc", FormatTimestamp(conclusion.CompletedUtc));
            await result.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            JobAuditObservation stored = await RequireCurrentJobAuditAsync(connection, transaction, request, token).ConfigureAwait(false);
            if (stored.Conclusion != conclusion || stored.Report?.Digest != report.Digest)
                throw new TransferJournalException("JOB_AUDIT_COMPLETION_NOT_STORED");
            if (_requireIndependentAuditWitness)
            {
                string snapshotDigest = (await ReadContentReconciliationAsync(connection, transaction, manifest, stored,
                    SavedManifestOrigin.WindowsAccountBound, token).ConfigureAwait(false)).Digest;
                lease.CreateAuditWitness(manifest, stored, WindowsJournalReadLease.AuditWitnessStage.Sealed, snapshotDigest, token);
            }
            return conclusion;
        }, cancellationToken);
    }

    public async ValueTask<JobAuditObservation?> ReadJobAuditAsync(TransferManifest expectedManifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedManifest);
        if (_requireIndependentAuditWitness)
        {
            ReconciliationSnapshot snapshot = await ReadReconciliationSnapshotAsync(expectedManifest.Plan, cancellationToken).ConfigureAwait(false);
            if (snapshot.Manifest is { } observed && observed.Digest != expectedManifest.Digest)
                throw new TransferJournalException("JOB_AUDIT_MANIFEST_CHANGED");
            return snapshot.Audit;
        }

        JobAuditDefinition definition = new(expectedManifest);
        return await JobAuditTransactionAsync(false, (connection, transaction, token) =>
            ReadJobAuditCoreAsync(connection, transaction, definition, token), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<T> JobAuditTransactionAsync<T>(bool write,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask<T>> operation, CancellationToken token)
    {
        if (write)
            return await WriteJobAuditTransactionAsync((connection, transaction, _, ct) =>
                operation(connection, transaction, ct), token).ConfigureAwait(false);
        try
        {
            return await ReadRecordedEvidenceAsync(JournalFamily.Audit, operation, default!, token).ConfigureAwait(false);
        }
        catch (SqliteException exception) { throw new TransferJournalException("JOB_AUDIT_STORAGE_FAILED", exception); }
        catch (Exception exception) when (IsInvalidManifestData(exception) || exception is JsonException)
        { throw new TransferJournalException("JOB_AUDIT_INVALID_RECORD", exception); }
    }

    private async ValueTask<T> WriteJobAuditTransactionAsync<T>(
        Func<SqliteConnection, SqliteTransaction, WindowsJournalReadLease, CancellationToken, ValueTask<T>> operation, CancellationToken token)
    {
        ThrowIfDisposed(); token.ThrowIfCancellationRequested();
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            await using JournalWriteConnection writer = await OpenWriterAsync(token).ConfigureAwait(false);
            SqliteConnection connection = writer.Connection;
            using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, token).ConfigureAwait(false);
            await EnsureJobAuditTablesAsync(connection, transaction, token).ConfigureAwait(false);
            T result = await operation(connection, transaction, writer.PathLease, token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            RecordPipelineLabCommit();
            return result;
        }
        catch (SqliteException exception) { throw new TransferJournalException("JOB_AUDIT_STORAGE_FAILED", exception); }
        catch (Exception exception) when (IsInvalidManifestData(exception) || exception is JsonException)
        { throw new TransferJournalException("JOB_AUDIT_INVALID_RECORD", exception); }
    }

    private static async ValueTask RequireWitnessedObservationAsync(WindowsJournalReadLease lease, SqliteConnection connection,
        SqliteTransaction transaction, TransferManifest manifest, JobAuditObservation? audit, CancellationToken token, bool forCompletion = false)
    {
        SavedManifestOrigin origin = lease.ReadManifestOrigin(manifest, HashCanonicalPlan(SerializePlan(manifest.Plan)));
        if (origin != SavedManifestOrigin.WindowsAccountBound)
            throw new TransferJournalException("AUDIT_WITNESS_MANIFEST_REQUIRED");
        string? snapshotDigest = audit?.Conclusion is null ? null
            : (await ReadContentReconciliationAsync(connection, transaction, manifest, audit, origin, token).ConfigureAwait(false)).Digest;
        lease.RequireAuditWitness(manifest, audit, snapshotDigest, token, forCompletion);
    }

    private static async ValueTask<JobAuditObservation> RequireCurrentJobAuditAsync(SqliteConnection connection,
        SqliteTransaction transaction, JobAuditRequest request, CancellationToken token)
    {
        JobAuditObservation observation = await ReadJobAuditCoreAsync(connection, transaction, request.Definition, token).ConfigureAwait(false)
            ?? throw new TransferJournalException("JOB_AUDIT_INTENT_REQUIRED");
        if (observation.AuditId != request.AuditId || observation.IntentDigest != request.Digest)
            throw new TransferJournalException("JOB_AUDIT_REQUEST_IS_NOT_CURRENT");
        return observation;
    }

    private static async ValueTask RequireFullAuditManifestAsync(SqliteConnection connection, SqliteTransaction transaction,
        TransferManifest expected, CancellationToken token)
    {
        TransferManifest stored = await ReadContentCoreAsync(connection, transaction, expected.Plan, SerializePlan(expected.Plan), token).ConfigureAwait(false)
            ?? throw new TransferJournalException("JOB_AUDIT_CONTENT_MANIFEST_REQUIRED");
        if (stored.Digest != expected.Digest) throw new TransferJournalException("JOB_AUDIT_MANIFEST_CHANGED");
    }

    private static void AddJobAuditKey(SqliteCommand command, JobAuditRequest request)
    {
        command.Parameters.AddWithValue("$job", request.Definition.Manifest.Plan.JobId.ToString());
        command.Parameters.AddWithValue("$audit", request.AuditId.ToString("N"));
    }
}
