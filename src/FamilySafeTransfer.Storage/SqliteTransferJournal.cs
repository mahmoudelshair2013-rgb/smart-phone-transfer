using System.Globalization;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal : ITransferJournal, IConsecutiveCheckpointJournal, IJobAuditJournal, IReadOnlyReconciliationJournal, IDisposable
{
    internal const string DatabaseFileName = "transfer-journal.v1.sqlite3";
    private readonly string _directory;
    private readonly string _connectionString;
    private readonly IWindowsHandleInformationReader _readNamespaceInformation;
    private readonly IWindowsOpenedPathReader _readNamespacePaths;
    private readonly bool _requireIndependentAuditWitness;
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private int _creationResolved;
    private bool _disposed;

    public SqliteTransferJournal(string ownedDataDirectory, IWindowsHandleInformationReader? readNamespaceInformation = null,
        IWindowsOpenedPathReader? readNamespacePaths = null, bool requireIndependentAuditWitness = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownedDataDirectory);
        _directory = Path.GetFullPath(ownedDataDirectory);
        string databasePath = Path.Combine(_directory, DatabaseFileName);
        // Trusted injectable metadata readers, matching the existing protected-read pattern; never storage authentication.
        _readNamespaceInformation = readNamespaceInformation ?? new WindowsHandleInformationReader();
        _readNamespacePaths = readNamespacePaths ?? new WindowsOpenedPathReader();
        _requireIndependentAuditWitness = requireIndependentAuditWitness;

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5,
        }.ToString();
    }

    public async ValueTask<JournalIntent> RecordIntentAsync(
        JobId jobId,
        string itemId,
        TransferItemState targetState,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        string normalizedItemId = NormalizeItemId(itemId);
        EnsureKnownState(targetState);
        await InitializeCheckpointWriterAsync(cancellationToken).ConfigureAwait(false);
        await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken, checkpointProfile: true).ConfigureAwait(false);
        return await CommitCheckpointIntentAsync(writer.Connection, jobId, normalizedItemId, targetState,
            checkpointOnClose: true, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<TransferCheckpoint> RecordConsecutiveCheckpointAsync(JobId jobId, string itemId,
        TransferItemState targetState, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        string normalizedItemId = NormalizeItemId(itemId);
        EnsureKnownState(targetState);
        await InitializeCheckpointWriterAsync(cancellationToken).ConfigureAwait(false);
        await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken, checkpointProfile: true).ConfigureAwait(false);
        JournalIntent intent = await CommitCheckpointIntentAsync(writer.Connection, jobId, normalizedItemId, targetState,
            checkpointOnClose: false, cancellationToken).ConfigureAwait(false);

        // First FULL commit is already durable in SQLite's WAL. No transaction or external effect spans this gap.
        // Retain the original name guard and redo the physical admission checks on the live journal; do not
        // checkpoint on a refused second admission. The second write revalidates schema and rereads the intent.
        long checkpointLab = 0;
        StartCheckpointLab(ref checkpointLab);
        writer.PathLease.RevalidateWriterAdmission(cancellationToken);
        RecordCheckpointLab(ref checkpointLab, "validateBetweenCommits");
        return await CommitCheckpointOutcomeAsync(writer.Connection, intent, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask InitializeCheckpointWriterAsync(CancellationToken cancellationToken)
    {
        long checkpointLab = 0;
        StartCheckpointLab(ref checkpointLab);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        RecordCheckpointLab(ref checkpointLab, "initialize");
    }

    private static async ValueTask<JournalIntent> CommitCheckpointIntentAsync(SqliteConnection connection,
        JobId jobId, string normalizedItemId, TransferItemState targetState, bool checkpointOnClose, CancellationToken cancellationToken)
    {
        long checkpointLab = 0;
        StartCheckpointLab(ref checkpointLab);
        using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, cancellationToken, checkpointOnClose).ConfigureAwait(false);
        RecordCheckpointLab(ref checkpointLab, "admit");

        CheckpointRow? current = await ReadCheckpointRowAsync(
            connection,
            transaction,
            jobId,
            normalizedItemId,
            cancellationToken).ConfigureAwait(false);

        TransferItemState fromState = current?.State ?? TransferItemState.Planned;
        long version = current?.Version ?? 0;
        if (current?.ActiveIntentId is not null)
        {
            throw new InvalidOperationException("The transfer item already has an unresolved journal intent.");
        }

        TransferItemStateMachine.EnsureTransition(fromState, targetState);

        Guid intentId = Guid.NewGuid();
        DateTimeOffset recordedUtc = DateTimeOffset.UtcNow;
        await InsertIntentAsync(
            connection,
            transaction,
            intentId,
            jobId,
            normalizedItemId,
            fromState,
            targetState,
            recordedUtc,
            cancellationToken).ConfigureAwait(false);

        int affected = current is null
            ? await InsertInitialCheckpointAsync(
                connection,
                transaction,
                jobId,
                normalizedItemId,
                intentId,
                recordedUtc,
                cancellationToken).ConfigureAwait(false)
            : await AttachIntentToCheckpointAsync(
                connection,
                transaction,
                jobId,
                normalizedItemId,
                version,
                intentId,
                recordedUtc,
                cancellationToken).ConfigureAwait(false);

        if (affected != 1)
        {
            throw new InvalidOperationException("Concurrent journal modification detected while recording intent.");
        }

        RecordCheckpointLab(ref checkpointLab, "intentRows");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        RecordPipelineLabCommit();
        RecordCheckpointLab(ref checkpointLab, "intentCommit");
        return new JournalIntent(intentId, jobId, normalizedItemId, fromState, targetState, recordedUtc);
    }

    public async ValueTask<TransferCheckpoint> RecordOutcomeAsync(
        JournalIntent intent,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(intent);
        string normalizedItemId = NormalizeItemId(intent.ItemId);
        EnsureKnownState(intent.FromState);
        EnsureKnownState(intent.TargetState);
        await InitializeCheckpointWriterAsync(cancellationToken).ConfigureAwait(false);
        await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken, checkpointProfile: true).ConfigureAwait(false);
        return await CommitCheckpointOutcomeAsync(writer.Connection, intent with { ItemId = normalizedItemId }, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<TransferCheckpoint> CommitCheckpointOutcomeAsync(SqliteConnection connection,
        JournalIntent intent, CancellationToken cancellationToken)
    {
        long checkpointLab = 0;
        StartCheckpointLab(ref checkpointLab);
        using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, cancellationToken).ConfigureAwait(false);
        RecordCheckpointLab(ref checkpointLab, "admit");

        JournalIntent storedIntent = await ReadStoredIntentAsync(
            connection,
            transaction,
            intent.IntentId,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Journal intent does not exist.");

        if (storedIntent != intent)
        {
            throw new InvalidOperationException("Journal intent evidence does not match the durable record.");
        }

        CheckpointRow checkpoint = await ReadCheckpointRowAsync(
            connection,
            transaction,
            intent.JobId,
            intent.ItemId,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Journal checkpoint does not exist.");

        if (checkpoint.ActiveIntentId != intent.IntentId || checkpoint.State != intent.FromState)
        {
            throw new InvalidOperationException("Journal checkpoint is not bound to this intent.");
        }

        TransferItemStateMachine.EnsureTransition(checkpoint.State, intent.TargetState);
        DateTimeOffset completedUtc = DateTimeOffset.UtcNow;

        await InsertOutcomeAsync(
            connection,
            transaction,
            intent.IntentId,
            completedUtc,
            cancellationToken).ConfigureAwait(false);

        int affected = await CompleteCheckpointAsync(
            connection,
            transaction,
            intent,
            checkpoint.Version,
            completedUtc,
            cancellationToken).ConfigureAwait(false);

        if (affected != 1)
        {
            throw new InvalidOperationException("Concurrent journal modification detected while recording outcome.");
        }

        RecordCheckpointLab(ref checkpointLab, "outcomeRows");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        RecordPipelineLabCommit();
        RecordCheckpointLab(ref checkpointLab, "outcomeCommit");
        return new TransferCheckpoint(
            intent.JobId,
            intent.ItemId,
            intent.TargetState,
            checked(checkpoint.Version + 1),
            completedUtc,
            null);
    }

    public ValueTask<TransferCheckpoint?> ReadCheckpointAsync(
        JobId jobId,
        string itemId,
        CancellationToken cancellationToken)
    {
        string normalizedItemId = NormalizeItemId(itemId);
        return ReadRecordedEvidenceAsync<TransferCheckpoint?>(JournalFamily.Checkpoint, async (connection, transaction, token) =>
        {
            CheckpointRow? checkpoint = await ReadCheckpointRowAsync(connection, transaction, jobId, normalizedItemId, token).ConfigureAwait(false);
            return checkpoint is null ? null : new TransferCheckpoint(
                jobId,
                normalizedItemId,
                checkpoint.State,
                checkpoint.Version,
                checkpoint.UpdatedUtc,
                checkpoint.ActiveIntentId);
        }, null, cancellationToken);
    }

    public ValueTask<IReadOnlyList<JournalIntent>> ReadUnresolvedIntentsAsync(
        JobId jobId,
        CancellationToken cancellationToken) => ReadRecordedEvidenceAsync<IReadOnlyList<JournalIntent>>(JournalFamily.Checkpoint,
        async (connection, transaction, token) =>
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT i.intent_id, i.item_id, i.from_state, i.target_state, i.recorded_utc
            FROM journal_intents AS i
            INNER JOIN transfer_checkpoints AS c ON c.active_intent_id = i.intent_id
            WHERE i.job_id = $job_id
            ORDER BY i.recorded_utc, i.intent_id;
            """;
        command.Parameters.AddWithValue("$job_id", jobId.ToString());

        List<JournalIntent> intents = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            intents.Add(new JournalIntent(
                ParseGuid(reader.GetString(0)),
                jobId,
                reader.GetString(1),
                ReadState(reader.GetInt32(2)),
                ReadState(reader.GetInt32(3)),
                ParseTimestamp(reader.GetString(4))));
        }

        return intents.AsReadOnly();
    }, [], cancellationToken);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _initializationGate.Dispose();
        _disposed = true;
    }

    private async ValueTask EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _creationResolved) != 0) return;

        await _initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_creationResolved != 0) return;

            using (WindowsJournalReadLease path = OpenWriterPath(mayCreate: true, cancellationToken, out bool created))
            {
                // Never bootstrap a file opened by name as an existing journal, even if it is empty.
                if (created)
                {
                    await using SqliteConnection connection = await OpenWriterSqliteAsync(created: true, cancellationToken).ConfigureAwait(false);
                    path.Validate();
                    using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                    await EnsureCheckpointTablesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                    await RequireWriterSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            Volatile.Write(ref _creationResolved, 1); // Not a cached format, schema or origin decision.
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    private static async ValueTask EnsureCheckpointTablesAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS journal_intents (
                intent_id TEXT PRIMARY KEY NOT NULL,
                job_id TEXT NOT NULL,
                item_id TEXT NOT NULL,
                from_state INTEGER NOT NULL,
                target_state INTEGER NOT NULL,
                recorded_utc TEXT NOT NULL
            ) STRICT;

            CREATE TABLE IF NOT EXISTS journal_outcomes (
                intent_id TEXT PRIMARY KEY NOT NULL REFERENCES journal_intents(intent_id),
                completed_utc TEXT NOT NULL
            ) STRICT;

            CREATE TABLE IF NOT EXISTS transfer_checkpoints (
                job_id TEXT NOT NULL,
                item_id TEXT NOT NULL,
                state INTEGER NOT NULL,
                version INTEGER NOT NULL CHECK(version >= 0),
                active_intent_id TEXT NULL REFERENCES journal_intents(intent_id),
                updated_utc TEXT NOT NULL,
                PRIMARY KEY(job_id, item_id)
            ) STRICT;

            CREATE INDEX IF NOT EXISTS ix_journal_intents_job_item
                ON journal_intents(job_id, item_id, recorded_utc);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private WindowsJournalReadLease OpenWriterPath(bool mayCreate, CancellationToken token, out bool created)
    {
        try { return WindowsJournalReadLease.OpenWriterDatabase(_directory, _readNamespaceInformation, _readNamespacePaths, mayCreate, token, out created); }
        catch (TransferJournalException) { throw; }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        { throw new TransferJournalException("JOURNAL_WRITE_DATABASE_MISSING", exception); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DomainException)
        { throw new TransferJournalException("JOURNAL_WRITE_PATH_UNAVAILABLE", exception); }
    }

    private async ValueTask<JournalWriteConnection> OpenWriterAsync(CancellationToken token, bool checkpointProfile = false)
    {
#if FST_G4_JOURNAL_LAB
        checkpointProfile |= G4PipelineLabDeferCheckpointOnClose.HasValue;
#endif
        long checkpointLab = 0;
        StartCheckpointLab(ref checkpointLab, checkpointProfile);
        WindowsJournalReadLease path = OpenWriterPath(mayCreate: false, token, out _);
        try
        {
            RecordCheckpointLab(ref checkpointLab, "openProtectedPath", checkpointProfile);
            SqliteConnection connection = await OpenWriterSqliteAsync(created: false, token).ConfigureAwait(false);
            try
            {
                RecordCheckpointLab(ref checkpointLab, "openSqlite", checkpointProfile);
                path.Validate();
                RecordCheckpointLab(ref checkpointLab, "validateOpenedPath", checkpointProfile);
                return new(connection, path)
                {
#if FST_G4_JOURNAL_LAB
                    CheckpointProfile = checkpointProfile,
#endif
                };
            }
            catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
        }
        catch { path.Dispose(); throw; }
    }

    private async ValueTask<SqliteConnection> OpenWriterSqliteAsync(bool created, CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            // A refused WAL database must not have its committed frames checkpointed by our close.
            if (!created) SetCheckpointOnClose(connection, enabled: false);
            if (SQLitePCL.raw.sqlite3_db_readonly(connection.Handle!, "main") != 0)
                throw new TransferJournalException("JOURNAL_WRITE_NOT_WRITABLE");
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA main.synchronous=FULL; PRAGMA busy_timeout=5000;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (created)
            {
                command.CommandText = "PRAGMA main.journal_mode=WAL;";
                if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "wal")
                    throw new TransferJournalException("JOURNAL_WRITE_MODE_UNSUPPORTED");
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask<SqliteTransaction> BeginAdmittedWriteAsync(SqliteConnection connection, CancellationToken token,
        bool checkpointOnClose = true)
    {
        token.ThrowIfCancellationRequested();
        SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        try
        {
            await using SqliteCommand mode = connection.CreateCommand();
            mode.Transaction = transaction;
            mode.CommandText = "PRAGMA main.journal_mode;";
            if (await mode.ExecuteScalarAsync(token).ConfigureAwait(false) is not "wal")
                throw new TransferJournalException("JOURNAL_WRITE_MODE_UNSUPPORTED");
            mode.CommandText = "PRAGMA main.synchronous;";
            if (await mode.ExecuteScalarAsync(token).ConfigureAwait(false) is not 2L)
                throw new TransferJournalException("JOURNAL_WRITE_SYNC_UNSUPPORTED");
            await RequireWriterSchemaAsync(connection, transaction, token).ConfigureAwait(false);
#if FST_G4_JOURNAL_LAB
            if (G4PipelineLabDeferCheckpointOnClose is bool defer)
            {
                if (defer) G4PipelineLabBudget?.RequireAdmission(connection, token);
                checkpointOnClose &= !defer;
                G4CheckpointLabObserver?.Invoke("pipelineFullAdmission", 0);
            }
#endif
            SetCheckpointOnClose(connection, enabled: checkpointOnClose);
            return transaction;
        }
        catch { transaction.Dispose(); throw; }
    }

    private static void SetCheckpointOnClose(SqliteConnection connection, bool enabled)
    {
        int requested = enabled ? 0 : 1;
        if (SQLitePCL.raw.sqlite3_db_config(connection.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE,
            requested, out int actual) != SQLitePCL.raw.SQLITE_OK || actual != requested)
            throw new TransferJournalException("JOURNAL_WRITE_CLOSE_POLICY_UNAVAILABLE");
    }

    private async ValueTask<T> ReadRecordedEvidenceAsync<T>(JournalFamily family,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask<T>> operation, T missing, CancellationToken token)
    {
        ThrowIfDisposed(); token.ThrowIfCancellationRequested();
        try
        {
            await using GuardedJournalReadConnection? guarded = await OpenSavedJobReadOnlyAsync(token).ConfigureAwait(false);
            if (guarded is null) return missing;
            SqliteConnection connection = guarded.Connection;
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            HashSet<string> tables = await ReadJournalTablesAsync(connection, transaction, JournalReadPurpose.RecordedEvidence, token).ConfigureAwait(false);
            JournalFamily? latest = CheckSchemaFamilies(tables, "JOURNAL_READ_SCHEMA_INCOMPLETE");
            if (!latest.HasValue || latest.Value < family) return missing;
            T result = await operation(connection, transaction, token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return result;
        }
        catch (TransferJournalException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new TransferJournalException("JOURNAL_READ_UNREADABLE", exception); }
    }

    private sealed class JournalWriteConnection(SqliteConnection connection, WindowsJournalReadLease path) : IAsyncDisposable
    {
        internal SqliteConnection Connection { get; } = connection;
        internal WindowsJournalReadLease PathLease { get; } = path;
#if FST_G4_JOURNAL_LAB
        internal bool CheckpointProfile { get; init; }
#endif

        public async ValueTask DisposeAsync()
        {
#if FST_G4_JOURNAL_LAB
            long checkpointLab = 0;
            StartCheckpointLab(ref checkpointLab, CheckpointProfile);
#endif
            try { await Connection.DisposeAsync().ConfigureAwait(false); }
            finally
            {
#if FST_G4_JOURNAL_LAB
                RecordCheckpointLab(ref checkpointLab, "closeSqlite", CheckpointProfile);
#endif
                try { PathLease.Validate(); }
                finally { PathLease.Dispose(); }
#if FST_G4_JOURNAL_LAB
                RecordCheckpointLab(ref checkpointLab, "releaseProtectedPath", CheckpointProfile);
#endif
            }
        }
    }

    private static async ValueTask<CheckpointRow?> ReadCheckpointRowAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        JobId jobId,
        string itemId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT state, version, active_intent_id, updated_utc
            FROM transfer_checkpoints
            WHERE job_id = $job_id AND item_id = $item_id;
            """;
        command.Parameters.AddWithValue("$job_id", jobId.ToString());
        command.Parameters.AddWithValue("$item_id", itemId);

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Guid? activeIntentId = reader.IsDBNull(2) ? null : ParseGuid(reader.GetString(2));
        return new CheckpointRow(
            ReadState(reader.GetInt32(0)),
            reader.GetInt64(1),
            activeIntentId,
            ParseTimestamp(reader.GetString(3)));
    }

    private static async ValueTask<JournalIntent?> ReadStoredIntentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid intentId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT job_id, item_id, from_state, target_state, recorded_utc
            FROM journal_intents
            WHERE intent_id = $intent_id;
            """;
        command.Parameters.AddWithValue("$intent_id", FormatGuid(intentId));

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new JournalIntent(
            intentId,
            new JobId(ParseGuid(reader.GetString(0))),
            reader.GetString(1),
            ReadState(reader.GetInt32(2)),
            ReadState(reader.GetInt32(3)),
            ParseTimestamp(reader.GetString(4)));
    }

    private static async ValueTask InsertIntentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid intentId,
        JobId jobId,
        string itemId,
        TransferItemState fromState,
        TransferItemState targetState,
        DateTimeOffset recordedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO journal_intents(
                intent_id, job_id, item_id, from_state, target_state, recorded_utc)
            VALUES(
                $intent_id, $job_id, $item_id, $from_state, $target_state, $recorded_utc);
            """;
        command.Parameters.AddWithValue("$intent_id", FormatGuid(intentId));
        command.Parameters.AddWithValue("$job_id", jobId.ToString());
        command.Parameters.AddWithValue("$item_id", itemId);
        command.Parameters.AddWithValue("$from_state", (int)fromState);
        command.Parameters.AddWithValue("$target_state", (int)targetState);
        command.Parameters.AddWithValue("$recorded_utc", FormatTimestamp(recordedUtc));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<int> InsertInitialCheckpointAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        JobId jobId,
        string itemId,
        Guid intentId,
        DateTimeOffset recordedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO transfer_checkpoints(
                job_id, item_id, state, version, active_intent_id, updated_utc)
            VALUES(
                $job_id, $item_id, $state, 0, $intent_id, $updated_utc);
            """;
        command.Parameters.AddWithValue("$job_id", jobId.ToString());
        command.Parameters.AddWithValue("$item_id", itemId);
        command.Parameters.AddWithValue("$state", (int)TransferItemState.Planned);
        command.Parameters.AddWithValue("$intent_id", FormatGuid(intentId));
        command.Parameters.AddWithValue("$updated_utc", FormatTimestamp(recordedUtc));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<int> AttachIntentToCheckpointAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        JobId jobId,
        string itemId,
        long version,
        Guid intentId,
        DateTimeOffset recordedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE transfer_checkpoints
            SET active_intent_id = $intent_id, updated_utc = $updated_utc
            WHERE job_id = $job_id
              AND item_id = $item_id
              AND version = $version
              AND active_intent_id IS NULL;
            """;
        command.Parameters.AddWithValue("$intent_id", FormatGuid(intentId));
        command.Parameters.AddWithValue("$updated_utc", FormatTimestamp(recordedUtc));
        command.Parameters.AddWithValue("$job_id", jobId.ToString());
        command.Parameters.AddWithValue("$item_id", itemId);
        command.Parameters.AddWithValue("$version", version);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask InsertOutcomeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid intentId,
        DateTimeOffset completedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO journal_outcomes(intent_id, completed_utc)
            VALUES($intent_id, $completed_utc);
            """;
        command.Parameters.AddWithValue("$intent_id", FormatGuid(intentId));
        command.Parameters.AddWithValue("$completed_utc", FormatTimestamp(completedUtc));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<int> CompleteCheckpointAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        JournalIntent intent,
        long version,
        DateTimeOffset completedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE transfer_checkpoints
            SET state = $target_state,
                version = version + 1,
                active_intent_id = NULL,
                updated_utc = $updated_utc
            WHERE job_id = $job_id
              AND item_id = $item_id
              AND state = $from_state
              AND version = $version
              AND active_intent_id = $intent_id;
            """;
        command.Parameters.AddWithValue("$target_state", (int)intent.TargetState);
        command.Parameters.AddWithValue("$updated_utc", FormatTimestamp(completedUtc));
        command.Parameters.AddWithValue("$job_id", intent.JobId.ToString());
        command.Parameters.AddWithValue("$item_id", intent.ItemId);
        command.Parameters.AddWithValue("$from_state", (int)intent.FromState);
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$intent_id", FormatGuid(intent.IntentId));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeItemId(string itemId)
    {
        ArgumentNullException.ThrowIfNull(itemId);
        string normalized = itemId.Trim();
        if (normalized.Length is 0 or > 512 || normalized.Any(char.IsControl))
        {
            throw new DomainException("Transfer item identifier is invalid.");
        }

        return normalized;
    }

    private static void EnsureKnownState(TransferItemState state)
    {
        if (!Enum.IsDefined(state))
        {
            throw new DomainException("Transfer item state is unknown.");
        }
    }

    private static TransferItemState ReadState(int value)
    {
        TransferItemState state = (TransferItemState)value;
        EnsureKnownState(state);
        return state;
    }

    private static string FormatGuid(Guid value) => value.ToString("N", CultureInfo.InvariantCulture);

    private static Guid ParseGuid(string value) => Guid.ParseExact(value, "N");

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed record CheckpointRow(
        TransferItemState State,
        long Version,
        Guid? ActiveIntentId,
        DateTimeOffset UpdatedUtc);
}
