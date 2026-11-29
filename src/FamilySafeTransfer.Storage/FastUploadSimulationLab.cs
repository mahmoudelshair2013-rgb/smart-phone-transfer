#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;
using System.Text.Json;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

internal sealed record UploadLabSession(JobId Job, DeviceIdentity Device, string Root, Guid Generation, bool AtomicNoReplace);
internal sealed record UploadLabTarget(JobId Job, int Index, string Final, string Stage, long Length);
internal sealed record UploadLabObject(ulong Volume, ulong Inode, long Length, bool IsRegular = true);
internal sealed record UploadLabObservation(UploadLabSession Session, UploadLabTarget Target, UploadLabObject Object);
internal sealed record UploadLabPublication(UploadLabSession Session, UploadLabTarget Target, CommitOutcome Outcome);

/// <summary>Simulation boundary only. No real Android adapter, raw paths or shell are exposed to runtime callers.</summary>
internal interface IUploadSimulationDestination
{
    public ValueTask<UploadLabSession> ObserveSessionAsync(TransferPlan plan, CancellationToken token);
    public ValueTask<UploadLabObservation?> ObserveFinalAsync(UploadLabSession session, UploadLabTarget target, CancellationToken token);
    public ValueTask<UploadLabObservation?> ObserveStageAsync(UploadLabSession session, UploadLabTarget target, CancellationToken token);
    public ValueTask<UploadLabObservation> CreateStageAsync(UploadLabSession session, UploadLabTarget target, CancellationToken token);
    public ValueTask<IUploadSimulationSink> OpenStageAsync(UploadLabObservation created, CancellationToken token);
    public ValueTask<UploadLabPublication> PublishNoReplaceAsync(UploadLabObservation received, CancellationToken token);
}

internal interface IUploadSimulationSink : IAsyncDisposable
{
    public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token);
    public ValueTask<UploadLabObservation> CompleteAsync(CancellationToken token);
}

internal enum UploadLabCollision { Stop = 1, SkipNameWithoutComparing = 2 }
internal enum UploadLabOutcome { LengthOnlyCompleted, CompletedWithSkips, NeedsAttention, Cancelled }
internal enum UploadLabItem { NotStarted, LengthChecked, SkippedNameUncompared, Unconfirmed }
internal sealed record UploadLabResult(UploadLabOutcome Outcome, string Evidence, IReadOnlyList<UploadLabItem> Items);

internal static class FastUploadSimulationLab
{
    private const int EvidenceLimit = 16 * 1024 * 1024;
    internal const string NoContentAssurance = "LENGTH_ONLY_CONTENT_NOT_VERIFIED";

    internal static async ValueTask<UploadLabResult> ExecuteAsync(WindowsFastUploadPlanLab snapshot, IUploadSimulationDestination destination,
        string existingEvidenceFolder, UploadLabCollision collision, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(destination);
        if (!Enum.IsDefined(collision)) throw new DomainException("FAST_UPLOAD_COLLISION_POLICY_REQUIRED");
        TransferPlan plan = snapshot.Plan;
        if (plan.Direction != TransferDirection.WindowsToAndroid || plan.Mode != OperationMode.Copy
            || plan.VerificationPolicy != VerificationPolicy.ExplicitSizeOnlyUnverified || plan.AndroidPublicationPolicy != AndroidPublicationPolicy.AtomicNoReplace
            || plan.Destination.Device is not { } device) throw new DomainException("FAST_UPLOAD_UNSUPPORTED_DRAFT");
        string evidenceFolder = Endpoint.ForWindows(existingEvidenceFolder).Root;
        WindowsCommitPathPolicy.EnsureExistingLocalDirectoryChain(evidenceFolder);
        if (Within(plan.Source.Root, evidenceFolder) || Within(evidenceFolder, plan.Source.Root))
            throw new DomainException("FAST_UPLOAD_EVIDENCE_SCOPE_OVERLAPS_SOURCE");
        CanonicalAndroidPath root = CanonicalAndroidPath.Parse(plan.Destination.Root);
        UploadLabTarget[] targets = SelectTargets(plan, root);
        snapshot.ConsumeForSimulation();

        var states = new UploadLabItem[targets.Length];
        var published = new UploadLabObservation?[targets.Length];
        int active = -1;
        byte[]? buffer = null;
        UploadLabResult Result(UploadLabOutcome result, string code) => new(result, code, Array.AsReadOnly(states));
        try
        {
            token.ThrowIfCancellationRequested();
            UploadLabSession session = await destination.ObserveSessionAsync(plan, token).ConfigureAwait(false);
            if (session.Job != plan.JobId || session.Device != device || session.Root != root.Canonical || session.Generation == Guid.Empty)
                throw new LabFault("FAST_UPLOAD_DESTINATION_BINDING_INVALID");
            if (!session.AtomicNoReplace) throw new LabFault("FAST_UPLOAD_ATOMIC_NO_REPLACE_UNAVAILABLE");
            using var evidenceParent = WindowsFastLabDirectoryLease.Open(evidenceFolder);
            using var log = new Journal(Path.Combine(evidenceFolder, $"{plan.JobId}.fast-upload-sim.jsonl"));
            log.Record("plan", -1, new { Plan = plan.Digest, Assurance = NoContentAssurance, Simulated = true });
            for (int index = 0; index < targets.Length; index++)
            {
                active = index;
                UploadLabTarget target = targets[index];
                await RequireSameAsync();
                UploadLabObservation? existing = await destination.ObserveFinalAsync(session, target, token).ConfigureAwait(false);
                if (existing is not null)
                {
                    RequireOccurrence(existing, session, target);
                    SkipOrStop("occupied-before-staging");
                    continue;
                }

                using var source = snapshot.OpenBoundSource(index, token);
                log.Record("stage-intent", index, target);
                token.ThrowIfCancellationRequested();
                UploadLabObservation initial = await destination.CreateStageAsync(session, target, token).ConfigureAwait(false);
                RequireOrdinary(initial, session, target, 0);
                log.Record("stage-owned", index, initial.Object);
                buffer ??= new byte[1024 * 1024];
                UploadLabObservation received;
                await using (IUploadSimulationSink sink = await destination.OpenStageAsync(initial, token).ConfigureAwait(false))
                {
                    long offset = 0;
                    while (offset < target.Length)
                    {
                        int requested = (int)Math.Min(target.Length - offset, buffer.Length);
                        int count = await source.ReadAsync(buffer.AsMemory(0, requested), offset, token).ConfigureAwait(false);
                        if (count <= 0 || count > requested) throw new LabFault("FAST_UPLOAD_SOURCE_ENDED_EARLY");
                        await sink.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        offset += count;
                    }
                    if (await source.ReadAsync(buffer.AsMemory(0, 1), offset, token).ConfigureAwait(false) != 0)
                        throw new LabFault("FAST_UPLOAD_SOURCE_GREW");
                    received = await sink.CompleteAsync(token).ConfigureAwait(false);
                }
                RequireOrdinary(received, session, target, target.Length);
                if (received.Object.Volume != initial.Object.Volume || received.Object.Inode != initial.Object.Inode)
                    throw new LabFault("FAST_UPLOAD_STAGE_IDENTITY_CHANGED");
                await RequireSameAsync();
                if (await destination.ObserveStageAsync(session, target, token).ConfigureAwait(false) != received)
                    throw new LabFault("FAST_UPLOAD_STAGE_REOBSERVATION_FAILED");
                source.ConfirmUnchanged(token);
                log.Record("payload-confirmed", index, received.Object);

                await RequireSameAsync();
                log.Record("publish-intent", index, received.Object);
                token.ThrowIfCancellationRequested();
                UploadLabPublication effect = await destination.PublishNoReplaceAsync(received, token).ConfigureAwait(false);
                if (effect.Session != session || effect.Target != target)
                    throw new LabFault("FAST_UPLOAD_PUBLICATION_RECEIPT_UNBOUND");
                await RequireSameAsync();
                if (effect.Outcome == CommitOutcome.Conflict)
                {
                    UploadLabObservation? late = await destination.ObserveFinalAsync(session, target, token).ConfigureAwait(false);
                    if (late is null || (late.Object.Volume == received.Object.Volume && late.Object.Inode == received.Object.Inode)
                        || await destination.ObserveStageAsync(session, target, token).ConfigureAwait(false) != received)
                        throw new LabFault("FAST_UPLOAD_PUBLICATION_CONFLICT_UNCONFIRMED");
                    RequireOccurrence(late, session, target);
                    SkipOrStop("occupied-during-publication-stage-retained");
                    continue;
                }
                if (effect.Outcome != CommitOutcome.Published || await destination.ObserveFinalAsync(session, target, token).ConfigureAwait(false) != received
                    || await destination.ObserveStageAsync(session, target, token).ConfigureAwait(false) is not null)
                    throw new LabFault("FAST_UPLOAD_FINAL_REOBSERVATION_FAILED");
                source.ConfirmUnchanged(token);
                log.Record("published-length-checked", index, received.Object);
                states[index] = UploadLabItem.LengthChecked;
                published[index] = received;
                active = -1;

                void SkipOrStop(string reason)
                {
                    if (collision == UploadLabCollision.Stop)
                    {
                        log.Record("collision-stop", index, new { reason });
                        throw new LabFault("FAST_UPLOAD_DESTINATION_NAME_OCCUPIED");
                    }
                    log.Record("skipped-name-without-comparison", index, new { reason });
                    states[index] = UploadLabItem.SkippedNameUncompared;
                    active = -1;
                }
            }

            await RequireSameAsync();
            for (int index = 0; index < targets.Length; index++)
            {
                if (published[index] is not { } expected) continue;
                active = index;
                if (await destination.ObserveFinalAsync(session, targets[index], token).ConfigureAwait(false) != expected)
                    throw new LabFault("FAST_UPLOAD_FINAL_ITEM_CHANGED_BEFORE_SETTLEMENT");
                active = -1;
            }
            await RequireSameAsync();
            evidenceParent.Validate();
            token.ThrowIfCancellationRequested();
            UploadLabOutcome outcome = states.Contains(UploadLabItem.SkippedNameUncompared) ? UploadLabOutcome.CompletedWithSkips : UploadLabOutcome.LengthOnlyCompleted;
            log.Record("job-complete", -1, new { Outcome = outcome.ToString(), Assurance = NoContentAssurance });
            return Result(outcome, NoContentAssurance);

            async ValueTask RequireSameAsync()
            {
                token.ThrowIfCancellationRequested();
                if (await destination.ObserveSessionAsync(plan, token).ConfigureAwait(false) != session)
                    throw new LabFault("FAST_UPLOAD_SESSION_CHANGED");
                token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (active >= 0) states[active] = UploadLabItem.Unconfirmed;
            return Result(UploadLabOutcome.Cancelled, "FAST_UPLOAD_CANCELLED_RETAIN_EFFECTS");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or DomainException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (active >= 0) states[active] = UploadLabItem.Unconfirmed;
            return Result(UploadLabOutcome.NeedsAttention, ex is LabFault ? ex.Message : "FAST_UPLOAD_UNCONFIRMED_RETAIN_EFFECTS");
        }
        finally { if (buffer is not null) CryptographicOperations.ZeroMemory(buffer); }
    }

    private static UploadLabTarget[] SelectTargets(TransferPlan plan, CanonicalAndroidPath root)
    {
        var finals = plan.Entries.Select(row => CanonicalAndroidPath.Parse(root.Canonical.TrimEnd('/') + "/" + row.DestinationRelativePath.Value.Replace('\\', '/'))).ToArray();
        var reserved = finals.Select(path => path.Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = new UploadLabTarget[plan.Entries.Count];
        for (int i = 0; i < targets.Length; ++i)
        {
            string final = finals[i].Canonical;
            string stage = final[..(final.LastIndexOf('/') + 1)] + $".fst-fast-upload-{plan.JobId}-{i:D4}.part";
            if (!root.Contains(finals[i]) || finals[i].Canonical == root.Canonical || !root.Contains(CanonicalAndroidPath.Parse(stage)) || !reserved.Add(stage)
                || plan.Entries[i].Kind != TransferEntryKind.File || plan.Entries[i].Length < 0)
                throw new DomainException("FAST_UPLOAD_INVALID_STAGE_MAPPING");
            targets[i] = new(plan.JobId, i, final, stage, plan.Entries[i].Length);
        }
        return targets;
    }

    private static void RequireOccurrence(UploadLabObservation seen, UploadLabSession session, UploadLabTarget target)
    {
        if (seen.Session != session || seen.Target != target) throw new LabFault("FAST_UPLOAD_OBSERVATION_UNBOUND");
    }

    private static void RequireOrdinary(UploadLabObservation seen, UploadLabSession session, UploadLabTarget target, long length)
    {
        RequireOccurrence(seen, session, target);
        if (!seen.Object.IsRegular || seen.Object.Volume == 0 || seen.Object.Inode == 0 || seen.Object.Length != length)
            throw new LabFault("FAST_UPLOAD_OBJECT_OR_LENGTH_INVALID");
    }

    private static bool Within(string root, string path) => string.Equals(root, path, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private sealed class Journal(string path) : IDisposable
    {
        private readonly FileStream _stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        private int _sequence;
        internal void Record(string action, int entry, object value)
        {
            byte[] row = JsonSerializer.SerializeToUtf8Bytes(new { seq = ++_sequence, action, entry, value });
            if (_stream.Position + row.Length + 1 > EvidenceLimit) throw new LabFault("FAST_UPLOAD_EVIDENCE_LIMIT");
            _stream.Write(row);
            _stream.WriteByte((byte)'\n');
            _stream.Flush(flushToDisk: true);
        }
        public void Dispose() => _stream.Dispose();
    }

    private sealed class LabFault(string code) : IOException(code);
}
#endif
