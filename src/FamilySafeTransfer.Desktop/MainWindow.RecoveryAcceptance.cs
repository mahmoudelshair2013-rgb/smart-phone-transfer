using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    // Explicit synthetic-only developer mode. An invalid request never falls through to device discovery.
    private async Task<bool> RunRecoveryUiAcceptanceIfRequestedAsync()
    {
        string? argument = Environment.GetCommandLineArgs().FirstOrDefault(value => value.StartsWith("--recovery-ui-synthetic=", StringComparison.Ordinal));
        if (argument is null) return false;
        _layoutAcceptanceActive = true;
        if (Environment.GetEnvironmentVariable("FST_RUN_SYNTHETIC_UI_ACCEPTANCE") != "1")
        { Close(); return true; }
        string? output = null;
        try
        {
            output = RequireFreshSyntheticUiDirectory(argument["--recovery-ui-synthetic=".Length..]);
            Directory.CreateDirectory(output);
            string journalRoot = Path.Combine(output, "fixture", "journal");
            string localRoot = Path.Combine(output, "fixture", "destination"); Directory.CreateDirectory(localRoot);
            DeviceIdentity device = new("RECOVERY-UI-SYNTHETIC", "177", "Synthetic UI fixture");
            CanonicalAndroidPath androidRoot = CanonicalAndroidPath.Parse("/storage/emulated/0/SmartPhoneTransfer-Synthetic-UI");
            SyntheticRecoveryTransport android = new(device, androidRoot);
            TransferEntry[] entries = Enumerable.Range(0, 205).Select(index =>
            {
                string name = $"{index:D3} — ملف اصطناعي طويل لاختبار المراجعة والصفحات 😀.bin";
                CanonicalAndroidPath source = CanonicalAndroidPath.Parse(androidRoot.Canonical + '/' + name); android.Add(source);
                return new TransferEntry(source.Canonical, WindowsPathPolicy.ValidateRelativePath(name), TransferEntryKind.File, 3);
            }).ToArray();
            TransferPlan plan = TransferPlan.Create(JobId.New(), TransferDirection.AndroidToWindows, OperationMode.Copy, VerificationPolicy.StrictSha256,
                Endpoint.ForAndroid(androidRoot, device), Endpoint.ForWindows(localRoot), BatchTransferCoordinator.CurrentPlanningCapabilities, entries);
            FileEvidence evidence = SyntheticRecoveryTransport.Evidence();
            TransferManifest manifest = TransferManifest.Create(plan, entries.ToDictionary(static entry => entry.SourcePath, _ => evidence, StringComparer.Ordinal));
            using SqliteTransferJournal journal = new(journalRoot);
            await Task.Run(async () =>
            {
                await journal.StoreContentManifestAsync(manifest, CancellationToken.None);
                await journal.BeginJobAuditAsync(JobAuditRequest.Create(manifest, actionEvidenceRequired: true), CancellationToken.None);
            });
            await File.WriteAllBytesAsync(Path.Combine(localRoot, entries[0].DestinationRelativePath.Value), "abc"u8.ToArray());
            string database = Path.Combine(journalRoot, "transfer-journal.v1.sqlite3");
            string before = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(database)));
            SavedJobInspectionService service = new(journal,
                new ReconciliationProbeRouter(new WindowsReconciliationProbe(), new AndroidReconciliationProbe(android)), new ReadOnlySourceScopeInspector(android));
            SavedJobCatalog catalog = await Task.Run(async () => await service.ReadCatalogAsync(256, CancellationToken.None));
            SavedJobCandidate candidate = await Task.Run(async () => await service.LoadForReviewAsync(new(plan.JobId, plan.Digest, manifest.Digest), CancellationToken.None));
            if (android.EvidenceCalls != 0 || android.InventoryCalls != 0) throw new InvalidOperationException("SYNTHETIC_METADATA_READ_REACHED_PAYLOAD");
            SavedJobInspectionApproval approval = SavedJobInspectionPresentation.ApproveReviewedCandidate(candidate, localRoot, androidRoot.Canonical,
                device, BatchTransferCoordinator.CurrentPlanningCapabilities, plan.Direction, plan.AndroidPublicationPolicy, true, DateTimeOffset.UtcNow);
            ReadOnlyReconciliationReport report = await Task.Run(async () => await service.InspectAsync(approval, device, CancellationToken.None));
            SavedJobObservationPresentation observations = new(candidate, report);
            if (observations.Counts.SourceMatches != 205 || observations.Counts.FinalMatches != 1 || observations.Counts.FinalMissing != 204
                || observations.MutationAuthorized || observations.StableObjectIdentityProven)
                throw new InvalidOperationException("SYNTHETIC_OBSERVATION_COUNTS_MISMATCH");
            var probeFixture = await CreateSyntheticProbeObservationViewAsync(output);
            DeviceSummaryTitle.Text = "بيانات قبول اصطناعية فقط — لا اتصال هاتف";
            DeviceSummarySubtitle.Text = "مراجعة G2 للقراءة فقط؛ ليست قبول أجهزة أو استئناف";
            WindowsDestinationTextBox.Text = localRoot; AndroidPathTextBox.Text = androidRoot.Canonical;
            List<object> captures = [];
            foreach (ElementTheme theme in new[] { ElementTheme.Light, ElementTheme.Dark })
                foreach (var size in new[] { (Width: 1000, Height: 720), (Width: 440, Height: 400) })
                {
                    RootGrid.RequestedTheme = theme;
                    double scale = RootGrid.XamlRoot.RasterizationScale;
                    AppWindow.Resize(new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale)));
                    await Task.Delay(350); UpdateLayoutForWidth(RootGrid.ActualWidth);
                    string prefix = $"{theme}-{size.Width}x{size.Height}";
                    RecoveryCatalogDialog catalogDialog = new(RootGrid.XamlRoot, catalog);
                    if (catalogDialog.IsPrimaryButtonEnabled) throw new InvalidOperationException("SYNTHETIC_CATALOG_AUTO_SELECTION");
                    captures.Add(await CaptureSyntheticDialogAsync(catalogDialog, Path.Combine(output, prefix + "-catalog.png")));
                    bool current = true;
                    RecoveryReviewDialog review = new(RootGrid.XamlRoot, candidate, device, localRoot, androidRoot.Canonical,
                        BatchTransferCoordinator.CurrentPlanningCapabilities, () => current);
                    if (review.IsPrimaryButtonEnabled || review.Approval is not null) throw new InvalidOperationException("SYNTHETIC_REVIEW_AUTO_APPROVAL");
                    review.Direction.SelectedIndex = 0; review.Publication.SelectedIndex = 0; review.Confirm.IsChecked = true; review.RefreshValidation();
                    if (!review.IsPrimaryButtonEnabled || review.Approval is not null) throw new InvalidOperationException("SYNTHETIC_REVIEW_VALIDATION_STATE");
                    review.Mappings.ShowPage(2);
                    if (review.Mappings.DisplayedItems != 5) throw new InvalidOperationException("SYNTHETIC_REVIEW_PAGE_OMISSION");
                    captures.Add(await CaptureSyntheticDialogAsync(review, Path.Combine(output, prefix + "-review.png")));
                    current = false; review.RefreshValidation();
                    if (review.IsPrimaryButtonEnabled) throw new InvalidOperationException("SYNTHETIC_CHANGED_SESSION_APPROVED");
                    RecoveryObservationsDialog result = new(RootGrid.XamlRoot, observations); result.Observations.ShowPage(2);
                    if (result.Observations.DisplayedItems != 5) throw new InvalidOperationException("SYNTHETIC_RESULT_PAGE_OMISSION");
                    captures.Add(await CaptureSyntheticDialogAsync(result, Path.Combine(output, prefix + "-observations.png")));
                    RecoveryObservationsDialog probeResult = new(RootGrid.XamlRoot, probeFixture.View);
                    captures.Add(await CaptureSyntheticDialogAsync(probeResult, Path.Combine(output, prefix + "-probe-observations.png")));
                    captures.Add(await CaptureSyntheticDialogAsync(new RecoveryObservationsDialog(RootGrid.XamlRoot, probeFixture.View),
                        Path.Combine(output, prefix + "-probe-observations-scrolled.png"), showNativeProbeFinalPath: true));
                }
            string after = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(database)));
            if (before != after) throw new InvalidOperationException("SYNTHETIC_INSPECTION_CHANGED_JOURNAL");
            string probeAfter = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(probeFixture.Database)));
            if (probeFixture.Before != probeAfter) throw new InvalidOperationException("SYNTHETIC_PROBE_INSPECTION_CHANGED_JOURNAL");
            await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
            {
                Status = "PASS", SyntheticOnly = true, PhoneProcessesStarted = false, Captures = captures,
                SourceMatches = observations.Counts.SourceMatches, FinalMatches = observations.Counts.FinalMatches, FinalMissing = observations.Counts.FinalMissing,
                DatabaseBeforeSha256 = before, DatabaseAfterSha256 = after, MutationAuthorized = false, StableIdentityProven = false,
                NativeProbeRows = probeFixture.View.NativeProbeRows.Count, NativeProbeContentRead = false,
                ProbeDatabaseBeforeSha256 = probeFixture.Before, ProbeDatabaseAfterSha256 = probeAfter,
                Qualification = "Native review/observation dialogs and read-only service with a generated journal/fake Android; production USB lease path and human review NOT_RUN.",
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception exception)
        {
            if (output is not null && Directory.Exists(output))
                await File.WriteAllTextAsync(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new
                {
                    Status = "FAIL", SyntheticOnly = true, Reason = "SYNTHETIC_UI_ACCEPTANCE_FAILED", ExceptionType = exception.GetType().Name,
                    HResult = exception.HResult, EvidenceCode = exception.Message.StartsWith("SYNTHETIC_", StringComparison.Ordinal) ? exception.Message : "SYNTHETIC_STEP_FAILED",
                    InnerType = exception.InnerException?.GetType().Name, InnerHResult = exception.InnerException?.HResult,
                }));
        }
        finally { Close(); }
        return true;
    }

    private static async Task<(SavedJobObservationPresentation View, string Database, string Before)> CreateSyntheticProbeObservationViewAsync(string output)
    {
        string local = Path.Combine(output, "probe-fixture", "source"), journalRoot = Path.Combine(output, "probe-fixture", "journal");
        Directory.CreateDirectory(local); string source = Path.Combine(local, "synthetic-source.bin");
        await File.WriteAllBytesAsync(source, "abc"u8.ToArray());
        DeviceIdentity device = new("NATIVE-PROBE-UI-SYNTHETIC", "178", "Synthetic probe UI fixture");
        CanonicalAndroidPath root = CanonicalAndroidPath.Parse("/storage/emulated/0/SmartPhoneTransfer-Synthetic-Probe-UI");
        TransferEntry entry = new(source, WindowsPathPolicy.ValidateRelativePath("synthetic-source.bin"), TransferEntryKind.File, 3);
        TransferPlan plan = TransferPlan.Create(JobId.New(), TransferDirection.WindowsToAndroid, OperationMode.Copy, VerificationPolicy.StrictSha256,
            Endpoint.ForWindows(local), Endpoint.ForAndroid(root, device), BatchTransferCoordinator.CurrentPlanningCapabilities, [entry]);
        TransferManifest manifest = TransferManifest.Create(plan, new Dictionary<string, FileEvidence> { [source] = SyntheticRecoveryTransport.Evidence() });
        using SqliteTransferJournal journal = new(journalRoot);
        await journal.StoreContentManifestAsync(manifest, CancellationToken.None);
        JobAuditRequest audit = JobAuditRequest.Create(manifest, actionEvidenceRequired: true);
        await journal.BeginJobAuditAsync(audit, CancellationToken.None); await journal.BeginJobActionScopeAsync(audit, CancellationToken.None);
        JobActionRequest probe = JobActionRequest.NamedProbePreflight(manifest);
        await journal.BeginJobActionAsync(probe, CancellationToken.None);
        SyntheticRecoveryTransport android = new(device, root); android.Add(CanonicalAndroidPath.Parse(probe.ProbePaths[0]));
        string database = Path.Combine(journalRoot, "transfer-journal.v1.sqlite3");
        string before = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(database)));
        SavedJobInspectionService service = new(journal,
            new ReconciliationProbeRouter(new WindowsReconciliationProbe(), new AndroidReconciliationProbe(android)), new ReadOnlySourceScopeInspector(android));
        SavedJobCandidate candidate = await service.LoadForReviewAsync(new(plan.JobId, plan.Digest, manifest.Digest), CancellationToken.None);
        SavedJobInspectionApproval approval = SavedJobInspectionPresentation.ApproveReviewedCandidate(candidate, local, root.Canonical, device,
            BatchTransferCoordinator.CurrentPlanningCapabilities, plan.Direction, plan.AndroidPublicationPolicy, true, DateTimeOffset.UtcNow);
        ReadOnlyReconciliationReport report = await service.InspectAsync(approval, device, CancellationToken.None);
        if (report.NativeProbeArtifacts is not { Complete: true, SourcePresence: NativeProbeArtifactPresence.FileContentNotRead,
                FinalPresence: NativeProbeArtifactPresence.Missing, RecordedActionConfirmed: false }
            || android.EvidenceCalls != 0 || !report.LedgerStable || report.HistoricalAuditConclusion is not null)
            throw new InvalidOperationException("SYNTHETIC_PROBE_METADATA_OBSERVATION_MISMATCH");
        return (new(candidate, report), database, before);
    }

    private static string RequireFreshSyntheticUiDirectory(string path)
    {
        DirectoryInfo? repository = new(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "FamilySafeTransfer.slnx"))) repository = repository.Parent;
        if (repository is null) throw new InvalidOperationException("SYNTHETIC_UI_REPOSITORY_REQUIRED");
        string output = Path.GetFullPath(path);
        string expected = Path.Combine(repository.FullName, "artifacts", "g2-recovery-ui-2026-11-16", "native-ui", Path.GetFileName(output));
        if (output != expected || !Guid.TryParseExact(Path.GetFileName(output), "N", out Guid id) || id == Guid.Empty || Directory.Exists(output)
            || output.StartsWith("\\\\", StringComparison.Ordinal)) throw new InvalidOperationException("SYNTHETIC_UI_OUTPUT_SCOPE_INVALID");
        for (DirectoryInfo? parent = Directory.GetParent(output); parent is not null; parent = parent.Parent)
            if (parent.Exists && (parent.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                throw new InvalidOperationException("SYNTHETIC_UI_OUTPUT_REDIRECTED");
        return output;
    }

    private async Task<object> CaptureSyntheticDialogAsync(ContentDialog dialog, string path, bool showNativeProbeFinalPath = false,
        FrameworkElement? reveal = null, bool checkSecondaryButton = false, IReadOnlyList<FrameworkElement>? visibleWithoutScrolling = null)
    {
        dialog.RequestedTheme = RootGrid.ActualTheme;
        Exception? failure = null; object? result = null;
        dialog.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(250); dialog.UpdateLayout();
                if (visibleWithoutScrolling is not null)
                {
                    if (dialog.Content is not ScrollViewer viewport) throw new InvalidOperationException("SYNTHETIC_DECISION_VIEWPORT_MISSING");
                    foreach (FrameworkElement choice in visibleWithoutScrolling)
                    {
                        var bounds = choice.TransformToVisual(viewport).TransformBounds(new(0, 0, choice.ActualWidth, choice.ActualHeight));
                        if (choice.ActualHeight <= 0 || bounds.Y < -1 || bounds.Bottom > viewport.ActualHeight + 1
                            || bounds.X < -1 || bounds.Right > viewport.ActualWidth + 1)
                            throw new InvalidOperationException("SYNTHETIC_DECISION_REQUIRES_SCROLL");
                    }
                }
                Windows.Foundation.Rect? probePathBounds = null;
                if (reveal is not null)
                {
                    if (dialog.Content is not ScrollViewer body) throw new InvalidOperationException("SYNTHETIC_REPORT_SCROLL_VIEW_MISSING");
                    Windows.Foundation.Rect start = reveal.TransformToVisual(body).TransformBounds(new(0, 0, reveal.ActualWidth, 1));
                    body.ChangeView(null, Math.Clamp(body.VerticalOffset + start.Y - 8, 0, body.ScrollableHeight), null, true);
                    await Task.Delay(150); dialog.UpdateLayout();
                    Windows.Foundation.Rect shown = reveal.TransformToVisual(body).TransformBounds(new(0, 0, reveal.ActualWidth, 1));
                    // The bounds are relative to the outer control; the viewport dimensions exclude its padding.
                    if (reveal.ActualWidth <= 0 || reveal.ActualHeight <= 0 || shown.Y < -1 || shown.Bottom > body.ActualHeight + 1
                        || shown.X < -1 || shown.Right > body.ActualWidth + 1)
                        throw new InvalidOperationException($"SYNTHETIC_REPORT_PAGE_NOT_REACHABLE y={shown.Y:0.##} h={body.ActualHeight:0.##} x={shown.X:0.##} right={shown.Right:0.##} w={body.ActualWidth:0.##}");
                }
                if (showNativeProbeFinalPath)
                {
                    if (dialog.Content is not ScrollViewer scroll) throw new InvalidOperationException("SYNTHETIC_PROBE_SCROLL_VIEW_MISSING");
                    FrameworkElement finalPath = SyntheticNamedElement(dialog, "NativeProbeFinalPath")
                        ?? throw new InvalidOperationException("SYNTHETIC_PROBE_FINAL_PATH_MISSING");
                    var current = finalPath.TransformToVisual(scroll).TransformBounds(new Windows.Foundation.Rect(0, 0, finalPath.ActualWidth, finalPath.ActualHeight));
                    scroll.ChangeView(null, Math.Min(scroll.ScrollableHeight, Math.Max(0, scroll.VerticalOffset + current.Y - 10)), null, true);
                    await Task.Delay(150); dialog.UpdateLayout();
                    var visible = finalPath.TransformToVisual(scroll).TransformBounds(new Windows.Foundation.Rect(0, 0, finalPath.ActualWidth, finalPath.ActualHeight));
                    if (scroll.VerticalOffset <= 0 || visible.X < 0 || visible.Y < -1 || visible.Right > scroll.ActualWidth + 1 || visible.Bottom > scroll.ActualHeight + 1)
                        throw new InvalidOperationException("SYNTHETIC_PROBE_FINAL_PATH_NOT_REACHABLE");
                    probePathBounds = visible;
                }
                if (dialog.ActualTheme != RootGrid.ActualTheme) throw new InvalidOperationException("SYNTHETIC_DIALOG_THEME_MISMATCH");
                FrameworkElement frame = SyntheticNamedElement(dialog, "BackgroundElement") ?? throw new InvalidOperationException("SYNTHETIC_DIALOG_FRAME_NOT_FOUND");
                var frameBounds = frame.TransformToVisual(dialog).TransformBounds(new Windows.Foundation.Rect(0, 0, frame.ActualWidth, frame.ActualHeight));
                if (frameBounds.Width <= 0 || frameBounds.Height <= 0 || frameBounds.X < -1 || frameBounds.Y < -1
                    || frameBounds.Right > RootGrid.XamlRoot.Size.Width + 1 || frameBounds.Bottom > RootGrid.XamlRoot.Size.Height + 1)
                    throw new InvalidOperationException("SYNTHETIC_DIALOG_FRAME_OUTSIDE_WINDOW");
                List<object> buttons = [];
                string[] actionNames = checkSecondaryButton ? ["PrimaryButton", "SecondaryButton", "CloseButton"] : ["PrimaryButton", "CloseButton"];
                foreach (string name in actionNames)
                {
                    FrameworkElement button = SyntheticNamedElement(dialog, name) ?? throw new InvalidOperationException("SYNTHETIC_DIALOG_BUTTON_NOT_FOUND");
                    if (button.Visibility != Visibility.Visible || button.ActualWidth == 0 || button.ActualHeight == 0)
                    {
                        if (checkSecondaryButton) throw new InvalidOperationException("SYNTHETIC_COPY_REVIEW_ACTION_NOT_VISIBLE");
                        continue;
                    }
                    var bounds = button.TransformToVisual(dialog).TransformBounds(new Windows.Foundation.Rect(0, 0, button.ActualWidth, button.ActualHeight));
                    if (bounds.X < frameBounds.X - 1 || bounds.Y < frameBounds.Y - 1 || bounds.Right > frameBounds.Right + 1 || bounds.Bottom > frameBounds.Bottom + 1)
                        throw new InvalidOperationException("SYNTHETIC_DIALOG_BUTTON_OUTSIDE_FRAME");
                    buttons.Add(new { Name = name, bounds.X, bounds.Y, bounds.Width, bounds.Height });
                }
                RenderTargetBitmap bitmap = new(); await bitmap.RenderAsync(dialog);
                byte[] bytes = (await bitmap.GetPixelsAsync()).ToArray();
                if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0 || bytes.Length == 0) throw new InvalidOperationException("SYNTHETIC_EMPTY_RENDER");
                await using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
                await encoder.FlushAsync();
                result = new { File = Path.GetFileName(path), Width = dialog.ActualWidth, Height = dialog.ActualHeight,
                    RootWidth = RootGrid.XamlRoot.Size.Width, RootHeight = RootGrid.XamlRoot.Size.Height, PixelWidth = bitmap.PixelWidth,
                    PixelHeight = bitmap.PixelHeight, Scale = RootGrid.XamlRoot.RasterizationScale, PrimaryEnabled = dialog.IsPrimaryButtonEnabled,
                    Theme = dialog.ActualTheme.ToString(), ExpectedTheme = RootGrid.ActualTheme.ToString(), Frame = frameBounds, Buttons = buttons,
                    ProbePathScrolledIntoView = showNativeProbeFinalPath, ProbePathBounds = probePathBounds };
            }
            catch (Exception exception) { failure = exception; }
            finally { dialog.Hide(); }
        };
        await dialog.ShowAsync();
        if (failure is not null) throw new InvalidOperationException("SYNTHETIC_DIALOG_CAPTURE_FAILED", failure);
        return result ?? throw new InvalidOperationException("SYNTHETIC_DIALOG_CAPTURE_NOT_COMPLETED");
    }

    private static FrameworkElement? SyntheticNamedElement(DependencyObject root, string name)
    {
        Queue<DependencyObject> pending = new(); pending.Enqueue(root); int visited = 0;
        while (pending.TryDequeue(out DependencyObject? current))
        {
            if (++visited > 5000) throw new InvalidOperationException("SYNTHETIC_VISUAL_TREE_LIMIT");
            if (current is FrameworkElement element && element.Name == name) return element;
            int count = VisualTreeHelper.GetChildrenCount(current);
            for (int index = 0; index < count; index++) pending.Enqueue(VisualTreeHelper.GetChild(current, index));
        }
        return null;
    }
}

internal sealed class SyntheticRecoveryTransport(DeviceIdentity device, CanonicalAndroidPath root) : IReadOnlyAndroidTransport
{
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    internal int EvidenceCalls { get; private set; }
    internal int InventoryCalls { get; private set; }
    internal void Add(CanonicalAndroidPath path) { if (!root.Contains(path)) throw new DomainException("SYNTHETIC_SCOPE_ESCAPE"); _files.Add(path.Canonical); }
    internal static FileEvidence Evidence() => new(3, new(Convert.ToHexStringLower(SHA256.HashData("abc"u8))),
        DateTimeOffset.UtcNow, "Synthetic-UI/SHA-256");
    public ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId jobId, DeviceIdentity selected, CanonicalAndroidPath path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); if (selected != device || path.Canonical != root.Canonical) throw new DomainException("SYNTHETIC_SCOPE_ESCAPE");
        InventoryCalls++;
        return ValueTask.FromResult<IReadOnlyList<AndroidDirectoryEntry>>(_files.Select(static path => new AndroidDirectoryEntry(CanonicalAndroidPath.Parse(path), AndroidDirectoryEntryKind.File)).ToArray());
    }
    public ValueTask<FileEvidence> ReadEvidenceAsync(JobId jobId, DeviceIdentity selected, CanonicalAndroidPath path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); if (selected != device || !_files.Contains(path.Canonical)) throw new DomainException("SYNTHETIC_SCOPE_ESCAPE");
        EvidenceCalls++; return ValueTask.FromResult(Evidence());
    }
}
