#if FST_FAST_COPY_MAIN_WINDOW_LAB
using System.Security.Cryptography;
using System.Text.Json;
using FamilySafeTransfer.Adb;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private static bool UseFastMainWindowLab => true;
    private string? _fastMainRoot;
    private bool _fastMainInitialized;
    private bool _fastMainLive;
    private bool _fastMainUsbUsed;
    private bool _fastMainLengthOnlyActive;
    private FastMainScript? _fastMainScript;
    private FastDownloadLabReport? _fastMainReport;
    private FastMainRun? _fastMainRun;

    private enum FastMainMode { Strict, Fast }
    private sealed record FastMainScript(FastMainMode? Mode, bool KeepBoth);
    private sealed record FastMainRun(string Destination, int Renamed, int Conflicts, int ProgressEvents, int MatchedUsbOutputs,
        int? SourceContentReads = null, int? StrictPayloads = null, int? FastPayloads = null);

    private async Task InitializeFastMainWindowLabAsync()
    {
        if (_fastMainInitialized) return;
        _fastMainInitialized = true;
        _layoutAcceptanceActive = true;
        Title = "Smart phone transfer — Preview";
        SetLocalizedLabel(BrandTitle, P("معاينة المسارين", "Two-mode preview"));
        string[] args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        bool visualTest = args.SequenceEqual(["--self-test-fast-main-preview"]);
        bool selfTest = visualTest || args.SequenceEqual(["--self-test-fast-main"]);
        _fastMainLive = args.SequenceEqual(["--fast-main-approved-usb"]);
        try
        {
            _fastMainRoot = RequireFastMainRoot();
            if (args.Length != 0 && !selfTest && !_fastMainLive) throw new IOException("FAST_MAIN_LAUNCH_NOT_ALLOWED");
            SetLocalizedLabel(DeviceSummaryTitle, _fastMainLive
                ? P("هاتف الاختبار فقط — لا اكتشاف قبل الموافقة", "Test phone only — no discovery before approval")
                : P("معاينة المسارين • ملفات تجريبية", "Two-mode preview • synthetic files"));
            SetLocalizedLabel(DeviceSummarySubtitle, P("إلى الكمبيوتر فقط. لا تصفّح شخصي أو رفع أو حذف.",
                "To this PC only. No personal browsing, uploads or deletion."));
            AndroidPathTextBox.Text = _fastMainLive ? G4FastMainWindowFixture.Root.Canonical : FastCopySyntheticSource.Root.Canonical;
            WindowsDestinationTextBox.Text = _fastMainRoot;
            SetLocalizedLabel(AndroidEmptyTitle, P("ثلاثة ملفات اختبار فقط", "Three test files only"));
            SetLocalizedLabel(AndroidEmptyDetail, P("اضغط «مراجعة النسخ إلى الكمبيوتر» لاختيار المسار.", "Select Review copy to PC to choose a mode."));
            SetLocalizedLabel(WindowsEmptyTitle, P("وجهة خاصة بكل محاولة", "A separate destination for each run"));
            SetLocalizedLabel(WindowsEmptyDetail, P("النتائج تظهر هنا بعد النسخ، داخل مجلد اختبار جديد.", "Results appear here after the copy, in a new test folder."));
            ShowStatus(P("جاهز لاختبار المسارين", "Ready to try both modes"),
                P("التحقق الكامل هو الافتراضي. النسخ السريع اختيار صريح.", "Full verification is the default. Fast copy is an explicit choice."));
            if (!_fastMainLive) InitializeSyntheticPreview();
            UpdateFastMainWindowActions();
            if (selfTest) await RunFastMainSelfTestAsync(_fastMainRoot, visualTest);
        }
        catch (Exception exception) when (IsExpected(exception) || exception is OperationCanceledException)
        {
            if (selfTest && _fastMainRoot is not null)
                await WriteFastMainJsonAsync(Path.Combine(_fastMainRoot, "failure.json"), new { Status = "FAIL", Type = exception.GetType().Name,
                    Code = exception.Message.StartsWith("FAST_MAIN_", StringComparison.Ordinal) ? exception.Message : "FAST_MAIN_FAILURE", exception.HResult });
            _fastMainRoot = null;
            if (selfTest) { Environment.ExitCode = 1; Close(); }
            else { ShowStatus("مسار المختبر غير صالح", "افتح أداة القبول من مكانها داخل المشروع.", true); UpdateFastMainWindowActions(); }
        }
    }

    private void UpdateFastMainWindowActions()
    {
        if (DownloadButton is null) return;
        bool idle = !_closed && !_transferInProgress && !_dialogOpen;
        bool synthetic = !_fastMainLive && _fastMainRoot is not null;
        DownloadButton.IsEnabled = idle && _fastMainRoot is not null
            && (_fastMainLive ? !_fastMainUsbUsed : AndroidEntriesList.SelectedItems.Count > 0);
        LanguageToggleButton.IsEnabled = idle && !_fastMainLive && _fastMainRoot is not null;
        UploadButton.IsEnabled = DeviceSelector.IsEnabled = false;
        ChooseAndroidFolderButton.IsEnabled = ChooseWindowsFolderButton.IsEnabled = idle && synthetic;
        AndroidDirectoryRefreshButton.IsEnabled = WindowsDirectoryRefreshButton.IsEnabled = false;
        AndroidUpButton.IsEnabled = WindowsUpButton.IsEnabled = false;
        AndroidSearchBox.IsEnabled = WindowsSearchBox.IsEnabled = false;
        AndroidEntriesList.IsEnabled = WindowsEntriesList.IsEnabled = idle && synthetic;
        UpdateSelectionActions(idle && synthetic);
        SavedJobsButton.IsEnabled = ReportHistoryButton.IsEnabled = false;
        SavedJobsButton.Visibility = ReportHistoryButton.Visibility = Visibility.Collapsed;
        ReportButton.IsEnabled = idle;
        ReportButton.Visibility = _lastReport is not null || _fastMainReport is not null ? Visibility.Visible : Visibility.Collapsed;
        CancelTransferButton.Visibility = _transferInProgress ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RunFastMainWindowCopyAsync(TransferDirection direction)
    {
        if (_closed || _transferInProgress || _dialogOpen || direction != TransferDirection.AndroidToWindows
            || _fastMainRoot is not { } root || (_fastMainLive && _fastMainUsbUsed)) return;
        AndroidDirectoryEntry[]? previewSelection = _fastMainLive ? null
            : AndroidEntriesList.SelectedItems.OfType<AndroidBrowserItem>().Select(item => item.Entry).ToArray();
        if (previewSelection is { Length: 0 }) return;
        _transferInProgress = true;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _transferCancellation = attempt;
        CancellationToken token = attempt.Token;
        bool usedLive = false;
        bool success = false;
        UpdateFastMainWindowActions();
        try
        {
            CopyModeOffer offer = CopyModeOffer.ScopedLab(direction, admittedDestination: true);
            FastMainMode? selection = await ShowFastMainModeAsync(offer, token);
            if (selection is not { } mode)
            {
                ShowStatus(P("أُلغيت الخطة", "Plan canceled"), P("لم يبدأ النسخ أو الاتصال بالهاتف.", "No copy or phone connection started."));
                return;
            }
            _fastMainLengthOnlyActive = mode == FastMainMode.Fast;
            _fastMainRun = null; _fastMainReport = null; _lastReport = null; _lastReportPath = null;
            UpdateFastMainWindowActions();
            SetJobProgress(activityOnly: _fastMainLengthOnlyActive);
            string folder = MakeFastMainChild(root, "copy-" + Guid.NewGuid().ToString("N"));
            if (_fastMainLive)
            {
                usedLive = _fastMainUsbUsed = true;
                ShowStatus(P("فحص هاتف الاختبار", "Checking the test phone"), P("تُقرأ ملفات الاختبار المثبّتة فقط.", "Only the pinned test files are read."));
                await Task.Run(() => _devices.StartAsync(token), token);
                using IDisposable lease = await _devices.AcquireOperationLeaseAsync(token);
                SelectedUsbSession session = _devices.CurrentSession ?? throw new IOException("FAST_MAIN_NO_USB_SESSION");
                IFastDownloadExecutionSource fast = _devices.OpenFastMainWindowSource(session);
                IAndroidTransport strict = G4FastMainWindowFixture.RestrictStrictSource(session.Transport, session.Device);
                await G4FastMainWindowFixture.RequireExactSourceAsync(strict, session.Device, token);
                _fastMainRun = await ExecuteFastMainJobAsync(mode, offer, folder, strict, fast, session.Device, G4FastMainWindowFixture.Root,
                    G4FastMainWindowFixture.Selection, live: true, token);
                await G4FastMainWindowFixture.RequireExactSourceAsync(strict, session.Device, token);
                if (_fastMainRun is { } observed)
                    await WriteFastMainJsonAsync(Path.Combine(folder, "usb-result.json"), new
                    {
                        Outcome = _lastReport?.Outcome.ToString() ?? _fastMainReport?.Outcome.ToString(),
                        Mode = mode.ToString(), SourceBeforeAndAfter = true, PhoneWrites = 0, ScopeFiles = 3,
                        observed.MatchedUsbOutputs, observed.Renamed, observed.Conflicts,
                        Acceptance = "Scoped MainWindow workflow, not a release or speed result",
                    });
            }
            else
            {
                var source = new FastCopySyntheticSource();
                AndroidDirectoryEntry[] selected = previewSelection ?? throw new IOException("FAST_MAIN_PREVIEW_SELECTION_REQUIRED");
                if (selected.Any(entry => !source.Selection().Contains(entry)))
                    throw new IOException("FAST_MAIN_PREVIEW_SELECTION_OUTSIDE_FIXTURE");
                _fastMainRun = await ExecuteFastMainJobAsync(mode, offer, folder, source, source, FastCopySyntheticSource.Device,
                    FastCopySyntheticSource.Root, selected, live: false, token);
                if (_fastMainRun is { } observed) _fastMainRun = observed with
                { SourceContentReads = source.ContentReads, StrictPayloads = source.StrictPayloads, FastPayloads = source.FastPayloads };
            }
            if (_closed || _fastMainRun is null) return;
            if (!_fastMainLive) await PresentSyntheticPreviewOutputAsync(_fastMainRun.Destination);
            if (_closed) return;
            success = _lastReport?.Outcome == JobOutcome.Verified || FastMainCompleted(_fastMainReport);
            if (_lastReport is { } strictReport)
                ShowStatus(BatchReportDialog.OutcomeTitlePhrase(strictReport.Outcome), BatchReportDialog.FileSummaryPhrase(strictReport.Counts), !success);
            else if (_fastMainReport is { } fastReport)
                ShowStatus(FastPreviewOutcome(fastReport.Outcome), FastMainSummary(fastReport), !success);
        }
        catch (OperationCanceledException)
        {
            if (!_closed) ShowStatus(P("أُلغي الاختبار", "Preview canceled"),
                P("لا استئناف تلقائي ولا استبدال للملفات.", "No automatic resuming or file replacement."));
        }
        catch (Exception exception) when (IsExpected(exception) || exception is InvalidDataException)
        {
            _lastReport = null; _lastReportPath = null; _fastMainReport = null;
            if (_fastMainScript is not null) throw;
            if (!_closed) ShowStatus(P("لم يُعتمد اختبار النسخ", "The copy preview could not be confirmed"),
                P("راجع نطاق الاختبار. لم يُبدّل البرنامج المسار ولم يستبدل الملفات.", "Review the test scope. The app did not switch modes or replace files."), true);
        }
        finally
        {
            if (usedLive) await _devices.DisposeAsync();
            _fastMainLengthOnlyActive = false;
            _transferCancellation = null; _transferInProgress = false;
            if (!_closed)
            {
                if (_lastReport?.Outcome == JobOutcome.Verified) SetJobProgress(100, verified: true);
                else HideJobProgress();
                HideFileProgress(); UpdateFastMainWindowActions();
            }
        }
    }

    private async Task<FastMainMode?> ShowFastMainModeAsync(CopyModeOffer offer, CancellationToken token)
    {
        var (dialog, full, quick) = CreateFastMainModeDialog(offer);
        if (_fastMainScript is { } script)
        {
            if (full.IsChecked != true || quick.IsChecked == true) throw new IOException("FAST_MAIN_STRICT_NOT_DEFAULT");
            await ExerciseFastMainDialogAsync(dialog, () => { if (script.Mode == FastMainMode.Fast) quick.IsChecked = true; }, token);
            if (script.Mode is null) return null;
        }
        else if (await ShowRecoveryDialogAsync(dialog, token) != ContentDialogResult.Primary) return null;
        return ConfirmCopyMode(offer, full.IsChecked == true, quick.IsChecked == true) switch
        {
            VerificationPolicy.StrictSha256 => FastMainMode.Strict,
            VerificationPolicy.ExplicitSizeOnlyUnverified => FastMainMode.Fast,
            _ => throw new DomainException("COPY_OFFER_MODE_NOT_AVAILABLE"),
        };
    }

    private async Task<FastMainRun?> ExecuteFastMainJobAsync(FastMainMode mode, CopyModeOffer offer, string parent, IAndroidTransport strict, IFastDownloadExecutionSource fast,
        DeviceIdentity device, CanonicalAndroidPath root, IReadOnlyList<AndroidDirectoryEntry> selection, bool live, CancellationToken token)
    {
        string destination = MakeFastMainChild(parent, "destination");
        string evidence = MakeFastMainChild(parent, "evidence");
        string name = live ? "many-001.bin" : FastCopySyntheticSource.DifferentName;
        await WriteFastMainBytesAsync(Path.Combine(destination, name), FastCopySyntheticSource.OldConflict, token);
        if (!live) await WriteFastMainBytesAsync(Path.Combine(destination, FastCopySyntheticSource.EqualName), FastCopySyntheticSource.Existing, token);
        using var journal = new SqliteTransferJournal(MakeFastMainChild(parent, "strict-jobs"), requireIndependentAuditWitness: true);
        using var progress = new CoalescedTransferProgress(DispatcherQueue, PresentTransferProgress);
        var source = mode == FastMainMode.Fast ? fast : strict;
        BatchTransferCoordinator engine = new(source, new FastMainNoAndroidDestination(), new WindowsStageAllocator(),
            new WindowsFileEvidenceReader(), new WindowsSafeCommitService(), journal);
        int renamed, conflicts, events = 0;
        if (mode == FastMainMode.Strict)
        {
            var draft = await Task.Run(async () => await engine.PlanAsync(TransferDirection.AndroidToWindows, device, root, destination, selection, [], progress, token), token);
            var review = await Task.Run(async () => await engine.ReviewFileConflictsAsync(draft, progress, token), token);
            int[]? chosen = await ReviewFastMainNamesAsync(review.Conflicts, mode, token);
            if (chosen is null) { ShowStatus(P("أُلغيت الخطة", "Plan canceled"), P("لم يبدأ النسخ.", "Copying did not start.")); return null; }
            renamed = chosen.Length; conflicts = review.Conflicts.Count;
            var approved = BatchTransferCoordinator.WithKeepBothChoices(review, chosen);
            offer.RequireApprovedPlan(VerificationPolicy.StrictSha256, approved.Plan);
            var report = await Task.Run(async () => await engine.ExecuteAsync(approved, progress, token), CancellationToken.None);
            _lastReport = report.Report ?? throw new IOException("FAST_MAIN_STRICT_REPORT_MISSING");
            _lastReportPath = await LocalBatchReportWriter.WriteNewAsync(evidence, _lastReport, CancellationToken.None);
        }
        else
        {
            var draft = await Task.Run(async () => await engine.ObserveFastDownloadPlanAsync(device, root, destination, selection, token), token);
            var review = await Task.Run(async () => await engine.ReviewFastNamesLabAsync(draft, token), token);
            int[]? chosen = await ReviewFastMainNamesAsync(review.Conflicts, mode, token);
            if (chosen is null) { ShowStatus(P("أُلغيت الخطة", "Plan canceled"), P("لم يبدأ النسخ.", "Copying did not start.")); return null; }
            renamed = chosen.Length; conflicts = review.Conflicts.Count;
            var approved = BatchTransferCoordinator.WithFastKeepBothChoicesLab(review, chosen);
            offer.RequireApprovedPlan(VerificationPolicy.ExplicitSizeOnlyUnverified, approved.Plan);
            var adapter = new FastMainInlineProgress(sample =>
            {
                if (sample is { Phase: FastDownloadLabPhase.Copying, StagedBytes: > 0 }) events++;
                progress.Report(new(sample.Phase switch { FastDownloadLabPhase.Copying => "Transfer", FastDownloadLabPhase.Checking => "FastLengthCheck", _ => "FastFinalReview" },
                    sample.HandledFiles, sample.PlannedFiles, sample.CurrentFile ?? "", sample is { PlannedBytes: > 0, StagedBytes: long written }
                        ? 100.0 * written / sample.PlannedBytes.Value : null)
                { PlannedEntries = sample.PlannedFiles, HandledEntries = sample.HandledFiles, CurrentStagedBytes = sample.StagedBytes, CurrentFilePlannedBytes = sample.PlannedBytes });
            });
            _fastMainReport = await Task.Run(async () => await WindowsFastDownloadLab.ExecuteReportedLabAsync(approved, fast, evidence,
                FastDownloadCollisionChoice.SkipWithoutComparing, adapter, token), CancellationToken.None);
            await WriteFastMainJsonAsync(Path.Combine(evidence, "fast-result.json"), _fastMainReport);
        }
        int matched = live ? await ReconcileFastMainUsbOutputsAsync(destination, token) : 0;
        return new(destination, renamed, conflicts, events, matched);
    }

    private async Task<int[]?> ReviewFastMainNamesAsync(IReadOnlyList<BatchFileConflict> conflicts, FastMainMode mode, CancellationToken token)
    {
        if (conflicts.Count == 0) return [];
        var dialog = new ConflictReviewDialog(RootGrid.XamlRoot, conflicts, [],
            mode == FastMainMode.Fast ? ConflictReviewBasis.OccupiedName : ConflictReviewBasis.DifferentContent,
            L("ابدأ النسخ", "Start copy"));
        if (_fastMainScript is { } script)
        {
            await ExerciseFastMainDialogAsync(dialog, () => dialog.ApplyToAll(script.KeepBoth), token);
            return dialog.ChoicesFor(ContentDialogResult.Primary);
        }
        return dialog.ChoicesFor(await ShowRecoveryDialogAsync(dialog, token));
    }

    private ContentDialog FastMainDialog(string title, string action, StackPanel body) => new()
    {
        XamlRoot = RootGrid.XamlRoot, FlowDirection = ReadingDirection, Language = LanguageTag, RequestedTheme = RootGrid.ActualTheme,
        Title = title, PrimaryButtonText = action,
        CloseButtonText = L("رجوع", "Back"), DefaultButton = ContentDialogButton.Close, Content = CopyReviewScroll(body),
    };

    private static async Task ExerciseFastMainDialogAsync(ContentDialog dialog, Action opened, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<ContentDialogResult> showing = dialog.ShowAsync().AsTask();
        try { await Task.Delay(110, token); opened(); }
        finally { dialog.Hide(); await showing; }
    }

    private async Task OpenFastMainWindowReportAsync()
    {
        if (_closed || _transferInProgress || _dialogOpen) return;
        try
        {
            if (_lastReport is { } strict) await ShowRecoveryDialogAsync(new BatchReportDialog(RootGrid.XamlRoot, strict, _lastReportPath), _lifetimeCancellation.Token);
            else if (_fastMainReport is { } fast) await ShowRecoveryDialogAsync(CreateFastMainReportDialog(fast), _lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (_closed) { }
    }

    private static bool FastMainCompleted(FastDownloadLabReport? report) => report?.Outcome is
        FastDownloadLabOutcome.CompletedWithoutContentCheck or FastDownloadLabOutcome.CompletedWithSkips;

    private async Task<int> ReconcileFastMainUsbOutputsAsync(string destination, CancellationToken token)
    {
        string old = Path.Combine(destination, "many-001.bin");
        if (!(await File.ReadAllBytesAsync(old, token)).AsSpan().SequenceEqual(FastCopySyntheticSource.OldConflict)) throw new IOException("FAST_MAIN_USB_EXISTING_CHANGED");
        string[] expectedTargets = ["many-000.bin", "many-001 (2).bin", "many-002.bin"];
        string[] published = _lastReport is { } strict ? strict.ReadPage(0).Items.Where(row => row.Outcome == BatchReportEntryOutcome.CopiedAndChecked)
            .Select(row => row.DestinationRelativePath).ToArray() : _fastMainReport?.Items.Where(row => row.State == FastDownloadLabItemState.CopiedLengthChecked)
            .Select(row => row.DestinationRelativePath).ToArray() ?? [];
        HashSet<string> pending = new(published, StringComparer.Ordinal);
        if (pending.Count != published.Length) throw new IOException("FAST_MAIN_USB_DUPLICATE_OUTPUT_PROOF");
        for (int i = 0; i < expectedTargets.Length; ++i)
        {
            string path = Path.Combine(destination, expectedTargets[i]);
            if (!pending.Remove(expectedTargets[i])) continue;
            if (!File.Exists(path)) throw new IOException("FAST_MAIN_USB_PROVEN_OUTPUT_MISSING");
            await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length != 256 * 1024 || Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) != G4FastMainWindowFixture.ExpectedDigest(i))
                throw new IOException("FAST_MAIN_USB_OUTPUT_MISMATCH");
        }
        if (pending.Count != 0) throw new IOException("FAST_MAIN_USB_UNEXPECTED_OUTPUT_PROOF");
        return published.Length;
    }

    private async Task RunFastMainSelfTestAsync(string root, bool visualTest)
    {
        List<object> captures = [];
        CheckFastMain(!DownloadButton.IsEnabled && AndroidEntriesList.SelectedItems.Count == 0
            && AndroidEntriesList.IsEnabled && ChooseAndroidFolderButton.IsEnabled && ChooseWindowsFolderButton.IsEnabled, "PREVIEW_EMPTY_SELECTION");
        if (visualTest)
        {
            await CaptureFastPreviewChoicesAsync(root, captures, _lifetimeCancellation.Token);
            await CaptureFastConflictReviewAsync(root, captures, _lifetimeCancellation.Token);
        }
        await StartCopyAsync(TransferDirection.WindowsToAndroid);
        CheckFastMain(!Directory.EnumerateDirectories(root, "copy-*").Any(), "UPLOAD_EFFECT");
        AndroidEntriesList.SelectAll();
        _fastMainScript = new(null, false);
        await StartCopyAsync(TransferDirection.AndroidToWindows);
        CheckFastMain(!Directory.EnumerateDirectories(root, "copy-*").Any(), "CANCEL_EFFECT");
        List<object> cases = [];
        foreach (var script in new FastMainScript[] { new(FastMainMode.Strict, true), new(FastMainMode.Fast, false), new(FastMainMode.Fast, true) })
        {
            _fastMainScript = script;
            await StartCopyAsync(TransferDirection.AndroidToWindows);
            var run = _fastMainRun ?? throw new IOException("FAST_MAIN_HANDLER_DID_NOT_EXECUTE");
            var source = new FastCopySyntheticSource();
            byte[] old = await File.ReadAllBytesAsync(Path.Combine(run.Destination, FastCopySyntheticSource.DifferentName));
            byte[] fresh = await File.ReadAllBytesAsync(Path.Combine(run.Destination, FastCopySyntheticSource.NewName));
            byte[] equal = await File.ReadAllBytesAsync(Path.Combine(run.Destination, FastCopySyntheticSource.EqualName));
            CheckFastMain(old.AsSpan().SequenceEqual(FastCopySyntheticSource.OldConflict)
                && equal.AsSpan().SequenceEqual(FastCopySyntheticSource.Existing)
                && fresh.AsSpan().SequenceEqual(source.Bytes(FastCopySyntheticSource.NewName)), "UNEXPECTED_OUTPUT");
            string renamedPath = Path.Combine(run.Destination, "02-conflict (2).bin");
            CheckFastMain(File.Exists(renamedPath) == script.KeepBoth, "WRONG_NAME");
            if (script.KeepBoth)
                CheckFastMain((await File.ReadAllBytesAsync(renamedPath)).SequenceEqual(source.Bytes(FastCopySyntheticSource.DifferentName)), "RENAMED_CONTENT");
            CheckFastMain(_windowsItems.Any(item => item.Name == FastCopySyntheticSource.NewName)
                && WindowsDestinationTextBox.Text == run.Destination, "PREVIEW_OUTPUT_NOT_BOUND");
            if (script.Mode == FastMainMode.Strict)
                CheckFastMain(_lastReport is { Outcome: JobOutcome.Verified, Counts: { Copied: 2, Existing: 1 } } && _fastMainReport is null
                    && run.SourceContentReads > 0 && run.StrictPayloads == 2 && run.FastPayloads == 0, "STRICT_MISSING");
            else
            {
                CheckFastMain(_lastReport is null && _fastMainReport is { } && FastMainCompleted(_fastMainReport) && run.ProgressEvents > 0
                    && run.SourceContentReads == 0 && run.StrictPayloads == 0 && run.FastPayloads == (script.KeepBoth ? 3 : 1), "FAST_MISSING");
                CheckFastMain(_fastMainReport!.Items.Count(row => row.State == FastDownloadLabItemState.SkippedExistingUncompared) == (script.KeepBoth ? 0 : 2), "FAST_SKIP_COUNT");
                ContentDialog report = CreateFastMainReportDialog(_fastMainReport);
                CheckFastMain(report.Content is ScrollViewer { Content: StackPanel summary } &&
                    summary.Children.OfType<TextBlock>().Any(text => text.Text.Contains("لم تُقارن بصمات المحتوى", StringComparison.Ordinal)),
                    "FAST_REPORT_LABEL");
                await ExerciseFastMainDialogAsync(report, () => { }, _lifetimeCancellation.Token);
            }
            CheckFastMain(ReportButton.Visibility == Visibility.Visible && ReportButton.IsEnabled
                && (script.Mode == FastMainMode.Strict ? OperationPercentageText.Text == "المهمة: 100%"
                    : OperationMeter.Visibility == Visibility.Collapsed), "FOOTER_STATE");
            if (visualTest) await CaptureFastPreviewReportAsync(root, captures, script, _lifetimeCancellation.Token);
            cases.Add(new { Mode = script.Mode.ToString(), script.KeepBoth, run.Renamed, run.Conflicts, run.ProgressEvents,
                Strict = _lastReport?.Outcome.ToString(), Fast = _fastMainReport?.Outcome.ToString(),
                run.SourceContentReads, run.StrictPayloads, run.FastPayloads });
        }
        await CheckFastPreviewManualSelectionAsync(root, _lifetimeCancellation.Token);
        _fastMainScript = null;
        await WriteFastMainJsonAsync(Path.Combine(root, "result.json"), new { Status = "PASS", SameMainWindowHandler = true,
            RealUsb = "NOT_RUN", Source = "synthetic", ReverseAndCancelHadNoEffects = true,
            ManualSelectionRespected = true, ScopedBrowse = true, ConflictDialogChoicesPassed = visualTest,
            Cases = cases, Captures = captures });
        Close();
    }

    private static string RequireFastMainRoot()
    {
        DirectoryInfo app = new(AppContext.BaseDirectory);
        if (app.Name != "app" || app.Parent is not { } run || !Guid.TryParseExact(run.Name, "N", out Guid id) || id == Guid.Empty
            || run.Parent?.Name != "fast-copy-main-window-2026-11-25" || run.Parent.Parent?.Name != "artifacts"
            || run.Parent.Parent.Parent is not { } repo || !File.Exists(Path.Combine(repo.FullName, "FamilySafeTransfer.slnx"))) throw new IOException("FAST_MAIN_ROOT_REFUSED");
        for (DirectoryInfo? parent = app; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & (System.IO.FileAttributes.ReparsePoint | System.IO.FileAttributes.Offline | System.IO.FileAttributes.Device)) != 0)
                throw new IOException("FAST_MAIN_REDIRECTED_ROOT");
        DriveInfo drive = new(Path.GetPathRoot(run.FullName)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS") throw new IOException("FAST_MAIN_FIXED_NTFS_REQUIRED");
        return run.FullName;
    }

    private static string MakeFastMainChild(string parent, string leaf)
    {
        if (Path.GetFileName(leaf) != leaf || leaf is "." or "..") throw new IOException("FAST_MAIN_INVALID_LEAF");
        string path = Path.Combine(parent, leaf);
        if (Path.Exists(path)) throw new IOException("FAST_MAIN_ALREADY_EXISTS");
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & System.IO.FileAttributes.ReparsePoint) != 0) throw new IOException("FAST_MAIN_REDIRECTED_CHILD");
        return path;
    }

    private static async Task WriteFastMainBytesAsync(string path, byte[] bytes, CancellationToken token)
    {
        await using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await stream.WriteAsync(bytes, token); stream.Flush(flushToDisk: true);
    }

    private static Task WriteFastMainJsonAsync<T>(string path, T value) => WriteFastMainBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(value), CancellationToken.None);
    private static void CheckFastMain(bool value, string code) { if (!value) throw new IOException("FAST_MAIN_" + code); }
    private sealed class FastMainInlineProgress(Action<FastDownloadLabProgress> report) : IProgress<FastDownloadLabProgress> { public void Report(FastDownloadLabProgress value) => report(value); }

    private sealed class FastMainNoAndroidDestination : IAndroidDestination
    {
        private static NotSupportedException Refuse() => new("FAST_MAIN_NO_PHONE_WRITES");
        public ValueTask PreflightAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, long size, AndroidPublicationPolicy policy, CancellationToken token) => throw Refuse();
        public ValueTask EnsureDirectoryAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw Refuse();
        public ValueTask<StageHandle> CreateStageAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw Refuse();
        public ValueTask<CommitResult> PublishAsync(JobId job, DeviceIdentity device, StageHandle stage, CanonicalAndroidPath path, FileEvidence expected, CancellationToken token) => throw Refuse();
    }
}
#endif
