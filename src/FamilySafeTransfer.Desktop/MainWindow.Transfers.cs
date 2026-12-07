using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _transferCancellation;
    private BatchTransferReport? _lastReport;
    private string? _lastReportPath;

    private async void OnDownloadClicked(object sender, RoutedEventArgs e) => await StartCopyAsync(TransferDirection.AndroidToWindows);
    private async void OnUploadClicked(object sender, RoutedEventArgs e) => await StartCopyAsync(TransferDirection.WindowsToAndroid);
    private void OnCancelTransferClicked(object sender, RoutedEventArgs e) => _transferCancellation?.Cancel();

    private async Task StartCopyAsync(TransferDirection direction)
    {
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        if (UseFastMainWindowLab) { await RunFastMainWindowCopyAsync(direction); return; }
#endif
#if FST_G2_LIVE_RECOVERY_LAB
        if (UseG2LiveRecoveryLab) return;
#endif
        if (_devices.IsUsbIsolationBlocked || _layoutAcceptanceActive || _transferInProgress || _dialogOpen || _deviceSwitchInProgress || _androidBrowseInProgress
            || _windowsBrowseInProgress || _currentWindowsPath is not { } windowsRoot) return;
        CanonicalAndroidPath androidRoot = _currentAndroidPath;
        AndroidDirectoryEntry[] androidSelection = AndroidEntriesList.SelectedItems.OfType<AndroidBrowserItem>().Select(i => i.Entry).ToArray();
        string[] windowsSelection = WindowsEntriesList.SelectedItems.OfType<WindowsBrowserItem>().Select(i => i.FullPath).ToArray();
        if ((direction == TransferDirection.AndroidToWindows ? androidSelection.Length : windowsSelection.Length) == 0) return;
        _transferInProgress = true;
        _transferCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, _devices.UsbIsolationBlockedToken);
        CancellationToken token = _transferCancellation.Token;
        CancelTransferButton.Visibility = Visibility.Visible;
        ReportButton.Visibility = Visibility.Collapsed;
        ShowStatus(P("تجهيز مهمة النسخ…", "Preparing the copy job…"), P("التحقق من الهاتف ومسار المصدر.", "Checking the phone and source path."));
        SetJobProgress();
        UpdateActions();
        bool executed = false;
        try
        {
            SelectedUsbSession expected = _devices.CurrentSession ?? throw new InvalidOperationException("USB_SESSION_NOT_READY");
            if (!string.Equals(_displayedSerial, expected.Device.Serial, StringComparison.Ordinal))
                throw new DomainException("The displayed selection no longer belongs to the leased USB phone.");
            CopyModeOffer offer = CopyModeOffer.ForSelectedRead(direction, direction == TransferDirection.AndroidToWindows
                && CanOfferSelectedFastRead(expected, windowsRoot, androidSelection));
            if (offer.CanSelectLengthOnly)
            {
                VerificationPolicy? choice = await ChooseSelectedCopyModeAsync(offer, token);
                if (choice is null)
                {
                    ShowStatus(P("أُلغيت المراجعة", "Review canceled"), P("لم يبدأ النسخ.", "Copying did not start."));
                    return;
                }
                if (choice == VerificationPolicy.ExplicitSizeOnlyUnverified)
                {
                    await RunSelectedFastCopyAsync(offer, expected, androidRoot, windowsRoot, androidSelection,
                        () => { _lastReport = null; _lastReportPath = null; _lastSelectedFastCopy = null; executed = true; }, token);
                    return;
                }
            }
            using IDisposable lease = await _devices.AcquireOperationLeaseAsync(token);
            SelectedUsbSession session = _devices.CurrentSession ?? throw new InvalidOperationException("USB_SESSION_NOT_READY");
            if (!ReferenceEquals(expected, session) || !string.Equals(_displayedSerial, session.Device.Serial, StringComparison.Ordinal))
                throw new DomainException("The displayed selection no longer belongs to the leased USB phone.");
            using IDisposable? heldDestination = direction == TransferDirection.AndroidToWindows
                ? await Task.Run(() => WindowsTransferDestinationScope.Hold(windowsRoot, _devices.BlockUsbForUnconfirmedDestination), token) : null;
            string dataRoot = OwnedJobDirectory();
            string applicationState = OwnedApplicationStateDirectory();
            if (direction == TransferDirection.WindowsToAndroid)
            {
                string[] runtimeState = [applicationState, Path.Combine(Path.GetTempPath(), "SmartPhoneTransfer"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android")];
                if (await Task.Run(() => windowsSelection.Any(source => runtimeState.Any(state =>
                    string.Equals(Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar), state.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                    || state.StartsWith(Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFullPath(source).StartsWith(state.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))), token))
                    throw new DomainException("SOURCE_CONTAINS_APPLICATION_STATE");
            }
            await Task.Run(() => Directory.CreateDirectory(dataRoot), token);
            using SqliteTransferJournal journal = OpenOwnedJournal();
            BatchTransferCoordinator coordinator = new(session.Transport, session.Transport,
                new WindowsStageAllocator(_devices.BlockUsbForUnconfirmedDestination), new WindowsFileEvidenceReader(),
                new WindowsSafeCommitService(_devices.BlockUsbForUnconfirmedDestination), journal);
            using CoalescedTransferProgress progress = new(DispatcherQueue, PresentTransferProgress);
            ShowStatus(P("جرد الاختيار والتحقق من المصدر…", "Listing and checking the selection…"), P("لا تُكتب ملفات الاختيار أثناء إعداد الخطة. يمكنك الإلغاء في أي وقت.", "No selected files are written while the plan is prepared. You can cancel at any time."));
            SetJobProgress();
            BatchTransferPlan batch = await Task.Run(async () => await coordinator.PlanAsync(direction, session.Device,
                androidRoot, windowsRoot, androidSelection, windowsSelection, progress, token), token);
            offer.RequireApprovedPlan(offer.Default, batch.Plan);
            token.ThrowIfCancellationRequested();
            if (direction == TransferDirection.AndroidToWindows && await Task.Run(() => batch.Plan.Entries.Any(entry =>
            {
                token.ThrowIfCancellationRequested();
                string mapped = Path.GetFullPath(Path.Combine(batch.Plan.Destination.Root, entry.DestinationRelativePath.Value));
                return string.Equals(mapped, applicationState, StringComparison.OrdinalIgnoreCase)
                    || mapped.StartsWith(applicationState + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }), token))
                throw new DomainException("DESTINATION_CONTAINS_APPLICATION_STATE");
            BatchTransferPlan? approved = await ReviewCopyPlanAsync(coordinator, batch, progress, token);
            if (approved is null) { ShowStatus(P("أُلغيت الخطة", "Plan canceled"), P("لم تبدأ عملية النسخ.", "Copying did not start.")); return; }
            batch = approved;
            offer.RequireApprovedPlan(offer.Default, batch.Plan);
            token.ThrowIfCancellationRequested();
            // A newly approved attempt must not display the previous attempt's report on an early failure.
            _lastReport = null;
            _lastReportPath = null;
            _lastSelectedFastCopy = null;
            executed = true;
            BatchTransferResult result = await Task.Run(async () => await coordinator.ExecuteAsync(batch, progress, token), CancellationToken.None);
            progress.Dispose();
            _devices.UsbIsolationBlockedToken.ThrowIfCancellationRequested();
            BatchTransferReport report = result.Report ?? throw new InvalidOperationException("BATCH_REPORT_MISSING");
            _lastReport = report;
            _lastReportPath = null;
            try
            {
                _lastReportPath = await Task.Run(async () => await LocalBatchReportWriter.WriteNewAsync(dataRoot, report));
            }
            catch (Exception exception) when (IsExpected(exception)) { /* The same results remain available in memory. */ }
            if (_closed) return;
            _devices.UsbIsolationBlockedToken.ThrowIfCancellationRequested();
            ReportButton.Visibility = Visibility.Visible;
            bool success = report.Outcome == JobOutcome.Verified;
            if (success) SetJobProgress(100, verified: true);
            else HideJobProgress();
            UiPhrase detail = BatchReportDialog.NamedProbeStopPhrase(report) ?? BatchReportDialog.FileSummaryPhrase(report.Counts);
            if (_lastReportPath is null) detail += P(" • تعذّر حفظ التقرير؛ النتائج متاحة من زر التقرير.", " • Could not save the report. Results are available from Report.");
            ShowStatus(BatchReportDialog.OutcomeTitlePhrase(report.Outcome), detail, !success || _lastReportPath is null);
        }
        catch (Exception exception) when (_devices.IsUsbIsolationBlocked
            && (exception is OperationCanceledException || IsExpected(exception)))
        {
            HideJobProgress();
            if (!_closed) ShowUsbDiscoveryFailure(FamilySafeTransfer.Adb.AdbUsbIsolationBarrier.EvidenceCode);
        }
        catch (OperationCanceledException)
        {
            ShowStatus(executed ? P("أُلغيت المهمة", "Job canceled") : P("أُلغيت المراجعة", "Review canceled"),
                executed ? BatchReportDialog.CopyCanceledPhrase
                         : P("لم يبدأ نسخ ملفات الاختيار.", "Copying the selected files did not start."));
        }
        catch (Exception exception) when (IsExpected(exception) || exception is InvalidDataException)
        {
            HideJobProgress();
            ShowStatus(P("تعذر إكمال المهمة", "Could not complete the job"), exception is DomainException && exception.Message == "SOURCE_CONTAINS_APPLICATION_STATE"
                ? P("الاختيار يحتوي مجلدات حالة التطبيق أو ADB التي تتغير أثناء التشغيل. اختر مجلدات ملفاتك مباشرة للمحافظة على المصدر دون كتابة داخله.", "The selection includes app or ADB state folders that change during use. Select your own folders directly to keep the source read-only.")
                : exception is DomainException { Message: "CONFLICT_REVIEW_LIMIT" }
                ? P("المراجعة تسمح باختيار 256 تعارضًا في المهمة الواحدة. اختر دفعة أصغر، أو ابدأ النسخ بدون إعادة تسمية. لم تُنسخ ملفات في هذه المحاولة.", "The review allows up to 256 name conflicts per job. Choose a smaller batch, or continue without renaming. No files were copied in this attempt.")
                : exception is DomainException { Message: "CONFLICT_ALTERNATE_NAME_UNAVAILABLE" }
                ? P("لم نجد اسمًا بديلًا متاحًا لأحد الملفات. راجع أسماء الوجهة أو اختر دفعة أخرى. لم تُنسخ ملفات في هذه المحاولة.", "No alternate name was available for one of the files. Review the destination names or choose another batch. No files were copied in this attempt.")
                : exception is DomainException
                ? P("الاختيار يحتوي اسمًا أو مسارًا أو قدرة غير مدعومة بأمان. راجع العناصر واختر نطاقًا صالحًا.", "The selection contains a name, path or capability that is not supported safely. Review the items and choose a supported location.")
                : P("تحقق من الاتصال والصلاحيات والمساحة. حُفظت الأصول والملفات المكتملة؛ لم تُستبدل ملفات موجودة.", "Check the connection, permissions and free space. Originals and completed files were kept; no existing files were replaced."), true);
        }
        finally
        {
            _transferInProgress = false;
            FooterFileSlot.Height = new GridLength(0);
            HideFileProgress();
            if (!executed || (_lastReport?.Outcome != JobOutcome.Verified && _lastSelectedFastCopy is null)) HideJobProgress();
            if (_lastReport is not null || _lastSelectedFastCopy is not null) ReportButton.Visibility = Visibility.Visible;
            CancelTransferButton.Visibility = Visibility.Collapsed;
            _transferCancellation.Dispose(); _transferCancellation = null;
            UpdateActions();
            if (executed && !_closed && !_devices.IsUsbIsolationBlocked)
            {
                if (_currentWindowsPath is not null) await LoadWindowsDirectoryAsync(_currentWindowsPath);
                await LoadAndroidDirectoryAsync(_currentAndroidPath);
            }
        }
    }

    private void PresentTransferProgress(BatchTransferProgress progress)
    {
        if (_closed || !_transferInProgress) return;
        OperationStageText.Text = progress.Phase switch
        {
            "Inventory" => L($"جرد وتحقق المصدر • {progress.CompletedFiles:N0} ملف مكتشف", $"Listing and checking the source • {progress.CompletedFiles:N0} files found"),
            "ReviewConflicts" => L($"مراجعة أسماء الوجهة • {progress.CompletedFiles:N0}/{progress.TotalFiles:N0}", $"Reviewing destination names • {progress.CompletedFiles:N0}/{progress.TotalFiles:N0}"),
            "PrepareDirectories" => L("تهيئة المجلدات في الوجهة", "Preparing destination folders"),
            "VerifySource" => L("التحقق من المصدر قبل النسخ", "Checking the source before copying"),
            "Transfer" => L("نسخ الملف إلى نسخة مؤقتة", "Copying to a staged file"),
            "VerifyStage" => L("مقارنة SHA-256 للنسخة المؤقتة والمصدر", "Checking the staged copy against the source (SHA-256)"),
#if FST_FAST_COPY_MAIN_WINDOW_LAB
            "FastLengthCheck" => L("فحص الطول والاتصال قبل النشر — بدون SHA-256", "Checking length and connection before publishing — no SHA-256"),
            "FastFinalReview" => L("مراجعة أسماء الملفات ونتائج فحص الطول", "Reviewing file names and length-check results"),
#endif
            "FinalAudit" => L("انتهت معالجة النسخ — جارٍ التدقيق النهائي", "Copy processing finished — final audit in progress"),
            "AuditScope" => L("التدقيق النهائي — مراجعة نطاق المصدر", "Final audit — checking source scope"),
            "SealAudit" => L("حفظ الدليل النهائي للمهمة محليًا", "Saving the final job evidence locally"),
            "Completed" => L("اكتمل التحقق النهائي", "Final verification complete"),
            _ => L("مراجعة نتائج المهمة", "Reviewing job results"),
        };
        ToolTipService.SetToolTip(OperationStageText, OperationStageText.Text);
        string phase = progress.Phase;
        string file = Path.GetFileName(progress.CurrentPath);
        bool audit = phase == "FinalAudit";
        bool copy = phase is "PrepareDirectories" or "VerifySource" or "Transfer" or "VerifyStage";
        string detail = audit
            ? L($"تمت مراجعة {progress.CompletedFiles:N0} من {progress.TotalFiles:N0} عنصر في التدقيق النهائي.", $"Final audit: {progress.CompletedFiles:N0} of {progress.TotalFiles:N0} items checked.")
            : copy && progress.PlannedEntries is int entries
                ? L($"عولج {progress.HandledEntries:N0} من {entries:N0} عنصر في مرحلة النسخ.", $"Copy phase: {progress.HandledEntries:N0} of {entries:N0} items processed.")
                : "";
        if (copy && progress.Payload is { } measuredPayload)
        {
            string size = LeftToRightText(BatchSizeText.Format(measuredPayload.ObservedPayloadBytes));
            string payloadText = L($"حمولة نسخ مقاسة: {size}", $"Measured copy payload: {size}");
            detail = detail.Length == 0 ? payloadText : detail + " · " + payloadText;
        }
        if (progress.JobPercentage is double job && double.IsFinite(job))
        {
            string overall = L($"المهمة: {PercentageText(Math.Clamp(job, 0, 99))}", $"Job: {PercentageText(Math.Clamp(job, 0, 99))}");
            detail = detail.Length == 0 ? overall : detail + " · " + overall;
        }
        OperationDetailText.Text = detail;
        ToolTipService.SetToolTip(OperationProgressBar, detail);
        ToolTipService.SetToolTip(OperationDetailText, progress.Payload is { } payload
            ? detail + "\n" + BatchReportDialog.PayloadSummary(payload) : detail);
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        if (_fastMainLengthOnlyActive) SetJobProgress(activityOnly: true);
        else
#endif
        if (audit)
            SetJobProgress(PhasePercentage(progress.CompletedFiles, progress.TotalFiles), phaseLabel: L("التدقيق", "Audit"));
        else if (copy)
            SetJobProgress(PhasePercentage(progress.HandledEntries, progress.PlannedEntries), phaseLabel: L("النسخ", "Copy"));
        else
            SetJobProgress(activityOnly: true, phaseLabel: phase is "AuditScope" or "SealAudit" ? L("التدقيق", "Audit") : null);

        bool copyingFile = phase == "Transfer";
        bool showingFile = !string.IsNullOrEmpty(file) && phase is "Transfer" or "VerifySource" or "VerifyStage" or "FinalAudit";
        if (!showingFile) { HideFileProgress(); return; }
        double? measuredFile = copyingFile && progress.Percentage is double percent && double.IsFinite(percent)
            ? Math.Clamp(percent, 0, 100) : null;
        FileProgressRow.Visibility = Visibility.Visible;
        string isolatedName = "\u2068" + file + "\u2069";
        string fileLine = copyingFile ? L($"جارٍ نسخ: {isolatedName}", $"Copying: {isolatedName}")
            : L($"جارٍ التحقق من: {isolatedName}", $"Checking: {isolatedName}");
        if (measuredFile is double filePercentage)
            fileLine += $" · {LeftToRightText($"{(int)filePercentage}%")}";
        if (copyingFile && progress.CurrentStagedBytes is long staged && progress.CurrentFilePlannedBytes is long total)
            fileLine += $" · {LeftToRightText($"{BatchSizeText.Format(staged)} / {BatchSizeText.Format(total)}")}";
        if (copyingFile && progress.CurrentFileRate is { } rate)
        {
            string speed = LeftToRightText($"{BatchSizeText.Format((decimal)rate.BytesPerSecond)}/s");
            fileLine += L($" · {speed} · متبقي للملف ≈ {FormatRemaining(rate.EstimatedRemaining)}",
                $" · {speed} · File time left ≈ {FormatRemaining(rate.EstimatedRemaining)}");
        }
        FileProgressNameText.Text = fileLine;
        ToolTipService.SetToolTip(FileProgressNameText, fileLine);
    }

    // Isolate Latin unit labels and numeric ranges embedded in the Arabic progress sentence.
    private static string LeftToRightText(string value) => "\u2066" + value + "\u2069";

    private static double? PhasePercentage(long processed, long? count) =>
        count is > 0 && processed >= 0 && processed <= count ? processed * 100d / count.Value : null;

    private static string PercentageText(double percentage) => $"{(int)percentage}%";

    private void SetJobProgress(double? percentage = null, bool verified = false, bool activityOnly = false, string? phaseLabel = null,
        bool lengthOnlyCompleted = false)
    {
        double? measured = verified || lengthOnlyCompleted ? 100 : percentage is double value && double.IsFinite(value)
            ? Math.Clamp(value, 0, 99) : null;
        OperationMeterRow.Height = new GridLength(20);
        FooterFileSlot.Height = _transferInProgress && !_recoveryInProgress ? new GridLength(20) : new GridLength(0);
        OperationMeter.Visibility = Visibility.Visible;
        OperationProgressBar.Visibility = Visibility.Visible;
        OperationProgressBar.IsIndeterminate = !measured.HasValue;
        OperationProgressBar.Value = measured ?? 0;
        OperationPercentageText.Text = measured is double percent
            ? $"{phaseLabel ?? L("المهمة", "Job")}: {PercentageText(percent)}"
            : phaseLabel ?? (activityOnly ? L("العملية جارية", "In progress") : L("لم تُحسب النسبة بعد", "Progress not calculated yet"));
    }

    private void HideJobProgress()
    {
        OperationMeter.Visibility = OperationProgressBar.Visibility = Visibility.Collapsed;
        OperationMeterRow.MinHeight = 0;
        OperationMeterRow.Height = new GridLength(0);
        FooterFileSlot.Height = new GridLength(0);
        OperationProgressBar.IsIndeterminate = false;
        OperationProgressBar.Value = 0;
        OperationPercentageText.Text = "";
    }

    private static string FormatRemaining(TimeSpan remaining) => remaining.TotalHours >= 1
        ? L($"{Math.Ceiling(remaining.TotalHours):N0} س", $"{Math.Ceiling(remaining.TotalHours):N0} hr") : remaining.TotalMinutes >= 1
        ? L($"{Math.Ceiling(remaining.TotalMinutes):N0} د", $"{Math.Ceiling(remaining.TotalMinutes):N0} min") : L($"{Math.Ceiling(remaining.TotalSeconds):N0} ث", $"{Math.Ceiling(remaining.TotalSeconds):N0} s");

    private void HideFileProgress()
    {
        FileProgressRow.Visibility = Visibility.Collapsed;
        FileProgressNameText.Text = "";
        ToolTipService.SetToolTip(FileProgressNameText, null);
    }

    private async void OnReportClicked(object sender, RoutedEventArgs e)
    {
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        if (UseFastMainWindowLab) { await OpenFastMainWindowReportAsync(); return; }
#endif
        if (_closed || _transferInProgress || _dialogOpen) return;
        try
        {
            if (_lastSelectedFastCopy is { } fast)
                await ShowRecoveryDialogAsync(CreateSelectedFastReportDialog(fast), _lifetimeCancellation.Token);
            else if (_lastReport is { } report)
                await ShowRecoveryDialogAsync(new BatchReportDialog(RootGrid.XamlRoot, report, _lastReportPath), _lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (_closed) { }
    }

}
