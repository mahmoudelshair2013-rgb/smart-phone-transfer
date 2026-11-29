using System.Collections.ObjectModel;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed record BatchTransferProgress(string Phase, int CompletedFiles, int TotalFiles,
    string CurrentPath, double? Percentage)
{
    public BatchPayloadMetrics? Payload { get; init; }
    public long? CurrentStagedBytes { get; init; }
    public long? CurrentFilePlannedBytes { get; init; }
    public StagedFileRate? CurrentFileRate { get; init; }
    public int HandledEntries { get; init; }
    public int? PlannedEntries { get; init; }
    public double? JobPercentage { get; init; }
}

public sealed record BatchTransferItemResult(string SourcePath, string DestinationPath,
    TransferItemState State, string EvidenceCode, long? VerifiedLength = null,
    string? VerifiedSha256 = null, string? PublicationMethod = null);

public sealed record BatchTransferResult(JobOutcome Outcome, int VerifiedFiles, int AlreadyVerifiedFiles,
    int TotalFiles, IReadOnlyList<BatchTransferItemResult> Items, string EvidenceCode, JobAuditConclusion? Audit = null)
{
    public BatchTransferReport? Report { get; init; }
}

public sealed class BatchTransferPlan
{
    internal BatchTransferPlan(TransferPlan plan, IReadOnlyList<AndroidDirectoryEntry> androidSelection,
        IReadOnlyList<string> windowsSelection, IReadOnlyDictionary<string, FileEvidence> evidence)
    {
        Manifest = TransferManifest.Create(plan, evidence);
        AndroidSelection = androidSelection;
        WindowsSelection = windowsSelection;
        TotalFiles = plan.Entries.Count(static entry => entry.Kind == TransferEntryKind.File);
        TotalDirectories = plan.Entries.Count - TotalFiles;
    }

    public TransferPlan Plan => Manifest.Plan;
    public TransferManifest Manifest { get; }
    public int TotalFiles { get; }
    public int TotalDirectories { get; }
    public long TotalBytes => Plan.TotalBytes;
    internal IReadOnlyList<AndroidDirectoryEntry> AndroidSelection { get; }
    internal IReadOnlyList<string> WindowsSelection { get; }
    internal IReadOnlyDictionary<string, FileEvidence> SourceEvidence => Manifest.SourceEvidence;
}

/// <summary>Copy-only orchestration. One payload writer, immutable mapping, strict readbacks, no replacement.</summary>
public sealed partial class BatchTransferCoordinator
{
    // Defined by the current application, never reconstructed from a saved job.
    public static CapabilityProfile CurrentPlanningCapabilities { get; } = new(true, true, true, true, false,
        "strict-batch-v1-capability-gated-commit");

    private const int MaximumEntries = 1_000_000;
    private readonly IAndroidTransport _transport;
    private readonly IAndroidDestination _androidDestination;
    private readonly IWindowsStageAllocator _allocator;
    private readonly IWindowsFileEvidenceReader _reader;
    private readonly ISafeCommitService _windowsCommit;
    private readonly ITransferJournal _journal;
    private readonly IAndroidDownloadPayloadReader? _retainedPayloadReader;

    public BatchTransferCoordinator(IAndroidTransport transport, IAndroidDestination androidDestination,
        IWindowsStageAllocator allocator, IWindowsFileEvidenceReader evidenceReader,
        ISafeCommitService windowsCommit, ITransferJournal journal, IAndroidDownloadPayloadReader? retainedPayloadReader = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _androidDestination = androidDestination ?? throw new ArgumentNullException(nameof(androidDestination));
        _allocator = allocator ?? throw new ArgumentNullException(nameof(allocator));
        _reader = evidenceReader ?? throw new ArgumentNullException(nameof(evidenceReader));
        _windowsCommit = windowsCommit ?? throw new ArgumentNullException(nameof(windowsCommit));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        if (retainedPayloadReader is not null && allocator is not IRetainedWindowsStageFactory)
            throw new ArgumentException("A retained payload reader requires a retained Windows stage factory.", nameof(allocator));
        _retainedPayloadReader = retainedPayloadReader;
    }

    public static BatchTransferPlan WithExplicitExclusivePublication(BatchTransferPlan batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        TransferPlan original = batch.Plan;
        if (original.Direction != TransferDirection.WindowsToAndroid)
            throw new DomainException("Exclusive-create approval applies only to Android destinations.");
        TransferPlan approved = TransferPlan.Create(JobId.New(), original.Direction, original.Mode,
            original.VerificationPolicy, original.Source, original.Destination, original.Capabilities,
            original.Entries, AndroidPublicationPolicy.ExplicitExclusiveCreate);
        return new(approved, batch.AndroidSelection, batch.WindowsSelection, batch.SourceEvidence);
    }

    public async ValueTask<BatchTransferPlan> PlanAsync(TransferDirection direction, DeviceIdentity device,
        CanonicalAndroidPath androidRoot, string windowsRoot,
        IReadOnlyList<AndroidDirectoryEntry> androidSelection, IReadOnlyList<string> windowsSelection,
        IProgress<BatchTransferProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(androidRoot);
        ArgumentNullException.ThrowIfNull(androidSelection);
        ArgumentNullException.ThrowIfNull(windowsSelection);
        EnsureLocalDirectory(windowsRoot, create: false);
        JobId jobId = JobId.New();
        List<TransferEntry> entries = [];
        Dictionary<string, FileEvidence> evidence = new(StringComparer.Ordinal);
        AndroidDirectoryEntry[] androidRoots = DeduplicateAndroid(androidSelection);
        string[] windowsRoots = DeduplicateWindows(windowsSelection);

        if (direction == TransferDirection.AndroidToWindows)
        {
            foreach (AndroidDirectoryEntry selected in androidRoots)
            {
                if (!androidRoot.Contains(selected.Path) || selected.Path == androidRoot)
                {
                    throw new DomainException("Selected Android entry is outside the browser root.");
                }

                Queue<(AndroidDirectoryEntry Entry, string Relative)> pending = new();
                pending.Enqueue((selected, Basename(selected.Path.Canonical)));
                while (pending.TryDequeue(out var item))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureEntryBudget(entries.Count);
                    progress?.Report(new("Inventory", evidence.Count, 0, item.Entry.Path.Canonical, null));
                    if (item.Entry.Kind == AndroidDirectoryEntryKind.Unsupported)
                    {
                        throw new DomainException("Selection includes an unsupported Android link or special file.");
                    }

                    ValidatedRelativePath relative = WindowsPathPolicy.ValidateRelativePath(item.Relative);
                    if (item.Entry.Kind == AndroidDirectoryEntryKind.Directory)
                    {
                        entries.Add(new(item.Entry.Path.Canonical, relative, TransferEntryKind.Directory, 0));
                        IReadOnlyList<AndroidDirectoryEntry> children = await _transport.InventoryAsync(
                            jobId, device, item.Entry.Path, cancellationToken).ConfigureAwait(false);
                        foreach (AndroidDirectoryEntry child in children)
                        {
                            pending.Enqueue((child, item.Relative + "/" + Basename(child.Path.Canonical)));
                        }
                    }
                    else
                    {
                        FileEvidence captured = await _transport.ReadEvidenceAsync(jobId, device,
                            item.Entry.Path, cancellationToken).ConfigureAwait(false);
                        evidence.Add(item.Entry.Path.Canonical, captured);
                        entries.Add(new(item.Entry.Path.Canonical, relative, TransferEntryKind.File, captured.Length));
                    }
                }
            }
        }
        else if (direction == TransferDirection.WindowsToAndroid)
        {
            foreach (string selected in windowsRoots)
            {
                if (!Within(windowsRoot, selected) || string.Equals(Path.GetFullPath(windowsRoot), selected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new DomainException("Selected Windows entry is outside the browser root.");
                }

                Queue<(string Path, string Relative)> pending = new();
                pending.Enqueue((selected, Path.GetFileName(selected)));
                while (pending.TryDequeue(out var item))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureEntryBudget(entries.Count);
                    progress?.Report(new("Inventory", evidence.Count, 0, item.Path, null));
                    FileAttributes attributes = File.GetAttributes(item.Path);
                    RejectUnsupported(attributes);
                    EnsureLocalDirectory(Path.GetDirectoryName(item.Path)!, create: false);
                    ValidatedRelativePath relative = WindowsPathPolicy.ValidateRelativePath(item.Relative);
                    _ = AndroidPath(androidRoot.Canonical, relative.Value);
                    if (attributes.HasFlag(FileAttributes.Directory))
                    {
                        entries.Add(new(item.Path, relative, TransferEntryKind.Directory, 0));
                        foreach (string child in Directory.EnumerateFileSystemEntries(item.Path))
                        {
                            pending.Enqueue((child, item.Relative + "/" + Path.GetFileName(child)));
                        }
                    }
                    else
                    {
                        FileEvidence captured = await _reader.ReadAsync(item.Path, cancellationToken).ConfigureAwait(false);
                        evidence.Add(item.Path, captured);
                        entries.Add(new(item.Path, relative, TransferEntryKind.File, captured.Length));
                    }
                }
            }
        }
        else
        {
            throw new DomainException("Unknown transfer direction.");
        }

        Endpoint android = Endpoint.ForAndroid(androidRoot, device);
        Endpoint windows = Endpoint.ForWindows(windowsRoot);
        CapabilityProfile capabilities = CurrentPlanningCapabilities;
        TransferPlan plan = TransferPlan.Create(jobId, direction, OperationMode.Copy,
            VerificationPolicy.StrictSha256, direction == TransferDirection.AndroidToWindows ? android : windows,
            direction == TransferDirection.AndroidToWindows ? windows : android, capabilities, entries);
        return new(plan, Array.AsReadOnly(androidRoots), Array.AsReadOnly(windowsRoots),
            new ReadOnlyDictionary<string, FileEvidence>(evidence));
    }

    public async ValueTask<BatchTransferResult> ExecuteAsync(BatchTransferPlan batch,
        IProgress<BatchTransferProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        BatchReportBuilder report = new(batch);
        BatchTransferResult result = await ExecuteCoreAsync(batch, report.AttachMetrics(progress), report, cancellationToken)
            .ConfigureAwait(false);
        return result with { Report = report.Build(result) };
    }

    private async ValueTask<BatchTransferResult> ExecuteCoreAsync(BatchTransferPlan batch,
        IProgress<BatchTransferProgress>? progress, BatchReportBuilder report, CancellationToken cancellationToken)
    {
        TransferPlan plan = batch.Plan;
        DeviceIdentity device = (plan.Source.Device ?? plan.Destination.Device)
            ?? throw new DomainException("No bound device in plan.");
        bool download = plan.Direction == TransferDirection.AndroidToWindows;
        List<BatchTransferItemResult> results = [];
        int verified = 0;
        int already = 0;
        bool failed = false;
        BatchTransferItemResult? activeItem = null;
        Dictionary<string, IReadOnlyDictionary<string, AndroidDirectoryEntry>> destinationListings = new(StringComparer.Ordinal);

        void RecordFileResult(int index, BatchTransferItemResult item)
        {
            results.Add(item);
            report.ObserveFile(index, item);
        }

        try
        {
            if (_journal is not IContentBoundManifestJournal manifestJournal)
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "CONTENT_MANIFEST_JOURNAL_REQUIRED");
            await manifestJournal.StoreContentManifestAsync(batch.Manifest, cancellationToken).ConfigureAwait(false);
            if (_journal is not IStageCreationJournal creationJournal)
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "STAGE_CREATION_JOURNAL_REQUIRED");
            if (_journal is not IPublicationJournal publicationJournal)
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "PUBLICATION_JOURNAL_REQUIRED");
            if (_journal is not IJobAuditJournal auditJournal)
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "JOB_AUDIT_JOURNAL_REQUIRED");
            if ((download && _allocator is not IReservedWindowsStageAllocator)
                || (!download && _androidDestination is not IReservedAndroidDestination))
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "RESERVED_STAGE_ALLOCATOR_REQUIRED");
            if (_journal is not IJobActionJournal actionJournal)
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "JOB_ACTION_JOURNAL_REQUIRED");
            if (!download && _androidDestination is not IJobActionBoundAndroidDestination)
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "JOB_ACTION_DESTINATION_REQUIRED");
            if (!download && _androidDestination is not IRecordedAndroidPreflight)
                return new(JobOutcome.NeedsAttention, 0, 0, batch.TotalFiles, [], "RECORDED_PROBE_PREFLIGHT_REQUIRED");
            JobAuditRequest auditRequest = JobAuditRequest.Create(batch.Manifest, actionEvidenceRequired: true);
            await auditJournal.BeginJobAuditAsync(auditRequest, cancellationToken).ConfigureAwait(false);
            await actionJournal.BeginJobActionScopeAsync(auditRequest, cancellationToken).ConfigureAwait(false);
            if (!download) ((IJobActionBoundAndroidDestination)_androidDestination).BindJobActions(batch.Manifest, actionJournal);

            JobActionRequest preflight = download ? JobActionRequest.Preflight(batch.Manifest) : JobActionRequest.NamedProbePreflight(batch.Manifest);
            _ = await JobActionRunner.RunAsync(actionJournal, preflight, async token =>
            {
                DestinationSpaceObservation observed;
                if (download)
                {
                    EnsureLocalDirectory(plan.Destination.Root, create: false);
                    if (_allocator is not IWindowsDestinationSpaceReader spaceReader) throw new DomainException("PEAK_SPACE_READER_REQUIRED");
                    observed = await spaceReader.ReadDestinationSpaceAsync(batch.Manifest, token).ConfigureAwait(false);
                }
                else
                {
                    observed = await ((IRecordedAndroidPreflight)_androidDestination).PreflightAsync(preflight, token).ConfigureAwait(false);
                }
                observed.RequireFor(batch.Manifest);
                return observed;
            }, observed => (download ? "DESTINATION_PREFLIGHT_OBSERVED" : "NAMED_PROBE_PREFLIGHT_OBSERVED", JobActionRunner.PostconditionDigest(preflight,
                observed.Budget.Digest + ":" + observed.AvailableBytes.ToString(System.Globalization.CultureInfo.InvariantCulture))), cancellationToken).ConfigureAwait(false);

            foreach ((TransferEntry directory, int directoryIndex) in plan.Entries.Select(static (entry, index) => (entry, index))
                .Where(static item => item.entry.Kind == TransferEntryKind.Directory)
                .OrderBy(static item => item.entry.DestinationRelativePath.Value.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                JobActionRequest action = JobActionRequest.Directory(batch.Manifest, directoryIndex);
                report.BeginEntry(directoryIndex);
                progress?.Report(new("PrepareDirectories", 0, batch.TotalFiles, directory.SourcePath, null));
                _ = await JobActionRunner.RunAsync(actionJournal, action, async token =>
                {
                    if (download)
                    {
                        using IDisposable? parentScope = (_allocator as IWindowsDestinationScopeGuard)?
                            .HoldDestinationDirectory(Path.GetDirectoryName(action.TargetPath)!);
                        token.ThrowIfCancellationRequested();
                        EnsureLocalDirectory(action.TargetPath, create: true);
                    }
                    else
                    {
                        await _androidDestination.EnsureDirectoryAsync(plan.JobId, device,
                            CanonicalAndroidPath.Parse(action.TargetPath), token).ConfigureAwait(false);
                        if (!await AndroidEntryHasKindAsync(plan, device, action.TargetPath, AndroidDirectoryEntryKind.Directory, token).ConfigureAwait(false))
                            throw new IOException("DIRECTORY_POSTCONDITION_NOT_OBSERVED");
                    }
                    return true;
                }, _ => ("DIRECTORY_OBSERVED", JobActionRunner.PostconditionDigest(action, action.TargetPath)), cancellationToken).ConfigureAwait(false);
                report.ObserveDirectory(directoryIndex);
            }

            for (int entryIndex = 0; entryIndex < plan.Entries.Count; entryIndex++)
            {
                TransferEntry entry = plan.Entries[entryIndex];
                if (entry.Kind != TransferEntryKind.File) continue;
                cancellationToken.ThrowIfCancellationRequested();
                string itemId = StageCreationRequest.ItemIdFor(batch.Manifest, entryIndex);
                string finalPath = download
                    ? WindowsPath(plan.Destination.Root, entry.DestinationRelativePath.Value)
                    : AndroidPath(plan.Destination.Root, entry.DestinationRelativePath.Value).Canonical;
                activeItem = new(entry.SourcePath, finalPath, TransferItemState.Cancelled,
                    "INTERRUPTED_STAGE_OR_EXCLUSIVE_FINAL_REQUIRES_REVALIDATION");
                report.BeginEntry(entryIndex);
                progress?.Report(new("VerifySource", verified + already, batch.TotalFiles, entry.SourcePath, null));
                bool creationUnconfirmed = false;
                bool publicationStarted = false;
                bool retainedPayloadStarted = false;
                try
                {
                    using IDisposable? parentScope = download ? (_allocator as IWindowsDestinationScopeGuard)?
                        .HoldDestinationDirectory(Path.GetDirectoryName(finalPath)!) : null;
                    await Transition(plan.JobId, itemId, TransferItemState.Pending, cancellationToken).ConfigureAwait(false);
                    FileEvidence sourceBefore = await SourceEvidence(plan, device, entry, cancellationToken).ConfigureAwait(false);
                    report.ObserveHash(sourceBefore, source: true);
                    if (!Matches(sourceBefore, batch.SourceEvidence[entry.SourcePath]))
                    {
                        await Transition(plan.JobId, itemId, TransferItemState.SourceChanged, cancellationToken).ConfigureAwait(false);
                        RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, TransferItemState.SourceChanged, "SOURCE_CHANGED_SINCE_PLAN"));
                        failed = true;
                        continue;
                    }

                    FileEvidence? existing = await ExistingEvidence(plan, device, finalPath, cancellationToken, destinationListings).ConfigureAwait(false);
                    report.ObserveHash(existing, source: false);
                    if (existing is not null)
                    {
                        bool equal = Matches(existing, sourceBefore);
                        TransferItemState state = equal ? TransferItemState.AlreadyVerified : TransferItemState.Conflict;
                        await Transition(plan.JobId, itemId, state, cancellationToken).ConfigureAwait(false);
                        RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, state, equal ? "EXISTING_CONTENT_REVALIDATED" : "DESTINATION_CONFLICT",
                            equal ? sourceBefore.Length : null, equal ? sourceBefore.Digest.Value : null, "ExistingReadback"));
                        if (equal) already++;
                        else { failed = true; }
                        continue;
                    }

                    StageCreationRequest creation = StageCreationRequest.Create(batch.Manifest, entryIndex);
                    creationUnconfirmed = true;
                    await creationJournal.BeginStageCreationAsync(creation, cancellationToken).ConfigureAwait(false);
                    await using IRetainedWindowsStage? retained = download && _retainedPayloadReader is not null
                        ? await ((IRetainedWindowsStageFactory)_allocator).CreateRetainedAsync(creation, cancellationToken).ConfigureAwait(false)
                            ?? throw new IOException("RETAINED_WINDOWS_STAGE_REQUIRED")
                        : null;
                    StageHandle stage = retained?.Stage ?? (download
                        ? await ((IReservedWindowsStageAllocator)_allocator).CreateReservedAsync(creation, cancellationToken).ConfigureAwait(false)
                        : await ((IReservedAndroidDestination)_androidDestination).CreateReservedStageAsync(
                            device, creation, cancellationToken).ConfigureAwait(false));
                    creation.EnsureMatches(stage);
                    await creationJournal.ConfirmStageCreationAsync(creation, stage, cancellationToken).ConfigureAwait(false);
                    creationUnconfirmed = false;
                    await Transition(plan.JobId, itemId, TransferItemState.Transferring, cancellationToken).ConfigureAwait(false);
                    report.BeginPayload();
                    StagedFileRateEstimator? rate = download && progress is not null ? new() : null;
                    long payloadStarted = rate is not null ? TimeProvider.System.GetTimestamp() : 0;
                    retainedPayloadStarted = retained is not null;
                    Task<FileEvidence>? retainedReceipt = retained is null ? null : ReceiveRetainedPayloadAsync(
                        _retainedPayloadReader!, retained, new(plan.JobId, device, CanonicalAndroidPath.Parse(plan.Source.Root),
                            CanonicalAndroidPath.Parse(entry.SourcePath), entry.Length), cancellationToken).AsTask();
                    Task payload = (Task?)retainedReceipt ?? (download
                        ? _transport.PullToOwnedStageAsync(plan.JobId, device, CanonicalAndroidPath.Parse(entry.SourcePath), stage, cancellationToken).AsTask()
                        : _transport.PushToOwnedStageAsync(plan.JobId, device, entry.SourcePath, stage, cancellationToken).AsTask());
                    while (!payload.IsCompleted)
                    {
                        long? currentBytes = download && progress is not null
                            ? retained?.WrittenBytes ?? ObservedLength(stage.OpaquePath, entry.Length) : null;
                        progress?.Report(new BatchTransferProgress("Transfer", verified + already, batch.TotalFiles, entry.SourcePath,
                            currentBytes is long length && entry.Length > 0 ? length / (double)entry.Length * 100d : null)
                        {
                            CurrentStagedBytes = currentBytes,
                            CurrentFilePlannedBytes = entry.Length,
                            CurrentFileRate = rate?.Observe(currentBytes, entry.Length, TimeProvider.System.GetElapsedTime(payloadStarted)),
                        });
                        await Task.WhenAny(payload, Task.Delay(200, CancellationToken.None)).ConfigureAwait(false);
                    }

                    await payload.ConfigureAwait(false);
                    await Transition(plan.JobId, itemId, TransferItemState.Transferred, cancellationToken).ConfigureAwait(false);
                    await Transition(plan.JobId, itemId, TransferItemState.VerifyingStage, cancellationToken).ConfigureAwait(false);
                    progress?.Report(new("VerifyStage", verified + already, batch.TotalFiles, entry.SourcePath, null));
                    FileEvidence staged = retainedReceipt is not null
                        ? await retainedReceipt.ConfigureAwait(false)
                        : download
                        ? await _reader.ReadAsync(stage.OpaquePath, cancellationToken).ConfigureAwait(false)
                        : await _transport.ReadEvidenceAsync(plan.JobId, device, CanonicalAndroidPath.Parse(stage.OpaquePath), cancellationToken).ConfigureAwait(false);
                    report.ObserveHash(staged, source: false);
                    report.ObservePayload(entry.Length, staged.Length);
                    FileEvidence sourceAfter = await SourceEvidence(plan, device, entry, cancellationToken).ConfigureAwait(false);
                    report.ObserveHash(sourceAfter, source: true);
                    if (!Matches(sourceBefore, sourceAfter) || !Matches(sourceBefore, staged))
                    {
                        TransferItemState state = !Matches(sourceBefore, sourceAfter)
                            ? TransferItemState.SourceChanged : TransferItemState.DestinationChanged;
                        await Transition(plan.JobId, itemId, state, cancellationToken).ConfigureAwait(false);
                        RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, state, "STAGE_OR_SOURCE_HASH_MISMATCH_STAGE_RETAINED"));
                        failed = true;
                        continue;
                    }

                    await Transition(plan.JobId, itemId, TransferItemState.ReadyToCommit, cancellationToken).ConfigureAwait(false);
                    await Transition(plan.JobId, itemId, TransferItemState.Committing, cancellationToken).ConfigureAwait(false);
                    PublicationRequest publication = PublicationRequest.Create(creation, sourceBefore, staged, sourceAfter);
                    publicationStarted = true;
                    await publicationJournal.BeginPublicationAsync(publication, cancellationToken).ConfigureAwait(false);
                    CommitResult commit = retained is not null
                        ? await retained.PublishAsync(publication, cancellationToken).ConfigureAwait(false)
                        : download
                        ? await _windowsCommit.PublishNoClobberAsync(new(plan.JobId, plan.Direction, stage,
                            finalPath, staged.Digest, staged.Length), cancellationToken).ConfigureAwait(false)
                        : await _androidDestination.PublishAsync(plan.JobId, device, stage,
                            CanonicalAndroidPath.Parse(finalPath), staged, cancellationToken).ConfigureAwait(false);
                    await publicationJournal.RecordPublicationOutcomeAsync(publication, commit, cancellationToken).ConfigureAwait(false);
                    if (commit.Outcome != CommitOutcome.Published)
                    {
                        TransferItemState state = commit.Outcome == CommitOutcome.Conflict
                            ? TransferItemState.Conflict : TransferItemState.DestinationChanged;
                        await Transition(plan.JobId, itemId, state, cancellationToken).ConfigureAwait(false);
                        RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, state, commit.EvidenceCode));
                        return new(JobOutcome.NeedsAttention, verified, already, batch.TotalFiles,
                            results.AsReadOnly(), "PUBLICATION_REQUIRES_RECONCILIATION");
                    }

                    if (retained is not null) await retained.DisposeAsync().ConfigureAwait(false);
                    await Transition(plan.JobId, itemId, TransferItemState.VerifyingFinal, cancellationToken).ConfigureAwait(false);
                    FileEvidence final = download
                        ? await _reader.ReadAsync(finalPath, cancellationToken).ConfigureAwait(false)
                        : await _transport.ReadEvidenceAsync(plan.JobId, device, CanonicalAndroidPath.Parse(finalPath), cancellationToken).ConfigureAwait(false);
                    report.ObserveHash(final, source: false);
                    FileEvidence sourceFinal = await SourceEvidence(plan, device, entry, cancellationToken).ConfigureAwait(false);
                    report.ObserveHash(sourceFinal, source: true);
                    await publicationJournal.RecordPublicationReadbackAsync(publication, sourceFinal, final, cancellationToken).ConfigureAwait(false);
                    if (!Matches(sourceBefore, final) || !Matches(sourceBefore, sourceFinal))
                    {
                        TransferItemState changed = !Matches(sourceBefore, sourceFinal)
                            ? TransferItemState.SourceChanged : TransferItemState.DestinationChanged;
                        await Transition(plan.JobId, itemId, changed, cancellationToken).ConfigureAwait(false);
                        RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, changed, "FINAL_READBACK_MISMATCH"));
                        return new(JobOutcome.NeedsAttention, verified, already, batch.TotalFiles,
                            results.AsReadOnly(), "PUBLICATION_REQUIRES_RECONCILIATION");
                    }

                    await Transition(plan.JobId, itemId, TransferItemState.Verified, cancellationToken).ConfigureAwait(false);
                    if (!download && plan.AndroidPublicationPolicy == AndroidPublicationPolicy.ExplicitExclusiveCreate)
                    {
                        JobActionRequest release = JobActionRequest.Release(creation);
                        _ = await JobActionRunner.RunAsync(actionJournal, release, async token =>
                        {
                            await _androidDestination.ReleaseVerifiedStageAsync(plan.JobId, device, stage,
                                CanonicalAndroidPath.Parse(finalPath), final, token).ConfigureAwait(false);
                            if (await AndroidEntryHasKindAsync(plan, device, stage.OpaquePath, null, token).ConfigureAwait(false))
                                throw new IOException("OWNED_STAGE_ABSENCE_NOT_OBSERVED");
                            return true;
                        }, _ => ("OWNED_STAGE_OBSERVED_ABSENT", JobActionRunner.PostconditionDigest(release, final.Digest.Value)), cancellationToken).ConfigureAwait(false);
                    }
                    verified++;
                    RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, TransferItemState.Verified, "FOUR_POINT_SHA256_MATCH",
                        final.Length, final.Digest.Value, download ? "WindowsNoReplace" : plan.AndroidPublicationPolicy.ToString()));
                }
                catch (OperationCanceledException)
                {
                    if (activeItem is not null) RecordFileResult(entryIndex, activeItem);
                    throw;
                }
                catch (TransferJournalException exception)
                {
                    RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, TransferItemState.Failed, exception.EvidenceCode));
                    throw; // No later item may write after a journal barrier failed or became uncertain.
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or DomainException)
                {
                    failed = true;
                    RecordFileResult(entryIndex, new(entry.SourcePath, finalPath, TransferItemState.Failed,
                        exception is ITransferFailureEvidence evidence ? evidence.EvidenceCode :
                            exception is DomainException ? "UNSAFE_PATH_OR_CAPABILITY" : "TRANSFER_FAILED_STAGE_RETAINED"));
                    if (creationUnconfirmed)
                        return new(JobOutcome.NeedsAttention, verified, already, batch.TotalFiles, results.AsReadOnly(),
                            "STAGE_CREATION_REQUIRES_RECONCILIATION");
                    if (publicationStarted)
                        return new(JobOutcome.NeedsAttention, verified, already, batch.TotalFiles, results.AsReadOnly(),
                            "PUBLICATION_REQUIRES_RECONCILIATION");
                    if (retainedPayloadStarted)
                        return new(JobOutcome.NeedsAttention, verified, already, batch.TotalFiles, results.AsReadOnly(),
                            "RETAINED_PAYLOAD_REQUIRES_RECONCILIATION");
                }
                finally { activeItem = null; }
            }

            progress?.Report(new("FinalAudit", 0, plan.Entries.Count, string.Empty, null));
            JobAuditReport auditReport = await AuditAsync(batch, auditRequest, device, results, progress, report, failed, cancellationToken).ConfigureAwait(false);
            report.ObserveFinalAudit(auditReport);
            progress?.Report(new("SealAudit", 0, plan.Entries.Count, string.Empty, null));
            JobAuditConclusion conclusion = await auditJournal.CompleteJobAuditAsync(auditRequest, auditReport, cancellationToken).ConfigureAwait(false);
            if (!conclusion.IsBoundTo(auditRequest, auditReport))
                throw new TransferJournalException("JOB_AUDIT_CONCLUSION_NOT_CONFIRMED");
            verified = conclusion.CopiedFiles;
            already = conclusion.ExistingFiles;
            failed = conclusion.Outcome != JobOutcome.Verified;
            JobOutcome outcome = conclusion.Outcome;
            progress?.Report(new(failed ? "NeedsAttention" : "Completed", verified + already,
                batch.TotalFiles, string.Empty, failed ? null : 100));
            return new(outcome, verified, already, batch.TotalFiles, results.AsReadOnly(),
                failed ? "BATCH_REQUIRES_REVIEW" : "BATCH_STRICT_FINAL_AUDIT_VERIFIED", conclusion);
        }
        catch (OperationCanceledException)
        {
            if (activeItem is not null) results.Add(activeItem);
            return new(JobOutcome.Cancelled, verified, already, batch.TotalFiles,
                results.AsReadOnly(), "CANCELLED_OWNED_STAGES_RETAINED");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or DomainException)
        {
            return new(JobOutcome.NeedsAttention, verified, already, batch.TotalFiles,
                results.AsReadOnly(), exception is ITransferFailureEvidence evidence
                    ? evidence.EvidenceCode : "PREFLIGHT_OR_AUDIT_FAILED_REVIEW_REQUIRED");
        }
    }

    private static async ValueTask<FileEvidence> ReceiveRetainedPayloadAsync(IAndroidDownloadPayloadReader reader,
        IRetainedWindowsStage stage, AndroidDownloadPayloadRequest request, CancellationToken cancellationToken)
    {
        await using IAndroidDownloadPayload payload = await reader.OpenAsync(request, cancellationToken).ConfigureAwait(false);
        return await stage.ReceiveAsync(payload.Content, payload.RequireReceiptAsync, cancellationToken).ConfigureAwait(false);
    }


    private ValueTask<FileEvidence> SourceEvidence(TransferPlan plan, DeviceIdentity device,
        TransferEntry entry, CancellationToken token) => plan.Direction == TransferDirection.AndroidToWindows
        ? _transport.ReadEvidenceAsync(plan.JobId, device, CanonicalAndroidPath.Parse(entry.SourcePath), token)
        : _reader.ReadAsync(entry.SourcePath, token);

    private async ValueTask<FileEvidence?> ExistingEvidence(TransferPlan plan, DeviceIdentity device,
        string path, CancellationToken token,
        Dictionary<string, IReadOnlyDictionary<string, AndroidDirectoryEntry>> listings)
    {
        if (plan.Direction == TransferDirection.AndroidToWindows)
        {
            if (Directory.Exists(path)) { throw new IOException("A directory occupies the final file mapping."); }
            if (!File.Exists(path)) { return null; }
            return await _reader.ReadAsync(path, token).ConfigureAwait(false);
        }

        CanonicalAndroidPath canonical = CanonicalAndroidPath.Parse(path);
        int separator = canonical.Canonical.LastIndexOf('/');
        string parent = canonical.Canonical[..separator];
        if (!listings.TryGetValue(parent, out IReadOnlyDictionary<string, AndroidDirectoryEntry>? siblings))
        {
            IReadOnlyList<AndroidDirectoryEntry> entries = await _transport.InventoryAsync(plan.JobId, device,
                CanonicalAndroidPath.Parse(parent), token).ConfigureAwait(false);
            siblings = entries.ToDictionary(static entry => entry.Path.Canonical, StringComparer.Ordinal);
            listings.Add(parent, siblings);
        }
        siblings.TryGetValue(canonical.Canonical, out AndroidDirectoryEntry? found);
        if (found is null) { return null; }
        if (found.Kind != AndroidDirectoryEntryKind.File) { throw new IOException("A non-file occupies the final mapping."); }
        return await _transport.ReadEvidenceAsync(plan.JobId, device, canonical, token).ConfigureAwait(false);
    }

    private async ValueTask Transition(JobId jobId, string itemId, TransferItemState state, CancellationToken token)
    {
        try
        {
            TransferCheckpoint checkpoint;
            if (_journal is IConsecutiveCheckpointJournal consecutive)
            {
                // This helper never performs a payload, filesystem or publication effect between the two commits.
                checkpoint = await consecutive.RecordConsecutiveCheckpointAsync(jobId, itemId, state, token).ConfigureAwait(false);
            }
            else
            {
                JournalIntent intent = await _journal.RecordIntentAsync(jobId, itemId, state, token).ConfigureAwait(false);
                checkpoint = await _journal.RecordOutcomeAsync(intent, token).ConfigureAwait(false);
            }
            if (checkpoint.JobId != jobId || checkpoint.ItemId != itemId || checkpoint.State != state
                || checkpoint.ActiveIntentId is not null)
                throw new TransferJournalException("CHECKPOINT_BARRIER_NOT_CONFIRMED");
        }
        catch (TransferJournalException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or DomainException or System.Data.Common.DbException)
        { throw new TransferJournalException("CHECKPOINT_BARRIER_FAILED", exception); }
    }

    private static AndroidDirectoryEntry[] DeduplicateAndroid(IReadOnlyList<AndroidDirectoryEntry> selections)
    {
        Dictionary<string, AndroidDirectoryEntry> unique = new(StringComparer.Ordinal);
        foreach (AndroidDirectoryEntry entry in selections)
        {
            if (unique.TryGetValue(entry.Path.Canonical, out AndroidDirectoryEntry? prior) && prior.Kind != entry.Kind)
                throw new DomainException("Selected Android entry changed type.");
            unique.TryAdd(entry.Path.Canonical, entry);
        }
        HashSet<string> directories = unique.Values.Where(static entry => entry.Kind == AndroidDirectoryEntryKind.Directory)
            .Select(static entry => entry.Path.Canonical).ToHashSet(StringComparer.Ordinal);
        return unique.Values.Where(entry => !HasSelectedAndroidAncestor(entry.Path.Canonical, directories)).ToArray();
    }

    private async ValueTask<bool> AndroidEntryHasKindAsync(TransferPlan plan, DeviceIdentity device, string path,
        AndroidDirectoryEntryKind? expectedKind, CancellationToken token)
    {
        CanonicalAndroidPath target = CanonicalAndroidPath.Parse(path);
        string parent = target.Canonical[..target.Canonical.LastIndexOf('/')];
        IReadOnlyList<AndroidDirectoryEntry> rows = await _transport.InventoryAsync(plan.JobId, device, CanonicalAndroidPath.Parse(parent), token).ConfigureAwait(false);
        if (rows.Count > 100_000) throw new InvalidDataException("ACTION_POSTCONDITION_INVENTORY_TOO_LARGE");
        HashSet<string> unique = new(StringComparer.Ordinal);
        bool found = false;
        foreach (AndroidDirectoryEntry row in rows)
        {
            string value = row.Path.Canonical;
            if (!Enum.IsDefined(row.Kind) || !unique.Add(value) || value == parent || value[..value.LastIndexOf('/')] != parent)
                throw new InvalidDataException("ACTION_POSTCONDITION_INVENTORY_INVALID");
            if (value == target.Canonical) found = expectedKind is null || row.Kind == expectedKind;
        }
        return found;
    }

    private static bool HasSelectedAndroidAncestor(string path, HashSet<string> directories)
    {
        for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            if (directories.Contains(path[..slash])) return true;
        return false;
    }

    private static string[] DeduplicateWindows(IReadOnlyList<string> selections)
    {
        HashSet<string> paths = selections.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return paths.Where(path =>
        {
            for (DirectoryInfo? parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
                if (paths.Contains(parent.FullName)) return false;
            return true;
        }).ToArray();
    }

    private static string Basename(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static bool Matches(FileEvidence left, FileEvidence right) => left.Length == right.Length && left.Digest == right.Digest;
    private static CanonicalAndroidPath AndroidPath(string root, string relative) =>
        CanonicalAndroidPath.Parse(root.TrimEnd('/') + '/' + relative.Replace('\\', '/'));
    private static string WindowsPath(string root, string relative)
    {
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!Within(root, path)) { throw new DomainException("Destination mapping escaped its root."); }
        return path;
    }
    private static bool Within(string root, string path) => Path.GetFullPath(path).StartsWith(
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static void EnsureEntryBudget(int count)
    { if (count >= MaximumEntries) { throw new DomainException("Selection exceeds the one-million-entry inventory bound."); } }
    private static void RejectUnsupported(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
        { throw new DomainException("A source link, placeholder, or special file is unsupported."); }
    }
    private static void EnsureLocalDirectory(string path, bool create)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal))
        { throw new DomainException("Only local Windows paths are supported."); }
        List<DirectoryInfo> chain = [];
        for (DirectoryInfo? current = new(Path.GetFullPath(path)); current is not null; current = current.Parent) { chain.Add(current); }
        chain.Reverse();
        foreach (DirectoryInfo directory in chain)
        {
            directory.Refresh();
            if (!directory.Exists)
            {
                if (!create) { throw new IOException("A required directory is missing."); }
                directory.Create();
                directory.Refresh();
            }
            FileAttributes attributes = directory.Attributes;
            RejectUnsupported(attributes);
            if (!directory.Exists || !attributes.HasFlag(FileAttributes.Directory))
                throw new IOException("DIRECTORY_POSTCONDITION_NOT_OBSERVED");
        }
    }
    private static long? ObservedLength(string path, long total)
    {
        try
        {
            long observed = new FileInfo(path).Length;
            return observed >= 0 && observed <= total ? observed : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
}
