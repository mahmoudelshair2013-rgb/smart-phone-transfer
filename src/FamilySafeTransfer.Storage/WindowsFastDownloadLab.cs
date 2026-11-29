#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using static FamilySafeTransfer.Storage.WindowsFastDownloadNativeLab;

namespace FamilySafeTransfer.Storage;

/// <summary>Isolated, size-only Copy. No strict result, overwrites, retries, cleanup or recovery authority.</summary>
public static class WindowsFastDownloadLab
{
    private const int EntryLimit = 4096;
    private const int JournalLimit = 16 * 1024 * 1024;
    private const int MappingCharacterLimit = 512 * 1024;

    public static ValueTask<FastDownloadLabReport> ExecuteAsync(FastDownloadPlanningSnapshot snapshot,
        IFastDownloadExecutionSource source, string existingEvidenceDirectory, FastDownloadCollisionChoice collision, CancellationToken token) =>
        ExecuteCoreAsync(snapshot, source, existingEvidenceDirectory, collision, reuseRootAnchors: false, null, token);

    public static ValueTask<FastDownloadLabReport> ExecuteReportedLabAsync(FastDownloadPlanningSnapshot snapshot,
        IFastDownloadExecutionSource source, string existingEvidenceDirectory, FastDownloadCollisionChoice collision,
        IProgress<FastDownloadLabProgress> progress, CancellationToken token) =>
        ExecuteCoreAsync(snapshot, source, existingEvidenceDirectory, collision, reuseRootAnchors: false, progress, token);

    internal static ValueTask<FastDownloadLabReport> ExecuteWithReusedRootAnchorsLabAsync(FastDownloadPlanningSnapshot snapshot,
        IFastDownloadExecutionSource source, string existingEvidenceDirectory, FastDownloadCollisionChoice collision, CancellationToken token) =>
        ExecuteCoreAsync(snapshot, source, existingEvidenceDirectory, collision, reuseRootAnchors: true, null, token);

    private static async ValueTask<FastDownloadLabReport> ExecuteCoreAsync(FastDownloadPlanningSnapshot snapshot,
        IFastDownloadExecutionSource source, string existingEvidenceDirectory, FastDownloadCollisionChoice collision,
        bool reuseRootAnchors, IProgress<FastDownloadLabProgress>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(source);
        if (!OperatingSystem.IsWindows() || !Enum.IsDefined(collision)) throw new DomainException("FAST_LAB_UNSUPPORTED_EXECUTION_REQUEST");
        TransferPlan plan = snapshot.Plan;
        if (plan.Direction != TransferDirection.AndroidToWindows || plan.Mode != OperationMode.Copy
            || plan.VerificationPolicy != VerificationPolicy.ExplicitSizeOnlyUnverified
            || plan.Entries.Count is 0 or > EntryLimit || plan.Source.Device is not { } device
            || plan.Entries.Sum(static entry => (long)entry.SourcePath.Length + entry.DestinationRelativePath.Value.Length) > MappingCharacterLimit)
            throw new DomainException("FAST_LAB_UNSUPPORTED_PLAN");
        string root = RequireLocalFolder(plan.Destination.Root);
        string evidenceRoot = RequireLocalFolder(existingEvidenceDirectory);
        if (Within(root, evidenceRoot) || Within(evidenceRoot, root)) throw new DomainException("FAST_LAB_EVIDENCE_OVERLAPS_DESTINATION");

        CanonicalAndroidPath androidRoot = CanonicalAndroidPath.Parse(plan.Source.Root);
        string[] targets = ValidateMappings(plan, root);
        HashSet<string> reservedTargets = targets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        snapshot.ConsumeForExecutionLab(source);
        FastDownloadLabItem[] rows = plan.Entries.Select(static entry => new FastDownloadLabItem(entry.DestinationRelativePath.Value,
            entry.Kind, FastDownloadLabItemState.NotStarted, null)).ToArray();
        FastDownloadLabReport Report(FastDownloadLabOutcome result, string reason) => new(plan.JobId, result, reason, Array.AsReadOnly(rows));
        int active = -1;
        int handled = 0;
        int plannedFiles = progress is null ? 0 : rows.Count(static row => row.Kind == TransferEntryKind.File);
        byte[]? buffer = null;
        try
        {
            token.ThrowIfCancellationRequested();
            await source.RequireSessionAsync(plan.JobId, device, androidRoot, token).ConfigureAwait(false);
            using WindowsFastLabDirectoryLease rootLease = WindowsFastLabDirectoryLease.Open(root);
            using WindowsFastLabDirectoryLease evidenceLease = WindowsFastLabDirectoryLease.Open(evidenceRoot);
            RequireSpace(plan, root, evidenceRoot, rootLease.Identity.VolumeSerial == evidenceLease.Identity.VolumeSerial);
            Dictionary<string, WindowsFileObjectId> directories = new(StringComparer.OrdinalIgnoreCase) { [root] = rootLease.Identity };
            WindowsFastLabDirectoryLease OpenTargetDirectory(string path) =>
                WindowsFastLabDirectoryLease.Open(path, directories, reuseRootAnchors ? rootLease : null);
            WindowsFileObjectId?[] published = new WindowsFileObjectId?[rows.Length];
            token.ThrowIfCancellationRequested();
            using EvidenceLog evidence = new(Path.Combine(evidenceRoot, $"{plan.JobId}.fast-lab.jsonl"));
            evidence.Append("job-intent", -1, new { plan = plan.Digest, job = plan.JobId.ToString(), root, androidRoot = androidRoot.Canonical,
                sessionTransportId = device.TransportId, collision, assurance = FastDownloadLabReport.ContentAssurance }, flush: false);
            for (int index = 0; index < rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                TransferEntry row = plan.Entries[index];
                evidence.Append("mapping", index, new { row.SourcePath, destination = rows[index].DestinationRelativePath, row.Kind, row.Length,
                    stamp = snapshot.SourceStamps.GetValueOrDefault(row.SourcePath) }, flush: false);
            }
            evidence.Append("plan-sealed", -1, new { entries = rows.Length, plan = plan.Digest });

            foreach (int index in Enumerable.Range(0, rows.Length).Where(i => rows[i].Kind == TransferEntryKind.Directory)
                .OrderBy(i => targets[i].Length))
            {
                token.ThrowIfCancellationRequested();
                active = index;
                string target = targets[index];
                using WindowsFastLabDirectoryLease parents = OpenTargetDirectory(Path.GetDirectoryName(target)!);
                if (ReadAttributes(target) is null)
                {
                    evidence.Append("directory-intent", index, new { target });
                    parents.Validate();
                    token.ThrowIfCancellationRequested();
                    CreateFreshDirectory(target);
                }
                using WindowsFastLabDirectoryLease held = OpenTargetDirectory(target);
                if (held.Identity.VolumeSerial != rootLease.Identity.VolumeSerial) throw new LabFault("FAST_LAB_DIRECTORY_VOLUME_CHANGED");
                directories.Add(target, held.Identity);
                evidence.Append("directory-ready", index, new { identity = Id(held.Identity) });
                rows[index] = rows[index] with { State = FastDownloadLabItemState.DirectoryReady };
                active = -1;
            }

            for (int index = 0; index < rows.Length; index++)
            {
                if (rows[index].Kind != TransferEntryKind.File) continue;
                token.ThrowIfCancellationRequested();
                active = index;
                TransferEntry entry = plan.Entries[index];
                string final = targets[index];
                string parent = Path.GetDirectoryName(final)!;
                using WindowsFastLabDirectoryLease parents = OpenTargetDirectory(parent);
                await source.RequireSessionAsync(plan.JobId, device, androidRoot, token).ConfigureAwait(false);
                if (ReadAttributes(final) is not null)
                {
                    RecordSkipOrStop(evidence, index, rows, collision, "name-present-before-stage");
                    handled++;
                    active = -1;
                    continue;
                }
                CanonicalAndroidPath remote = CanonicalAndroidPath.Parse(entry.SourcePath);
                AndroidFileStamp planned = snapshot.SourceStamps[entry.SourcePath];
                await RequireSourceStampAsync(source, plan.JobId, device, androidRoot, remote, planned, token).ConfigureAwait(false);

                string stagePath = Path.Combine(parent, $".fst-fast-{plan.JobId}-{index:D4}.part");
                // Every final mapping was already validated; the deterministic stage may not claim any of them.
                if (reservedTargets.Contains(stagePath)) throw new LabFault("FAST_LAB_STAGE_ALIASES_APPROVED_MAPPING");
                evidence.Append("stage-intent", index, new { stagePath, length = planned.Length });
                parents.Validate();
                token.ThrowIfCancellationRequested();
                await using FileStream stage = CreateStage(stagePath);
                WindowsFileObjectId stageId = RequireIdentity(stage.SafeFileHandle, stagePath, directory: false);
                if (stageId.VolumeSerial != parents.Identity.VolumeSerial) throw new LabFault("FAST_LAB_STAGE_VOLUME_CHANGED");
                evidence.Append("stage-owned", index, new { identity = Id(stageId) });

                buffer ??= new byte[1024 * 1024];
                string name = rows[index].DestinationRelativePath;
                progress?.Report(new(FastDownloadLabPhase.Copying, handled, plannedFiles, name, 0, planned.Length));
                await using (IFastDownloadPayload payload = await source.OpenPayloadAsync(plan.JobId, device, androidRoot,
                    remote, planned.Length, token).ConfigureAwait(false))
                {
                    await CopyExactLengthAsync(payload.Content, stage, planned.Length, buffer, progress is null ? null
                        : bytes => progress.Report(new(FastDownloadLabPhase.Copying, handled, plannedFiles, name, bytes, planned.Length)), token).ConfigureAwait(false);
                    await payload.RequireCompleteAsync(token).ConfigureAwait(false);
                }
                progress?.Report(new(FastDownloadLabPhase.Checking, handled, plannedFiles, name, planned.Length, planned.Length));
                await source.RequireSessionAsync(plan.JobId, device, androidRoot, token).ConfigureAwait(false);
                await RequireSourceStampAsync(source, plan.JobId, device, androidRoot, remote, planned, token).ConfigureAwait(false);
                stage.Flush(flushToDisk: true);
                parents.Validate();
                if (RequireIdentity(stage.SafeFileHandle, stagePath, directory: false) != stageId || stage.Length != planned.Length)
                    throw new LabFault("FAST_LAB_STAGE_READBACK_UNCONFIRMED");

                token.ThrowIfCancellationRequested();
                evidence.Append("publish-intent", index, new { stagePath, final, identity = Id(stageId), length = planned.Length });
                token.ThrowIfCancellationRequested();
                parents.Validate();
                uint? nativeError = RenameNoReplace(stage.SafeFileHandle, final);
                if (nativeError is not null)
                {
                    evidence.Append("publication-native-refusal", index, new { win32Error = nativeError });
                    if (nativeError is not (80 or 183) || ReadAttributes(final) is null
                        || RequireIdentity(stage.SafeFileHandle, stagePath, directory: false) != stageId)
                        throw new LabFault(FormattableString.Invariant($"FAST_LAB_PUBLICATION_UNCONFIRMED_WIN32_{nativeError}"));
                    RecordSkipOrStop(evidence, index, rows, collision, "name-claimed-during-publication-stage-retained");
                    handled++;
                    active = -1;
                    continue;
                }
                parents.Validate();
                var finalRead = ReadLeaf(final);
                if (finalRead.Identity != stageId || finalRead.Length != planned.Length || ReadAttributes(stagePath) is not null)
                    throw new LabFault("FAST_LAB_FINAL_READBACK_UNCONFIRMED");
                evidence.Append("published-length-checked", index, new { identity = Id(stageId), length = finalRead.Length });
                published[index] = stageId;
                rows[index] = rows[index] with { State = FastDownloadLabItemState.CopiedLengthChecked, CheckedLength = finalRead.Length };
                handled++;
                active = -1;
            }

            progress?.Report(new(FastDownloadLabPhase.FinalReview, handled, plannedFiles, null, null, null));
            await RequireSourceScopeAsync(source, plan, androidRoot, device, token).ConfigureAwait(false);
            await source.RequireSessionAsync(plan.JobId, device, androidRoot, token).ConfigureAwait(false);
            for (int index = 0; index < rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (rows[index].State == FastDownloadLabItemState.SkippedExistingUncompared) continue;
                active = index;
                string target = targets[index];
                bool isDirectory = rows[index].Kind == TransferEntryKind.Directory;
                using WindowsFastLabDirectoryLease held = OpenTargetDirectory(isDirectory ? target : Path.GetDirectoryName(target)!);
                if (!isDirectory && ReadLeaf(target) != (published[index], rows[index].CheckedLength))
                    throw new LabFault("FAST_LAB_FINAL_ENTRY_CHANGED");
                active = -1;
            }
            rootLease.Validate();
            evidenceLease.Validate();
            token.ThrowIfCancellationRequested();
            FastDownloadLabOutcome outcome = rows.Any(static row => row.State == FastDownloadLabItemState.SkippedExistingUncompared)
                ? FastDownloadLabOutcome.CompletedWithSkips : FastDownloadLabOutcome.CompletedWithoutContentCheck;
            evidence.Append("job-complete", -1, new { outcome, assurance = FastDownloadLabReport.ContentAssurance });
            return Report(outcome, FastDownloadLabReport.ContentAssurance);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            MarkUnconfirmed();
            return Report(FastDownloadLabOutcome.Cancelled, "FAST_LAB_CANCELLED_RETAIN_EFFECTS");
        }
        catch (Exception exception) when (exception is IOException or DomainException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or OverflowException)
        {
            MarkUnconfirmed();
            return Report(FastDownloadLabOutcome.NeedsAttention, exception is LabFault ? exception.Message : "FAST_LAB_IO_OR_EVIDENCE_UNCONFIRMED");
        }
        finally { if (buffer is not null) CryptographicOperations.ZeroMemory(buffer); }

        void MarkUnconfirmed()
        {
            if (active >= 0) rows[active] = rows[active] with { State = FastDownloadLabItemState.Unconfirmed, CheckedLength = null };
        }
    }

    private static void RecordSkipOrStop(EvidenceLog evidence, int index, FastDownloadLabItem[] rows,
        FastDownloadCollisionChoice collision, string reason)
    {
        if (collision == FastDownloadCollisionChoice.Stop)
        {
            evidence.Append("collision-stop", index, new { reason });
            throw new LabFault("FAST_LAB_COLLISION_STOPPED_WITHOUT_REPLACEMENT");
        }
        evidence.Append("skipped-name-without-content-check", index, new { reason });
        rows[index] = rows[index] with { State = FastDownloadLabItemState.SkippedExistingUncompared };
    }

    private static async ValueTask CopyExactLengthAsync(Stream source, Stream stage, long expected, byte[] buffer,
        Action<long>? onStaged, CancellationToken token)
    {
        long remaining = expected;
        long lastReported = 0;
        while (remaining != 0)
        {
            int asked = (int)Math.Min(remaining, buffer.Length);
            int read = await source.ReadAsync(buffer.AsMemory(0, asked), token).ConfigureAwait(false);
            if (read <= 0 || read > asked) throw new LabFault("FAST_LAB_PAYLOAD_SHORT_OR_INVALID");
            await stage.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            remaining -= read;
            long written = expected - remaining;
            if (onStaged is not null && (remaining == 0 || written - lastReported >= buffer.Length))
            {
                onStaged(written);
                lastReported = written;
            }
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
            throw new LabFault("FAST_LAB_PAYLOAD_EXCEEDS_APPROVED_LENGTH");
    }

    private static async ValueTask RequireSourceStampAsync(IFastDownloadExecutionSource source, JobId job, DeviceIdentity device,
        CanonicalAndroidPath root, CanonicalAndroidPath file, AndroidFileStamp expected, CancellationToken token)
    {
        if (await source.ReadSourceStampAsync(job, device, root, file, token).ConfigureAwait(false) != expected)
            throw new LabFault("FAST_LAB_SOURCE_METADATA_CHANGED");
    }

    private static async ValueTask RequireSourceScopeAsync(IFastDownloadExecutionSource source, TransferPlan plan,
        CanonicalAndroidPath root, DeviceIdentity device, CancellationToken token)
    {
        ILookup<string, TransferEntry> expectedChildren = plan.Entries.ToLookup(static entry => SourceParent(entry.SourcePath), StringComparer.Ordinal);
        foreach (TransferEntry entry in plan.Entries.Where(static row => row.Kind == TransferEntryKind.Directory))
        {
            token.ThrowIfCancellationRequested();
            Dictionary<string, AndroidDirectoryEntryKind> expected = expectedChildren[entry.SourcePath].ToDictionary(static row => row.SourcePath,
                static row => row.Kind == TransferEntryKind.Directory ? AndroidDirectoryEntryKind.Directory : AndroidDirectoryEntryKind.File, StringComparer.Ordinal);
            var found = await source.InventoryAsync(plan.JobId, device, CanonicalAndroidPath.Parse(entry.SourcePath), token).ConfigureAwait(false);
            if (found.Count != expected.Count || found.Any(row => !root.Contains(row.Path)
                || !expected.Remove(row.Path.Canonical, out AndroidDirectoryEntryKind kind) || kind != row.Kind) || expected.Count != 0)
                throw new LabFault("FAST_LAB_SOURCE_SCOPE_CHANGED");
        }
    }

    private static string SourceParent(string path) => path[..path.LastIndexOf('/')];

    private static string[] ValidateMappings(TransferPlan plan, string root)
    {
        List<string> targets = new(plan.Entries.Count);
        HashSet<string> directoryPaths = new(StringComparer.OrdinalIgnoreCase) { root };
        foreach (TransferEntry entry in plan.Entries)
        {
            string path = Path.GetFullPath(Path.Combine(root, entry.DestinationRelativePath.Value));
            if (path == root || !Within(root, path)) throw new DomainException("FAST_LAB_DESTINATION_MAPPING_ESCAPED");
            targets.Add(path);
            if (entry.Kind == TransferEntryKind.Directory) directoryPaths.Add(path);
        }
        if (targets.Any(path => !directoryPaths.Contains(Path.GetDirectoryName(path)!))) throw new DomainException("FAST_LAB_PARENT_NOT_IN_PLAN");
        return targets.ToArray();
    }

    private static string RequireLocalFolder(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith("\\\\", StringComparison.Ordinal))
            throw new DomainException("FAST_LAB_LOCAL_FOLDER_REQUIRED");
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        string drive = Path.GetPathRoot(path)!;
        if (path == drive || drive.Length != 3) throw new DomainException("FAST_LAB_DEDICATED_FOLDER_REQUIRED");
        _ = WindowsPathPolicy.ValidateRelativePath(path[drive.Length..]);
        DriveInfo info = new(drive);
        if (info.DriveType != DriveType.Fixed || !string.Equals(info.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new DomainException("FAST_LAB_FIXED_NTFS_REQUIRED");
        return path;
    }

    private static bool Within(string root, string path) => string.Equals(root, path, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void RequireSpace(TransferPlan plan, string root, string evidence, bool sameVolume)
    {
        DriveInfo payloadDrive = new(Path.GetPathRoot(root)!);
        DriveInfo evidenceDrive = new(Path.GetPathRoot(evidence)!);
        long unit = ReadAllocationUnit(payloadDrive.RootDirectory.FullName);
        long needed = checked(plan.TotalBytes + 2 * unit * plan.Entries.Count + 8 * 1024 * 1024 + (sameVolume ? JournalLimit : 0));
        if (payloadDrive.AvailableFreeSpace < needed || (!sameVolume && evidenceDrive.AvailableFreeSpace < JournalLimit))
            throw new LabFault("FAST_LAB_INSUFFICIENT_AVAILABLE_SPACE");
    }

    private static string Id(WindowsFileObjectId value) => value.VolumeHex + ":" + value.FileIdHex;

    private sealed class EvidenceLog(string path) : IDisposable
    {
        private readonly FileStream _stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.None);
        private int _sequence;

        internal void Append<T>(string action, int entry, T value, bool flush = true)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, seq = ++_sequence, action, entry, value });
            if (_stream.Position + bytes.Length + 1 > JournalLimit) throw new LabFault("FAST_LAB_EVIDENCE_LIMIT");
            _stream.Write(bytes);
            _stream.WriteByte((byte)'\n');
            if (flush) _stream.Flush(flushToDisk: true);
        }

        public void Dispose() => _stream.Dispose();
    }

    private sealed class LabFault(string code) : IOException(code);
}
#endif
