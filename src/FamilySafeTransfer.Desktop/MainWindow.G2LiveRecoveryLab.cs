#if FST_G2_LIVE_RECOVERY_LAB
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FamilySafeTransfer.Adb;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Devices.Enumeration;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private const string LiveLabPrefix = "g2-live-recovery-";
    private const string LiveLabFile = "g2-recovery-ui-fixture.bin";
    private static bool UseG2LiveRecoveryLab => true;
    private LiveRecoveryLab? _g2Lab;
    private SelectedUsbSession? _g2LabSession;
    private SavedJobReference? _g2LabReference;
    private Button? _g2LabButton;
    private TextBlock? _g2LabStatus;
    private bool _g2LabStartup;
    private bool _g2LabSeeding;
    private bool _g2LabCompleted;
    private Sha256Digest? _g2LabSourceDigest;
    private string? _g2LabDatabaseDigest;

    private sealed record LiveRecoveryLab(string Directory, CanonicalAndroidPath AndroidRoot, byte[] PhoneBinding)
    {
        internal string SourceDirectory => Path.Combine(Directory, "source");
        internal string JournalDirectory => Path.Combine(Directory, "state", "Jobs");
        internal string Receipt => Path.Combine(Directory, "acceptance.json");
    }

    private async Task<bool> RunG2LiveRecoveryLabAsync()
    {
        if (_g2LabStartup) return true;
        _g2LabStartup = true;
        Title = "Smart phone transfer — G2 USB Review Lab";
        ExtendsContentIntoTitleBar = false;
        // Keep the same Window, XamlRoot and production recovery dialogs. In the lab build,
        // hide every normal browser/transfer control before starting any discovery.
        foreach (UIElement element in RootGrid.Children)
        {
            element.IsHitTestVisible = false;
            element.Visibility = Visibility.Collapsed;
        }
        _g2LabStatus = new() { Text = "التحقق من مجلد الاختبار والهاتف…", TextWrapping = TextWrapping.Wrap };
        _g2LabButton = new() { Content = "المهام المحفوظة", IsEnabled = false };
        _g2LabButton.Click += OnSavedJobsClicked;
        StackPanel panel = new() { Margin = new(36), Spacing = 16, FlowDirection = FlowDirection.RightToLeft };
        panel.Children.Add(new TextBlock { Text = "جلسة قبول G2 — الاستعادة للقراءة فقط", FontSize = 24, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "نسخة اختبار معزولة. لا تعرض ملفاتك الشخصية، ولا تنسخ أو تستأنف أو تحذف.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_g2LabStatus);
        panel.Children.Add(_g2LabButton);
        ScrollViewer surface = new() { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        RootGrid.Children.Add(surface);
        Grid.SetRowSpan(surface, Math.Max(1, RootGrid.RowDefinitions.Count));
        Grid.SetColumnSpan(surface, Math.Max(1, RootGrid.ColumnDefinitions.Count));
        try
        {
            _g2Lab = ReadLiveRecoveryScope();
            _g2LabStatus.Text = "بانتظار نفس هاتف الاختبار المصرح به عبر USB…";
            _devices.DiscoveryFailed += _ => DispatcherQueue.TryEnqueue(() =>
            {
                if (_g2LabSession is null) _g2LabStatus.Text = "الهاتف غير جاهز للاختبار. لم تُفتح أي بيانات شخصية.";
            });
            using CancellationTokenSource connect = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            connect.CancelAfter(TimeSpan.FromSeconds(35));
            string approvedSerial = await FindG2BoundUsbSerialAsync(_g2Lab.PhoneBinding, connect.Token);
            await Task.Run(() => _devices.StartG2AcceptanceBoundAsync(approvedSerial, connect.Token), connect.Token);
            await PrepareG2LiveRecoverySessionAsync(_devices.CurrentSession);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (OperationCanceledException) { ReportG2LiveRecoveryFailure(new IOException("G2_LIVE_UI_USB_DEADLINE")); }
        catch (Exception error) when (IsExpected(error) || error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        { ReportG2LiveRecoveryFailure(error); }
        return true;
    }

    private static async Task<string> FindG2BoundUsbSerialAsync(byte[] binding, CancellationToken token)
    {
        const string instanceId = "System.Devices.DeviceInstanceId";
        DeviceInformationCollection interfaces = await DeviceInformation.FindAllAsync(
            "System.Devices.InterfaceClassGuid:=\"{A5DCBF10-6530-11D2-901F-00C04FB951ED}\"",
            [instanceId], DeviceInformationKind.DeviceInterface).AsTask(token);
        if (interfaces.Count is < 1 or > 256) throw new IOException("G2_LIVE_UI_USB_INTERFACES_UNAVAILABLE");
        HashSet<string> matched = new(StringComparer.Ordinal);
        foreach (DeviceInformation device in interfaces)
        {
            if (!device.IsEnabled || !device.Properties.TryGetValue(instanceId, out object? instance)
                || instance is not string path) continue;
            string[] parts = path.Split('\\');
            if (parts.Length != 3 || !parts[0].Equals("USB", StringComparison.OrdinalIgnoreCase)
                || parts[1].Length != 17 || !parts[1].StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
                || !parts[1].AsSpan(8, 5).Equals("&PID_", StringComparison.OrdinalIgnoreCase)
                || !parts[1].AsSpan(4, 4).ToArray().All(Uri.IsHexDigit)
                || !parts[1].AsSpan(13, 4).ToArray().All(Uri.IsHexDigit)
                || parts[2] is not { Length: > 0 and <= 256 } serial || !char.IsAsciiLetterOrDigit(serial[0])
                || serial.Any(static ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-' or '.'))
                || serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)) continue;
            if (CryptographicOperations.FixedTimeEquals(binding, G2LiveUsbBinding(serial))) matched.Add(serial);
        }
        if (matched.Count != 1) throw new IOException("G2_LIVE_UI_APPROVED_USB_INTERFACE_NOT_FOUND");
        return matched.Single();
    }

    private static byte[] G2LiveUsbBinding(string serial) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("SmartPhoneTransfer/G2LiveRecoveryUsb/v1\0" + serial));

    private static LiveRecoveryLab ReadLiveRecoveryScope()
    {
        DirectoryInfo app = new(AppContext.BaseDirectory);
        DirectoryInfo run = app.Parent ?? throw new IOException("G2_LIVE_UI_LAB_ROOT_MISSING");
        DirectoryInfo artifacts = run.Parent ?? throw new IOException("G2_LIVE_UI_ARTIFACTS_MISSING");
        if (app.Name != "app" || artifacts.Name != "artifacts"
            || artifacts.Parent is not { } repo || !File.Exists(Path.Combine(repo.FullName, "FamilySafeTransfer.slnx"))
            || !run.Name.StartsWith(LiveLabPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(run.Name.AsSpan(LiveLabPrefix.Length), "N", out Guid id)
            || id == Guid.Empty || run.Name != LiveLabPrefix + id.ToString("N"))
            throw new IOException("G2_LIVE_UI_EXACT_LAB_ROOT_REQUIRED");
        for (DirectoryInfo? parent = app; parent is not null; parent = parent.Parent)
        {
            if (!parent.Exists || parent.FullName.StartsWith("\\\\", StringComparison.Ordinal)
                || (parent.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                throw new IOException("G2_LIVE_UI_LAB_PATH_REFUSED");
        }
        string approvalPath = Path.Combine(run.FullName, "fixture-usb-binding.bin");
        FileInfo approval = new(approvalPath);
        if (!approval.Exists || approval.Length != 32 ||
            (approval.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
            throw new IOException("G2_LIVE_UI_EXACT_USB_BINDING_REQUIRED");
        foreach (string name in new[] { "source", "state", "acceptance.json" })
        {
            string path = Path.Combine(run.FullName, name);
            if (File.Exists(path) || Directory.Exists(path)) throw new IOException("G2_LIVE_UI_FRESH_SCOPE_REQUIRED");
        }
        return new(run.FullName,
            CanonicalAndroidPath.Parse("/storage/emulated/0/SmartPhoneTransfer-batch-test-" + id.ToString("N")),
            File.ReadAllBytes(approvalPath));
    }

    private async Task PrepareG2LiveRecoverySessionAsync(SelectedUsbSession? session)
    {
        if (_closed || _g2Lab is not { } scope || _g2LabCompleted) return;
        if (session is null || (_g2LabSession is not null && !ReferenceEquals(_g2LabSession, session)))
        {
            if (_recoveryInProgress) _transferCancellation?.Cancel();
            if (_g2LabSession is not null) _g2LabStatus!.Text = "تغيّرت جلسة USB؛ لم تُقبل هذه المحاولة.";
            UpdateG2LiveRecoveryButton();
            return;
        }
        if (_g2LabSeeding || _g2LabReference is not null) return;
        _g2LabSeeding = true;
        CancellationToken token = _lifetimeCancellation.Token;
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(scope.PhoneBinding, G2LiveUsbBinding(session.Device.Serial)))
                throw new IOException("G2_LIVE_UI_DIFFERENT_PHONE");
            using IDisposable lease = await _devices.AcquireOperationLeaseAsync(token);
            if (!ReferenceEquals(_devices.CurrentSession, session)) throw new IOException("G2_LIVE_UI_SESSION_CHANGED");
            _g2LabSession = session;
            JobId job = JobId.New();
            string path = Path.Combine(scope.SourceDirectory, LiveLabFile);
            _g2LabReference = await Task.Run(async () =>
            {
                if ((await session.Transport.InventoryAsync(job, session.Device, scope.AndroidRoot, token)).Count != 0)
                    throw new IOException("G2_LIVE_UI_PHONE_FIXTURE_NOT_EMPTY");
                System.IO.Directory.CreateDirectory(scope.SourceDirectory);
                await using (FileStream source = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await source.WriteAsync("G2 isolated recovery fixture only\n"u8.ToArray(), token);
                    source.Flush(flushToDisk: true);
                }
                FileEvidence sourceEvidence = await new WindowsFileEvidenceReader().ReadAsync(path, token);
                TransferEntry entry = new(path, WindowsPathPolicy.ValidateRelativePath(LiveLabFile), TransferEntryKind.File, sourceEvidence.Length);
                TransferPlan plan = TransferPlan.Create(job, TransferDirection.WindowsToAndroid, OperationMode.Copy, VerificationPolicy.StrictSha256,
                    Endpoint.ForWindows(scope.SourceDirectory), Endpoint.ForAndroid(scope.AndroidRoot, session.Device),
                    BatchTransferCoordinator.CurrentPlanningCapabilities, [entry], AndroidPublicationPolicy.ExplicitExclusiveCreate);
                TransferManifest manifest = TransferManifest.Create(plan,
                    new Dictionary<string, FileEvidence>(StringComparer.Ordinal) { [path] = sourceEvidence });
                using SqliteTransferJournal writer = OpenOwnedJournal();
                await writer.StoreContentManifestAsync(manifest, token);
                JobAuditRequest audit = JobAuditRequest.Create(manifest, actionEvidenceRequired: true);
                await writer.BeginJobAuditAsync(audit, token);
                await writer.BeginJobActionScopeAsync(audit, token);
                await writer.BeginJobActionAsync(JobActionRequest.NamedProbePreflight(manifest), token);
                _g2LabSourceDigest = sourceEvidence.Digest;
                _g2LabDatabaseDigest = await HashLiveFileAsync(Path.Combine(scope.JournalDirectory, "transfer-journal.v1.sqlite3"), token);
                return new SavedJobReference(plan.JobId, plan.Digest, manifest.Digest);
            }, token);
            if (!ReferenceEquals(_devices.CurrentSession, session)) throw new IOException("G2_LIVE_UI_SESSION_CHANGED");
            _currentWindowsPath = scope.SourceDirectory;
            _currentAndroidPath = scope.AndroidRoot;
            _g2LabStatus!.Text = "الهاتف ونطاق الاختبار جاهزان. افتح «المهام المحفوظة» للمراجعة.";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsExpected(error) || error is InvalidOperationException)
        { ReportG2LiveRecoveryFailure(error); }
        finally { _g2LabSeeding = false; UpdateG2LiveRecoveryButton(); }
    }

    private bool CanRunG2LiveRecovery => !_closed && !_g2LabCompleted && !_transferInProgress && !_dialogOpen
        && _g2LabReference is not null && _g2LabSession is not null && ReferenceEquals(_devices.CurrentSession, _g2LabSession);

    private void UpdateG2LiveRecoveryButton()
    {
        if (_g2LabButton is not null) _g2LabButton.IsEnabled = CanRunG2LiveRecovery;
    }

    private void RequireG2LabSelection(SavedJobReference selected, SavedJobCandidate candidate, SelectedUsbSession? session)
    {
        if (!Equals(selected, _g2LabReference) || !Equals(candidate.Reference, _g2LabReference) || !ReferenceEquals(session, _g2LabSession)
            || _g2Lab is not { } lab || candidate.Source.Root != lab.SourceDirectory || candidate.Destination.Root != lab.AndroidRoot.Canonical)
            throw new IOException("G2_LIVE_UI_SCOPE_CHANGED");
    }

    private async Task CompleteG2LiveRecoveryAsync(SelectedUsbSession session, ReadOnlyReconciliationReport report,
        ContentDialog results, bool catalogOpened, bool reviewOpened, bool resultsOpened, CancellationToken token)
    {
        LiveRecoveryLab scope = _g2Lab ?? throw new IOException("G2_LIVE_UI_SCOPE_MISSING");
        if (!catalogOpened || !reviewOpened || !resultsOpened || !ReferenceEquals(session, _g2LabSession)
            || !ReferenceEquals(_devices.CurrentSession, session) || _g2LabReference is not { } expected
            || report.JobId != expected.JobId || report.ManifestDigest != expected.ManifestDigest
            || results.DefaultButton != ContentDialogButton.Close || !string.IsNullOrEmpty(results.PrimaryButtonText)
            || !string.IsNullOrEmpty(results.SecondaryButtonText)
            || report.Status != ReadOnlyReconciliationStatus.ObservationsCompleted || !report.LedgerStable
            || !report.HistoricalAuditIncomplete || report.HistoricalAuditConclusion is not null || report.MutationAuthorized
            || report.Entries.Count != 1 || report.Entries[0].Source.ContentState != ReconciledContentState.MatchesAnchor
            || report.Entries[0].Final.ContentState != ReconciledContentState.Missing
            || report.NativeProbeArtifacts is not { Complete: true, SourcePresence: NativeProbeArtifactPresence.Missing,
                FinalPresence: NativeProbeArtifactPresence.Missing, RecordedActionConfirmed: false })
            throw new IOException("G2_LIVE_UI_OBSERVATIONS_NOT_ACCEPTED");
        if ((await session.Transport.InventoryAsync(expected.JobId, session.Device, scope.AndroidRoot, token)).Count != 0
            || (await new WindowsFileEvidenceReader().ReadAsync(Path.Combine(scope.SourceDirectory, LiveLabFile), token)).Digest != _g2LabSourceDigest
            || await HashLiveFileAsync(Path.Combine(scope.JournalDirectory, "transfer-journal.v1.sqlite3"), token) != _g2LabDatabaseDigest
            || !ReferenceEquals(_devices.CurrentSession, session))
            throw new IOException("G2_LIVE_UI_FIXTURE_CHANGED");
        byte[] evidence = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Status = "PASS", Utc = DateTimeOffset.UtcNow, Protocol = "SmartPhoneTransfer/G2LiveRecoveryUi/v1",
            CatalogOpened = catalogOpened, ExplicitCatalogSelection = true, ReviewOpened = reviewOpened, ExplicitReviewApproved = true,
            ResultsOpened = resultsOpened, ResultsClosed = true, ResultOnlyOffersClose = true, PhysicallyBoundUsbUnchanged = true,
            ExactSyntheticScope = true, SourceDigestUnchanged = true, DatabaseDigestUnchanged = true, LedgerStable = report.LedgerStable,
            AndroidFixtureStillEmpty = true, AuditPending = true, MutationAuthorized = report.MutationAuthorized,
            AcceptedHistoricalResult = false,
        });
        await using (FileStream receipt = new(scope.Receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            await receipt.WriteAsync(evidence, token);
            receipt.Flush(flushToDisk: true);
        }
        _g2LabCompleted = true;
        _g2LabStatus!.Text = "نجح فحص الاستعادة على الهاتف للقراءة فقط. تقدر تغلق نافذة الاختبار.";
    }

    private static async Task<string> HashLiveFileAsync(string path, CancellationToken token)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 1024 * 1024) throw new IOException("G2_LIVE_UI_SYNTHETIC_FILE_LENGTH");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    }

    private void ReportG2LiveRecoveryFailure(Exception error)
    {
        string diagnostic = error.Message is { Length: <= 70 } code
            && (code.StartsWith("G2_LIVE_UI_", StringComparison.Ordinal) || code == "USB_BOUND_IDENTITY_NOT_CONFIRMED")
            && code.All(static ch => char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == '_')
            ? code : error.GetType().Name;
        if (_g2LabStatus is not null)
            _g2LabStatus.Text = $"لم يُعتمد الاختبار ({diagnostic}). لم تُستخدم أي ملفات شخصية.";
    }
}
#endif
