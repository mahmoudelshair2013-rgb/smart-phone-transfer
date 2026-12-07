using FamilySafeTransfer.Application;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

internal sealed partial class SqliteLengthOnlyStageLedger
{
    private static readonly Lazy<Dictionary<string, string>> SelectedNameTables = new(() => new(Tables, StringComparer.Ordinal)
    {
        ["fast_selected_name"] = """
            CREATE TABLE fast_selected_name (
                entry INTEGER PRIMARY KEY NOT NULL CHECK(entry>=0 AND entry<100),
                action INTEGER NOT NULL CHECK(action IN (1,2,3)),
                original TEXT NOT NULL, final TEXT,
                CHECK((action=1 AND final IS NOT NULL AND final=original)
                   OR (action=2 AND final IS NULL)
                   OR (action=3 AND final IS NOT NULL AND final<>original))
            ) STRICT
            """,
    });

    private static FastCopyNameDecision? RequireSelectedNameRequest(LengthOnlyWindowsStageRequest request)
    {
        if (request.SelectedNameApproval is not { } approval) return null;
        if (!ReferenceEquals(approval.Review.Plan, request.Plan) || !ReferenceEquals(approval.Review.Admission, request.Admission)
            || approval.Decisions.Count != request.Plan.Entries.Count || request.EntryIndex >= approval.Decisions.Count)
            throw Refused("SELECTED_NAME_SCOPE_NOT_BOUND");
        var decision = approval.Decisions[request.EntryIndex];
        if (decision.EntryIndex != request.EntryIndex || decision.Action is not (FastCopyNameAction.Copy or FastCopyNameAction.KeepBoth)
            || decision.OriginalRelativePath != request.Entry.DestinationRelativePath.Value || decision.FinalRelativePath is not { } relative
            || Path.Combine(request.Admission.WindowsRoot, relative) != request.ApprovedFinalPath)
            throw Refused("SELECTED_NAME_REQUEST_NOT_BOUND");
        return decision;
    }

    private void RequireSameSelectedNameOwner(LengthOnlyWindowsStageRequest request)
    {
        if (!ReferenceEquals(_owner.SelectedNameApproval, request.SelectedNameApproval)) throw Refused("SELECTED_NAME_OWNER_NOT_BOUND");
        _ = RequireSelectedNameRequest(request);
    }

    private async ValueTask InitializeSelectedNamesAsync(SqliteTransaction transaction, CancellationToken token)
    {
        if (_owner.SelectedNameApproval is not { } approval) return;
        foreach (var row in approval.Decisions)
        {
            token.ThrowIfCancellationRequested();
            await using SqliteCommand insert = Command(transaction,
                "INSERT INTO fast_selected_name(entry,action,original,final) VALUES($entry,$action,$original,$final);");
            BindSelectedName(insert, row);
            if (await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Refused("SELECTED_NAME_NOT_RECORDED");
        }
        await RequireRecordedSelectedPartitionAsync(transaction, token).ConfigureAwait(false);
    }

    private async ValueTask RequireRecordedSelectedNameAsync(SqliteTransaction transaction, LengthOnlyWindowsStageRequest request,
        CancellationToken token)
    {
        if (RequireSelectedNameRequest(request) is not { } row) return;
        await using SqliteCommand check = Command(transaction, """
            SELECT 1 FROM fast_selected_name WHERE entry=$entry AND action=$action AND original=$original AND final IS $final;
            """);
        BindSelectedName(check, row);
        if (await check.ExecuteScalarAsync(token).ConfigureAwait(false) is not 1L) throw Refused("SELECTED_NAME_CHANGED");
    }

    private async ValueTask RequireRecordedSelectedPartitionAsync(SqliteTransaction transaction, CancellationToken token)
    {
        if (_owner.SelectedNameApproval is not { } approval) return;
        await using SqliteCommand check = Command(transaction, "SELECT entry,action,original,final FROM fast_selected_name ORDER BY entry;");
        await using var rows = await check.ExecuteReaderAsync(token).ConfigureAwait(false);
        foreach (var row in approval.Decisions)
        {
            token.ThrowIfCancellationRequested();
            if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.GetInt64(0) != row.EntryIndex
                || rows.GetInt64(1) != (int)row.Action || rows.GetString(2) != row.OriginalRelativePath
                || (rows.IsDBNull(3) ? null : rows.GetString(3)) != row.FinalRelativePath)
                throw Refused("SELECTED_NAME_PARTITION_CHANGED");
        }
        if (await rows.ReadAsync(token).ConfigureAwait(false)) throw Refused("SELECTED_NAME_PARTITION_CHANGED");
    }

    private static void BindSelectedName(SqliteCommand command, FastCopyNameDecision row)
    {
        command.Parameters.AddWithValue("$entry", row.EntryIndex);
        command.Parameters.AddWithValue("$action", (int)row.Action);
        command.Parameters.AddWithValue("$original", row.OriginalRelativePath);
        command.Parameters.AddWithValue("$final", (object?)row.FinalRelativePath ?? DBNull.Value);
    }
}
