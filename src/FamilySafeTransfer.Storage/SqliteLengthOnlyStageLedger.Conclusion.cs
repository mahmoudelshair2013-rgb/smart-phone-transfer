using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>One live length-only job observation, not a SHA-256 result or recovery authority.</summary>
internal sealed class FastLengthOnlyJobReceipt(int files, int directories, long bytes, int skippedFiles = 0)
{
    internal int Files { get; } = files;
    internal int DirectoriesObserved { get; } = directories;
    internal long Bytes { get; } = bytes;
    internal int SkippedFiles { get; } = skippedFiles;
    internal string Assurance => "LENGTH_ONLY_JOB_CONTENT_NOT_VERIFIED";
}

internal sealed partial class SqliteLengthOnlyStageLedger
{
    /// <summary>The source callback must be a fresh, bounded, read-only observation of the selected scope.
    /// All payload owners must have closed. This holds the selected Windows entries through recording,
    /// but is not a cross-endpoint filesystem snapshot.</summary>
    internal async ValueTask<FastLengthOnlyJobReceipt> CompleteLengthOnlyJobAsync(FastDownloadPlanningSnapshot initial,
        Func<CancellationToken, ValueTask<IReadOnlyList<FastAuditSourceEntry>>> observeSource,
        Func<CancellationToken, ValueTask> requireCurrentLease, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(observeSource);
        ArgumentNullException.ThrowIfNull(requireCurrentLease);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (_retired || _conclusionStarted || _publicationSpace is null || !ReferenceEquals(initial.Plan, _owner.Plan)) throw Refused("CONCLUSION_NOT_LIVE");
            _conclusionStarted = true; // No additional entries even if this attempt fails midway.
            _owner.Admission.RequireObservedPlan(initial.Plan);
            int files = initial.Plan.Entries.Count(static entry => entry.Kind == TransferEntryKind.File);
            int directories = initial.Plan.Entries.Count - files;
            int skipped = 0;
            long expectedBytes = initial.Plan.TotalBytes;
            if (_owner.SelectedNameApproval is { } selected)
            {
                skipped = selected.Decisions.Count(static row => row.Action == FastCopyNameAction.Skip);
                files -= skipped;
                expectedBytes = selected.Decisions.Where(static row => row.FinalRelativePath is not null)
                    .Sum(row => initial.Plan.Entries[row.EntryIndex].Length);
            }
#if FST_G4_JOURNAL_LAB
            if (_owner.ConflictPlanLab is { } conflict)
            {
                if (!ReferenceEquals(conflict.Initial.Snapshot, initial) || conflict.IsTree != (directories != 0)
                    || conflict.CopiedFiles + conflict.SkippedFiles != files)
                    throw Refused("CONFLICT_CONCLUSION_NOT_BOUND");
                files = conflict.CopiedFiles;
                skipped = conflict.SkippedFiles;
                expectedBytes = conflict.CopyBytes;
            }
#endif
            if (files == 0 || _active.Count != files) throw Refused("CONCLUSION_NOT_ALL_FILES_PUBLISHED");
            await requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            FastSourceScopeAudit.RequireExact(_owner.Admission, initial, await observeSource(token).ConfigureAwait(false));
            await requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using WindowsAncestorReadLease scope = WindowsTransferDestinationScope.Open(_owner.Admission.WindowsRoot, null);
            using ConclusionDestinationHandles handles = new(initial.Plan.Entries.Count);
            long bytes = ObserveAllDestinations(initial, scope, handles, token);
            if (bytes != expectedBytes) throw Refused("CONCLUSION_LENGTH_INCOMPLETE");
            await requireCurrentLease(token).ConfigureAwait(false);
            _ = scope.ValidateAndCapture();
            RequirePath(token);
            using (SqliteTransaction transaction = _connection.BeginTransaction(deferred: false))
            {
                await RequireSchemaAndScopeAsync(transaction, token).ConfigureAwait(false);
                await RequireRecordedSelectedPartitionAsync(transaction, token).ConfigureAwait(false);
                if (_tree is not null) await RequireRecordedTreeDirectoriesAsync(transaction, token).ConfigureAwait(false);
#if FST_G4_JOURNAL_LAB
                await RequireRecordedConflictPartitionLabAsync(transaction, token).ConfigureAwait(false);
#endif
                await RequireCompleteRecordedJobAsync(initial.Plan, files, transaction, token).ConfigureAwait(false);
                await using SqliteCommand result = Command(transaction, """
                    INSERT INTO fast_job_conclusion(row_id,files,directories,bytes,assurance)
                    VALUES(1,$files,$directories,$bytes,'LENGTH_ONLY_JOB_CONTENT_NOT_VERIFIED');
                    """);
                result.Parameters.AddWithValue("$files", files);
                result.Parameters.AddWithValue("$directories", directories);
                result.Parameters.AddWithValue("$bytes", bytes);
                if (await result.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw Refused("CONCLUSION_NOT_RECORDED");
                token.ThrowIfCancellationRequested();
                await transaction.CommitAsync(token).ConfigureAwait(false);
            }
            await requireCurrentLease(token).ConfigureAwait(false);
            _ = scope.ValidateAndCapture();
            RequirePath(token);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            return new(files, directories, bytes, skipped);
        }
        catch (SqliteException) { _retired = true; throw Refused("CONCLUSION_STORAGE_REFUSED"); }
        catch { _retired = true; throw; }
        finally { _gate.Release(); }
    }

    private long ObserveAllDestinations(FastDownloadPlanningSnapshot initial, WindowsAncestorReadLease scope,
        ConclusionDestinationHandles handles, CancellationToken token)
    {
        string root = _owner.Admission.WindowsRoot;
        var metadata = new WindowsHandleInformationReader();
        // Admission requires each nested parent to be a planned directory. Hold the exact selected
        // chain top-down once, not a separate duplicate ancestor chain for every file.
        foreach (int index in Enumerable.Range(0, initial.Plan.Entries.Count)
            .Where(index => initial.Plan.Entries[index].Kind == TransferEntryKind.Directory)
            .OrderBy(index => initial.Plan.Entries[index].DestinationRelativePath.Value.Length))
        {
            token.ThrowIfCancellationRequested();
            TransferEntry entry = initial.Plan.Entries[index];
            string directory = Path.Combine(root, entry.DestinationRelativePath.Value);
            SafeFileHandle held = handles.Open(directory, directory: true);
            var info = metadata.Read(held);
            const FileAttributes refused = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
            if (!info.Attributes.HasFlag(FileAttributes.Directory) || (info.Attributes & refused) != 0 || info.Identity is null)
                throw Refused("CONCLUSION_DIRECTORY_UNCONFIRMED");
            if (_tree is not null && _tree.Identities.GetValueOrDefault(index) != info.Identity)
                throw Refused("TREE_DIRECTORY_OBJECT_CHANGED");
            scope.RequirePath(held, directory);
        }

        long bytes = 0;
        for (int index = 0; index < initial.Plan.Entries.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            TransferEntry entry = initial.Plan.Entries[index];
            if (entry.Kind == TransferEntryKind.Directory) continue;
            if (ResolveFinalRelativePath(index) is not { } finalRelative) continue;
            string destination = Path.Combine(root, finalRelative);
            if (!_active.TryGetValue(index, out Attempt? attempt) || attempt.Step != Step.FinalObserved || attempt.Identity is null
                || attempt.Request.ApprovedFinalPath != destination || attempt.Request.Entry != entry
                || !initial.SourceStamps.TryGetValue(entry.SourcePath, out AndroidFileStamp? original) || original != attempt.Request.SourceStamp)
                throw Refused("CONCLUSION_NOT_ALL_FILES_PUBLISHED");

            // No write/delete sharing at final observation. Unlike in-publication verification this runs after the output owner closed.
            SafeFileHandle final = handles.Open(destination, directory: false);
            if (WindowsNativePublication.RequireOrdinarySingleLink(final, destination) != attempt.Identity
                || RandomAccess.GetLength(final) != entry.Length)
                throw Refused("CONCLUSION_FINAL_CHANGED");
            RequireAbsentOwnedStage(attempt.Request.Stage.OpaquePath);
            bytes = checked(bytes + entry.Length);
        }
        return bytes;
    }

    private string? ResolveFinalRelativePath(int index)
    {
        if (_owner.SelectedNameApproval is { } selected) return selected.Decisions[index].FinalRelativePath;
#if FST_G4_JOURNAL_LAB
        if (_owner.ConflictPlanLab is { } conflict)
        {
            var decision = conflict.Decisions[index];
            return decision.Action == FastDescriptorConflictActionLab.Skip ? null
                : decision.FinalRelativePath ?? throw Refused("CONFLICT_FINAL_NOT_BOUND");
        }
#endif
        return _owner.Plan.Entries[index].DestinationRelativePath.Value;
    }

    private sealed class ConclusionDestinationHandles(int capacity) : IDisposable
    {
        private readonly List<SafeFileHandle> _held = new(capacity);

        internal SafeFileHandle Open(string path, bool directory)
        {
            var handle = WindowsReadPathNative.OpenExisting(path, directory);
            _held.Add(handle);
            return handle;
        }

        public void Dispose()
        {
            for (int index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
        }
    }

    private static void RequireAbsentOwnedStage(string stagePath)
    {
        try { using var reopened = WindowsReadPathNative.OpenExisting(stagePath, directory: false); }
        catch (FileNotFoundException) { return; }
        throw Refused("CONCLUSION_STAGE_NAME_PRESENT");
    }

    private async ValueTask RequireCompleteRecordedJobAsync(TransferPlan plan, int files, SqliteTransaction transaction, CancellationToken token)
    {
        // The tables all have a unique entry key. Counting every table prevents an unplanned or dangling row from being ignored.
        await using (SqliteCommand counts = Command(transaction, """
            SELECT (SELECT count(*) FROM fast_intent), (SELECT count(*) FROM fast_allocated),
                   (SELECT count(*) FROM fast_received), (SELECT count(*) FROM fast_publish_intent),
                   (SELECT count(*) FROM fast_final_observed), (SELECT count(*) FROM fast_job_conclusion);
            """))
        await using (var count = await counts.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await count.ReadAsync(token).ConfigureAwait(false) || count.GetInt64(0) != files || count.GetInt64(1) != files
                || count.GetInt64(2) != files || count.GetInt64(3) != files || count.GetInt64(4) != files || count.GetInt64(5) != 0)
                throw Refused("CONCLUSION_EVIDENCE_SET_CHANGED");
        }

        await using SqliteCommand joined = Command(transaction, """
            SELECT i.entry,i.source,i.dest,i.stage,i.owner,i.wanted,
                   a.volume,a.object_id,r.length,r.assurance,p.final_path,f.volume,f.object_id,f.length,f.assurance
            FROM fast_intent i JOIN fast_allocated a ON a.entry=i.entry JOIN fast_received r ON r.entry=i.entry
              JOIN fast_publish_intent p ON p.entry=i.entry JOIN fast_final_observed f ON f.entry=i.entry ORDER BY i.entry;
            """);
        await using var rows = await joined.ExecuteReaderAsync(token).ConfigureAwait(false);
        for (int index = 0; index < plan.Entries.Count; index++)
        {
            TransferEntry entry = plan.Entries[index];
            if (entry.Kind != TransferEntryKind.File || ResolveFinalRelativePath(index) is null) continue;
            Attempt expected = _active[index];
            if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.GetInt64(0) != index || rows.GetString(1) != entry.SourcePath
                || rows.GetString(2) != expected.Request.ApprovedFinalPath || rows.GetString(3) != expected.Request.Stage.OpaquePath
                || rows.GetString(4) != expected.Request.Stage.OwnershipToken || rows.GetInt64(5) != entry.Length
                || rows.GetString(6) != expected.Identity!.VolumeHex || rows.GetString(7) != expected.Identity.FileIdHex
                || rows.GetInt64(8) != entry.Length || rows.GetString(9) != "LENGTH_ONLY_STAGE_CONTENT_NOT_VERIFIED"
                || rows.GetString(10) != expected.Request.ApprovedFinalPath || rows.GetString(11) != expected.Identity.VolumeHex
                || rows.GetString(12) != expected.Identity.FileIdHex || rows.GetInt64(13) != entry.Length
                || rows.GetString(14) != "LENGTH_ONLY_PUBLISHED_CONTENT_NOT_VERIFIED")
                throw Refused("CONCLUSION_RECORDED_ROW_CHANGED");
        }
        if (await rows.ReadAsync(token).ConfigureAwait(false)) throw Refused("CONCLUSION_EVIDENCE_SET_CHANGED");
    }
}
