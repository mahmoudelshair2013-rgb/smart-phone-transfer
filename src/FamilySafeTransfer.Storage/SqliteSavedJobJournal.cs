using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal : IReadOnlySavedJobJournal
{
    // Explicit inspection limits, not a claim of million-file streaming qualification.
    public const int MaximumSavedPlanJsonBytes = 4 * 1024 * 1024;
    public const int MaximumSavedPlanEntries = 100_000;
    private const int MaximumSchemaDefinitionBytes = 8 * 1024;
    private static readonly Lazy<Task<JournalSchemaContract>> SupportedJournalSchema = new(BuildSupportedJournalSchemaAsync);

    private enum JournalReadPurpose { Catalog, Candidate, Manifest, Reconciliation, RecordedEvidence }
    private enum JournalFamily { Checkpoint, Plan, Content, StageCreation, Publication, Audit, Action }

    // The app adds these lazy schema groups in order. Missing trailing groups are compatible, a gap
    // inside a group or followed by a later group is not. This says nothing about who wrote the rows.
    private static readonly string[][] JournalFamilies =
    [
        ["journal_intents", "journal_outcomes", "transfer_checkpoints"],
        ["transfer_plans", "transfer_stages"],
        ["transfer_content_manifests_v1", "transfer_source_evidence_v1"],
        ["transfer_stage_creations_v1"],
        ["transfer_publications_v1", "transfer_publication_results_v1", "transfer_publication_readbacks_v1"],
        ["transfer_job_audits_v1", "transfer_job_audit_heads_v1", "transfer_job_audit_entries_v1", "transfer_job_audit_results_v1"],
        ["transfer_action_scopes_v1", "transfer_job_actions_v1"],
    ];

    private sealed record JournalSchemaObject(string Type, string Table, string? Sql);
    private sealed record JournalSchemaContract(FrozenDictionary<string, JournalSchemaObject> Objects,
        FrozenDictionary<string, string> Tables);

    public ValueTask<SavedJobCatalog> ReadSavedJobCatalogAsync(int pageSize, CancellationToken cancellationToken) =>
        ReadSavedJobCatalogAfterAsync(pageSize, after: null, cancellationToken);

    /// <summary>Keyset pagination by canonical job ID, not time or audit outcome.</summary>
    public async ValueTask<SavedJobCatalog> ReadSavedJobCatalogAfterAsync(int pageSize, JobId? after, CancellationToken cancellationToken)
    {
        ThrowIfDisposed(); cancellationToken.ThrowIfCancellationRequested();
        if (pageSize is < 1 or > SavedJobCatalog.MaximumPageSize) throw new ArgumentOutOfRangeException(nameof(pageSize));
        try
        {
            await using GuardedJournalReadConnection? guarded = await OpenSavedJobReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            if (guarded is null) return new(SavedJobCatalogState.MissingJournal, 0, [], pageSize);
            SqliteConnection connection = guarded.Connection;
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            HashSet<string> tables = await ReadJournalTablesAsync(connection, transaction, JournalReadPurpose.Catalog, cancellationToken).ConfigureAwait(false);
            if (!tables.Contains("transfer_plans")) return new(SavedJobCatalogState.MissingSchema, 0, [], pageSize);
            long total;
            await using (SqliteCommand count = connection.CreateCommand())
            {
                count.Transaction = transaction;
                count.CommandText = "SELECT count(*) FROM transfer_plans WHERE ($after IS NULL OR job_id COLLATE BINARY > $after);";
                count.Parameters.AddWithValue("$after", (object?)after?.ToString() ?? DBNull.Value);
                total = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }
            int contentTables = new[] { "transfer_content_manifests_v1", "transfer_source_evidence_v1" }.Count(tables.Contains);
            if (contentTables == 1) return new(SavedJobCatalogState.IncompleteSchema, total, [], pageSize);
            List<SavedJobCatalogEntry> entries = [];
            await using (SqliteCommand rows = connection.CreateCommand())
            {
                rows.Transaction = transaction;
                rows.CommandText = contentTables == 2 ? """
                    SELECT CASE WHEN length(CAST(p.job_id AS BLOB))=32 THEN p.job_id END,
                           CASE WHEN length(CAST(p.digest AS BLOB))=64 THEN p.digest END,
                           c.schema_version,
                           CASE WHEN length(CAST(c.manifest_digest AS BLOB))=64 THEN c.manifest_digest END,
                           c.file_count,c.total_bytes
                    FROM transfer_plans p LEFT JOIN transfer_content_manifests_v1 c ON c.job_id=p.job_id
                    WHERE ($after IS NULL OR p.job_id COLLATE BINARY > $after)
                    ORDER BY p.job_id COLLATE BINARY LIMIT $limit;
                    """ : """
                    SELECT CASE WHEN length(CAST(job_id AS BLOB))=32 THEN job_id END,
                           CASE WHEN length(CAST(digest AS BLOB))=64 THEN digest END,
                           NULL,NULL,NULL,NULL FROM transfer_plans WHERE ($after IS NULL OR job_id COLLATE BINARY > $after)
                    ORDER BY job_id COLLATE BINARY LIMIT $limit;
                    """;
                rows.Parameters.AddWithValue("$limit", pageSize);
                rows.Parameters.AddWithValue("$after", (object?)after?.ToString() ?? DBNull.Value);
                await using SqliteDataReader read = await rows.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await read.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (read.IsDBNull(0) || read.IsDBNull(1) || (!read.IsDBNull(2) && read.IsDBNull(3)))
                        throw new TransferJournalException("SAVED_JOB_CATALOG_INVALID_METADATA");
                    entries.Add(new(ParseSavedJobId(read.GetString(0)), read.GetString(1),
                        read.IsDBNull(2) ? null : read.GetInt32(2), read.IsDBNull(3) ? null : read.GetString(3),
                        read.IsDBNull(4) ? null : read.GetInt32(4), read.IsDBNull(5) ? null : read.GetInt64(5)));
                }
            }
            SavedJobCatalog catalog = new(SavedJobCatalogState.Available, total, entries, pageSize);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return catalog;
        }
        catch (TransferJournalException) { throw; }
        catch (SqliteException exception) { throw new TransferJournalException("SAVED_JOB_CATALOG_STORAGE_FAILED", exception); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("SAVED_JOB_CATALOG_UNREADABLE", exception); }
        catch (Exception exception) when (IsInvalidSavedJobData(exception))
        { throw new TransferJournalException("SAVED_JOB_CATALOG_INVALID_METADATA", exception); }
    }

    public async ValueTask<BatchTransferReport?> ReadCompletedBatchReportAsync(SavedJobReference selection, CancellationToken token)
    {
        if (!_requireIndependentAuditWitness) throw new TransferJournalException("BATCH_REPORT_HISTORY_WITNESS_REQUIRED");
        (SavedJobCandidate candidate, TransferManifest manifest) = await ReadSavedJobDefinitionAsync(selection, token).ConfigureAwait(false);
        if (candidate.ManifestOrigin != SavedManifestOrigin.WindowsAccountBound)
            throw new TransferJournalException("BATCH_REPORT_HISTORY_ORIGIN_REQUIRED");
        ReconciliationSnapshot snapshot = await ReadReconciliationSnapshotAsync(manifest.Plan, token).ConfigureAwait(false);
        return BatchReportHistory.Project(selection, snapshot, token);
    }

    public async ValueTask<SavedJobCandidate> ReadSavedJobCandidateAsync(SavedJobReference selection, CancellationToken cancellationToken) =>
        (await ReadSavedJobDefinitionAsync(selection, cancellationToken).ConfigureAwait(false)).Candidate;

    private async ValueTask<(SavedJobCandidate Candidate, TransferManifest Manifest)> ReadSavedJobDefinitionAsync(
        SavedJobReference selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection); ThrowIfDisposed(); cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using GuardedJournalReadConnection? guarded = await OpenSavedJobReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            if (guarded is null) throw new TransferJournalException("SAVED_JOB_JOURNAL_MISSING");
            SqliteConnection connection = guarded.Connection;
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            HashSet<string> tables = await ReadJournalTablesAsync(connection, transaction, JournalReadPurpose.Candidate, cancellationToken).ConfigureAwait(false);
            if (!new[] { "transfer_plans", "transfer_content_manifests_v1", "transfer_source_evidence_v1" }.All(tables.Contains))
                throw new TransferJournalException("SAVED_JOB_CONTENT_SCHEMA_UNAVAILABLE");
            string json;
            await using (SqliteCommand row = connection.CreateCommand())
            {
                row.Transaction = transaction;
                // Bound the untrusted blob before materializing/decoding it. Never repair or initialize here.
                row.CommandText = """
                    SELECT CASE WHEN length(CAST(digest AS BLOB))=64 THEN digest END,
                           length(CAST(plan_json AS BLOB)),
                           CASE WHEN length(CAST(plan_json AS BLOB)) BETWEEN 1 AND $maximum THEN plan_json END
                    FROM transfer_plans WHERE job_id=$job LIMIT 2;
                    """;
                row.Parameters.AddWithValue("$maximum", MaximumSavedPlanJsonBytes);
                row.Parameters.AddWithValue("$job", selection.JobId.ToString());
                await using SqliteDataReader read = await row.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await read.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new TransferJournalException("SAVED_JOB_NOT_FOUND");
                if (read.IsDBNull(0) || read.GetString(0) != selection.PlanDigest)
                    throw new TransferJournalException("SAVED_JOB_SELECTION_CHANGED");
                if (read.IsDBNull(1) || read.GetInt64(1) is < 1 or > MaximumSavedPlanJsonBytes || read.IsDBNull(2))
                    throw new TransferJournalException("SAVED_JOB_PLAN_SIZE_UNSUPPORTED");
                json = read.GetString(2);
                if (await read.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new TransferJournalException("SAVED_JOB_SELECTION_AMBIGUOUS");
            }
            TransferPlan plan = ParseSavedPlan(json, selection, cancellationToken);
            TransferManifest manifest = await ReadContentCoreAsync(connection, transaction, plan, json, cancellationToken).ConfigureAwait(false)
                ?? throw new TransferJournalException("SAVED_JOB_CONTENT_MISSING");
            if (manifest.Digest != selection.ManifestDigest) throw new TransferJournalException("SAVED_JOB_SELECTION_CHANGED");
            _ = new JobAuditDefinition(manifest); // Also reject case-aliasing source identities.
            byte[] planJsonDigest = HashCanonicalPlan(json);
            SavedManifestOrigin origin = guarded.PathLease.ReadManifestOrigin(manifest, planJsonDigest);
            SavedJobCandidate candidate = SavedJobCandidate.ForReview(manifest, Convert.ToHexStringLower(planJsonDigest), origin);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (candidate, manifest);
        }
        catch (TransferJournalException) { throw; }
        catch (SqliteException exception) { throw new TransferJournalException("SAVED_JOB_READ_STORAGE_FAILED", exception); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("SAVED_JOB_READ_UNREADABLE", exception); }
        catch (Exception exception) when (IsInvalidSavedJobData(exception))
        { throw new TransferJournalException("SAVED_JOB_INVALID_PLAN", exception); }
    }

    private ValueTask<GuardedJournalReadConnection?> OpenSavedJobReadOnlyAsync(CancellationToken token) =>
        GuardedJournalReadConnection.OpenAsync(_connectionString, _readNamespaceInformation, _readNamespacePaths, token);

    private static async ValueTask<HashSet<string>> ReadJournalTablesAsync(SqliteConnection connection, SqliteTransaction transaction,
        JournalReadPurpose purpose, CancellationToken token)
    {
        await RequireJournalFormatAsync(connection, transaction, "JOURNAL_READ_FORMAT_UNSUPPORTED", token).ConfigureAwait(false);
        // Preserve refusal of the historically reserved metadata names. Do not call table-valued PRAGMAs on this database.
        await using (SqliteCommand names = connection.CreateCommand())
        {
            names.Transaction = transaction;
            names.CommandText = "SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE name COLLATE NOCASE IN ('pragma_table_list','pragma_table_xinfo'));";
            if ((long)(await names.ExecuteScalarAsync(token).ConfigureAwait(false))! != 0)
                throw new TransferJournalException("SAVED_JOB_SCHEMA_METADATA_NAME_COLLISION");
        }
        string failure = purpose switch
        {
            JournalReadPurpose.Catalog or JournalReadPurpose.Candidate => "SAVED_JOB_SCHEMA_UNSUPPORTED",
            JournalReadPurpose.Manifest => "CONTENT_MANIFEST_SCHEMA_UNSUPPORTED",
            JournalReadPurpose.Reconciliation => "RECONCILIATION_SCHEMA_UNSUPPORTED",
            JournalReadPurpose.RecordedEvidence => "JOURNAL_READ_SCHEMA_UNSUPPORTED",
            _ => throw new ArgumentOutOfRangeException(nameof(purpose)),
        };
        FrozenDictionary<string, string> approved = (await SupportedJournalSchema.Value.WaitAsync(token).ConfigureAwait(false)).Tables;
        HashSet<string> tables = new(StringComparer.Ordinal);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$max", MaximumSchemaDefinitionBytes);
        string[] parameters = new string[approved.Count];
        int index = 0;
        foreach (string table in approved.Keys)
        {
            string parameter = FormattableString.Invariant($"$table{index}");
            parameters[index++] = parameter;
            command.Parameters.AddWithValue(parameter, table);
        }
        command.CommandText = $"""
            SELECT name,type,tbl_name,rootpage,CASE WHEN length(CAST(sql AS BLOB)) BETWEEN 1 AND $max THEN sql END
            FROM main.sqlite_schema WHERE name COLLATE NOCASE IN ({string.Join(',', parameters)});
            """;
        await using SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await read.ReadAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            string name = read.GetString(0), type = read.GetString(1);
            // Retain the existing empty-catalog behavior for a view named like the plan table. It is never queried.
            if (purpose == JournalReadPurpose.Catalog && name == "transfer_plans" && type == "view") continue;
            if (type != "table" || read.GetString(2) != name || read.GetInt64(3) <= 0 || read.IsDBNull(4)
                || !approved.TryGetValue(name, out string? definition) || definition != NormalizeSchemaLineEndings(read.GetString(4))
                || !tables.Add(name))
                throw new TransferJournalException(failure);
        }
        return tables;
    }

    private static async ValueTask RequireJournalFormatAsync(SqliteConnection connection, SqliteTransaction transaction,
        string evidenceCode, CancellationToken token)
    {
        // The currently shipped format has unstamped logical headers. Zero is not proof of origin.
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA main.application_id;";
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not 0L)
            throw new TransferJournalException(evidenceCode);
        command.CommandText = "PRAGMA main.user_version;";
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not 0L)
            throw new TransferJournalException(evidenceCode);
    }

    private static async ValueTask RequireWriterSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        const string failure = "JOURNAL_WRITE_SCHEMA_UNSUPPORTED";
        await RequireJournalFormatAsync(connection, transaction, "JOURNAL_WRITE_FORMAT_UNSUPPORTED", token).ConfigureAwait(false);
        JournalSchemaContract approved = await SupportedJournalSchema.Value.WaitAsync(token).ConfigureAwait(false);
        HashSet<string> observed = new(StringComparer.Ordinal);
        HashSet<string> tables = new(StringComparer.Ordinal);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CASE WHEN length(CAST(name AS BLOB)) BETWEEN 1 AND 128 THEN name END,type,
                   CASE WHEN length(CAST(tbl_name AS BLOB)) BETWEEN 1 AND 128 THEN tbl_name END,rootpage,sql IS NULL,
                   CASE WHEN length(CAST(sql AS BLOB)) BETWEEN 1 AND $max THEN sql END
            FROM main.sqlite_schema LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$max", MaximumSchemaDefinitionBytes);
        command.Parameters.AddWithValue("$limit", approved.Objects.Count + 1);
        await using (SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await read.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (read.IsDBNull(0) || !approved.Objects.TryGetValue(read.GetString(0), out JournalSchemaObject? expected)
                    || read.GetString(1) != expected.Type || read.IsDBNull(2) || read.GetString(2) != expected.Table
                    || read.GetInt64(3) <= 0 || (expected.Sql is null
                        ? read.GetInt64(4) != 1
                        : read.IsDBNull(5) || NormalizeSchemaLineEndings(read.GetString(5)) != expected.Sql)
                    || !observed.Add(read.GetString(0)))
                    throw new TransferJournalException(failure);
                if (expected.Type == "table") tables.Add(expected.Table);
            }
        if (!tables.Contains(JournalFamilies[0][0]) || !CheckSchemaFamilies(tables, failure).HasValue
            || approved.Objects.Any(entry => tables.Contains(entry.Value.Table) && !observed.Contains(entry.Key)))
            throw new TransferJournalException(failure);
    }

    private static JournalFamily? CheckSchemaFamilies(HashSet<string> tables, string failure)
    {
        JournalFamily? latest = null;
        bool missing = false;
        for (int index = 0; index < JournalFamilies.Length; index++)
        {
            string[] family = JournalFamilies[index];
            int count = family.Count(tables.Contains);
            if (count == 0) missing = true;
            else if (missing || count != family.Length) throw new TransferJournalException(failure);
            else latest = (JournalFamily)index;
        }
        return latest;
    }

    // Canonicalize the shipped DDL once, in a private in-memory database. Do not execute user schema text or write to the journal.
    private static async Task<JournalSchemaContract> BuildSupportedJournalSchemaAsync()
    {
        const int knownTableCount = 17;
        await using SqliteConnection schema = new("Data Source=:memory:;Cache=Private;Pooling=False;Foreign Keys=True");
        CancellationToken token = CancellationToken.None;
        await schema.OpenAsync(token).ConfigureAwait(false);
        using SqliteTransaction transaction = schema.BeginTransaction();
        await EnsureCheckpointTablesAsync(schema, transaction, token).ConfigureAwait(false);
        await EnsureJobAuditTablesAsync(schema, transaction, token).ConfigureAwait(false); // Includes plans, content, stages and publication.
        await EnsureJobActionTablesAsync(schema, transaction, token).ConfigureAwait(false);
        Dictionary<string, JournalSchemaObject> objects = new(StringComparer.Ordinal);
        Dictionary<string, string> tables = new(knownTableCount, StringComparer.Ordinal);
        await using SqliteCommand command = schema.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name,type,tbl_name,rootpage,sql FROM main.sqlite_schema;";
        await using (SqliteDataReader read = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await read.ReadAsync(token).ConfigureAwait(false))
            {
                string name = read.GetString(0), type = read.GetString(1), table = read.GetString(2);
                string? sql = read.IsDBNull(4) ? null : NormalizeSchemaLineEndings(read.GetString(4));
                if (type is not ("table" or "index") || read.GetInt64(3) <= 0
                    || (sql is not null && Encoding.UTF8.GetByteCount(sql) > MaximumSchemaDefinitionBytes))
                    throw new InvalidOperationException("The journal schema contract includes an unreviewed object.");
                objects.Add(name, new(type, table, sql));
                if (type == "table") tables.Add(name, sql ?? throw new InvalidOperationException("The journal table has no definition."));
            }
        if (tables.Count != knownTableCount || !tables.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(JournalFamilies.SelectMany(static group => group)))
            throw new InvalidOperationException("The journal schema contract has not been reviewed for this definition set.");
        return new(objects.ToFrozenDictionary(StringComparer.Ordinal), tables.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static string NormalizeSchemaLineEndings(string sql) => sql.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static JobId ParseSavedJobId(string value)
    {
        if (!Guid.TryParseExact(value, "N", out Guid id) || id == Guid.Empty || id.ToString("N") != value)
            throw new DomainException("Saved job identity is not canonical.");
        return new(id);
    }

    private static bool IsInvalidSavedJobData(Exception exception) => IsInvalidManifestData(exception)
        || exception is JsonException or KeyNotFoundException or NotSupportedException;
}
