using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

/// <summary>A new live-only WAL journal for staging observations. No existing journal is ever adopted for writes.</summary>
internal sealed partial class SqliteLengthOnlyStageLedger : ILengthOnlyWindowsStageLedger, IAsyncDisposable
{
    internal const string DatabaseFileName = "fast-stage.v1.sqlite3";
    private const int ApplicationId = 0x46535446; // FSTF
    private const int SchemaVersion = 3;
    private static readonly Dictionary<string, string> Tables = new(StringComparer.Ordinal)
    {
        ["fast_scope"] = """
            CREATE TABLE fast_scope (
                row_id INTEGER PRIMARY KEY NOT NULL CHECK(row_id=1), job TEXT NOT NULL,
                plan TEXT NOT NULL, generation TEXT NOT NULL
            ) STRICT
            """,
        ["fast_intent"] = """
            CREATE TABLE fast_intent (
                entry INTEGER PRIMARY KEY NOT NULL CHECK(entry>=0 AND entry<4096),
                source TEXT NOT NULL, dest TEXT NOT NULL, stage TEXT NOT NULL, owner TEXT NOT NULL,
                wanted INTEGER NOT NULL CHECK(wanted>=0)
            ) STRICT
            """,
        ["fast_allocated"] = """
            CREATE TABLE fast_allocated (
                entry INTEGER PRIMARY KEY NOT NULL REFERENCES fast_intent(entry),
                volume TEXT NOT NULL CHECK(length(volume)=16), object_id TEXT NOT NULL CHECK(length(object_id)=32)
            ) STRICT
            """,
        ["fast_received"] = """
            CREATE TABLE fast_received (
                entry INTEGER PRIMARY KEY NOT NULL REFERENCES fast_allocated(entry),
                length INTEGER NOT NULL CHECK(length>=0),
                assurance TEXT NOT NULL CHECK(assurance='LENGTH_ONLY_STAGE_CONTENT_NOT_VERIFIED')
            ) STRICT
            """,
        ["fast_publish_intent"] = """
            CREATE TABLE fast_publish_intent (
                entry INTEGER PRIMARY KEY NOT NULL REFERENCES fast_received(entry),
                final_path TEXT NOT NULL
            ) STRICT
            """,
        ["fast_final_observed"] = """
            CREATE TABLE fast_final_observed (
                entry INTEGER PRIMARY KEY NOT NULL REFERENCES fast_publish_intent(entry),
                volume TEXT NOT NULL CHECK(length(volume)=16), object_id TEXT NOT NULL CHECK(length(object_id)=32),
                length INTEGER NOT NULL CHECK(length>=0),
                assurance TEXT NOT NULL CHECK(assurance='LENGTH_ONLY_PUBLISHED_CONTENT_NOT_VERIFIED')
            ) STRICT
            """,
        ["fast_job_conclusion"] = """
            CREATE TABLE fast_job_conclusion (
                row_id INTEGER PRIMARY KEY NOT NULL REFERENCES fast_scope(row_id) CHECK(row_id=1),
                files INTEGER NOT NULL CHECK(files>0), directories INTEGER NOT NULL CHECK(directories>=0),
                bytes INTEGER NOT NULL CHECK(bytes>=0),
                assurance TEXT NOT NULL CHECK(assurance='LENGTH_ONLY_JOB_CONTENT_NOT_VERIFIED')
            ) STRICT
            """,
    };

    private readonly WindowsJournalReadLease _path;
    private readonly SqliteConnection _connection;
    private readonly LengthOnlyWindowsStageRequest _owner;
    private readonly LengthOnlyWindowsSpaceBudget? _publicationSpace;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, Attempt> _active = [];
    private readonly HashSet<string> _stagePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tokens = new(StringComparer.Ordinal);
    private bool _retired;
    private bool _conclusionStarted;
    private int _closed;

    private enum Step { Intent, Allocated, Received, PublishIntent, FinalObserved }
    private sealed record Attempt(LengthOnlyWindowsStageRequest Request, Step Step, WindowsFileObjectId? Identity);

    private SqliteLengthOnlyStageLedger(WindowsJournalReadLease path, SqliteConnection connection, LengthOnlyWindowsStageRequest owner,
        LengthOnlyWindowsSpaceBudget? publicationSpace, TreeDirectoryState? tree)
    {
        _path = path; _connection = connection; _owner = owner; _publicationSpace = publicationSpace;
        _tree = tree;
        ActiveSchemaVersion = SchemaVersion;
        ActiveTables = Tables;
        if (owner.SelectedNameApproval is not null)
        {
            ActiveSchemaVersion = tree is null ? 8 : 9;
            ActiveTables = tree is null ? SelectedNameTables.Value : SelectedTreeTables.Value;
        }
#if FST_G4_JOURNAL_LAB
        else if (tree is not null)
        {
            ActiveSchemaVersion = owner.ConflictPlanLab is not null ? 7 : tree.Reused is null ? 5 : 6;
            ActiveTables = owner.ConflictPlanLab is not null ? ReviewedTreeTablesLab.Value
                : tree.Reused is null ? TreeTables.Value : PopulatedTreeTables.Value;
        }
        else if (owner.ConflictPlanLab is not null)
        {
            ActiveSchemaVersion = ConflictSchemaVersionLab;
            ActiveTables = ConflictTablesLab.Value;
        }
#endif
    }

    internal string DatabasePath => _path.DatabasePath;
    private int ActiveSchemaVersion { get; }
    private Dictionary<string, string> ActiveTables { get; }

    internal static ValueTask<SqliteLengthOnlyStageLedger> CreateNewAsync(string privateJobsRoot,
        LengthOnlyWindowsStageRequest owner, CancellationToken token) => CreateCoreAsync(privateJobsRoot, owner, false, token);

    internal static ValueTask<SqliteLengthOnlyStageLedger> CreateNewForPublicationAsync(string privateJobsRoot,
        LengthOnlyWindowsStageRequest owner, CancellationToken token) => CreateCoreAsync(privateJobsRoot, owner, true, token);

    private static async ValueTask<SqliteLengthOnlyStageLedger> CreateCoreAsync(string privateJobsRoot,
        LengthOnlyWindowsStageRequest owner, bool forPublication, CancellationToken token, bool tree = false,
        IReadOnlyDictionary<int, WindowsFileObjectId>? reusedTreeDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateJobsRoot);
        token.ThrowIfCancellationRequested();
        if (owner.SelectedNameApproval is not null)
        {
            if (!forPublication || tree != owner.Plan.Entries.Any(static row => row.Kind == TransferEntryKind.Directory)
                || tree != (reusedTreeDirectories is not null) || RequireSelectedNameRequest(owner) is null)
                throw Refused("SELECTED_PUBLICATION_SCOPE_REQUIRED");
        }
#if FST_G4_JOURNAL_LAB
        if (owner.ConflictPlanLab is { } conflicts)
        {
            if (!forPublication || tree != conflicts.IsTree || tree && reusedTreeDirectories is null)
                throw Refused("CONFLICT_PUBLICATION_REQUIRED");
            RequireConflictPartitionLab(owner, conflicts);
            RequireConflictRequestLab(owner);
        }
#endif
        var directoryState = tree ? new TreeDirectoryState(owner.Plan, reusedTreeDirectories) : null;
        if (!Path.IsPathFullyQualified(privateJobsRoot) || privateJobsRoot.StartsWith("\\\\", StringComparison.Ordinal))
            throw new DomainException("FAST_STAGE_JOURNAL_LOCAL_ROOT_REQUIRED");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateJobsRoot));
        string volume = Path.GetPathRoot(root)!;
        if (root == volume || PathsOverlap(root, owner.Admission.WindowsRoot))
            throw new DomainException("FAST_STAGE_JOURNAL_ROOT_OVERLAPS_DESTINATION");
        _ = WindowsPathPolicy.ValidateRelativePath(root[volume.Length..]);
        DriveInfo drive = new(volume);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new DomainException("FAST_STAGE_JOURNAL_FIXED_NTFS_REQUIRED");
        LengthOnlyWindowsSpaceBudget? publicationSpace = forPublication
            ? WindowsDestinationSpace.RequireInitialFastSpace(owner.Admission, owner.Plan, root, token) : null;
        string directory = Path.Combine(root, "fast-" + owner.JobId);
        WindowsJournalReadLease path = WindowsJournalReadLease.CreateNewFastStageDatabase(directory, token);
        SqliteConnection? connection = null;
        try
        {
            path.RequireSingleLinkForFastStageJournal(freshEmptyRequired: true);
            connection = new(new SqliteConnectionStringBuilder
            {
                DataSource = path.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
                ForeignKeys = true, Cache = SqliteCacheMode.Private, DefaultTimeout = 5,
            }.ToString());
            await connection.OpenAsync(token).ConfigureAwait(false);
            // Do not settle WAL data on closing an uncertain or rejected journal.
            if (SQLitePCL.raw.sqlite3_db_config(connection.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE,
                1, out int noCheckpointOnClose) != SQLitePCL.raw.SQLITE_OK || noCheckpointOnClose != 1)
                throw Refused("CLOSE_POLICY_REQUIRED");
            await using (SqliteCommand configure = connection.CreateCommand())
            {
                configure.CommandText = "PRAGMA main.journal_mode=WAL;";
                if (await configure.ExecuteScalarAsync(token).ConfigureAwait(false) is not "wal") throw Refused("WAL_REQUIRED");
                configure.CommandText = "PRAGMA main.synchronous=FULL; PRAGMA trusted_schema=OFF;";
                await configure.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            var ledger = new SqliteLengthOnlyStageLedger(path, connection, owner, publicationSpace, directoryState);
            using (SqliteTransaction transaction = connection.BeginTransaction(deferred: false))
            {
                // The retained fresh database contains no prior application evidence.
                await using SqliteCommand initialize = ledger.Command(transaction,
                    $"PRAGMA main.application_id={ApplicationId}; PRAGMA main.user_version={ledger.ActiveSchemaVersion}; "
                    + string.Join(";\n", ledger.ActiveTables.Values) + ";");
                await initialize.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                await using SqliteCommand scope = ledger.Command(transaction,
                    "INSERT INTO fast_scope(row_id,job,plan,generation) VALUES(1,$job,$plan,$generation);");
                BindScope(scope, owner);
                if (await scope.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Refused("SCOPE_NOT_RECORDED");
                await ledger.InitializeSelectedNamesAsync(transaction, token).ConfigureAwait(false);
#if FST_G4_JOURNAL_LAB
                await ledger.InitializeConflictDecisionsLabAsync(transaction, token).ConfigureAwait(false);
#endif
                await ledger.RequireSchemaAndScopeAsync(transaction, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                await transaction.CommitAsync(token).ConfigureAwait(false);
            }
            ledger.RequirePath(token);
            return ledger;
        }
        catch
        {
            try { if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false); }
            finally { path.Dispose(); }
            throw;
        }
    }

    public ValueTask BeginCreateAsync(LengthOnlyWindowsStageRequest request, CancellationToken token) =>
        ApplyAsync(request, Step.Intent, null, 0, token);

    public ValueTask ObserveCreatedAsync(LengthOnlyWindowsStageRequest request, WindowsFileObjectId identity, CancellationToken token) =>
        ApplyAsync(request, Step.Allocated, identity, 0, token);

    public ValueTask ObserveReceivedAsync(LengthOnlyWindowsStageRequest request, WindowsFileObjectId identity, long length, CancellationToken token) =>
        ApplyAsync(request, Step.Received, identity, length, token);

    internal ValueTask BeginPublicationAsync(LengthOnlyWindowsStageRequest request, WindowsFileObjectId identity, long length, CancellationToken token) =>
        ApplyAsync(request, Step.PublishIntent, identity, length, token);

    internal ValueTask ObserveFinalAsync(LengthOnlyWindowsStageRequest request, WindowsFileObjectId identity, long length, CancellationToken token) =>
        ApplyAsync(request, Step.FinalObserved, identity, length, token);

    internal void RequirePublicationAdmission(LengthOnlyWindowsStageRequest request)
    {
        if (_publicationSpace is null || !ReferenceEquals(_owner.Admission, request.Admission) || !ReferenceEquals(_owner.Plan, request.Plan)
            || _publicationSpace.JobId != request.JobId || _publicationSpace.LeaseGeneration != request.LeaseGeneration
            || _publicationSpace.PlanDigest != request.PlanDigest)
            throw Refused("PUBLICATION_SPACE_ADMISSION_REQUIRED");
        RequireSameSelectedNameOwner(request);
        _tree?.RequireComplete();
#if FST_G4_JOURNAL_LAB
        RequireSameConflictOwnerLab(request);
#endif
    }

    private async ValueTask ApplyAsync(LengthOnlyWindowsStageRequest request, Step step, WindowsFileObjectId? identity, long length,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (_retired || _conclusionStarted || !ReferenceEquals(_owner.Admission, request.Admission) || !ReferenceEquals(_owner.Plan, request.Plan))
                throw Refused("LIVE_OWNER_NOT_BOUND");
            RequireSameSelectedNameOwner(request);
            _tree?.RequireComplete();
#if FST_G4_JOURNAL_LAB
            RequireSameConflictOwnerLab(request);
#endif
            _active.TryGetValue(request.EntryIndex, out Attempt? current);
            if (step == Step.Intent ? current is not null || _stagePaths.Contains(request.Stage.OpaquePath) || _tokens.Contains(request.Stage.OwnershipToken)
                : current is null || !ReferenceEquals(current.Request, request) || identity is null || (int)current.Step + 1 != (int)step)
                throw Refused("NOT_NEXT_LIVE_OBSERVATION");
            if ((int)step >= (int)Step.Received && (current!.Identity != identity || length != request.ExpectedLength)) throw Refused("LENGTH_OR_OBJECT_CHANGED");
            if (step is Step.PublishIntent or Step.FinalObserved) RequirePublicationAdmission(request);

#if FST_G4_JOURNAL_LAB
            var timing = _timingLab;
            long mark = timing is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            RequirePath(token);
#if FST_G4_JOURNAL_LAB
            timing?.Record((int)step, FastStageLedgerTimingLab.Phase.PathBefore, ref mark);
#endif
            using (SqliteTransaction transaction = _connection.BeginTransaction(deferred: false))
            {
#if FST_G4_JOURNAL_LAB
                timing?.Record((int)step, FastStageLedgerTimingLab.Phase.BeginImmediate, ref mark);
#endif
                await RequireSchemaAndScopeAsync(transaction, token).ConfigureAwait(false);
                await RequireRecordedSelectedNameAsync(transaction, request, token).ConfigureAwait(false);
                if (_tree is not null) await RequireRecordedTreeDirectoriesAsync(transaction, token).ConfigureAwait(false);
#if FST_G4_JOURNAL_LAB
                await RequireRecordedConflictDecisionLabAsync(transaction, request, token).ConfigureAwait(false);
                timing?.Record((int)step, FastStageLedgerTimingLab.Phase.SchemaAndScope, ref mark);
#endif
                if (step != Step.Intent) await RequireRecordedPredecessorAsync(transaction, request, current!, token).ConfigureAwait(false);
#if FST_G4_JOURNAL_LAB
                timing?.Record((int)step, FastStageLedgerTimingLab.Phase.Predecessor, ref mark);
#endif
                await using SqliteCommand insert = step switch
                {
                    Step.Intent => Command(transaction, "INSERT INTO fast_intent(entry,source,dest,stage,owner,wanted) VALUES($entry,$source,$dest,$stage,$owner,$wanted);"),
                    Step.Allocated => Command(transaction, "INSERT INTO fast_allocated(entry,volume,object_id) VALUES($entry,$volume,$id);"),
                    Step.Received => Command(transaction, "INSERT INTO fast_received(entry,length,assurance) VALUES($entry,$length,'LENGTH_ONLY_STAGE_CONTENT_NOT_VERIFIED');"),
                    Step.PublishIntent => Command(transaction, "INSERT INTO fast_publish_intent(entry,final_path) VALUES($entry,$dest);"),
                    Step.FinalObserved => Command(transaction, "INSERT INTO fast_final_observed(entry,volume,object_id,length,assurance) VALUES($entry,$volume,$id,$length,'LENGTH_ONLY_PUBLISHED_CONTENT_NOT_VERIFIED');"),
                    _ => throw Refused("UNKNOWN_EVENT"),
                };
                if (step == Step.Intent) BindIntent(insert, request);
                else
                {
                    insert.Parameters.AddWithValue("$entry", request.EntryIndex);
                    if (step is Step.Allocated or Step.FinalObserved) BindIdentity(insert, identity!);
                    if (step is Step.Received or Step.FinalObserved) insert.Parameters.AddWithValue("$length", length);
                    if (step == Step.PublishIntent) insert.Parameters.AddWithValue("$dest", request.ApprovedFinalPath);
                }
                if (await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Refused("EVENT_NOT_RECORDED");
                token.ThrowIfCancellationRequested();
#if FST_G4_JOURNAL_LAB
                timing?.Record((int)step, FastStageLedgerTimingLab.Phase.Insert, ref mark);
#endif
                await transaction.CommitAsync(token).ConfigureAwait(false);
#if FST_G4_JOURNAL_LAB
                timing?.Record((int)step, FastStageLedgerTimingLab.Phase.FullCommit, ref mark);
#endif
            }
#if FST_G4_JOURNAL_LAB
            timing?.Record((int)step, FastStageLedgerTimingLab.Phase.ReleaseSqlite, ref mark);
#endif
            RequirePath(token);
#if FST_G4_JOURNAL_LAB
            timing?.Record((int)step, FastStageLedgerTimingLab.Phase.PathAfter, ref mark);
#endif
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            _active[request.EntryIndex] = new(request, step, identity);
            if (step == Step.Intent) { _stagePaths.Add(request.Stage.OpaquePath); _tokens.Add(request.Stage.OwnershipToken); }
        }
        catch (SqliteException) { _retired = true; throw Refused("STORAGE_REFUSED"); }
        catch { _retired = true; throw; }
        finally { _gate.Release(); }
    }

    private async ValueTask RequireRecordedPredecessorAsync(SqliteTransaction transaction, LengthOnlyWindowsStageRequest request,
        Attempt current, CancellationToken token)
    {
        await using SqliteCommand proof = Command(transaction, """
            SELECT 1 FROM fast_intent WHERE entry=$entry AND source=$source AND dest=$dest AND stage=$stage
              AND owner=$owner AND wanted=$wanted;
            """);
        BindIntent(proof, request);
        if (await proof.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L) throw Refused("INTENT_CHANGED");
        if ((int)current.Step < (int)Step.Allocated) return;
        await using SqliteCommand allocated = Command(transaction,
            "SELECT 1 FROM fast_allocated WHERE entry=$entry AND volume=$volume AND object_id=$id;");
        allocated.Parameters.AddWithValue("$entry", request.EntryIndex);
        BindIdentity(allocated, current.Identity!);
        if (await allocated.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L) throw Refused("ALLOCATION_CHANGED");

        if ((int)current.Step < (int)Step.Received) return;
        await using SqliteCommand received = Command(transaction,
            "SELECT 1 FROM fast_received WHERE entry=$entry AND length=$length AND assurance='LENGTH_ONLY_STAGE_CONTENT_NOT_VERIFIED';");
        received.Parameters.AddWithValue("$entry", request.EntryIndex);
        received.Parameters.AddWithValue("$length", request.ExpectedLength);
        if (await received.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L) throw Refused("RECEIVED_CHANGED");

        if ((int)current.Step < (int)Step.PublishIntent) return;
        await using SqliteCommand pending = Command(transaction, "SELECT 1 FROM fast_publish_intent WHERE entry=$entry AND final_path=$dest;");
        pending.Parameters.AddWithValue("$entry", request.EntryIndex);
        pending.Parameters.AddWithValue("$dest", request.ApprovedFinalPath);
        if (await pending.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L) throw Refused("PUBLICATION_INTENT_CHANGED");
    }

    private async ValueTask RequireSchemaAndScopeAsync(SqliteTransaction transaction, CancellationToken token)
    {
        await using SqliteCommand setting = Command(transaction, "PRAGMA main.application_id;");
        if (await setting.ExecuteScalarAsync(token).ConfigureAwait(false) is not (long)ApplicationId) throw Refused("HEADER_CHANGED");
        setting.CommandText = "PRAGMA main.user_version;";
        if (await setting.ExecuteScalarAsync(token).ConfigureAwait(false) is not long actualVersion || actualVersion != ActiveSchemaVersion)
            throw Refused("VERSION_CHANGED");
        setting.CommandText = "PRAGMA main.journal_mode;";
        if (await setting.ExecuteScalarAsync(token).ConfigureAwait(false) is not "wal") throw Refused("WAL_REQUIRED");
        setting.CommandText = "PRAGMA main.synchronous;";
        if (await setting.ExecuteScalarAsync(token).ConfigureAwait(false) is not 2L) throw Refused("FULL_SYNC_REQUIRED");
        setting.CommandText = "PRAGMA foreign_keys;";
        if (await setting.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L) throw Refused("FOREIGN_KEYS_REQUIRED");
        setting.CommandText = "PRAGMA trusted_schema;";
        if (await setting.ExecuteScalarAsync(token).ConfigureAwait(false) is not 0L) throw Refused("TRUSTED_SCHEMA_UNEXPECTED");

        var tables = ActiveTables;
        int seen = 0;
        await using (SqliteCommand definitions = Command(transaction, "SELECT name,type,sql FROM main.sqlite_schema;"))
        await using (var rows = await definitions.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                if (++seen > tables.Count || rows.GetString(1) != "table" || !tables.TryGetValue(rows.GetString(0), out string? expected)
                    || rows.IsDBNull(2) || !string.Equals(rows.GetString(2).TrimEnd(';'), expected, StringComparison.Ordinal))
                    throw Refused("SCHEMA_NOT_ADMITTED");
            }
        }
        if (seen != tables.Count) throw Refused("SCHEMA_NOT_ADMITTED");
        await using SqliteCommand scope = Command(transaction,
            "SELECT 1 FROM fast_scope WHERE row_id=1 AND job=$job AND plan=$plan AND generation=$generation;");
        BindScope(scope, _owner);
        if (await scope.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L) throw Refused("SCOPE_CHANGED");
    }

    private void RequirePath(CancellationToken token)
    {
        _path.RevalidateWriterAdmission(token);
        _path.RequireSingleLinkForFastStageJournal();
        token.ThrowIfCancellationRequested();
    }

    private SqliteCommand Command(SqliteTransaction transaction, string sql)
    {
        SqliteCommand command = _connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql; return command;
    }

    private static void BindScope(SqliteCommand command, LengthOnlyWindowsStageRequest request)
    {
        command.Parameters.AddWithValue("$job", request.JobId.ToString());
        command.Parameters.AddWithValue("$plan", request.PlanDigest);
        command.Parameters.AddWithValue("$generation", request.LeaseGeneration.ToString("N"));
    }

    private static void BindIntent(SqliteCommand command, LengthOnlyWindowsStageRequest request)
    {
        command.Parameters.AddWithValue("$entry", request.EntryIndex);
        command.Parameters.AddWithValue("$source", request.Entry.SourcePath);
        command.Parameters.AddWithValue("$dest", request.ApprovedFinalPath);
        command.Parameters.AddWithValue("$stage", request.Stage.OpaquePath);
        command.Parameters.AddWithValue("$owner", request.Stage.OwnershipToken);
        command.Parameters.AddWithValue("$wanted", request.ExpectedLength);
    }

    private static void BindIdentity(SqliteCommand command, WindowsFileObjectId identity)
    { command.Parameters.AddWithValue("$volume", identity.VolumeHex); command.Parameters.AddWithValue("$id", identity.FileIdHex); }

    private static bool PathsOverlap(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase)
        || left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static TransferJournalException Refused(string code) => new("FAST_STAGE_LEDGER_" + code);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await _connection.DisposeAsync().ConfigureAwait(false); }
        finally { _path.Dispose(); _gate.Release(); }
    }
}
