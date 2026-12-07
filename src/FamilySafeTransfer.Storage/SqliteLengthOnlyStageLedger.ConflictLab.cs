#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

internal sealed partial class SqliteLengthOnlyStageLedger
{
    private const int ConflictSchemaVersionLab = 4;
    private static readonly Lazy<Dictionary<string, string>> ConflictTablesLab = new(CreateConflictTablesLab);

    private static Dictionary<string, string> CreateConflictTablesLab() =>
        new(Tables, StringComparer.Ordinal)
        {
            ["fast_name_decision"] = """
                CREATE TABLE fast_name_decision (
                    entry INTEGER PRIMARY KEY NOT NULL CHECK(entry>=0 AND entry<4096),
                    action INTEGER NOT NULL CHECK(action IN (1,2,3)),
                    original_leaf TEXT NOT NULL,
                    final_leaf TEXT,
                    approval TEXT NOT NULL CHECK(length(approval)=64),
                    CHECK((action=2 AND final_leaf IS NULL) OR (action IN (1,3) AND final_leaf IS NOT NULL))
                ) STRICT
                """,
        };

    private static void RequireConflictPartitionLab(LengthOnlyWindowsStageRequest request, FastDescriptorConflictPlanLab conflicts)
    {
        if (!ReferenceEquals(conflicts.Initial.Admission, request.Admission)
            || !ReferenceEquals(conflicts.Initial.Snapshot.Plan, request.Plan)
            || conflicts.Decisions.Count != request.Plan.Entries.Count
            || conflicts.CopiedFiles <= 0
            || conflicts.Digest.Length != 64
            || conflicts.Digest.Any(static character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw Refused("CONFLICT_PARTITION_NOT_BOUND");

        var originalNames = request.Plan.Entries.Select(static entry => entry.DestinationRelativePath.ComparisonKey)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> finalNames = new(StringComparer.Ordinal);
        int copied = 0;
        int skipped = 0;
        long bytes = 0;
        for (int index = 0; index < conflicts.Decisions.Count; index++)
        {
            var decision = conflicts.Decisions[index];
            var entry = request.Plan.Entries[index];
            if (decision.EntryIndex != index || decision.OriginalRelativePath != entry.DestinationRelativePath.Value)
                throw Refused("CONFLICT_PARTITION_NOT_BOUND");
            if (entry.Kind == TransferEntryKind.Directory)
            {
                if (!conflicts.IsTree || decision.Action != FastDescriptorConflictActionLab.Copy
                    || decision.FinalRelativePath != decision.OriginalRelativePath)
                    throw Refused("CONFLICT_DIRECTORY_CHANGED");
                continue;
            }

            if (decision.Action == FastDescriptorConflictActionLab.Skip)
            {
                if (decision.FinalRelativePath is not null) throw Refused("CONFLICT_SKIP_HAS_FINAL");
                skipped++;
                continue;
            }

            if (decision.Action is not (FastDescriptorConflictActionLab.Copy or FastDescriptorConflictActionLab.KeepBoth)
                || decision.FinalRelativePath is not { } leaf
                || (!conflicts.IsTree ? Path.GetFileName(leaf) != leaf
                    : Path.GetDirectoryName(leaf) != Path.GetDirectoryName(decision.OriginalRelativePath)))
                throw Refused("CONFLICT_FINAL_NOT_BOUND");
            ValidatedRelativePath final = WindowsPathPolicy.ValidateRelativePath(leaf);
            if (final.Value != leaf || !finalNames.Add(final.ComparisonKey)
                || (decision.Action == FastDescriptorConflictActionLab.Copy ? leaf != decision.OriginalRelativePath
                    : originalNames.Contains(final.ComparisonKey)))
                throw Refused("CONFLICT_FINAL_NOT_BOUND");
            copied++;
            bytes = checked(bytes + entry.Length);
        }
        if (copied != conflicts.CopiedFiles || skipped != conflicts.SkippedFiles || bytes != conflicts.CopyBytes)
            throw Refused("CONFLICT_PARTITION_TOTALS_CHANGED");
    }

    private static FastDescriptorNameDecisionLab? RequireConflictRequestLab(LengthOnlyWindowsStageRequest request)
    {
        if (request.ConflictPlanLab is not { } conflicts) return null;
        if (!ReferenceEquals(conflicts.Initial.Admission, request.Admission)
            || !ReferenceEquals(conflicts.Initial.Snapshot.Plan, request.Plan)
            || (uint)request.EntryIndex >= (uint)conflicts.Decisions.Count)
            throw Refused("CONFLICT_SCOPE_NOT_BOUND");

        var decision = conflicts.Decisions[request.EntryIndex];
        if (decision.EntryIndex != request.EntryIndex || decision.OriginalRelativePath != request.Entry.DestinationRelativePath.Value
            || decision.Action is not (FastDescriptorConflictActionLab.Copy or FastDescriptorConflictActionLab.KeepBoth)
            || decision.FinalRelativePath is not { } final
            || Path.Combine(request.Admission.WindowsRoot, final) != request.ApprovedFinalPath)
            throw Refused("CONFLICT_STAGE_NOT_BOUND");
        return decision;
    }

    private void RequireSameConflictOwnerLab(LengthOnlyWindowsStageRequest request)
    {
        if (!ReferenceEquals(_owner.ConflictPlanLab, request.ConflictPlanLab))
            throw Refused("CONFLICT_OWNER_NOT_BOUND");
        _ = RequireConflictRequestLab(request);
    }

    private async ValueTask InitializeConflictDecisionsLabAsync(SqliteTransaction transaction, CancellationToken token)
    {
        if (_owner.ConflictPlanLab is not { } conflicts) return;
        foreach (var decision in conflicts.Decisions)
        {
            token.ThrowIfCancellationRequested();
            if (conflicts.Initial.Snapshot.Plan.Entries[decision.EntryIndex].Kind != TransferEntryKind.File) continue;
            await using SqliteCommand insert = Command(transaction, """
                INSERT INTO fast_name_decision(entry,action,original_leaf,final_leaf,approval)
                VALUES($entry,$action,$original,$final,$approval);
                """);
            BindConflictDecisionLab(insert, decision, conflicts.Digest);
            if (await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                throw Refused("CONFLICT_DECISION_NOT_RECORDED");
        }
        await RequireRecordedConflictPartitionLabAsync(transaction, token).ConfigureAwait(false);
    }

    private async ValueTask RequireRecordedConflictDecisionLabAsync(SqliteTransaction transaction,
        LengthOnlyWindowsStageRequest request, CancellationToken token)
    {
        if (_owner.ConflictPlanLab is not { } conflicts) return;
        var decision = RequireConflictRequestLab(request) ?? throw Refused("CONFLICT_STAGE_NOT_BOUND");
        await using SqliteCommand check = Command(transaction, """
            SELECT 1 FROM fast_name_decision WHERE entry=$entry AND action=$action AND original_leaf=$original
              AND final_leaf IS $final AND approval=$approval;
            """);
        BindConflictDecisionLab(check, decision, conflicts.Digest);
        if (await check.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L)
            throw Refused("CONFLICT_DECISION_CHANGED");
    }

    private async ValueTask RequireRecordedConflictPartitionLabAsync(SqliteTransaction transaction, CancellationToken token)
    {
        if (_owner.ConflictPlanLab is not { } conflicts) return;
        await using SqliteCommand check = Command(transaction, """
            SELECT entry,action,original_leaf,final_leaf,approval FROM fast_name_decision ORDER BY entry;
            """);
        await using var rows = await check.ExecuteReaderAsync(token).ConfigureAwait(false);
        foreach (var decision in conflicts.Decisions)
        {
            if (conflicts.Initial.Snapshot.Plan.Entries[decision.EntryIndex].Kind != TransferEntryKind.File) continue;
            if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.GetInt64(0) != decision.EntryIndex
                || rows.GetInt64(1) != (int)decision.Action || rows.GetString(2) != decision.OriginalRelativePath
                || (rows.IsDBNull(3) ? null : rows.GetString(3)) != decision.FinalRelativePath
                || rows.GetString(4) != conflicts.Digest)
                throw Refused("CONFLICT_PARTITION_CHANGED");
        }
        if (await rows.ReadAsync(token).ConfigureAwait(false)) throw Refused("CONFLICT_PARTITION_CHANGED");
    }

    private static void BindConflictDecisionLab(SqliteCommand command, FastDescriptorNameDecisionLab decision, string approval)
    {
        command.Parameters.AddWithValue("$entry", decision.EntryIndex);
        command.Parameters.AddWithValue("$action", (int)decision.Action);
        command.Parameters.AddWithValue("$original", decision.OriginalRelativePath);
        command.Parameters.AddWithValue("$final", (object?)decision.FinalRelativePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$approval", approval);
    }
}
#endif
