using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum BatchReportEntryOutcome
{
    NotStarted, Incomplete, CopiedAndChecked, ExistingAndChecked, DirectoryPrepared,
    Conflict, SourceChanged, DestinationChanged, Failed, Cancelled, FinalReadFailed,
}

/// <summary>Application payload measured on the stage after transport, not USB wire traffic.</summary>
public sealed record BatchPayloadMetrics(long ObservedPayloadBytes, long ExistingBytesMatched,
    int PayloadAttemptsWithoutMeasurement);

/// <summary>Lengths returned by successful coordinator SHA-256 observations, not physical disk or USB reads.</summary>
public sealed record BatchHashReadMetrics(decimal SourceBytes, decimal DestinationBytes, int Observations);

public sealed record BatchReportEntry(int Number, TransferEntryKind Kind, string SourcePath,
    string DestinationRelativePath, long PlannedLength, BatchReportEntryOutcome Outcome, string? EvidenceCode,
    long? CheckedLength, string? CheckedSha256, string? PublicationMethod, JobAuditEntryStatus? FinalObservation);

public sealed record BatchReportCounts(int Files, int Copied, int Existing, int Conflicts, int NotStarted,
    int OtherUnconfirmed, int Directories, int DirectoriesPrepared, int DirectoriesNotStarted);

public sealed record BatchReportPage(int Index, int PageCount, int Total, int First, int Last,
    IReadOnlyList<BatchReportEntry> Items);

/// <summary>Presentation of observed results; not a recovery instruction or a claim about current files.</summary>
public sealed class BatchTransferReport
{
    public const int PageSize = 40;

    internal BatchTransferReport(TransferManifest manifest, JobOutcome outcome, string evidenceCode, JobAuditConclusion? audit,
        BatchPayloadMetrics? payload, BatchHashReadMetrics? hashReads, JobAuditScope? scope, SourceScopeInspection? scopeDetails,
        BatchReportEntry[] entries, bool historical = false)
    {
        TransferPlan plan = manifest.Plan;
        CapturedUtc = historical && audit is not null ? audit.CompletedUtc : DateTimeOffset.UtcNow;
        JobId = plan.JobId.ToString();
        Direction = plan.Direction;
        PublicationPolicy = plan.AndroidPublicationPolicy;
        SourceRoot = plan.Source.Root;
        DestinationRoot = plan.Destination.Root;
        PlanDigest = plan.Digest;
        ManifestDigest = manifest.Digest;
        ManifestSchemaVersion = manifest.SchemaVersion;
        PlannedBytes = plan.TotalBytes;
        Outcome = outcome;
        EvidenceCode = evidenceCode;
        Audit = audit;
        Payload = payload;
        HashReads = hashReads;
        Scope = scope;
        ScopeDetails = scopeDetails;
        IsHistorical = historical;

        if (entries.Length != plan.Entries.Count)
            throw new DomainException("BATCH_REPORT_EVIDENCE_NOT_RECONCILED");
        bool inPresentationOrder = true;
        string? previousKey = null;
        int files = 0, copied = 0, existing = 0, conflicts = 0, notStarted = 0;
        int directories = 0, directoriesPrepared = 0, directoriesNotStarted = 0;
        for (int index = 0; index < entries.Length; index++)
        {
            BatchReportEntry entry = entries[index];
            TransferEntry mapped = plan.Entries[index];
            if (entry.Number != index + 1 || entry.Kind != mapped.Kind || entry.PlannedLength != mapped.Length
                || entry.SourcePath != mapped.SourcePath || entry.DestinationRelativePath != mapped.DestinationRelativePath.Value)
                throw new DomainException("BATCH_REPORT_ENTRY_MAPPING_NOT_RECONCILED");
            string key = mapped.DestinationRelativePath.ComparisonKey;
            inPresentationOrder &= string.CompareOrdinal(previousKey, key) < 0;
            previousKey = key;

            if (entry.Kind == TransferEntryKind.Directory)
            {
                directories++;
                if (entry.Outcome == BatchReportEntryOutcome.DirectoryPrepared) directoriesPrepared++;
                if (entry.Outcome == BatchReportEntryOutcome.NotStarted) directoriesNotStarted++;
                continue;
            }

            files++;
            switch (entry.Outcome)
            {
                case BatchReportEntryOutcome.CopiedAndChecked: copied++; break;
                case BatchReportEntryOutcome.ExistingAndChecked: existing++; break;
                case BatchReportEntryOutcome.Conflict: conflicts++; break;
                case BatchReportEntryOutcome.NotStarted: notStarted++; break;
            }
        }

        Counts = new(files, copied, existing, conflicts, notStarted, files - copied - existing - conflicts - notStarted,
            directories, directoriesPrepared, directoriesNotStarted);
        if (files != manifest.SourceEvidence.Count
            || (Outcome == JobOutcome.Verified && (Audit is not { Outcome: JobOutcome.Verified, ScopeExact: true }
                || copied != Audit.CopiedFiles || existing != Audit.ExistingFiles || directoriesPrepared != directories
                || directoriesPrepared != Audit.MatchedDirectories || copied + existing != files)))
            throw new DomainException("BATCH_REPORT_EVIDENCE_NOT_RECONCILED");
        Entries = Array.AsReadOnly(inPresentationOrder ? entries : OrderForPresentation(plan.Entries, entries));
    }

    private static BatchReportEntry[] OrderForPresentation(IReadOnlyList<TransferEntry> plan, BatchReportEntry[] rows)
    {
        // Persisted plan JSON already uses this ordinal comparison key. Do not reorder the plan or its evidence.
        int[] order = Enumerable.Range(0, rows.Length).ToArray();
        Array.Sort(order, (left, right) => string.CompareOrdinal(plan[left].DestinationRelativePath.ComparisonKey,
            plan[right].DestinationRelativePath.ComparisonKey));
        BatchReportEntry[] sorted = new BatchReportEntry[rows.Length];
        for (int index = 0; index < sorted.Length; index++)
        {
            BatchReportEntry row = rows[order[index]];
            sorted[index] = row.Number == index + 1 ? row : row with { Number = index + 1 };
        }
        return sorted;
    }

    public int SchemaVersion => 2;
    public DateTimeOffset CapturedUtc { get; }
    public string JobId { get; }
    public TransferDirection Direction { get; }
    public AndroidPublicationPolicy PublicationPolicy { get; }
    public string SourceRoot { get; }
    public string DestinationRoot { get; }
    public string PlanDigest { get; }
    public string ManifestDigest { get; }
    public int ManifestSchemaVersion { get; }
    public long PlannedBytes { get; }
    public JobOutcome Outcome { get; }
    public string EvidenceCode { get; }
    public JobAuditConclusion? Audit { get; }
    public BatchPayloadMetrics? Payload { get; }
    public BatchHashReadMetrics? HashReads { get; }
    public JobAuditScope? Scope { get; }
    public SourceScopeInspection? ScopeDetails { get; }
    public bool IsHistorical { get; }
    public BatchReportCounts Counts { get; }
    public IReadOnlyList<BatchReportEntry> Entries { get; }

    public BatchReportPage ReadPage(int index)
    {
        int pages = Math.Max(1, (Entries.Count + PageSize - 1) / PageSize);
        if ((uint)index >= (uint)pages) throw new ArgumentOutOfRangeException(nameof(index));
        int offset = index * PageSize;
        BatchReportEntry[] items = new BatchReportEntry[Math.Min(PageSize, Entries.Count - offset)];
        for (int i = 0; i < items.Length; i++) items[i] = Entries[offset + i];
        return new(index, pages, Entries.Count, items.Length == 0 ? 0 : offset + 1, offset + items.Length,
            Array.AsReadOnly(items));
    }
}

internal sealed class BatchReportBuilder(BatchTransferPlan batch)
{
    private readonly ItemObservation[] _items = new ItemObservation[batch.Plan.Entries.Count];
    private long _payloadBytes;
    private long _existingBytes;
    private int _unmeasuredAttempts;
    private decimal _sourceHashBytes = batch.TotalBytes;
    private decimal _destinationHashBytes;
    private int _hashObservations = batch.TotalFiles;
    private int _handledEntries;
    private SourceScopeInspection? _scopeDetails;
    private JobAuditReport? _observedAudit;

    private readonly record struct ItemObservation(BatchReportEntryOutcome Outcome, BatchTransferItemResult? Result);

    internal BatchPayloadMetrics Payload => new(_payloadBytes, _existingBytes, _unmeasuredAttempts);

    internal void BeginEntry(int index) => _items[index] = new(BatchReportEntryOutcome.Incomplete, null);
    internal void ObserveDirectory(int index)
    {
        _items[index] = new(BatchReportEntryOutcome.DirectoryPrepared, null);
        _handledEntries++;
    }
    internal void BeginPayload() => _unmeasuredAttempts++;

    internal void ObservePayload(long plannedLength, long stagedLength)
    {
        // Do not infer any length from the planned file, a failed attempt or a changing stage.
        if (stagedLength != plannedLength) return;
        _payloadBytes = checked(_payloadBytes + stagedLength);
        _unmeasuredAttempts--;
    }

    internal void ObserveFile(int index, BatchTransferItemResult item)
    {
        BatchReportEntryOutcome state = FileOutcome(item.State);
        if (state == BatchReportEntryOutcome.ExistingAndChecked && item.VerifiedLength is long length)
            _existingBytes = checked(_existingBytes + length);
        _items[index] = new(state, item);
        _handledEntries++;
    }

    internal static BatchReportEntryOutcome FileOutcome(TransferItemState? state) => state switch
    {
        null => BatchReportEntryOutcome.NotStarted,
        TransferItemState.Verified => BatchReportEntryOutcome.CopiedAndChecked,
        TransferItemState.AlreadyVerified => BatchReportEntryOutcome.ExistingAndChecked,
        TransferItemState.Conflict => BatchReportEntryOutcome.Conflict,
        TransferItemState.SourceChanged => BatchReportEntryOutcome.SourceChanged,
        TransferItemState.DestinationChanged => BatchReportEntryOutcome.DestinationChanged,
        TransferItemState.Failed => BatchReportEntryOutcome.Failed,
        TransferItemState.Cancelled => BatchReportEntryOutcome.Cancelled,
        _ => BatchReportEntryOutcome.Incomplete,
    };

    internal static BatchReportEntryOutcome FinalMismatch(BatchReportEntryOutcome otherwise, JobAuditEntryStatus? status) => status switch
    {
        JobAuditEntryStatus.SourceChanged => BatchReportEntryOutcome.SourceChanged,
        JobAuditEntryStatus.DestinationMissing or JobAuditEntryStatus.DestinationChanged => BatchReportEntryOutcome.DestinationChanged,
        JobAuditEntryStatus.ReadFailed => BatchReportEntryOutcome.FinalReadFailed,
        _ => otherwise,
    };

    internal void ObserveHash(FileEvidence? observation, bool source)
    {
        if (observation is null) return;
        if (source) _sourceHashBytes += observation.Length;
        else _destinationHashBytes += observation.Length;
        _hashObservations++;
    }

    internal void ObserveFinalAudit(JobAuditReport report) => _observedAudit = report;
    internal void ObserveScopeDetails(SourceScopeInspection details) => _scopeDetails = details;

    internal BatchTransferReport Build(BatchTransferResult result)
    {
        BatchReportEntry[] rows = new BatchReportEntry[_items.Length];
        int copied = 0, existing = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            TransferEntry entry = batch.Plan.Entries[i];
            ItemObservation observation = _items[i];
            BatchTransferItemResult? file = observation.Result;
            JobAuditEntryStatus? audit = null;
            if (_observedAudit is { } observed)
                audit = observed.Entries[entry.DestinationRelativePath.ComparisonKey].Status;

            BatchReportEntryOutcome outcome = observation.Outcome;
            // Final mismatch can invalidate an earlier match, but final observation alone cannot promote a failed action.
            if (outcome is BatchReportEntryOutcome.CopiedAndChecked or BatchReportEntryOutcome.ExistingAndChecked
                or BatchReportEntryOutcome.DirectoryPrepared)
                outcome = FinalMismatch(outcome, audit);
            bool checkedFile = outcome is BatchReportEntryOutcome.CopiedAndChecked or BatchReportEntryOutcome.ExistingAndChecked;
            if (outcome == BatchReportEntryOutcome.CopiedAndChecked) copied++;
            if (outcome == BatchReportEntryOutcome.ExistingAndChecked) existing++;
            rows[i] = new(i + 1, entry.Kind, entry.SourcePath, entry.DestinationRelativePath.Value, entry.Length,
                outcome, file?.EvidenceCode, checkedFile ? file?.VerifiedLength : null,
                checkedFile ? file?.VerifiedSha256 : null, checkedFile ? file?.PublicationMethod : null, audit);
        }
        if (result.Audit is { Outcome: JobOutcome.NeedsAttention } conclusion)
        {
            bool copiedUnbound = copied != conclusion.CopiedFiles;
            bool existingUnbound = existing != conclusion.ExistingFiles;
            // A batch conclusion carries group counts, not per-file pipeline attribution. If those counts
            // disagree with the observed matches, don't guess which member of a group was qualified.
            if (copiedUnbound || existingUnbound)
                for (int i = 0; i < rows.Length; i++)
                {
                    BatchReportEntry row = rows[i];
                    if ((copiedUnbound && row.Outcome == BatchReportEntryOutcome.CopiedAndChecked)
                        || (existingUnbound && row.Outcome == BatchReportEntryOutcome.ExistingAndChecked))
                        rows[i] = row with
                        {
                            Outcome = BatchReportEntryOutcome.Incomplete,
                            EvidenceCode = "BATCH_REPORT_ITEM_ATTRIBUTION_UNCONFIRMED",
                            CheckedLength = null, CheckedSha256 = null, PublicationMethod = null,
                        };
                }
        }
        return new(batch.Manifest, result.Outcome, result.EvidenceCode, result.Audit, Payload,
            new(_sourceHashBytes, _destinationHashBytes, _hashObservations), _observedAudit?.Scope, _scopeDetails, rows);
    }

    internal IProgress<BatchTransferProgress>? AttachMetrics(IProgress<BatchTransferProgress>? progress) =>
        progress is null ? null : new MeasuredProgress(progress, this);

    private sealed class MeasuredProgress(IProgress<BatchTransferProgress> sink, BatchReportBuilder builder)
        : IProgress<BatchTransferProgress>
    {
        public void Report(BatchTransferProgress value)
        {
            int entries = builder._items.Length;
            int audited = value.Phase == "FinalAudit" ? value.CompletedFiles :
                value.Phase is "AuditScope" or "SealAudit" or "Completed" or "NeedsAttention" ? entries : 0;
            // Discrete workflow steps, not byte/time weights. Leave the sealing step outstanding unless it succeeded.
            int observed = builder._handledEntries + audited + (value.Phase is "SealAudit" or "Completed" or "NeedsAttention" ? 1 : 0);
            int planned = entries * 2 + 2;
            sink.Report(value with
            {
                Payload = builder.Payload, HandledEntries = builder._handledEntries, PlannedEntries = entries,
                JobPercentage = value.Phase == "Completed" ? 100 : observed / (double)planned * 100,
            });
        }
    }
}
