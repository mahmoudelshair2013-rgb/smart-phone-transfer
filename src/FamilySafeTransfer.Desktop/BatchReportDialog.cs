using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

internal sealed class BatchReportDialog : ContentDialog
{
    internal Expander EntryDetails { get; }
    internal RecoveryPagedList? EntriesView => EntryDetails.Content as RecoveryPagedList;
    internal Expander EvidenceDetails { get; }

    internal BatchReportDialog(XamlRoot root, BatchTransferReport report, string? savedPath)
    {
        XamlRoot = root;
        FlowDirection = ReadingDirection;
        Language = LanguageTag;
        Title = L("تقرير النسخ والتحقق", "Copy and verification report");
        CloseButtonText = L("إغلاق", "Close");
        DefaultButton = ContentDialogButton.Close;

        StackPanel body = new() { Spacing = 12 };
        body.Children.Add(Heading(OutcomeTitle(report.Outcome), 18));
        if (report.IsHistorical)
            body.Children.Add(RecoveryReviewDialog.Label(L($"تقرير محفوظ وقت التدقيق: {report.CapturedUtc.ToLocalTime():g}. لم تُفحص الملفات مجددًا الآن.", $"Saved at the time of the audit: {report.CapturedUtc.ToLocalTime():g}. The files were not checked again now.")));
        if (NamedProbeStopPhrase(report) is { } stop)
        {
            body.Children.Add(RecoveryReviewDialog.Label(stop.Value));
            if (report.PublicationPolicy == AndroidPublicationPolicy.AtomicNoReplace
                && report.EvidenceCode == NamedDestinationProbeRefusalException.AtomicUnavailableCode)
            {
                body.Children.Add(RecoveryReviewDialog.Label(L(
                    "هذه المهمة لا تُستأنف. في جلسة USB جديدة، ابدأ مهمة جديدة بوجهة أخرى، أو وافق صراحةً على الإنشاء الحصري لتلك المهمة فقط. لا استبدال، لكن الانقطاع قد يترك ملفًا ناقصًا بالاسم النهائي.",
                    "This job cannot be resumed. In a new USB session, start a new job with another destination, or explicitly allow exclusive creation for that job only. It never replaces an existing file, but a disconnect can leave an incomplete file under the final name.")));
            }
            body.Children.Add(RecoveryReviewDialog.Label(L(
                "قد يبقى في الوجهة ملف مؤقت أنشأه الفحص. وجوده لا يعني أن النسخ بدأ.",
                "The check may leave a temporary file in the destination. Its presence does not mean copying started.")));
        }
        body.Children.Add(BuildFileCounts(report.Counts));
        if (report.Outcome == JobOutcome.Cancelled)
        {
            body.Children.Add(RecoveryReviewDialog.Label(CopyCanceledPhrase.Value));
            body.Children.Add(RecoveryReviewDialog.Label(L(
                "إذا بدأت نسخًا موثّقًا جديدًا لنفس الوجهة، يُفحص الموجود وتُتخطّى الملفات المطابقة. لا استئناف من آخر بايت.",
                "A new verified copy to the same destination checks existing files and skips matches. It does not resume from the last byte.")));
        }
        string? auditNote = report.Audit switch
        {
            null => L("لم يُثبَت تدقيق نهائي للدفعة. وجود ملفات متحققة لا يعني اكتمال المهمة.", "A final audit for this batch was not established. Verified files do not mean the entire job completed."),
            { ScopeExact: false } => L("نطاق المصدر تغيّر أو لم يُؤكَّد بالكامل.", "The source scope changed or was not fully confirmed."),
            { Outcome: JobOutcome.Verified } when report.Outcome == JobOutcome.Verified => null, // Already stated in the outcome heading.
            _ => L("التدقيق النهائي سُجّل، لكن الدفعة تحتاج مراجعة.", "A final audit was recorded, but the batch needs review."),
        };
        if (auditNote is not null) body.Children.Add(RecoveryReviewDialog.Label(auditNote));

        StackPanel evidence = new() { Spacing = 8 };
        evidence.Children.Add(RecoveryReviewDialog.Label(
            L($"المجلدات: {report.Counts.DirectoriesPrepared:N0} جاهز من {report.Counts.Directories:N0} • ", $"Folders: {report.Counts.DirectoriesPrepared:N0} of {report.Counts.Directories:N0} ready • ")
            + L($"{report.Counts.DirectoriesNotStarted:N0} لم يبدأ • ", $"{report.Counts.DirectoriesNotStarted:N0} not started • ")
            + L($"{report.Counts.Directories - report.Counts.DirectoriesPrepared - report.Counts.DirectoriesNotStarted:N0} غير مؤكد", $"{report.Counts.Directories - report.Counts.DirectoriesPrepared - report.Counts.DirectoriesNotStarted:N0} unconfirmed")));
        evidence.Children.Add(RecoveryReviewDialog.Label(report.Payload is { } payload ? PayloadSummary(payload)
            : L("قياسات حجم النسخ والملفات التي طابقت أثناء العملية غير متاحة من سجل التدقيق.", "Copy size and matched-file measurements are not available from the audit log.")));
        evidence.Children.Add(RecoveryReviewDialog.Label(report.HashReads is { } reads
            ? L($"قراءات SHA-256 الناجحة ({reads.Observations:N0}): المصدر {BatchSizeText.Format(reads.SourceBytes)} • ", $"Successful SHA-256 reads ({reads.Observations:N0}): Source {BatchSizeText.Format(reads.SourceBytes)} • ")
                + L($"الوجهة والمؤقت {BatchSizeText.Format(reads.DestinationBytes)}. هذه قراءات تحقق وليست حمولة USB. ", $"Destination and staging {BatchSizeText.Format(reads.DestinationBytes)}. These are verification reads, not USB payload. ")
                + L("لا إعادة محاولة تلقائية من التطبيق؛ المحاولات الداخلية للنقل غير مقاسة.", "The app does not retry automatically; internal transport retries are not measured.")
            : L("قياسات قراءات البصمة وإعادة المحاولة غير محفوظة في سجل التدقيق.", "Hash read and retry measurements were not saved in the audit log.")));
        evidence.Children.Add(Heading(L("مجلد الوجهة", "Destination folder"), 14));
        evidence.Children.Add(PathLabel(report.DestinationRoot));
        evidence.Children.Add(RecoveryReviewDialog.Label(report.IsHistorical
            ? L("عُرضت الأدلة المحفوظة بعد مطابقتها مع الشاهد المحلي المستقل. لا استئناف أو تعديل.", "Saved evidence was checked against the independent local witness. No resume or changes.")
            : savedPath is null
            ? L("لم يُحفظ ملف تقرير محلي. النتائج متاحة في هذا العرض.", "No local report file was saved. Results are available here.")
            : L("ملف التقرير محلي وخاص؛ يتضمن أسماء ومسارات الملفات.", "The report file is local and private. It contains file names and paths.")));
        if (!report.IsHistorical && savedPath is not null) evidence.Children.Add(PathLabel(savedPath));
        EntryDetails = ReportDisclosure.Create(L("تفاصيل الملفات والمجلدات", "File and folder details"), () => new RecoveryPagedList(index =>
        {
            BatchReportPage page = report.ReadPage(index);
            return (page.Items.Select(DescribeEntry).ToArray(), page.Total, page.First, page.Last, page.PageCount);
        }, L("نتائج صفحة تقرير النسخ الحالية", "Results on the current copy report page")));
        body.Children.Add(EntryDetails);
        EvidenceDetails = ReportDisclosure.Create(L("القياسات ومكان التقرير", "Measurements and report location"), () => evidence);
        body.Children.Add(EvidenceDetails);
        if (report.Scope is { } scope && !scope.Exact)
        {
            body.Children.Add(Heading(L("اختلافات نطاق المصدر", "Source scope differences"), 16));
            body.Children.Add(RecoveryReviewDialog.Label(L($"رصد نطاق المصدر: {scope.Files:N0} ملف • {scope.Directories:N0} مجلد • ", $"Source scope observed: {scope.Files:N0} files • {scope.Directories:N0} folders • ")
                + L($"{scope.Unsupported:N0} عنصر غير مدعوم. ", $"{scope.Unsupported:N0} unsupported items. ") + (scope.Complete ? L("اختلفت الأسماء أو الأنواع.", "Names or item types differed.") : L("لم يكتمل الرصد.", "The observation is incomplete."))));
            if (report.ScopeDetails is { } changes)
            {
                body.Children.Add(RecoveryReviewDialog.Label(L($"{changes.Added:N0} إضافة • {changes.Missing:N0} غائب • ", $"{changes.Added:N0} added • {changes.Missing:N0} missing • ")
                    + L($"{changes.TypeChanged:N0} تغيّر نوعه • {changes.NotObserved:N0} لم يُرصد. ", $"{changes.TypeChanged:N0} changed type • {changes.NotObserved:N0} not observed. ")
                    + (changes.DifferencesTruncated ? L($"لم تُعرض {changes.OmittedDifferences:N0} تفاصيل بسبب حد التقرير المعلن.", $"The displayed report limit omits {changes.OmittedDifferences:N0} details.") : "")));
                body.Children.Add(new RecoveryPagedList(index =>
                {
                    int total = changes.Differences.Count;
                    int offset = index * BatchTransferReport.PageSize;
                    string[] rows = changes.Differences.Skip(offset).Take(BatchTransferReport.PageSize).Select(DescribeScopeDifference).ToArray();
                    return (rows, total, rows.Length == 0 ? 0 : offset + 1, offset + rows.Length,
                        Math.Max(1, (total + BatchTransferReport.PageSize - 1) / BatchTransferReport.PageSize));
                }, L("اختلافات نطاق المصدر المرصودة", "Observed source scope differences")));
            }
            else body.Children.Add(RecoveryReviewDialog.Label(L("أسماء اختلافات النطاق غير متاحة في هذا العرض. لا يُفترض غياب الاختلافات.", "Names of the changes are not available in this view. That does not mean there were none.")));
        }
        Content = ReportDisclosure.CreateBody(body, root);
    }

    private static Grid BuildFileCounts(BatchReportCounts counts)
    {
        List<(string Label, int Value)> metrics =
        [
            (L("ملف في الخطة", "Files planned"), counts.Files),
            (L("مجلد في الخطة", "Folders planned"), counts.Directories),
            (L("نُسخ وتحقّق منه", "Copied and verified"), counts.Copied),
            (L("مطابق ولم يُنسخ", "Matched; not copied"), counts.Existing),
        ];
        if (counts.Conflicts > 0) metrics.Add((L("تعارض، لم يُستبدل", "Conflicts; not overwritten"), counts.Conflicts));
        if (counts.OtherUnconfirmed > 0) metrics.Add((L("غير مكتمل أو غير مؤكّد", "Incomplete or unconfirmed"), counts.OtherUnconfirmed));
        if (counts.NotStarted > 0) metrics.Add((L("لم يبدأ", "Not started"), counts.NotStarted));
        return CountGrid(metrics.ToArray());
    }

    internal static Grid CountGrid((string Label, int Value)[] metrics)
    {
        Grid countsGrid = new() { ColumnSpacing = 12, RowSpacing = 6 };
        countsGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        countsGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (int index = 0; index < metrics.Length; index++)
        {
            if (index % 2 == 0) countsGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            TextBlock cell = new() { FontSize = 14, TextWrapping = TextWrapping.WrapWholeWords };
            cell.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $"{metrics[index].Value:N0} ", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            cell.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = metrics[index].Label });
            Grid.SetRow(cell, index / 2);
            Grid.SetColumn(cell, index % 2);
            countsGrid.Children.Add(cell);
        }
        return countsGrid;
    }

    internal static TextBlock Heading(string text, double size)
    {
        TextBlock heading = new() { Text = text, TextWrapping = TextWrapping.WrapWholeWords, FontSize = size,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private static TextBlock PathLabel(string path)
    {
        TextBlock label = RecoveryReviewDialog.Label(path);
        label.FlowDirection = FlowDirection.LeftToRight;
        label.TextReadingOrder = TextReadingOrder.UseFlowDirection;
        return label;
    }

    internal static string OutcomeTitle(JobOutcome outcome) => OutcomeTitlePhrase(outcome).Value;

    internal static UiPhrase CopyCanceledPhrase => P(
        "الأصول والنسخ المكتملة تبقى. قد تبقى نسخة مؤقتة أو ملف غير مكتمل؛ لا يُحسب متحققًا.",
        "Originals and completed copies are kept. A staged or incomplete file may remain; it is not counted as verified.");

    internal static UiPhrase OutcomeTitlePhrase(JobOutcome outcome) => outcome switch
    {
        JobOutcome.Verified => P("اكتمل النسخ والتحقق والتدقيق", "Copy and final audit complete"),
        JobOutcome.Cancelled => P("أُلغيت المهمة", "Job canceled"),
        JobOutcome.Failed => P("تعذّر إكمال المهمة", "Could not complete the job"),
        JobOutcome.CompletedUnverified => P("انتهت المهمة دون إثبات تطابق المحتوى", "Job ended without verifying content matches"),
        _ => P("المهمة تحتاج مراجعة", "Job needs review"),
    };

    internal static string FileSummary(BatchReportCounts counts) => FileSummaryPhrase(counts).Value;

    internal static UiPhrase? NamedProbeStopPhrase(BatchTransferReport report)
    {
        if (report.IsHistorical || report.Outcome != JobOutcome.NeedsAttention || report.Direction != TransferDirection.WindowsToAndroid
            || report.Counts.NotStarted != report.Counts.Files || report.Counts.DirectoriesNotStarted != report.Counts.Directories)
            return null;
        return report.EvidenceCode switch
        {
            NamedDestinationProbeRefusalException.AtomicUnavailableCode when report.PublicationPolicy == AndroidPublicationPolicy.AtomicNoReplace =>
                P("الوجهة لا تدعم إظهار الاسم النهائي بعد التحقق دون استبدال. لم يبدأ نسخ الملفات.",
                    "This destination does not support making the final name visible after verification without replacing files. No files were copied."),
            NamedDestinationProbeRefusalException.UnconfirmedCode =>
                P("لم يتأكد فحص مجلد الوجهة. لم يبدأ النسخ.",
                    "The destination folder check could not be confirmed. Copying did not start."),
            _ => (UiPhrase?)null,
        };
    }

    internal static UiPhrase FileSummaryPhrase(BatchReportCounts counts)
    {
        UiPhrase summary = P($"نُسخ وتحقّق منه: {counts.Copied:N0} · مطابق دون نسخ: {counts.Existing:N0}",
            $"Copied and verified: {counts.Copied:N0} · Matched without copying: {counts.Existing:N0}");
        if (counts.Conflicts > 0) summary += P($" · تعارض: {counts.Conflicts:N0}", $" · Conflicts: {counts.Conflicts:N0}");
        if (counts.OtherUnconfirmed > 0) summary += P($" · غير مؤكّد: {counts.OtherUnconfirmed:N0}", $" · Unconfirmed: {counts.OtherUnconfirmed:N0}");
        if (counts.NotStarted > 0) summary += P($" · لم يبدأ: {counts.NotStarted:N0}", $" · Not started: {counts.NotStarted:N0}");
        return summary;
    }

    internal static string PayloadSummary(BatchPayloadMetrics payload) =>
        L($"حمولة النسخ المقاسة: {BatchSizeText.Format(payload.ObservedPayloadBytes)} • موجود طابق عند الفحص: ", $"Measured payload: {BatchSizeText.Format(payload.ObservedPayloadBytes)} • Already matched when checked: ")
        + BatchSizeText.Format(payload.ExistingBytesMatched)
        + (payload.PayloadAttemptsWithoutMeasurement > 0 ? L($" • محاولات دون قياس نهائي: {payload.PayloadAttemptsWithoutMeasurement:N0}", $" • Attempts without final measurements: {payload.PayloadAttemptsWithoutMeasurement:N0}") : "");

    private static string DescribeEntry(BatchReportEntry item)
    {
        string state = item.Outcome switch
        {
            BatchReportEntryOutcome.CopiedAndChecked => L("نُسخ وتحقّق منه", "Copied and verified"),
            BatchReportEntryOutcome.ExistingAndChecked => L("موجود مطابق؛ لم يُعَد نسخه", "Already matched; not copied again"),
            BatchReportEntryOutcome.DirectoryPrepared => L("مجلد جاهز في الوجهة", "Folder ready at the destination"),
            BatchReportEntryOutcome.Conflict => L("تعارض؛ لم يُستبدل الملف الموجود", "Conflict; existing file not replaced"),
            BatchReportEntryOutcome.SourceChanged => L("تغيّر المصدر", "Source changed"),
            BatchReportEntryOutcome.DestinationChanged => L("الوجهة غائبة أو مختلفة أو غير مؤكدة", "Destination missing, different or unconfirmed"),
            BatchReportEntryOutcome.FinalReadFailed => L("تعذّر فحص النتيجة النهائية", "Could not check the final result"),
            BatchReportEntryOutcome.Failed => L("تعذّر إكمال هذا العنصر", "Could not complete this item"),
            BatchReportEntryOutcome.Cancelled => L("أُلغي أثناء المعالجة", "Canceled while processing"),
            BatchReportEntryOutcome.NotStarted => L("لم تبدأ معالجته", "Not started"),
            _ => L("لم يُؤكَّد اكتماله", "Completion not confirmed"),
        };
        string observation = item.FinalObservation switch
        {
            JobAuditEntryStatus.SourceChanged => L("\nالتدقيق: المصدر تغيّر.", "\nAudit: Source changed."),
            JobAuditEntryStatus.DestinationMissing => L("\nالتدقيق: النهائي غير موجود.", "\nAudit: Final file is missing."),
            JobAuditEntryStatus.DestinationChanged => L("\nالتدقيق: محتوى النهائي مختلف.", "\nAudit: Final content differs."),
            JobAuditEntryStatus.ReadFailed => L("\nالتدقيق: تعذّرت القراءة.", "\nAudit: Could not read the item."),
            _ => "",
        };
        string evidence = item.CheckedLength is long length && item.CheckedSha256 is { } sha
            ? L($"\nالحجم: {BatchSizeText.Format(length)}\nSHA-256: {sha}", $"\nSize: {BatchSizeText.Format(length)}\nSHA-256: {sha}") : "";
        return $"#{item.Number:N0} • {state}\n{item.SourcePath}\n→ {item.DestinationRelativePath}{observation}{evidence}";
    }

    private static string DescribeScopeDifference(SourceScopeDifference difference) => $"{difference.Change switch
    {
        SourceScopeChange.Added => L("إضافة", "Added"),
        SourceScopeChange.Missing => L("غائب عند التدقيق", "Missing at audit"),
        SourceScopeChange.TypeChanged => L("تغيّر النوع", "Type changed"),
        _ => L("لم يُرصد؛ الفحص غير مكتمل", "Not observed; inspection incomplete"),
    }}\n{difference.Path}";
}

internal static class BatchSizeText
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB"];

    internal static string Format(decimal bytes)
    {
        decimal value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {Units[unit]}";
    }
}
