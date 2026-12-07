#if FST_G3_REPORT_LAB
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private const int G3FixtureRows = BatchTransferReport.PageSize + 5;

    private async Task RunG3ReportLabAsync(bool checkLanguage = false, bool checkAccessibility = false)
    {
        if (_layoutAcceptanceActive) return;
        _layoutAcceptanceActive = true;
        AppWindow.Title = "Smart phone transfer — G3 Synthetic Report Lab";
        string? output = null;
        try
        {
            output = RequireG3LabRoot();
            CancellationToken token = _lifetimeCancellation.Token;
            string local = Path.Combine(output, "fixture", "destination");
            string jobs = Path.Combine(output, "fixture", "Jobs");
            Directory.CreateDirectory(local);
            Directory.CreateDirectory(jobs);
            DeviceIdentity device = new("G3-SYNTHETIC-UI", "163", "Synthetic G3 fixture");
            CanonicalAndroidPath android = CanonicalAndroidPath.Parse("/storage/emulated/0/SmartPhoneTransfer-G3-Synthetic");
            SyntheticRecoveryTransport source = new(device, android);
            G3ReadOnlyFixturePhone phone = new(source);
            List<AndroidDirectoryEntry> selection = [];
            for (int index = 0; index < G3FixtureRows; index++)
            {
                string name = $"{index + 1:D3} — ملف اصطناعي لاختبار تقرير النسخ 😀.bin";
                CanonicalAndroidPath path = CanonicalAndroidPath.Parse($"{android.Canonical}/{name}");
                source.Add(path); selection.Add(new(path, AndroidDirectoryEntryKind.File));
                await File.WriteAllBytesAsync(Path.Combine(local, name), "abc"u8.ToArray(), token);
            }
            using SqliteTransferJournal journal = new(jobs, requireIndependentAuditWitness: true);
            BatchTransferCoordinator engine = new(phone, phone, new WindowsStageAllocator(), new WindowsFileEvidenceReader(),
                new WindowsSafeCommitService(), journal);
            var fixture = await Task.Run(async () =>
            {
                BatchTransferPlan plan = await engine.PlanAsync(TransferDirection.AndroidToWindows, device, android, local,
                    selection, [], null, token);
                BatchTransferResult result = await engine.ExecuteAsync(plan, null, token);
                BatchTransferReport current = result.Report ?? throw new IOException("SYNTHETIC_G3_CURRENT_MISSING");
                string reportPath = await LocalBatchReportWriter.WriteNewAsync(jobs, current, token);
                string database = Path.Combine(jobs, "transfer-journal.v1.sqlite3");
                byte[] before = SHA256.HashData(await File.ReadAllBytesAsync(database, token));
                int sourceCalls = source.EvidenceCalls + source.InventoryCalls;
                using SqliteTransferJournal reopened = new(jobs, requireIndependentAuditWitness: true);
                SavedJobCatalog catalog = await reopened.ReadSavedJobCatalogAfterAsync(40, null, token);
                SavedJobReference reference = catalog.Entries.Single().Reference ?? throw new IOException("SYNTHETIC_G3_SELECTION_MISSING");
                BatchTransferReport history = await reopened.ReadCompletedBatchReportAsync(reference, token)
                    ?? throw new IOException("SYNTHETIC_G3_HISTORY_MISSING");
                byte[] after = SHA256.HashData(await File.ReadAllBytesAsync(database, token));
                if (current.Outcome != JobOutcome.Verified || current.Counts.Existing != G3FixtureRows || current.Payload?.ObservedPayloadBytes != 0
                    || current.Counts != history.Counts || current.Audit != history.Audit || history.Payload is not null
                    || sourceCalls != source.EvidenceCalls + source.InventoryCalls
                    || !before.SequenceEqual(after))
                    throw new IOException("SYNTHETIC_G3_HISTORY_OR_COUNTS_MISMATCH");
                return (Current: current, History: history, Catalog: catalog, ReportPath: reportPath, Plan: plan);
            }, token);

            if (checkLanguage)
            {
                await CheckLanguagePresentationAsync(output, fixture.Current, fixture.History, fixture.ReportPath, fixture.Catalog,
                    fixture.Plan, token);
                return;
            }
            if (checkAccessibility)
            {
                await CheckReportAccessibilityAsync(output, fixture.History, token);
                return;
            }

            DeviceSummaryTitle.Text = "بيانات اصطناعية فقط — لا اتصال هاتف";
            DeviceSummarySubtitle.Text = "اختبار G3 للتقارير والتقدّم";
            List<object> captures = [];
            foreach (ElementTheme theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            foreach (var size in new[] { (Width: 1000, Height: 720), (Width: 440, Height: 400) })
            {
                RootGrid.RequestedTheme = theme;
                RootGrid.Background = new SolidColorBrush(theme == ElementTheme.Dark
                    ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 243, 243, 243));
                double scale = RootGrid.XamlRoot.RasterizationScale;
                AppWindow.Resize(new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale)));
                await Task.Delay(350, token);
                UpdateLayoutForWidth(RootGrid.ActualWidth);
                string prefix = $"{theme}-{size.Width}x{size.Height}";
                await CheckG3FooterAsync(output, prefix);
                CheckShellAlignment();
                BatchReportDialog current = new(RootGrid.XamlRoot, fixture.Current, fixture.ReportPath);
                if (current.EvidenceDetails.IsExpanded || current.EntryDetails.IsExpanded || current.EntriesView is not null)
                    throw new IOException("SYNTHETIC_G3_DETAILS_OPEN_BY_DEFAULT");
                captures.Add(await CaptureSyntheticDialogAsync(current, Path.Combine(output, prefix + "-current.png"),
                    visibleWithoutScrolling: [current.EntryDetails, current.EvidenceDetails]));
                BatchReportDialog evidence = new(RootGrid.XamlRoot, fixture.Current, fixture.ReportPath);
                evidence.EvidenceDetails.IsExpanded = true;
                captures.Add(await CaptureSyntheticDialogAsync(evidence, Path.Combine(output, prefix + "-evidence.png"),
                    reveal: evidence.EvidenceDetails));
                BatchReportDialog history = new(RootGrid.XamlRoot, fixture.History, savedPath: null);
                history.EntryDetails.IsExpanded = true;
                RecoveryPagedList entries = history.EntriesView ?? throw new IOException("SYNTHETIC_G3_DETAILS_NOT_CREATED");
                entries.ShowPage(1);
                if (entries.DisplayedItems != 5
                    || !entries.RangeText.Contains($"{BatchTransferReport.PageSize + 1:N0}", StringComparison.Ordinal)
                    || !entries.RangeText.Contains($"{G3FixtureRows:N0}", StringComparison.Ordinal))
                    throw new IOException("SYNTHETIC_G3_LAST_PAGE_MISMATCH");
                captures.Add(await CaptureSyntheticDialogAsync(history, Path.Combine(output, prefix + "-history-last-page.png"), reveal: entries));
                RecoveryCatalogDialog picker = new(RootGrid.XamlRoot, fixture.Catalog, forReports: true);
                if (picker.IsPrimaryButtonEnabled || picker.Selection is not null) throw new IOException("SYNTHETIC_G3_CATALOG_AUTO_SELECTED");
                captures.Add(await CaptureSyntheticDialogAsync(picker, Path.Combine(output, prefix + "-history-catalog.png")));
            }
            await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
            {
                Status = "PASS", SyntheticOnly = true, PhoneProcessesStarted = false, Captures = captures,
                ComparedRows = G3FixtureRows, LastPageRows = 5, FooterCaptures = 8, ProgressLayoutStable = true,
                StrictAndFastNumericProgressPassed = true, UnknownAndFinalizationStatesPassed = true,
                DefaultSummaryAndDetailsPassed = true, ExtendedProgressAndHeaderAlignmentPassed = true,
                HistoryReadHadNoPayloadOrJournalChanges = true,
                Qualification = "App-owned WinUI render and control state checks. No human input, USB, or portable release.",
            }, new JsonSerializerOptions { WriteIndented = true }), token);
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            if (output is not null)
                await File.WriteAllTextAsync(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new
                {
                    Status = "FAIL", Type = error.GetType().Name, error.HResult,
                    Evidence = error.Message.StartsWith("SYNTHETIC_", StringComparison.Ordinal) ? error.Message : "SYNTHETIC_G3_FAILED",
                    Inner = error.InnerException?.Message is { } inner && inner.StartsWith("SYNTHETIC_", StringComparison.Ordinal) ? inner : null,
                }));
        }
        finally { Close(); }
    }

    private async Task CheckG3FooterAsync(string output, string prefix)
    {
        _transferInProgress = true;
        CancelTransferButton.Visibility = Visibility.Visible;
        SetJobProgress();
        RootGrid.UpdateLayout();
        var window = AppWindow.Size;
        double footerHeight = OperationFooter.ActualHeight;
        double workspaceHeight = WorkspaceGrid.ActualHeight;
        void CheckStableLayout()
        {
            RootGrid.UpdateLayout();
            if (AppWindow.Size.Width != window.Width || AppWindow.Size.Height != window.Height
                || Math.Abs(OperationFooter.ActualHeight - footerHeight) > 0.5
                || Math.Abs(WorkspaceGrid.ActualHeight - workspaceHeight) > 0.5)
                throw new IOException("SYNTHETIC_G3_PROGRESS_RESIZED_LAYOUT");
        }
        BatchTransferProgress sample = new("Transfer", 20, 205, "ملف اصطناعي طويل لاختبار النص 😀.bin", 25)
        {
            HandledEntries = 20, PlannedEntries = 205, JobPercentage = 4.7,
            Payload = new(1234, 3000, 0),
            CurrentFilePlannedBytes = 400, CurrentStagedBytes = 100, CurrentFileRate = new(50, TimeSpan.FromSeconds(6)),
        };
        PresentTransferProgress(sample); RootGrid.UpdateLayout();
        CheckStableLayout();
        if (OperationProgressBar.Visibility != Visibility.Visible || OperationProgressBar.IsIndeterminate || OperationPercentageText.Text != "النسخ: 9%"
            || Math.Abs(OperationProgressBar.Value - 20 * 100d / 205) > 0.01
            || !FileProgressNameText.Text.Contains("25%", StringComparison.Ordinal) || !FileProgressNameText.Text.Contains("≈", StringComparison.Ordinal)
            || !FileProgressNameText.Text.Contains("\u2068" + sample.CurrentPath + "\u2069", StringComparison.Ordinal)
            || !FileProgressNameText.Text.Contains("\u206650 B/s\u2069", StringComparison.Ordinal)
            || !OperationDetailText.Text.Contains("حمولة نسخ مقاسة", StringComparison.Ordinal)
            || !OperationDetailText.Text.Contains("المهمة: 4%", StringComparison.Ordinal))
            throw new IOException("SYNTHETIC_G3_MEASURED_FOOTER");
        CheckWideProgressTrack();
        CheckG3FooterBounds();
        await CaptureG3FooterAsync(Path.Combine(output, prefix + "-copy-progress.png"));
        PresentTransferProgress(sample with { JobPercentage = null, PlannedEntries = null, Percentage = null, CurrentFileRate = null, CurrentStagedBytes = null,
            CurrentPath = "Long-Mixed-Synthetic-اختبار-" + new string('x', 230) + ".bin" });
        RootGrid.UpdateLayout();
        CheckStableLayout();
        if (OperationProgressBar.Visibility != Visibility.Visible || !OperationProgressBar.IsIndeterminate
            || !FileProgressNameText.Text.StartsWith("جارٍ نسخ:", StringComparison.Ordinal)
            || OperationPercentageText.Text != "النسخ" || FileProgressNameText.Text.Contains("≈", StringComparison.Ordinal))
            throw new IOException("SYNTHETIC_G3_UNKNOWN_FOOTER");
        CheckWideProgressTrack();
        CheckG3FooterBounds();
        await CaptureG3FooterAsync(Path.Combine(output, prefix + "-unmeasured-progress.png"));
        PresentTransferProgress(sample with { Phase = "FinalAudit", CompletedFiles = 205, JobPercentage = 100 });
        RootGrid.UpdateLayout();
        CheckStableLayout();
        if (OperationPercentageText.Text != "التدقيق: 99%" || OperationProgressBar.Value != 99
            || !FileProgressNameText.Text.StartsWith("جارٍ التحقق من:", StringComparison.Ordinal)
            || !OperationDetailText.Text.Contains("التدقيق النهائي", StringComparison.Ordinal))
            throw new IOException("SYNTHETIC_G3_AUDIT_BEFORE_COMPLETION");
        SetJobProgress(100, verified: true);
        CheckStableLayout();
        if (OperationPercentageText.Text != "المهمة: 100%") throw new IOException("SYNTHETIC_G3_TERMINAL_FOOTER");

        PresentTransferProgress(sample with { Phase = "VerifySource", HandledEntries = 5, PlannedEntries = 6,
            JobPercentage = 35, Payload = new(0, 3000, 2600) });
        CheckStableLayout();
        if (OperationPercentageText.Text != "النسخ: 83%" || !OperationDetailText.Text.Contains("المهمة: 35%", StringComparison.Ordinal)
            || FileProgressNameText.Text.Contains('%')) throw new IOException("SYNTHETIC_G3_MATCHED_WITHOUT_NEW_BYTES");

        PresentSelectedFastProgress(new(0, 0, "Synthetic.bin", 512, 256, false), 1, 512);
        CheckStableLayout();
        if (OperationPercentageText.Text != "السريع: 50%" || OperationProgressBar.Value != 50
            || !FileProgressNameText.Text.Contains("50%", StringComparison.Ordinal)
            || !OperationStageText.Text.Contains("فحص الطول فقط", StringComparison.Ordinal))
            throw new IOException("SYNTHETIC_G3_FAST_PARTIAL_PCT");
        PresentSelectedFastProgress(new(1, 0, null, 0, 0, false), 2, 0);
        if (OperationPercentageText.Text != "السريع: 50%") throw new IOException("SYNTHETIC_G3_FAST_EMPTY_FILE_COUNTER");
        PresentSelectedFastProgress(new(1, 512, null, 0, 0, true), 1, 512);
        CheckStableLayout();
        if (OperationPercentageText.Text != "السريع: 99%" || !OperationStageText.Text.Contains("حفظ النتيجة", StringComparison.Ordinal))
            throw new IOException("SYNTHETIC_G3_FAST_NOT_YET_COMPLETE");
        ShowSelectedFastCompletionProgress();
        if (OperationPercentageText.Text != "السريع: 100%") throw new IOException("SYNTHETIC_G3_FAST_TERMINAL_FOOTER");

        SetLanguage(InterfaceLanguage.English);
        try
        {
            PresentTransferProgress(sample with { Phase = "FinalAudit", CompletedFiles = 100 });
            if (OperationPercentageText.Text != "Audit: 48%") throw new IOException("SYNTHETIC_G3_ENGLISH_AUDIT_PCT");
            PresentSelectedFastProgress(new(0, 0, "Synthetic.bin", 512, 256, false), 1, 512);
            if (OperationPercentageText.Text != "Fast: 50%") throw new IOException("SYNTHETIC_G3_ENGLISH_FAST_PCT");
        }
        finally { SetLanguage(InterfaceLanguage.Arabic); }
        HideJobProgress();
        HideFileProgress();
        if (OperationMeter.Visibility != Visibility.Collapsed || FileProgressRow.Visibility != Visibility.Collapsed
            || FileProgressNameText.Text.Length != 0 || OperationPercentageText.Text.Length != 0)
            throw new IOException("SYNTHETIC_G3_STALE_FOOTER");
        _transferInProgress = false;
        CancelTransferButton.Visibility = Visibility.Collapsed;
        RootGrid.UpdateLayout();
        if (AppWindow.Size.Width != window.Width || AppWindow.Size.Height != window.Height
            || OperationFooter.ActualHeight >= footerHeight || WorkspaceGrid.ActualHeight <= workspaceHeight
            || OperationMeterRow.ActualHeight > 0.5)
            throw new IOException("SYNTHETIC_G3_IDLE_FOOTER_RESERVED_PROGRESS_SPACE");
    }

    private void CheckWideProgressTrack()
    {
        if (OperationMeter.ActualWidth < OperationFooterGrid.ActualWidth - 1
            || OperationProgressBar.ActualWidth < OperationFooterGrid.ActualWidth * 0.62)
            throw new IOException("SYNTHETIC_G3_PROGRESS_TRACK_DID_NOT_STRETCH");
    }

    private void CheckShellAlignment()
    {
        static Windows.Foundation.Rect Bounds(FrameworkElement control, FrameworkElement relativeTo) => control.TransformToVisual(relativeTo)
            .TransformBounds(new(0, 0, control.ActualWidth, control.ActualHeight));
        var icon = Bounds(BrandIcon, AppTitleBar);
        var title = Bounds(BrandTitle, AppTitleBar);
        var phone = Bounds(DeviceSelector, RootGrid);
        var language = Bounds(LanguageToggleButton, RootGrid);
        double gap = Math.Max(language.X - phone.Right, phone.X - language.Right);
        if (icon.Width <= 0 || title.Width <= 0 || title.X - icon.Right is < 0 or > 12
            || title.Right > AppTitleBar.ActualWidth - AppWindow.TitleBar.RightInset / Math.Max(1, RootGrid.XamlRoot.RasterizationScale) + 1)
            throw new IOException("SYNTHETIC_TITLE_IDENTITY_ALIGNMENT");
        if (LanguageToggleButton.Visibility == Visibility.Visible
            && (gap is < 6 or > 10 || Math.Abs(phone.Y - language.Y) > 1 || Math.Abs(phone.Height - language.Height) > 1
                || Math.Min(phone.X, language.X) < -1 || Math.Max(phone.Right, language.Right) > RootGrid.ActualWidth + 1))
            throw new IOException($"SYNTHETIC_TOOLBAR_ALIGNMENT gap={gap:F1} dy={phone.Y - language.Y:F1} dh={phone.Height - language.Height:F1}");
    }

    private void CheckG3FooterBounds()
    {
        foreach (FrameworkElement element in new FrameworkElement[] { OperationMeter, OperationPercentageText, OperationProgressBar,
            FileProgressNameText, CancelTransferButton })
        {
            if (!IsVisibleInTree(element)) continue;
            var rect = element.TransformToVisual(RootGrid).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            if (rect.X < -1 || rect.Y < -1 || rect.Right > RootGrid.ActualWidth + 1 || rect.Bottom > RootGrid.ActualHeight + 1)
                throw new IOException("SYNTHETIC_G3_FOOTER_OUTSIDE_WINDOW");
        }
    }

    private async Task CaptureG3FooterAsync(string path)
    {
        RenderTargetBitmap bitmap = new();
        await bitmap.RenderAsync(RootGrid);
        byte[] bytes = (await bitmap.GetPixelsAsync()).ToArray();
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0 || bytes.Length == 0)
            throw new IOException("SYNTHETIC_G3_EMPTY_FOOTER_RENDER");
        await using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync();
    }

    private static string RequireG3LabRoot()
    {
        DirectoryInfo app = new(AppContext.BaseDirectory);
        DirectoryInfo run = app.Parent ?? throw new IOException("SYNTHETIC_G3_ROOT_MISSING");
        DirectoryInfo? artifacts = run.Parent?.Parent?.Parent;
        if (app.Name != "app" || !Guid.TryParseExact(run.Name, "N", out Guid id) || id == Guid.Empty
            || run.Parent?.Name != "native-ui" || run.Parent.Parent?.Name != "g3-report-progress-history-2026-11-23"
            || artifacts?.Name != "artifacts" || artifacts.Parent is not { } repository
            || !File.Exists(Path.Combine(repository.FullName, "FamilySafeTransfer.slnx"))
            || Directory.Exists(Path.Combine(run.FullName, "fixture")) || File.Exists(Path.Combine(run.FullName, "result.json")))
            throw new IOException("SYNTHETIC_G3_ROOT_REFUSED");
        for (DirectoryInfo? parent = app; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                throw new IOException("SYNTHETIC_G3_ROOT_REDIRECTED");
        return run.FullName;
    }

    private sealed class G3ReadOnlyFixturePhone(SyntheticRecoveryTransport source) : IAndroidTransport, IAndroidDestination
    {
        public ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CancellationToken token) =>
            source.InventoryAsync(job, device, root, token);
        public ValueTask<FileEvidence> ReadEvidenceAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) =>
            source.ReadEvidenceAsync(job, device, path, token);
        public ValueTask PullToOwnedStageAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, StageHandle stage, CancellationToken token) => throw Unsupported();
        public ValueTask PushToOwnedStageAsync(JobId job, DeviceIdentity device, string path, StageHandle stage, CancellationToken token) => throw Unsupported();
        public ValueTask PreflightAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, long bytes, AndroidPublicationPolicy policy, CancellationToken token) => throw Unsupported();
        public ValueTask EnsureDirectoryAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw Unsupported();
        public ValueTask<StageHandle> CreateStageAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw Unsupported();
        public ValueTask<CommitResult> PublishAsync(JobId job, DeviceIdentity device, StageHandle stage, CanonicalAndroidPath path, FileEvidence file, CancellationToken token) => throw Unsupported();
        private static InvalidOperationException Unsupported() => new("SYNTHETIC_G3_COPY_NOT_PERMITTED");
    }
}
#endif
