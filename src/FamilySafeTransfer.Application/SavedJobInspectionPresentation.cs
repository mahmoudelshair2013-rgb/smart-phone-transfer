using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed record SavedJobMappingRow(int EntryIndex, string SourcePath, string DestinationPath, TransferEntryKind Kind, long Length);
public sealed record SavedJobObservationRow(int EntryIndex, string SourcePath, string DestinationPath,
    ReconciledContentState SourceState, ReconciledContentState FinalState, ReconciledContentState? StageState,
    bool PendingCheckpoint, bool PendingPublication, bool BothStageAndFinal, bool FinalWithoutRecordedPublication);
public sealed record SavedJobNativeProbeRow(string Role, string Path, NativeProbeArtifactPresence Presence, string Description);

public sealed class SavedJobReviewPage<T>
{
    internal SavedJobReviewPage(IEnumerable<T> items, int pageIndex, int pageSize, int total)
    {
        Items = Array.AsReadOnly(items.ToArray()); PageIndex = pageIndex; PageSize = pageSize; Total = total;
    }
    public IReadOnlyList<T> Items { get; }
    public int PageIndex { get; }
    public int PageSize { get; }
    public int Total { get; }
    public int PageCount => Math.Max(1, Total / PageSize + (Total % PageSize == 0 ? 0 : 1));
    public int FirstDisplayed => Items.Count == 0 ? 0 : PageIndex * PageSize + 1;
    public int LastDisplayed => Items.Count == 0 ? 0 : PageIndex * PageSize + Items.Count;
    public int NotDisplayed => Total - Items.Count;
}

/// <summary>Complete, explicitly paged metadata review. No file I/O, replay or result promotion.</summary>
public sealed class SavedJobInspectionPresentation(SavedJobCandidate candidate)
{
    public const int MaximumPageSize = 100;
    public SavedJobCandidate Candidate { get; } = candidate ?? throw new ArgumentNullException(nameof(candidate));
    public int FileCount { get; } = candidate.Entries.Count(static entry => entry.Kind == TransferEntryKind.File);
    public int DirectoryCount => Candidate.Entries.Count - FileCount;

    public SavedJobReviewPage<SavedJobMappingRow> GetMappings(int pageIndex, int pageSize = MaximumPageSize)
    {
        int offset = PageOffset(pageIndex, pageSize, Candidate.Entries.Count);
        IEnumerable<SavedJobMappingRow> rows = Candidate.Entries.Skip(offset).Take(pageSize).Select((entry, index) =>
            new SavedJobMappingRow(offset + index, entry.SourcePath, FinalPath(Candidate, entry), entry.Kind, entry.Length));
        return new(rows, pageIndex, pageSize, Candidate.Entries.Count);
    }

    public static SavedJobInspectionApproval ApproveReviewedCandidate(SavedJobCandidate candidate, string reviewedWindowsRoot,
        string reviewedAndroidRoot, DeviceIdentity currentDevice, CapabilityProfile trustedCapabilities,
        TransferDirection reviewedDirection, AndroidPublicationPolicy reviewedPublication, bool confirmed, DateTimeOffset now)
    {
        (Endpoint source, Endpoint destination) = ReviewedEndpoints(candidate, reviewedWindowsRoot, reviewedAndroidRoot, currentDevice, reviewedDirection, confirmed);
        return SavedJobInspectionApproval.Approve(candidate, source, destination, currentDevice, trustedCapabilities, reviewedPublication, now);
    }

    public static void ValidateReviewedCandidate(SavedJobCandidate candidate, string reviewedWindowsRoot, string reviewedAndroidRoot,
        DeviceIdentity currentDevice, CapabilityProfile trustedCapabilities, TransferDirection reviewedDirection,
        AndroidPublicationPolicy reviewedPublication, bool confirmed)
    {
        (Endpoint source, Endpoint destination) = ReviewedEndpoints(candidate, reviewedWindowsRoot, reviewedAndroidRoot, currentDevice, reviewedDirection, confirmed);
        SavedJobInspectionApproval.ValidateContext(candidate, source, destination, currentDevice, trustedCapabilities, reviewedPublication);
    }

    private static (Endpoint Source, Endpoint Destination) ReviewedEndpoints(SavedJobCandidate candidate, string reviewedWindowsRoot,
        string reviewedAndroidRoot, DeviceIdentity currentDevice, TransferDirection reviewedDirection, bool confirmed)
    {
        ArgumentNullException.ThrowIfNull(candidate); ArgumentNullException.ThrowIfNull(currentDevice);
        if (!confirmed || reviewedDirection != candidate.Direction || !Enum.IsDefined(reviewedDirection))
            throw new DomainException("Independent direction/scope review is required before read-only inspection.");
        Endpoint windows = Endpoint.ForWindows(reviewedWindowsRoot);
        if (windows.Root.StartsWith("\\\\", StringComparison.Ordinal) || windows.Root.Any(char.IsControl))
            throw new DomainException("Inspection review requires an ordinary local Windows root.");
        Endpoint android = Endpoint.ForAndroid(CanonicalAndroidPath.Parse(reviewedAndroidRoot), currentDevice);
        bool download = reviewedDirection == TransferDirection.AndroidToWindows;
        return (download ? android : windows, download ? windows : android);
    }

    internal static int PageOffset(int pageIndex, int pageSize, int total)
    {
        if (pageSize is < 1 or > MaximumPageSize || pageIndex < 0
            || pageIndex >= Math.Max(1, total / pageSize + (total % pageSize == 0 ? 0 : 1)))
            throw new ArgumentOutOfRangeException(nameof(pageIndex), "Review page is outside its complete bounded result.");
        return checked(pageIndex * pageSize);
    }

    internal static string FinalPath(SavedJobCandidate candidate, TransferEntry entry) => candidate.Destination.Kind == EndpointKind.Android
        ? CanonicalAndroidPath.Parse(candidate.Destination.Root.TrimEnd('/') + '/' + entry.DestinationRelativePath.Value.Replace('\\', '/')).Canonical
        : Path.GetFullPath(Path.Combine(candidate.Destination.Root, entry.DestinationRelativePath.Value));
}

public sealed record SavedJobInspectionCounts(int Files, int Directories, int SourceMatches, int FinalMatches,
    int SourceMissing, int FinalMissing, int SourceDifferent, int FinalDifferent, int UnreadableObjects,
    int UnsupportedObjects, int WrongTypeObjects, int PendingCheckpoints, int PendingPublications, int BothStageAndFinal,
    int FinalWithoutRecordedPublication);

/// <summary>Current read-only observations. Matching counts overlap; none grant deletion/resume permission.</summary>
public sealed class SavedJobObservationPresentation
{
    private readonly SavedJobCandidate _candidate;
    private readonly ReadOnlyReconciliationReport _report;
    public SavedJobObservationPresentation(SavedJobCandidate candidate, ReadOnlyReconciliationReport report)
    {
        ArgumentNullException.ThrowIfNull(candidate); ArgumentNullException.ThrowIfNull(report);
        if (candidate.Reference.JobId != report.JobId || candidate.Reference.PlanDigest != report.PlanDigest
            || candidate.Reference.ManifestDigest != report.ManifestDigest || report.Entries.Count != candidate.Entries.Count
            || report.MutationAuthorized)
            throw new DomainException("Inspection observations do not belong to the reviewed candidate.");
        _candidate = candidate; _report = report;
        NativeProbeRows = report.NativeProbeArtifacts is { } native ? Array.AsReadOnly(new[]
        {
            new SavedJobNativeProbeRow("ملف الاختبار الأول", native.Paths[0], native.SourcePresence, ProbePresence(native.SourcePresence)),
            new SavedJobNativeProbeRow("ملف الاختبار الثاني", native.Paths[1], native.FinalPresence, ProbePresence(native.FinalPresence)),
        }) : Array.Empty<SavedJobNativeProbeRow>();
        int files = 0, sourceMatches = 0, finalMatches = 0, sourceMissing = 0, finalMissing = 0, sourceDifferent = 0,
            finalDifferent = 0, unreadable = 0, unsupported = 0, wrongType = 0, pending = 0, publications = 0, both = 0, unexplainedFinal = 0;
        for (int index = 0; index < report.Entries.Count; index++)
        {
            ReconciledEntry entry = report.Entries[index]; TransferEntry planned = candidate.Entries[index];
            if (entry.MappingKey != planned.DestinationRelativePath.ComparisonKey || entry.Kind != planned.Kind
                || entry.Source.Path != planned.SourcePath || entry.Final.Path != SavedJobInspectionPresentation.FinalPath(candidate, planned))
                throw new DomainException("Inspection observation mapping differs from its review.");
            if (entry.Kind == TransferEntryKind.File) files++;
            if (entry.Source.ContentState == ReconciledContentState.MatchesAnchor) sourceMatches++;
            if (entry.Final.ContentState == ReconciledContentState.MatchesAnchor) finalMatches++;
            if (entry.Source.ContentState == ReconciledContentState.Missing) sourceMissing++;
            if (entry.Final.ContentState == ReconciledContentState.Missing) finalMissing++;
            if (entry.Source.ContentState == ReconciledContentState.DiffersFromAnchor) sourceDifferent++;
            if (entry.Final.ContentState == ReconciledContentState.DiffersFromAnchor) finalDifferent++;
            if (entry.HasUnresolvedCheckpointIntent) pending++;
            if (entry.PublicationIntentWithoutOutcome || entry.PublicationReadbackMissing) publications++;
            if (entry.BothStageAndFinalPresent) both++;
            if (entry.FinalPresentWithoutPublishedResult) unexplainedFinal++;
            CountObject(entry.Source); CountObject(entry.Final); if (entry.Stage is not null) CountObject(entry.Stage);
        }
        Counts = new(files, candidate.Entries.Count - files, sourceMatches, finalMatches, sourceMissing, finalMissing,
            sourceDifferent, finalDifferent, unreadable, unsupported, wrongType, pending, publications, both, unexplainedFinal);
        void CountObject(ReconciledObject item)
        {
            if (item.ContentState == ReconciledContentState.Unreadable) unreadable++;
            if (item.ContentState == ReconciledContentState.Unsupported) unsupported++;
            if (item.ContentState == ReconciledContentState.WrongType) wrongType++;
        }
    }
    public SavedJobInspectionCounts Counts { get; }
    public ReadOnlyReconciliationStatus Status => _report.Status;
    public bool LedgerStable => _report.LedgerStable;
    public bool SourceScopeMatchesPlan => _report.SourceScopeMatchesPlan;
    public bool SourceScopeStable => _report.SourceScopeStable;
    public bool MutationAuthorized => false;
    public bool StableObjectIdentityProven => false;
    public IReadOnlyList<SavedJobNativeProbeRow> NativeProbeRows { get; }
    public NativeProbeArtifactCoverage NativeProbeCoverage => _report.NativeProbeCoverage;
    public bool RecordedNativeProbeActionConfirmed => _report.NativeProbeArtifacts?.RecordedActionConfirmed == true;
    public string NativeProbeDescription => NativeProbeCoverage switch
    {
        NativeProbeArtifactCoverage.NotApplicable => "لا يوجد فحص نشر على Android لهذه الوجهة.",
        NativeProbeArtifactCoverage.NoExactNamesRecorded => "لا توجد أسماء فحص دقيقة في السجل؛ لم نفترض عدم وجود بقايا.",
        _ => "رصد أسماء فحص النشر فقط؛ لم يُقرأ المحتوى، ولا يثبت الرصد ملكية أو نجاحًا سابقًا أو يسمح بالتنظيف. "
            + (_report.NativeProbeArtifacts!.RecordedActionConfirmed ? "تأكيد الفحص تاريخي ولا يُعاد اعتماده." : "نية الفحص المسجلة لا تزال غير مؤكدة."),
    };
    private static string ProbePresence(NativeProbeArtifactPresence presence) => presence switch
    {
        NativeProbeArtifactPresence.Missing => "غير موجود وقت الرصد — لا يثبت نجاحًا سابقًا",
        NativeProbeArtifactPresence.FileContentNotRead => "ملف موجود — لم يُقرأ محتواه",
        NativeProbeArtifactPresence.Directory => "مجلد موجود بدل ملف الاختبار",
        NativeProbeArtifactPresence.Unsupported => "نوع غير مدعوم — لا اعتماد",
        _ => "تعذّر الرصد — لا نفترض الغياب",
    };

    public SavedJobReviewPage<SavedJobObservationRow> GetObservations(int pageIndex, int pageSize = SavedJobInspectionPresentation.MaximumPageSize)
    {
        int offset = SavedJobInspectionPresentation.PageOffset(pageIndex, pageSize, _report.Entries.Count);
        IEnumerable<SavedJobObservationRow> rows = _report.Entries.Skip(offset).Take(pageSize).Select((entry, index) =>
            new SavedJobObservationRow(offset + index, entry.Source.Path, entry.Final.Path, entry.Source.ContentState,
                entry.Final.ContentState, entry.Stage?.ContentState, entry.HasUnresolvedCheckpointIntent,
                entry.PublicationIntentWithoutOutcome || entry.PublicationReadbackMissing,
                entry.BothStageAndFinalPresent, entry.FinalPresentWithoutPublishedResult));
        return new(rows, pageIndex, pageSize, _candidate.Entries.Count);
    }
}
