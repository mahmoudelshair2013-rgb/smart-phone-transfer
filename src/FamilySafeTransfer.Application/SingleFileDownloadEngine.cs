using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed record SingleFileDownloadResult(
    JobOutcome Outcome,
    TransferItemState ItemState,
    string EvidenceCode,
    string FinalPath,
    VerificationEvidence? Evidence = null);

public sealed class SingleFileDownloadEngine
{
    private readonly IAndroidTransport _androidTransport;
    private readonly IWindowsStageAllocator _stageAllocator;
    private readonly IWindowsFileEvidenceReader _windowsEvidenceReader;
    private readonly ISafeCommitService _commitService;
    private readonly ITransferJournal _journal;

    public SingleFileDownloadEngine(
        IAndroidTransport androidTransport,
        IWindowsStageAllocator stageAllocator,
        IWindowsFileEvidenceReader windowsEvidenceReader,
        ISafeCommitService commitService,
        ITransferJournal journal)
    {
        _androidTransport = androidTransport ?? throw new ArgumentNullException(nameof(androidTransport));
        _stageAllocator = stageAllocator ?? throw new ArgumentNullException(nameof(stageAllocator));
        _windowsEvidenceReader = windowsEvidenceReader ?? throw new ArgumentNullException(nameof(windowsEvidenceReader));
        _commitService = commitService ?? throw new ArgumentNullException(nameof(commitService));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
    }

    public ValueTask<SingleFileDownloadResult> ExecuteAsync(
        TransferPlan plan,
        CancellationToken cancellationToken) =>
        ExecuteAsync(plan, progress: null, cancellationToken);

    public async ValueTask<SingleFileDownloadResult> ExecuteAsync(
        TransferPlan plan,
        IProgress<TransferProgressSnapshot>? progress,
        CancellationToken cancellationToken)
    {
        (TransferEntry entry, DeviceIdentity device, CanonicalAndroidPath source, string finalPath) =
            ValidatePlan(plan);
        ReportProgress(progress, TransferProgressStage.Preparing, 0, 0, entry.Length, "PLAN_VALIDATED");
        string itemId = $"{plan.Digest[..16]}-000000";
        TransferItemState state = TransferItemState.Planned;
        state = await TransitionAsync(plan.JobId, itemId, state, TransferItemState.Pending, cancellationToken)
            .ConfigureAwait(false);

        FileEvidence sourceBefore = await _androidTransport.ReadEvidenceAsync(
            plan.JobId,
            device,
            source,
            cancellationToken).ConfigureAwait(false);
        ReportProgress(
            progress,
            TransferProgressStage.VerifyingSource,
            10,
            0,
            sourceBefore.Length,
            "SOURCE_EVIDENCE_CAPTURED");
        if (sourceBefore.Length != entry.Length)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.SourceChanged,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.NeedsAttention,
                state,
                "SOURCE_LENGTH_CHANGED_BEFORE_TRANSFER",
                finalPath);
        }

        StageHandle stage = await _stageAllocator.CreateAsync(
            plan.JobId,
            finalPath,
            cancellationToken).ConfigureAwait(false);
        state = await TransitionAsync(
            plan.JobId,
            itemId,
            state,
            TransferItemState.Transferring,
            cancellationToken).ConfigureAwait(false);
        try
        {
            await PullWithMeasuredProgressAsync(
                plan.JobId,
                device,
                source,
                stage,
                sourceBefore.Length,
                progress,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.Failed,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.Failed,
                state,
                "PAYLOAD_TRANSPORT_FAILED",
                finalPath);
        }

        state = await TransitionAsync(
            plan.JobId,
            itemId,
            state,
            TransferItemState.Transferred,
            cancellationToken).ConfigureAwait(false);
        state = await TransitionAsync(
            plan.JobId,
            itemId,
            state,
            TransferItemState.VerifyingStage,
            cancellationToken).ConfigureAwait(false);
        ReportProgress(
            progress,
            TransferProgressStage.VerifyingStage,
            75,
            sourceBefore.Length,
            sourceBefore.Length,
            "PAYLOAD_TRANSFERRED");

        FileEvidence staged = await _windowsEvidenceReader.ReadAsync(
            stage.OpaquePath,
            cancellationToken).ConfigureAwait(false);
        FileEvidence sourceAfter = await _androidTransport.ReadEvidenceAsync(
            plan.JobId,
            device,
            source,
            cancellationToken).ConfigureAwait(false);
        if (sourceAfter.Length != sourceBefore.Length || sourceAfter.Digest != sourceBefore.Digest)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.SourceChanged,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.NeedsAttention,
                state,
                "SOURCE_CHANGED_DURING_TRANSFER",
                finalPath);
        }

        if (staged.Length != sourceBefore.Length || staged.Digest != sourceBefore.Digest)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.DestinationChanged,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.NeedsAttention,
                state,
                "STAGE_VERIFICATION_MISMATCH",
                finalPath);
        }

        state = await TransitionAsync(
            plan.JobId,
            itemId,
            state,
            TransferItemState.ReadyToCommit,
            cancellationToken).ConfigureAwait(false);
        state = await TransitionAsync(
            plan.JobId,
            itemId,
            state,
            TransferItemState.Committing,
            cancellationToken).ConfigureAwait(false);
        ReportProgress(
            progress,
            TransferProgressStage.Committing,
            90,
            staged.Length,
            sourceBefore.Length,
            "STAGE_STRICTLY_VERIFIED");
        CommitResult commit = await _commitService.PublishNoClobberAsync(
            new CommitRequest(
                plan.JobId,
                plan.Direction,
                stage,
                finalPath,
                staged.Digest,
                staged.Length),
            cancellationToken).ConfigureAwait(false);
        if (commit.Outcome == CommitOutcome.Conflict)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.Conflict,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.NeedsAttention,
                state,
                commit.EvidenceCode,
                finalPath);
        }

        if (commit.Outcome != CommitOutcome.Published)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.DestinationChanged,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.NeedsAttention,
                state,
                commit.EvidenceCode,
                finalPath);
        }

        state = await TransitionAsync(
            plan.JobId,
            itemId,
            state,
            TransferItemState.VerifyingFinal,
            cancellationToken).ConfigureAwait(false);
        ReportProgress(
            progress,
            TransferProgressStage.VerifyingFinal,
            96,
            staged.Length,
            sourceBefore.Length,
            "NO_CLOBBER_COMMIT_PUBLISHED");
        FileEvidence final = await _windowsEvidenceReader.ReadAsync(
            finalPath,
            cancellationToken).ConfigureAwait(false);
        FileEvidence sourceAudit = await _androidTransport.ReadEvidenceAsync(
            plan.JobId,
            device,
            source,
            cancellationToken).ConfigureAwait(false);
        if (sourceAudit.Length != sourceAfter.Length || sourceAudit.Digest != sourceAfter.Digest)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.SourceChanged,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.NeedsAttention,
                state,
                "SOURCE_CHANGED_DURING_FINAL_AUDIT",
                finalPath);
        }

        VerificationEvidence evidence = new(sourceBefore, staged, sourceAfter, final);
        if (!evidence.IsStrictMatch)
        {
            state = await TransitionAsync(
                plan.JobId,
                itemId,
                state,
                TransferItemState.DestinationChanged,
                cancellationToken).ConfigureAwait(false);
            return new SingleFileDownloadResult(
                JobOutcome.NeedsAttention,
                state,
                "FINAL_VERIFICATION_MISMATCH",
                finalPath,
                evidence);
        }

        state = await TransitionAsync(
            plan.JobId,
            itemId,
            state,
            TransferItemState.Verified,
            cancellationToken).ConfigureAwait(false);
        ReportProgress(
            progress,
            TransferProgressStage.Completed,
            100,
            sourceBefore.Length,
            sourceBefore.Length,
            "STRICT_VERIFICATION_COMPLETED");
        return new SingleFileDownloadResult(
            JobOutcome.Verified,
            state,
            "STRICT_FOUR_EVIDENCE_AND_FINAL_AUDIT_VERIFIED",
            finalPath,
            evidence);
    }

    private async ValueTask PullWithMeasuredProgressAsync(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath source,
        StageHandle stage,
        long totalBytes,
        IProgress<TransferProgressSnapshot>? progress,
        CancellationToken cancellationToken)
    {
        Task transfer = _androidTransport.PullToOwnedStageAsync(
            jobId,
            device,
            source,
            stage,
            cancellationToken).AsTask();

        while (!transfer.IsCompleted)
        {
            long completedBytes = ReadOwnedStageLength(stage.OpaquePath, totalBytes);
            int payloadPercentage = totalBytes == 0
                ? 70
                : 10 + (int)Math.Min(60d, completedBytes / (double)totalBytes * 60d);
            ReportProgress(
                progress,
                TransferProgressStage.TransferringPayload,
                payloadPercentage,
                completedBytes,
                totalBytes,
                "PAYLOAD_BYTES_OBSERVED_IN_OWNED_STAGE");

            Task delay = Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            await Task.WhenAny(transfer, delay).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        await transfer.ConfigureAwait(false);
        ReportProgress(
            progress,
            TransferProgressStage.TransferringPayload,
            70,
            totalBytes,
            totalBytes,
            "PAYLOAD_TRANSPORT_COMPLETED");
    }

    private static long ReadOwnedStageLength(string path, long totalBytes)
    {
        try
        {
            long length = new FileInfo(path).Length;
            return Math.Clamp(length, 0, totalBytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void ReportProgress(
        IProgress<TransferProgressSnapshot>? progress,
        TransferProgressStage stage,
        int overallPercentage,
        long completedBytes,
        long totalBytes,
        string evidenceCode) =>
        progress?.Report(new TransferProgressSnapshot(
            stage,
            overallPercentage,
            completedBytes,
            totalBytes,
            evidenceCode));

    private static (TransferEntry Entry, DeviceIdentity Device, CanonicalAndroidPath Source, string FinalPath)
        ValidatePlan(TransferPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Direction != TransferDirection.AndroidToWindows
            || plan.Mode != OperationMode.Copy
            || plan.VerificationPolicy != VerificationPolicy.StrictSha256
            || !plan.Capabilities.SupportsExact64BitStat
            || !plan.Capabilities.SupportsStrictSha256
            || !plan.Capabilities.SupportsNoClobberCommit
            || plan.Entries.Count != 1
            || plan.Entries[0].Kind != TransferEntryKind.File
            || plan.Source.Device is null)
        {
            throw new DomainException("The single-file download plan lacks mandatory safe capabilities or roles.");
        }

        TransferEntry entry = plan.Entries[0];
        CanonicalAndroidPath source = CanonicalAndroidPath.Parse(entry.SourcePath);
        CanonicalAndroidPath sourceRoot = CanonicalAndroidPath.Parse(plan.Source.Root);
        if (!sourceRoot.Contains(source))
        {
            throw new DomainException("The planned Android source is outside its approved root.");
        }

        string destinationRoot = Path.GetFullPath(plan.Destination.Root);
        string finalPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.DestinationRelativePath.Value));
        string containmentPrefix = destinationRoot.EndsWith(Path.DirectorySeparatorChar)
            ? destinationRoot
            : destinationRoot + Path.DirectorySeparatorChar;
        if (!finalPath.StartsWith(containmentPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException("The planned Windows destination escapes its approved root.");
        }

        return (entry, plan.Source.Device, source, finalPath);
    }

    private async ValueTask<TransferItemState> TransitionAsync(
        JobId jobId,
        string itemId,
        TransferItemState current,
        TransferItemState target,
        CancellationToken cancellationToken)
    {
        TransferItemStateMachine.EnsureTransition(current, target);
        JournalIntent intent = await _journal.RecordIntentAsync(
            jobId,
            itemId,
            target,
            cancellationToken).ConfigureAwait(false);
        TransferCheckpoint checkpoint = await _journal.RecordOutcomeAsync(
            intent,
            cancellationToken).ConfigureAwait(false);
        if (checkpoint.State != target)
        {
            throw new InvalidOperationException("The durable journal did not confirm the requested transition.");
        }

        return checkpoint.State;
    }
}
