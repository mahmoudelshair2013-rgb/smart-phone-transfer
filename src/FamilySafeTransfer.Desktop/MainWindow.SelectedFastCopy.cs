using FamilySafeTransfer.Adb;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private WindowsFastSelectedCopyReceipt? _lastSelectedFastCopy;

    private bool CanOfferSelectedFastRead(SelectedUsbSession session, string windowsRoot, IReadOnlyList<AndroidDirectoryEntry> selection)
    {
        if (selection.Count is 0 or > FastCopyNameReview.MaximumEntries
            || !_devices.CanOfferFastRead(session) || selection.Any(static row =>
                row.Kind is not (AndroidDirectoryEntryKind.File or AndroidDirectoryEntryKind.Directory))) return false;
        try
        {
            if (!AdbSelectedReaderSession.HasVerifiedEmbeddedReaders) return false;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(windowsRoot));
            string? volume = Path.GetPathRoot(root);
            if (volume is null || root == volume || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            DriveInfo drive = new(volume);
            return drive.DriveType == DriveType.Fixed && string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)
                && !Overlaps(root, OwnedApplicationStateDirectory())
                && !Overlaps(root, Path.Combine(Path.GetTempPath(), "SmartPhoneTransfer"))
                && !Overlaps(root, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android"));
        }
        catch (Exception error) when (IsExpected(error)) { return false; }

        static bool Overlaps(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
            || left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<VerificationPolicy?> ChooseSelectedCopyModeAsync(CopyModeOffer offer, CancellationToken token)
    {
        StackPanel body = new() { Spacing = 8 };
        var (full, quick) = AppendCopyModeOptions(body, offer);
        body.Children.Add(CopyReviewText(L("الأصول تبقى. لا تُستبدل الملفات الموجودة.", "Originals are kept. Existing files are not replaced.")));
        var dialog = SelectedFastDialog(L("اختَر طريقة النسخ", "Choose a copy mode"), L("متابعة", "Continue"), body);
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await ShowRecoveryDialogAsync(dialog, token) != ContentDialogResult.Primary) return null;
        return ConfirmCopyMode(offer, full.IsChecked == true, quick.IsChecked == true);
    }

    private async Task RunSelectedFastCopyAsync(CopyModeOffer offer, SelectedUsbSession session, CanonicalAndroidPath androidRoot,
        string windowsRoot, AndroidDirectoryEntry[] selection, Action beginCommittedAttempt, CancellationToken token)
    {
        await using var lease = await _devices.AcquireFastReadLeaseAsync(session, token);
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, lease.RevocationToken);
        CancellationToken active = live.Token;
        active.ThrowIfCancellationRequested();
        var admission = FastDownloadAdmission.Capture(session.Device, lease.Generation, androidRoot, selection, windowsRoot);
        using var held = await Task.Run(() => WindowsTransferDestinationScope.Hold(windowsRoot, _devices.BlockUsbForUnconfirmedDestination), active);
        ShowStatus(P("إعداد خطة النسخ السريع…", "Preparing the fast copy plan…"),
            P("نقرأ الأسماء وأحجام الملفات فقط. لم يبدأ النسخ.", "Reading names and file lengths only. Copying has not started."));
        SetJobProgress();
        var snapshot = await Task.Run(async () => await AdbSelectedReaderSession.ObservePlanAsync(admission,
            lease.ReadCurrentGeneration, lease.Bundle, lease.Server, lease.RevocationToken, active), active);
        offer.RequireApprovedPlan(VerificationPolicy.ExplicitSizeOnlyUnverified, snapshot.Plan);
        var review = await Task.Run(() => WindowsFastSelectedDestinationReview.Observe(admission, snapshot,
            active, _devices.BlockUsbForUnconfirmedDestination), active);

        FastCopyNameChoice[]? decisions = [];
        if (review.Names.Conflicts.Count != 0)
        {
            FastTreeNameReviewDialog conflict = new(RootGrid.XamlRoot, review.Names.Conflicts)
            {
                PrimaryButtonText = L("متابعة", "Continue"),
                CloseButtonText = L("إلغاء", "Cancel"),
            };
            decisions = conflict.ChoicesFor(await ShowRecoveryDialogAsync(conflict, active));
        }
        if (decisions is null)
        {
            ShowStatus(P("أُلغيت المراجعة", "Review canceled"), P("لم يبدأ النسخ.", "Copying did not start."));
            return;
        }
        var approved = review.Names.Approve(decisions);
        var copied = approved.Decisions.Where(row => row.FinalRelativePath is not null
            && snapshot.Plan.Entries[row.EntryIndex].Kind == TransferEntryKind.File).ToArray();
        if (copied.Length == 0)
        {
            ShowStatus(P("لا ملفات للنسخ", "No files to copy"),
                P("تخطّيت كل الملفات؛ لم يُثبّت القارئ ولم تُنسخ ملفات.", "All files were skipped; no reader was installed and no files were copied."));
            return;
        }
        int folders = snapshot.Plan.Entries.Count(static row => row.Kind == TransferEntryKind.Directory);
        long bytes = copied.Sum(row => snapshot.Plan.Entries[row.EntryIndex].Length);
        var (confirm, consent) = CreateSelectedFastInstallDialog(session, admission, copied.Length, folders, bytes);
        if (await ShowRecoveryDialogAsync(confirm, active) != ContentDialogResult.Primary || consent.IsChecked != true)
        {
            ShowStatus(P("أُلغي النسخ السريع", "Fast copy canceled"), P("لم يُثبّت القارئ ولم يبدأ النسخ.", "The reader was not installed and copying did not start."));
            return;
        }
        active.ThrowIfCancellationRequested();
        var accepted = FastSelectedReaderInstallApproval.ApproveForThisCopy(approved);
        beginCommittedAttempt();
        ShowStatus(P("النسخ السريع…", "Fast copy…"),
            P("إعداد قارئ المهمة ثم فحص الأطوال. المحتوى لا يُقارَن بـ SHA-256.", "Preparing the reader, then checking lengths. Contents are not compared with SHA-256."));
        SetJobProgress(activityOnly: true);
        WindowsFastSelectedCopyProgress observation = new();
        WindowsFastSelectedCopySnapshot? lastSnapshot = null;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(120);
        timer.IsRepeating = true;
        timer.Tick += RefreshMeter;
        timer.Start();
        WindowsFastSelectedCopyReceipt result;
        try
        {
            result = await Task.Run(async () =>
            {
                active.ThrowIfCancellationRequested();
                using var evidence = WindowsSelectedReaderInstallJournal.OpenDefaultJobs();
                IFastSelectedDownloadSource source = await AdbSelectedReaderSession.DeployAsync(accepted, snapshot,
                    lease.ReadCurrentGeneration, lease.Bundle, lease.Server, evidence, lease.RevocationToken, active);
                return await review.CopyAsync(approved, OwnedJobDirectory(), source, lease.RevocationToken, active,
                    _devices.BlockUsbForUnconfirmedDestination, observation);
            }, active);
        }
        finally
        {
            timer.Stop();
            timer.Tick -= RefreshMeter;
        }
        active.ThrowIfCancellationRequested();
        if (_closed) return;
        _lastSelectedFastCopy = result;
        ReportButton.Visibility = Visibility.Visible;
        ShowSelectedFastCompletionProgress();
        ShowStatus(P("اكتمل النسخ السريع · دون تحقق من المحتوى", "Fast copy complete · Contents not verified"),
            SelectedFastSummary(result));

        void RefreshMeter(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            if (_closed || active.IsCancellationRequested || observation.Read() is not { } current || current == lastSnapshot) return;
            lastSnapshot = current;
            PresentSelectedFastProgress(current, copied.Length, bytes);
        }
    }

    private void PresentSelectedFastProgress(WindowsFastSelectedCopySnapshot current, int fileTotal, long byteTotal)
    {
        long written = current.PublishedBytes + current.WrittenFileBytes;
        string byteCounts = LeftToRightText($"{BatchSizeText.Format(written)} / {BatchSizeText.Format(byteTotal)}");
        UiPhrase counts = P($"نُسخ وفُحص طوله: {current.PublishedFiles:N0} من {fileTotal:N0} ملف · بايتات كُتبت: {byteCounts}",
            $"Copied and length-checked: {current.PublishedFiles:N0} of {fileTotal:N0} files · Bytes written: {byteCounts}");
        ShowStatus(current.FinalReview
            ? P("مراجعة مسارات النسخ السريع وحفظ النتيجة…", "Reviewing Fast copy paths and saving the result…")
            : P("النسخ السريع · فحص الطول فقط", "Fast copy · Length check only"), counts);
        // Counts describe copy work, not SHA-256 or success. Hold the final point until the actual receipt returns.
        double? ratio = byteTotal > 0 && written < byteTotal ? PhasePercentage(written, byteTotal)
            : PhasePercentage(current.PublishedFiles, fileTotal);
        if (byteTotal > 0 && written == byteTotal && current.PublishedFiles != fileTotal)
            ratio = 99; // All bytes are staged; publication or an empty file may still be outstanding.
        SetJobProgress(ratio, phaseLabel: L("السريع", "Fast"));

        if (current.SourcePath is not { } path) { HideFileProgress(); return; }
        string name = "\u2068" + Path.GetFileName(path) + "\u2069";
        string text = L($"الملف: {name}", $"File: {name}");
        if (PhasePercentage(current.WrittenFileBytes, current.FileLength) is double fileRatio)
        {
            string fileCounts = LeftToRightText($"{BatchSizeText.Format(current.WrittenFileBytes)} / {BatchSizeText.Format(current.FileLength)}");
            text += $" · {LeftToRightText(PercentageText(fileRatio))} · {fileCounts}";
        }
        FileProgressRow.Visibility = Visibility.Visible;
        FileProgressNameText.Text = text;
        ToolTipService.SetToolTip(FileProgressNameText, text);
    }

    private void ShowSelectedFastCompletionProgress() =>
        SetJobProgress(phaseLabel: L("السريع", "Fast"), lengthOnlyCompleted: true);

    private (ContentDialog Dialog, CheckBox Consent) CreateSelectedFastInstallDialog(SelectedUsbSession session,
        FastDownloadAdmission admission, int copied, int folders, long bytes)
    {
        StackPanel body = new() { Spacing = 9 };
        body.Children.Add(CopyReviewText(L($"هاتف USB: {session.Device.Model} — {session.Device.MaskedSerial}",
            $"USB phone: {session.Device.Model} — {session.Device.MaskedSerial}")));
        AddCopyReviewSection(body, L("المصدر · الهاتف", "Source · Phone"), CopyReviewPath(admission.SourceRoot.Canonical));
        AddCopyReviewSection(body, L("الوجهة · هذا الكمبيوتر", "Destination · This PC"), CopyReviewPath(admission.WindowsRoot));
        body.Children.Add(CopyReviewText(L($"{copied:N0} ملف للنسخ · {folders:N0} مجلد في الخطة · {BatchSizeText.Format(bytes)}",
            $"{copied:N0} files to copy · {folders:N0} folders in the plan · {BatchSizeText.Format(bytes)}")));
        body.Children.Add(CopyReviewText(L("النسخ السريع يفحص الطول، ولا يقارن محتوى الملفات. الأصول تبقى ولا تُستبدل الملفات الموجودة.",
            "Fast copy checks length, not file contents. Originals are kept and existing files are not replaced.")));
        var disclosure = L("أوافق لهذه المهمة فقط على وضع قارئ مدمج للقراءة فقط في مجلد تقني خاص على الهاتف. التطبيق لا يزيل القارئ تلقائيًا.",
            "For this job only, allow the built-in read-only helper to be placed in a private technical folder on the phone. The app does not remove it automatically.");
        var consent = new CheckBox { Content = CopyReviewText(disclosure), IsChecked = false };
        AutomationProperties.SetName(consent, disclosure);
        AutomationProperties.SetAutomationId(consent, "SelectedFastInstallConsent");
        body.Children.Add(consent);
        var dialog = SelectedFastDialog(L("موافقة النسخ السريع", "Approve fast copy"), L("ابدأ النسخ السريع", "Start fast copy"), body);
        dialog.IsPrimaryButtonEnabled = false;
        consent.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        consent.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        return (dialog, consent);
    }

    private ContentDialog CreateSelectedFastReportDialog(WindowsFastSelectedCopyReceipt result)
    {
        StackPanel body = new() { Spacing = 9 };
        body.Children.Add(CopyReviewText(L("فُحص طول الملفات المنسوخة فقط؛ لم تُقارَن بصمة SHA-256.",
            "Only copied file lengths were checked. No SHA-256 content comparison was performed.")));
        body.Children.Add(CopyReviewText(SelectedFastSummary(result).Value));
        body.Children.Add(CopyReviewText(L($"مجلدات جديدة: {result.CreatedDirectories:N0} · موجودة: {result.ReusedDirectories:N0} · {BatchSizeText.Format(result.Bytes)}",
            $"Folders created: {result.CreatedDirectories:N0} · reused: {result.ReusedDirectories:N0} · {BatchSizeText.Format(result.Bytes)}")));
        return new ContentDialog { XamlRoot = RootGrid.XamlRoot, Title = L("تقرير النسخ السريع", "Fast copy report"),
            Content = RecoveryReviewDialog.ScrollBody(body, RootGrid.XamlRoot), CloseButtonText = L("إغلاق", "Close") };
    }

    private ContentDialog SelectedFastDialog(string title, string primary, StackPanel body) =>
        new() { XamlRoot = RootGrid.XamlRoot, Title = title, PrimaryButtonText = primary,
            CloseButtonText = L("إلغاء", "Cancel"), DefaultButton = ContentDialogButton.Close,
            Content = RecoveryReviewDialog.ScrollBody(body, RootGrid.XamlRoot) };

    private static UiPhrase SelectedFastSummary(WindowsFastSelectedCopyReceipt result) =>
        P($"نُسخ وفُحص طوله: {result.Copied:N0} · تخطٍّ بلا مقارنة: {result.Skipped:N0}",
            $"Copied and length-checked: {result.Copied:N0} · Skipped without comparison: {result.Skipped:N0}");
}
