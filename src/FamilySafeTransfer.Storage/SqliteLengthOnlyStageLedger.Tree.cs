using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

internal sealed partial class SqliteLengthOnlyStageLedger
{
    private readonly TreeDirectoryState? _tree;
    private static readonly Lazy<Dictionary<string, string>> TreeTables = new(CreateTreeTables);
    private static readonly Lazy<Dictionary<string, string>> PopulatedTreeTables = new(CreatePopulatedTreeTables);
    private static readonly Lazy<Dictionary<string, string>> SelectedTreeTables = new(() => new(PopulatedTreeTables.Value, StringComparer.Ordinal)
    {
        ["fast_selected_name"] = SelectedNameTables.Value["fast_selected_name"],
    });
#if FST_G4_JOURNAL_LAB
    private static readonly Lazy<Dictionary<string, string>> ReviewedTreeTablesLab = new(CreateReviewedTreeTablesLab);

    private static Dictionary<string, string> CreateReviewedTreeTablesLab() => new(PopulatedTreeTables.Value, StringComparer.Ordinal)
    {
        ["fast_name_decision"] = ConflictTablesLab.Value["fast_name_decision"],
    };
#endif

    private static Dictionary<string, string> CreatePopulatedTreeTables() => new(TreeTables.Value, StringComparer.Ordinal)
    {
        ["fast_directory_reuse"] = """
            CREATE TABLE fast_directory_reuse (
                entry INTEGER PRIMARY KEY NOT NULL REFERENCES fast_directory_intent(entry),
                volume TEXT NOT NULL CHECK(length(volume)=16), object_id TEXT NOT NULL CHECK(length(object_id)=32)
            ) STRICT
            """,
    };

    private static Dictionary<string, string> CreateTreeTables() => new(Tables, StringComparer.Ordinal)
    {
        ["fast_directory_intent"] = """
            CREATE TABLE fast_directory_intent (
                entry INTEGER PRIMARY KEY NOT NULL CHECK(entry>=0 AND entry<4096),
                source TEXT NOT NULL, dest TEXT NOT NULL,
                parent_entry INTEGER REFERENCES fast_directory_intent(entry)
            ) STRICT
            """,
        ["fast_directory_observed"] = """
            CREATE TABLE fast_directory_observed (
                entry INTEGER PRIMARY KEY NOT NULL REFERENCES fast_directory_intent(entry),
                volume TEXT NOT NULL CHECK(length(volume)=16), object_id TEXT NOT NULL CHECK(length(object_id)=32)
            ) STRICT
            """,
    };

    private sealed record PlannedDirectory(string Source, string Destination, int? ParentIndex);

    private sealed class TreeDirectoryState
    {
        internal TreeDirectoryState(TransferPlan plan, IReadOnlyDictionary<int, WindowsFileObjectId>? reused)
        {
            var indices = Enumerable.Range(0, plan.Entries.Count)
                .Where(index => plan.Entries[index].Kind == TransferEntryKind.Directory)
                .ToDictionary(index => plan.Entries[index].DestinationRelativePath.Value, StringComparer.Ordinal);
            foreach ((string relative, int index) in indices)
            {
                string? parent = Path.GetDirectoryName(relative);
                Planned.Add(index, new(plan.Entries[index].SourcePath,
                    Path.Combine(plan.Destination.Root, relative), string.IsNullOrEmpty(parent) ? null : indices[parent]));
            }
            if (reused is not null)
            {
                Reused = new(reused);
                if (Reused.Values.Distinct().Count() != Reused.Count || Reused.Keys.Any(index => !Planned.TryGetValue(index, out var directory)
                    || directory.ParentIndex is int parent && !Reused.ContainsKey(parent)))
                    throw Refused("TREE_REUSE_PARTITION_NOT_BOUND");
            }
        }

        internal Dictionary<int, PlannedDirectory> Planned { get; } = [];
        internal Dictionary<int, WindowsFileObjectId> Identities { get; } = [];
        internal Dictionary<int, WindowsFileObjectId>? Reused { get; }
        internal int? Pending { get; set; }

        internal void RequireComplete()
        {
            if (Pending is not null || Identities.Count != Planned.Count) throw Refused("TREE_DIRECTORY_PARTITION_INCOMPLETE");
        }
    }

    internal static ValueTask<SqliteLengthOnlyStageLedger> CreateNewForSelectedTreePublicationAsync(string privateJobsRoot,
        LengthOnlyWindowsStageRequest owner, IReadOnlyDictionary<int, WindowsFileObjectId> reused, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(reused);
        if (owner.SelectedNameApproval is null) throw Refused("TREE_SELECTED_OWNER_REQUIRED");
        return CreateCoreAsync(privateJobsRoot, owner, true, token, tree: true, reusedTreeDirectories: reused);
    }

#if FST_G4_JOURNAL_LAB
    internal static ValueTask<SqliteLengthOnlyStageLedger> CreateNewForTreePublicationLabAsync(string privateJobsRoot,
        LengthOnlyWindowsStageRequest owner, CancellationToken token, IReadOnlyDictionary<int, WindowsFileObjectId>? reused = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (owner.ConflictPlanLab is { IsTree: false } || owner.Plan.Entries.Count is < 2 or > 100
            || !owner.Plan.Entries.Any(static entry => entry.Kind == TransferEntryKind.Directory))
            throw Refused("TREE_PLAN_REFUSED");
        return CreateCoreAsync(privateJobsRoot, owner, true, token, tree: true, reusedTreeDirectories: reused);
    }
#endif

    internal ValueTask BeginTreeDirectoryAsync(int entryIndex, CancellationToken token) =>
        AdvanceTreeDirectoryAsync(entryIndex, null, token);

    internal ValueTask ObserveTreeDirectoryAsync(int entryIndex, WindowsFileObjectId identity, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return AdvanceTreeDirectoryAsync(entryIndex, identity, token);
    }

    private async ValueTask AdvanceTreeDirectoryAsync(int entryIndex, WindowsFileObjectId? identity, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (_tree is not { } tree || _retired || _conclusionStarted || _active.Count != 0
                || !tree.Planned.TryGetValue(entryIndex, out var directory) || tree.Identities.ContainsKey(entryIndex)
                || (identity is null ? tree.Pending is not null : tree.Pending != entryIndex)
                || directory.ParentIndex is int parent && !tree.Identities.ContainsKey(parent))
                throw Refused("TREE_DIRECTORY_PHASE_REFUSED");
            var reused = tree.Reused?.GetValueOrDefault(entryIndex);
            if (identity is not null && (reused is not null && identity != reused || tree.Identities.ContainsValue(identity)
                || directory.ParentIndex is int parentIndex && tree.Identities[parentIndex].VolumeSerial != identity.VolumeSerial))
                throw Refused("TREE_DIRECTORY_IDENTITY_REFUSED");
            RequirePath(token);
            using (SqliteTransaction tx = _connection.BeginTransaction(deferred: false))
            {
                await RequireSchemaAndScopeAsync(tx, token).ConfigureAwait(false);
                await RequireRecordedSelectedPartitionAsync(tx, token).ConfigureAwait(false);
                await RequireRecordedTreeDirectoriesAsync(tx, token, incompleteAllowed: true).ConfigureAwait(false);
                await using var insert = Command(tx, identity is null
                    ? "INSERT INTO fast_directory_intent(entry,source,dest,parent_entry) VALUES($index,$source,$dest,$parent);"
                    : "INSERT INTO fast_directory_observed(entry,volume,object_id) VALUES($index,$volume,$id);");
                insert.Parameters.AddWithValue("$index", entryIndex);
                if (identity is null)
                {
                    insert.Parameters.AddWithValue("$source", directory.Source);
                    insert.Parameters.AddWithValue("$dest", directory.Destination);
                    insert.Parameters.AddWithValue("$parent", (object?)directory.ParentIndex ?? DBNull.Value);
                }
                else BindIdentity(insert, identity);
                if (await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Refused("TREE_DIRECTORY_WRITE_REFUSED");
                if (identity is null && reused is not null)
                {
                    // Bind the previously observed directory object in the same durable transaction as its intent.
                    await using var reuse = Command(tx, "INSERT INTO fast_directory_reuse(entry,volume,object_id) VALUES($index,$volume,$id);");
                    reuse.Parameters.AddWithValue("$index", entryIndex);
                    BindIdentity(reuse, reused);
                    if (await reuse.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Refused("TREE_REUSE_WRITE_REFUSED");
                }
                token.ThrowIfCancellationRequested();
                await tx.CommitAsync(token).ConfigureAwait(false);
            }
            if (identity is null) tree.Pending = entryIndex;
            else
            {
                tree.Identities.Add(entryIndex, identity);
                tree.Pending = null;
            }
            RequirePath(token);
        }
        catch (SqliteException) { _retired = true; throw Refused("TREE_DIRECTORY_STORAGE_REFUSED"); }
        catch { _retired = true; throw; }
        finally { _gate.Release(); }
    }

    private async ValueTask RequireRecordedTreeDirectoriesAsync(SqliteTransaction tx, CancellationToken token,
        bool incompleteAllowed = false)
    {
        var tree = _tree ?? throw Refused("TREE_DIRECTORY_PHASE_REFUSED");
        if (!incompleteAllowed) tree.RequireComplete();
        if (tree.Reused is { } reused)
        {
            await using var list = Command(tx, "SELECT entry,volume,object_id FROM fast_directory_reuse ORDER BY entry;");
            await using var reusedRows = await list.ExecuteReaderAsync(token).ConfigureAwait(false);
            foreach (var (index, identity) in reused.OrderBy(static item => item.Key))
            {
                if (!tree.Identities.ContainsKey(index) && tree.Pending != index) continue;
                if (!await reusedRows.ReadAsync(token).ConfigureAwait(false) || reusedRows.GetInt64(0) != index
                    || reusedRows.GetString(1) != identity.VolumeHex || reusedRows.GetString(2) != identity.FileIdHex)
                    throw Refused("TREE_REUSE_EVIDENCE_CHANGED");
            }
            if (await reusedRows.ReadAsync(token).ConfigureAwait(false)) throw Refused("TREE_REUSE_EVIDENCE_CHANGED");
        }
        await using (var count = Command(tx, "SELECT count(*) FROM fast_directory_observed;"))
            if (await count.ExecuteScalarAsync(token).ConfigureAwait(false) is not long total || total != tree.Identities.Count)
                throw Refused("TREE_DIRECTORY_PARTITION_CHANGED");
        await using var select = Command(tx, """
            SELECT i.entry,i.source,i.dest,i.parent_entry,o.volume,o.object_id FROM fast_directory_intent i
                LEFT JOIN fast_directory_observed o USING(entry) ORDER BY i.entry;
            """);
        await using var rows = await select.ExecuteReaderAsync(token).ConfigureAwait(false);
        foreach (var (index, directory) in tree.Planned.OrderBy(static item => item.Key))
        {
            var identity = tree.Identities.GetValueOrDefault(index);
            if (identity is null && tree.Pending != index) continue;
            if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.GetInt64(0) != index
                || rows.GetString(1) != directory.Source || rows.GetString(2) != directory.Destination
                || (rows.IsDBNull(3) ? (long?)null : rows.GetInt64(3)) != directory.ParentIndex
                || (rows.IsDBNull(4) ? null : rows.GetString(4)) != identity?.VolumeHex
                || (rows.IsDBNull(5) ? null : rows.GetString(5)) != identity?.FileIdHex)
                throw Refused("TREE_DIRECTORY_PARTITION_CHANGED");
        }
        if (await rows.ReadAsync(token).ConfigureAwait(false)) throw Refused("TREE_DIRECTORY_PARTITION_CHANGED");
    }
}
