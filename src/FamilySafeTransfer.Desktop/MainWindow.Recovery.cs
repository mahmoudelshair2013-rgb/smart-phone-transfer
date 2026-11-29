using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private bool _recoveryInProgress;

    private async void OnSavedJobsClicked(object sender, RoutedEventArgs e)
    {
#if FST_G2_LIVE_RECOVERY_LAB
        if (!CanRunG2LiveRecovery) return;
#endif
        if (_closed || _layoutAcceptanceActive || _transferInProgress || _dialogOpen || _deviceSwitchInProgress
            || _androidBrowseInProgress || _windowsBrowseInProgress) return;
        _transferInProgress = _recoveryInProgress = true;
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _transferCancellation = cancellation;
        CancellationToken token = cancellation.Token;
        IDisposable? lease = null;
        ReportButton.Visibility = Visibility.Collapsed;
        CancelTransferButton.Visibility = Visibility.Visible;
        SetJobProgress();
        UpdateActions();
        try
        {
            // Only the application's known journal; no arbitrary database/file picker or initialization.
            using SqliteTransferJournal journal = OpenOwnedJournal();
            ShowStatus(P("قراءة سجل المهام المحفوظة…", "Reading the saved job log…"), P("بيانات وصفية فقط؛ لم يبدأ فحص محتوى المصدر أو الوجهة.", "Metadata only. Source and destination contents have not been checked."));
            SavedJobCatalog catalog = await Task.Run(async () => await journal.ReadSavedJobCatalogAsync(SavedJobCatalog.MaximumPageSize, token), token);
            token.ThrowIfCancellationRequested();
            RecoveryCatalogDialog picker = new(RootGrid.XamlRoot, catalog);
#if FST_G2_LIVE_RECOVERY_LAB
            bool catalogOpened = false;
            picker.Opened += (_, _) => catalogOpened = true;
#endif
            ContentDialogResult selected = await ShowRecoveryDialogAsync(picker, token);
            if (selected != ContentDialogResult.Primary || picker.Selection is not { } reference)
            { ShowStatus(P("أُغلقت مراجعة السجل", "Saved job review closed"), P("لم يبدأ فحص المحتوى، ولا نسخ أو استئناف أو حذف.", "No content check, copy, resume or deletion was started.")); return; }
            ShowStatus(P("التحقق من تعريف المهمة المحفوظة…", "Checking the saved job definition…"), P("يُرفض تغير المخطط أو الخطة أو البصمات؛ لا إصلاح أو ترقية تلقائية.", "Changes to schema, plan or fingerprints will be refused; no automatic repair or upgrade."));
            SavedJobCandidate candidate = await Task.Run(async () => await journal.ReadSavedJobCandidateAsync(reference, token), token);
            token.ThrowIfCancellationRequested();
            SelectedUsbSession? session = _devices.CurrentSession;
            if (session is not null)
            {
                lease = await _devices.AcquireOperationLeaseAsync(token);
                session = _devices.CurrentSession ?? throw new DomainException("USB_SESSION_NOT_READY");
            }
            bool SessionCurrent() => !_closed && !token.IsCancellationRequested && session is not null && ReferenceEquals(_devices.CurrentSession, session);
            RecoveryReviewDialog review = new(RootGrid.XamlRoot, candidate, session?.Device, _currentWindowsPath ?? "",
                _currentAndroidPath.Canonical, BatchTransferCoordinator.CurrentPlanningCapabilities, SessionCurrent);
#if FST_G2_LIVE_RECOVERY_LAB
            RequireG2LabSelection(reference, candidate, session);
            bool reviewOpened = false;
            review.Opened += (_, _) => reviewOpened = true;
#endif
            ContentDialogResult choice = await ShowRecoveryDialogAsync(review, token);
            if (choice != ContentDialogResult.Primary || review.Approval is not { } approval)
            { ShowStatus(P("أُلغيت مراجعة النطاق", "Scope review canceled"), P("لم يبدأ فحص المحتوى، ولا نسخ أو استئناف أو حذف.", "No content check, copy, resume or deletion was started.")); return; }
            token.ThrowIfCancellationRequested();
            if (!SessionCurrent() || session is null) throw new DomainException("USB_SESSION_CHANGED_BEFORE_INSPECTION");
            SelectedUsbSession activeSession = session;
            SavedJobInspectionService service = new(journal,
                new ReconciliationProbeRouter(new WindowsReconciliationProbe(), new AndroidReconciliationProbe(activeSession.Transport)),
                new ReadOnlySourceScopeInspector(activeSession.Transport));
            ShowStatus(P("فحص المهمة للقراءة فقط…", "Inspecting the job (read only)…"), P("تُقرأ المسارات التي راجعتها وتُقارن بالسجل. لا نسبة تخمينية، ولا استئناف أو حذف.", "Reviewed paths are read and checked against the log. No guessed percentage, resume or deletion."));
            ReadOnlyReconciliationReport report = await Task.Run(async () => await service.InspectAsync(approval, activeSession.Device, token), token);
            token.ThrowIfCancellationRequested();
            if (!SessionCurrent()) throw new DomainException("USB_SESSION_CHANGED_DURING_INSPECTION");
            SavedJobObservationPresentation observations = await Task.Run(() => new SavedJobObservationPresentation(candidate, report), token);
            HideJobProgress();
            ShowStatus(P("انتهى جمع ملاحظات الفحص", "Inspection observations are ready"), P("هذه ليست شهادة اكتمال نسخ، ولا صلاحية استئناف أو حذف. راجع الملاحظات المعروضة.", "This is not proof that the copy completed, and does not authorize resume or deletion. Review the observations."));
            RecoveryObservationsDialog results = new(RootGrid.XamlRoot, observations);
#if FST_G2_LIVE_RECOVERY_LAB
            bool resultsOpened = false;
            results.Opened += (_, _) => resultsOpened = true;
#endif
            await ShowRecoveryDialogAsync(results, token);
#if FST_G2_LIVE_RECOVERY_LAB
            await CompleteG2LiveRecoveryAsync(activeSession, report, results, catalogOpened, reviewOpened, resultsOpened, token);
#endif
        }
        catch (OperationCanceledException)
        { ShowStatus(P("أُلغي فحص المهمة", "Job inspection canceled"), P("لم تُنفّذ كتابة أو استئناف أو حذف؛ الفحص الملغى لا يُعد مكتملًا.", "No write, resume or deletion took place. The canceled inspection is incomplete.")); }
        catch (TransferJournalException exception) when (exception.EvidenceCode.StartsWith("AUDIT_WITNESS_", StringComparison.Ordinal))
        {
            ShowStatus(P("لم تُعتمد نتيجة المهمة المحفوظة", "Saved job result not accepted"),
                exception.EvidenceCode == "AUDIT_WITNESS_UNSEALED_HISTORY"
                    ? P("النتيجة من إصدار لم يحفظ شاهدًا مستقلًا. لم تُرقَّ تلقائيًا، ولم تُعدّل أي ملفات.", "This version did not record an independent audit witness. No automatic upgrade or file changes were made.")
                    : P("تعذّر مطابقة السجل مع شاهده المحلي المستقل. قد يكون السجل أقدم أو متغيرًا. لم يُنفّذ إصلاح أو استئناف أو حذف.", "The log could not be matched to its independent local witness. The log may be older or changed. No repair, resume or deletion took place."), true);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
#if FST_G2_LIVE_RECOVERY_LAB
            ReportG2LiveRecoveryFailure(exception);
#endif
            ShowStatus(P("تعذر إكمال فحص المهمة", "Could not complete the job inspection"), P("السجل أو المخطط أو النطاق أو جلسة USB غير متوافق أو تغير أثناء الفحص. لم يُنفّذ إصلاح أو استئناف أو حذف.", "The log, schema, scope or USB session was incompatible or changed during inspection. No repair, resume or deletion took place."), true);
        }
        finally
        {
            lease?.Dispose(); _dialogOpen = false; _recoveryInProgress = _transferInProgress = false;
            _transferCancellation = null;
            if (!_closed)
            {
                HideJobProgress();
                CancelTransferButton.Visibility = Visibility.Collapsed;
                ReportButton.Visibility = _lastReport is null ? Visibility.Collapsed : Visibility.Visible;
                UpdateActions();
            }
        }
    }

    private async Task<ContentDialogResult> ShowRecoveryDialogAsync(ContentDialog dialog, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); if (_closed) throw new OperationCanceledException(token);
        _dialogOpen = true; UpdateActions();
        dialog.RequestedTheme = RootGrid.ActualTheme;
        dialog.Language = LanguageTag;
        dialog.FlowDirection = ReadingDirection;
        void OnThemeChanged(FrameworkElement sender, object args) => dialog.RequestedTheme = RootGrid.ActualTheme;
        RootGrid.ActualThemeChanged += OnThemeChanged;
        bool finished = false;
        void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args) { if (token.IsCancellationRequested) sender.Hide(); }
        dialog.Opened += OnOpened;
        using CancellationTokenRegistration registration = token.Register(() => DispatcherQueue.TryEnqueue(() => { if (!finished) dialog.Hide(); }));
        try { ContentDialogResult result = await dialog.ShowAsync(); token.ThrowIfCancellationRequested(); return result; }
        finally { finished = true; dialog.Opened -= OnOpened; RootGrid.ActualThemeChanged -= OnThemeChanged; _dialogOpen = false; if (!_closed) UpdateActions(); }
    }

    private static string OwnedApplicationStateDirectory() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartPhoneTransfer");
    private static string OwnedJobDirectory() => Path.Combine(OwnedApplicationStateDirectory(), "Jobs");
#if FST_G2_LIVE_RECOVERY_LAB
    private SqliteTransferJournal OpenOwnedJournal() => new(
        _g2Lab?.JournalDirectory ?? throw new InvalidOperationException("G2_LIVE_UI_EXACT_JOURNAL_REQUIRED"),
        requireIndependentAuditWitness: true);
#else
    private static SqliteTransferJournal OpenOwnedJournal() => new(OwnedJobDirectory(), requireIndependentAuditWitness: true);
#endif
}
