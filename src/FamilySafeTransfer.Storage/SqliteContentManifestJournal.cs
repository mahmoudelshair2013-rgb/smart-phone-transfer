using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    public async ValueTask StoreContentManifestAsync(TransferManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string database = new SqliteConnectionStringBuilder(_connectionString).DataSource;
            string root = Path.GetPathRoot(database) ?? throw new TransferJournalException("JOURNAL_SPACE_ROOT_UNKNOWN");
            DriveInfo drive = new(root);
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)
                || drive.AvailableFreeSpace < PeakSpaceBudget.Create(manifest, 4096).JournalAllowanceBytes)
                throw new TransferJournalException("JOURNAL_SPACE_BUDGET_UNAVAILABLE");
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken).ConfigureAwait(false);
            SqliteConnection connection = writer.Connection;
            using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, cancellationToken).ConfigureAwait(false);
            await EnsureContentTablesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            TransferPlan plan = manifest.Plan;
            string json = SerializePlan(plan);
            byte[] planJsonDigest = HashCanonicalPlan(json);
            bool planExists = await HasMatchingStoredPlanAsync(connection, transaction, plan, json, cancellationToken).ConfigureAwait(false);
            if (planExists)
            {
                TransferManifest existing = await ReadContentCoreAsync(connection, transaction, plan, json, cancellationToken).ConfigureAwait(false)
                    ?? throw new TransferJournalException("CONTENT_MANIFEST_LEGACY_REVALIDATION_REQUIRED");
                if (existing.Digest != manifest.Digest)
                    throw new TransferJournalException("CONTENT_MANIFEST_IDENTITY_CHANGED");
                if (writer.PathLease.ReadManifestOrigin(existing, planJsonDigest) != SavedManifestOrigin.WindowsAccountBound)
                    throw new TransferJournalException("MANIFEST_ORIGIN_REQUIRED_FOR_WRITE");
            }
            else
            {
                await using SqliteCommand insertPlan = connection.CreateCommand();
                insertPlan.Transaction = transaction;
                insertPlan.CommandText = "INSERT INTO transfer_plans(job_id,digest,plan_json) VALUES($job,$digest,$json);";
                insertPlan.Parameters.AddWithValue("$job", plan.JobId.ToString());
                insertPlan.Parameters.AddWithValue("$digest", plan.Digest);
                insertPlan.Parameters.AddWithValue("$json", json);
                await insertPlan.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using SqliteCommand header = connection.CreateCommand();
                header.Transaction = transaction;
                header.CommandText = """
                    INSERT INTO transfer_content_manifests_v1(job_id,schema_version,plan_digest,manifest_digest,file_count,total_bytes)
                    VALUES($job,$schema,$plan,$manifest,$count,$bytes);
                    """;
                header.Parameters.AddWithValue("$job", plan.JobId.ToString());
                header.Parameters.AddWithValue("$schema", manifest.SchemaVersion);
                header.Parameters.AddWithValue("$plan", plan.Digest);
                header.Parameters.AddWithValue("$manifest", manifest.Digest);
                header.Parameters.AddWithValue("$count", manifest.SourceEvidence.Count);
                header.Parameters.AddWithValue("$bytes", plan.TotalBytes);
                await header.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using SqliteCommand item = connection.CreateCommand();
                item.Transaction = transaction;
                item.CommandText = """
                    INSERT INTO transfer_source_evidence_v1(job_id,source_path,byte_length,sha256,observed_utc,method)
                    VALUES($job,$path,$length,$sha,$time,$method);
                    """;
                item.Parameters.AddWithValue("$job", plan.JobId.ToString());
                SqliteParameter path = item.Parameters.Add("$path", SqliteType.Text);
                SqliteParameter length = item.Parameters.Add("$length", SqliteType.Integer);
                SqliteParameter digest = item.Parameters.Add("$sha", SqliteType.Text);
                SqliteParameter time = item.Parameters.Add("$time", SqliteType.Text);
                SqliteParameter method = item.Parameters.Add("$method", SqliteType.Text);
                item.Prepare();
                foreach ((string sourcePath, FileEvidence evidence) in manifest.SourceEvidence)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    path.Value = sourcePath;
                    length.Value = evidence.Length;
                    digest.Value = evidence.Digest.Value;
                    time.Value = FormatTimestamp(evidence.ObservedAtUtc);
                    method.Value = evidence.Method;
                    await item.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                TransferManifest confirmed = await ReadContentCoreAsync(connection, transaction, plan, json, cancellationToken).ConfigureAwait(false)
                    ?? throw new TransferJournalException("CONTENT_MANIFEST_NOT_STORED");
                if (confirmed.Digest != manifest.Digest)
                    throw new TransferJournalException("CONTENT_MANIFEST_IDENTITY_CHANGED");
                cancellationToken.ThrowIfCancellationRequested();
                // Finish an exclusive, flushed proof before the SQL commit. A failure/power cut may
                // leave an orphan proof but must never bless a previous row or silently reuse its name.
                writer.PathLease.CreateManifestOrigin(confirmed, planJsonDigest);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            RecordPipelineLabCommit();
        }
        catch (SqliteException exception)
        {
            throw new TransferJournalException("CONTENT_MANIFEST_STORAGE_FAILED", exception);
        }
        catch (Exception exception) when (IsInvalidManifestData(exception))
        {
            throw new TransferJournalException("CONTENT_MANIFEST_INVALID_EVIDENCE", exception);
        }
    }

    public async ValueTask<TransferManifest?> ReadContentManifestAsync(TransferPlan expectedPlan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedPlan);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using GuardedJournalReadConnection? guarded = await OpenSavedJobReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            if (guarded is null) return null;
            SqliteConnection connection = guarded.Connection;
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            HashSet<string> tables = await ReadJournalTablesAsync(connection, transaction, JournalReadPurpose.Manifest, cancellationToken).ConfigureAwait(false);
            int contentTables = new[] { "transfer_content_manifests_v1", "transfer_source_evidence_v1" }.Count(tables.Contains);
            if (contentTables == 0) return null; // No automatic promotion, initialization or repair on read.
            if (contentTables != 2 || !tables.Contains("transfer_plans"))
                throw new TransferJournalException("CONTENT_MANIFEST_SCHEMA_INCOMPLETE");
            string json = SerializePlan(expectedPlan);
            TransferManifest? manifest = await ReadContentCoreAsync(connection, transaction, expectedPlan, json, cancellationToken).ConfigureAwait(false);
            if (manifest is not null) _ = guarded.PathLease.ReadManifestOrigin(manifest, HashCanonicalPlan(json));
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return manifest;
        }
        catch (TransferJournalException) { throw; }
        catch (SqliteException exception)
        {
            throw new TransferJournalException("CONTENT_MANIFEST_STORAGE_FAILED", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new TransferJournalException("CONTENT_MANIFEST_READ_UNREADABLE", exception);
        }
        catch (Exception exception) when (IsInvalidManifestData(exception))
        {
            throw new TransferJournalException("CONTENT_MANIFEST_INVALID_EVIDENCE", exception);
        }
    }

    private static byte[] HashCanonicalPlan(string json) => SHA256.HashData(Encoding.UTF8.GetBytes(json));

    private static bool IsInvalidManifestData(Exception exception) =>
        exception is DomainException or ArgumentException or InvalidCastException
            or OverflowException or FormatException or InvalidOperationException;

    private static async ValueTask<TransferManifest?> ReadContentCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, TransferPlan expected, string expectedJson, CancellationToken token)
    {
        bool planExists = await HasMatchingStoredPlanAsync(connection, transaction, expected, expectedJson, token).ConfigureAwait(false);
        await using SqliteCommand header = connection.CreateCommand();
        header.Transaction = transaction;
        header.CommandText = """
            SELECT schema_version,
                   CASE WHEN length(CAST(plan_digest AS BLOB))=64 THEN plan_digest END,
                   CASE WHEN length(CAST(manifest_digest AS BLOB))=64 THEN manifest_digest END,
                   file_count,total_bytes
            FROM transfer_content_manifests_v1 WHERE job_id=$job;
            """;
        header.Parameters.AddWithValue("$job", expected.JobId.ToString());
        string manifestDigest;
        int count;
        await using (SqliteDataReader read = await header.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await read.ReadAsync(token).ConfigureAwait(false)) return null; // Legacy is not recoverable content evidence.
            int expectedCount = expected.Entries.Count(static entry => entry.Kind == TransferEntryKind.File);
            count = read.GetInt32(3);
            if (!planExists || read.GetInt64(0) != TransferManifest.CurrentSchemaVersion
                || read.IsDBNull(1) || read.GetString(1) != expected.Digest || count != expectedCount
                || count is < 0 or > TransferManifest.MaximumEntries || read.GetInt64(4) != expected.TotalBytes)
                throw new TransferJournalException("CONTENT_MANIFEST_PLAN_MISMATCH");
            if (read.IsDBNull(2)) throw new TransferJournalException("CONTENT_MANIFEST_INVALID_DIGEST");
            manifestDigest = read.GetString(2);
            if (manifestDigest.Length != 64 || manifestDigest.Any(static c => !Uri.IsHexDigit(c)))
                throw new TransferJournalException("CONTENT_MANIFEST_INVALID_DIGEST");
        }

        Dictionary<string, FileEvidence> evidence = new(StringComparer.Ordinal);
        await using SqliteCommand rows = connection.CreateCommand();
        rows.Transaction = transaction;
        rows.CommandText = """
            SELECT CASE WHEN length(CAST(source_path AS BLOB))<=$path_bytes THEN source_path END,
                   byte_length, CASE WHEN length(CAST(sha256 AS BLOB))=64 THEN sha256 END,
                   CASE WHEN length(CAST(observed_utc AS BLOB))<=48 THEN observed_utc END,
                   CASE WHEN length(CAST(method AS BLOB))<=$method_bytes THEN method END
            FROM transfer_source_evidence_v1 WHERE job_id=$job LIMIT $limit;
            """;
        rows.Parameters.AddWithValue("$job", expected.JobId.ToString());
        rows.Parameters.AddWithValue("$limit", count + 1);
        rows.Parameters.AddWithValue("$path_bytes", TransferManifest.MaximumPathCharacters * 4);
        rows.Parameters.AddWithValue("$method_bytes", TransferManifest.MaximumEvidenceMethodLength * 4);
        try
        {
            await using SqliteDataReader read = await rows.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await read.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (evidence.Count >= count || read.IsDBNull(0) || read.IsDBNull(2) || read.IsDBNull(3) || read.IsDBNull(4))
                    throw new TransferJournalException("CONTENT_MANIFEST_INVALID_EVIDENCE");
                if (!DateTimeOffset.TryParseExact(read.GetString(3), "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out DateTimeOffset observed) || observed.Offset != TimeSpan.Zero)
                    throw new TransferJournalException("CONTENT_MANIFEST_INVALID_EVIDENCE");
                FileEvidence item = new(read.GetInt64(1), new Sha256Digest(read.GetString(2)), observed, read.GetString(4));
                if (!evidence.TryAdd(read.GetString(0), item))
                    throw new TransferJournalException("CONTENT_MANIFEST_INVALID_EVIDENCE");
            }
            TransferManifest restored = TransferManifest.Create(expected, evidence);
            if (restored.Digest != manifestDigest)
                throw new TransferJournalException("CONTENT_MANIFEST_DIGEST_MISMATCH");
            return restored;
        }
        catch (Exception exception) when (exception is DomainException or ArgumentException or InvalidCastException or OverflowException)
        {
            throw new TransferJournalException("CONTENT_MANIFEST_INVALID_EVIDENCE", exception);
        }
    }

    private static async ValueTask<bool> HasMatchingStoredPlanAsync(SqliteConnection connection,
        SqliteTransaction transaction, TransferPlan expected, string expectedJson, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        // Compare in SQLite rather than materializing untrusted, arbitrarily large stored JSON.
        command.CommandText = """
            SELECT digest=$digest COLLATE BINARY AND plan_json=$json COLLATE BINARY
            FROM transfer_plans WHERE job_id=$job;
            """;
        command.Parameters.AddWithValue("$job", expected.JobId.ToString());
        command.Parameters.AddWithValue("$digest", expected.Digest);
        command.Parameters.AddWithValue("$json", expectedJson);
        await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await read.ReadAsync(token).ConfigureAwait(false)) return false;
        if (read.GetInt32(0) != 1)
            throw new TransferJournalException("CONTENT_MANIFEST_PLAN_MISMATCH");
        return true;
    }

    private static async ValueTask EnsureContentTablesAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        await EnsureManifestTablesAsync(connection, token, transaction).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS transfer_content_manifests_v1 (
                job_id TEXT PRIMARY KEY NOT NULL REFERENCES transfer_plans(job_id),
                schema_version INTEGER NOT NULL,
                plan_digest TEXT NOT NULL,
                manifest_digest TEXT NOT NULL,
                file_count INTEGER NOT NULL CHECK(file_count BETWEEN 0 AND 1000000),
                total_bytes INTEGER NOT NULL CHECK(total_bytes>=0)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_source_evidence_v1 (
                job_id TEXT NOT NULL REFERENCES transfer_content_manifests_v1(job_id),
                source_path TEXT NOT NULL,
                byte_length INTEGER NOT NULL CHECK(byte_length>=0),
                sha256 TEXT NOT NULL,
                observed_utc TEXT NOT NULL,
                method TEXT NOT NULL,
                PRIMARY KEY(job_id,source_path)
            ) STRICT;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
