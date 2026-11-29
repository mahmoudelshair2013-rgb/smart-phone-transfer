#if FST_G3_REPORT_LAB
using System.Text.Json;
using FamilySafeTransfer.Adb;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private async Task CheckLanguagePresentationAsync(string output, BatchTransferReport current, BatchTransferReport history,
        string savedPath, SavedJobCatalog catalog, BatchTransferPlan plan, CancellationToken token)
    {
        if (FromPreference("en") != InterfaceLanguage.English || FromPreference("ar") != InterfaceLanguage.Arabic
            || FromPreference(null) != InterfaceLanguage.Arabic || FromPreference(1) != InterfaceLanguage.Arabic
            || FromPreference("unexpected") != InterfaceLanguage.Arabic || IsEnglish)
            throw new IOException("SYNTHETIC_LANGUAGE_PREFERENCE");

        string windowsPath = plan.Plan.Destination.Root;
        string androidPath = plan.Plan.Source.Root;
        WindowsDestinationTextBox.Text = windowsPath;
        AndroidPathTextBox.Text = androidPath;
        AndroidBrowserItem androidFolder = new(new(CanonicalAndroidPath.Parse(androidPath + "/Mixed-اختبار"), AndroidDirectoryEntryKind.Directory));
        WindowsBrowserItem windowsFolder = new("Mixed-اختبار", Path.Combine(windowsPath, "Mixed-اختبار"),
            WindowsBrowserItemKind.Directory, null, DateTimeOffset.UnixEpoch);
        AndroidEntriesList.ItemsSource = _androidItems = [androidFolder];
        WindowsEntriesList.ItemsSource = _windowsItems = [windowsFolder];
        AndroidEntriesList.SelectedIndex = WindowsEntriesList.SelectedIndex = 0;
        AdbDeviceDescriptor phone = new("SYNTHETIC-LANGUAGE-PHONE", AdbDeviceState.Authorized, null, "Synthetic Android",
            null, "1", true);
        _updatingDevices = true;
        try
        {
            DeviceSelector.ItemsSource = new DeviceChoice[] { new(phone) };
            DeviceSelector.SelectedIndex = 0;
        }
        finally { _updatingDevices = false; }
        AndroidEmptyState.Visibility = WindowsEmptyState.Visibility = Visibility.Collapsed;
        SetLocalizedLabel(DeviceSummaryTitle, P("عرض اصطناعي — لا هاتف", "Synthetic preview — no phone"));
        SetLocalizedLabel(DeviceSummarySubtitle, P("معاينة اختبار اللغة فقط", "Language test preview only"));
        _lastReport = current;
        ShowStatus(BatchReportDialog.OutcomeTitlePhrase(current.Outcome), BatchReportDialog.FileSummaryPhrase(current.Counts));
        SetJobProgress(100, verified: true);
        ReportButton.Visibility = Visibility.Visible;

        _transferInProgress = true;
        UpdateActions();
        if (LanguageToggleButton.IsEnabled || TryToggleInterfaceLanguage())
            throw new IOException("SYNTHETIC_LANGUAGE_BUSY_TRANSFER");
        _transferInProgress = false;
        _dialogOpen = true;
        if (TryToggleInterfaceLanguage()) throw new IOException("SYNTHETIC_LANGUAGE_BUSY_DIALOG");
        _dialogOpen = false;
        UpdateActions();

        var captions = new List<string>();
        var dialogs = new List<object>();
        foreach (InterfaceLanguage language in new[] { InterfaceLanguage.Arabic, InterfaceLanguage.English, InterfaceLanguage.Arabic })
        {
            if (ActiveLanguage != language && !TryToggleInterfaceLanguage())
                throw new IOException("SYNTHETIC_LANGUAGE_SWITCH_REFUSED");
            string reportTitle = IsEnglish ? "Copy and verification report" : "تقرير النسخ والتحقق";
            if (RootGrid.FlowDirection != ReadingDirection || RootGrid.Language != LanguageTag
                || (string)WindowsPaneTab.Content != (IsEnglish ? "Computer" : "الكمبيوتر")
                || DeviceSelector.PlaceholderText != (IsEnglish ? "Select a USB phone" : "اختيار هاتف USB")
                || AutomationProperties.GetName(LanguageToggleButton) != (IsEnglish ? "التبديل إلى العربية" : "Switch to English")
                || AutomationProperties.GetName(ChooseAndroidFolderButton) != (IsEnglish ? "Browse Android folders" : "استعراض مجلدات هاتف Android")
                || windowsFolder.TypeLabel != (IsEnglish ? "Folder" : "مجلد") || androidFolder.TypeLabel != windowsFolder.TypeLabel
                || windowsFolder.NameAlignment != NameTextAlignment || androidFolder.NameAlignment != NameTextAlignment
                || DeviceSelector.SelectedItem is not DeviceChoice selected || !ReferenceEquals(selected.Descriptor, phone)
                || OperationStageText.Text != (IsEnglish ? "Copy and final audit complete" : "اكتمل النسخ والتحقق والتدقيق")
                || OperationPercentageText.Text != (IsEnglish ? "Job: 100%" : "المهمة: 100%")
                || !ReferenceEquals(AndroidEntriesList.SelectedItem, androidFolder)
                || !ReferenceEquals(WindowsEntriesList.SelectedItem, windowsFolder)
                || AndroidPathTextBox.Text != androidPath || WindowsDestinationTextBox.Text != windowsPath
                || !ReferenceEquals(_lastReport, current))
                throw new IOException("SYNTHETIC_LANGUAGE_VIEW_NOT_REPROJECTED");
            captions.Add(LanguageTag);
            if (captions.Count == 3) break;

            foreach (var size in new[] { (Width: 1000, Height: 720, Theme: ElementTheme.Light),
                                         (Width: 440, Height: 400, Theme: ElementTheme.Dark) })
            {
                RootGrid.RequestedTheme = size.Theme;
                RootGrid.Background = new SolidColorBrush(size.Theme == ElementTheme.Dark
                    ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 243, 243, 243));
                double scale = RootGrid.XamlRoot.RasterizationScale;
                AppWindow.Resize(new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale)));
                await Task.Delay(350, token);
                UpdateLayoutForWidth(RootGrid.ActualWidth);
                RootGrid.UpdateLayout();
                CheckShellAlignment();
                CheckWideProgressTrack();
                foreach (FrameworkElement element in new FrameworkElement[] { LanguageToggleButton, DeviceSelector, OperationPercentageText })
                {
                    var bounds = element.TransformToVisual(RootGrid).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
                    if (element.ActualWidth <= 0 || element.ActualHeight <= 0 || bounds.X < -1 || bounds.Y < -1
                        || bounds.Right > RootGrid.ActualWidth + 1 || bounds.Bottom > RootGrid.ActualHeight + 1)
                        throw new IOException("SYNTHETIC_LANGUAGE_CONTROL_OUTSIDE_WINDOW");
                }
                string prefix = $"{LanguageTag}-{size.Theme}-{size.Width}x{size.Height}";
                await CaptureG3FooterAsync(Path.Combine(output, prefix + "-main.png"));
                var report = new BatchReportDialog(RootGrid.XamlRoot, current, savedPath);
                if (!Equals(report.Title, reportTitle) || report.FlowDirection != ReadingDirection
                    || report.EntryDetails.IsExpanded || report.EntriesView is not null || report.EvidenceDetails.IsExpanded)
                    throw new IOException("SYNTHETIC_LANGUAGE_REPORT");
                dialogs.Add(await CaptureSyntheticDialogAsync(report, Path.Combine(output, prefix + "-report.png")));
            }

            var historical = new BatchReportDialog(RootGrid.XamlRoot, history, null);
            var picker = new RecoveryCatalogDialog(RootGrid.XamlRoot, catalog, forReports: true);
            var (review, _) = CreateCopyPlanPreview(plan, null, []);
            if (!Equals(historical.Title, reportTitle) || historical.FlowDirection != ReadingDirection
                || !Equals(picker.Title, IsEnglish ? "Previous reports" : "التقارير السابقة") || picker.IsPrimaryButtonEnabled
                || !Equals(review.Title, IsEnglish ? "Review copy to PC" : "مراجعة النسخ إلى الكمبيوتر")
                || review.FlowDirection != ReadingDirection)
                throw new IOException("SYNTHETIC_LANGUAGE_DIALOG_TEXT");
            dialogs.Add(await CaptureSyntheticDialogAsync(review, Path.Combine(output, LanguageTag + "-copy-review.png")));
            dialogs.Add(await CaptureSyntheticDialogAsync(picker, Path.Combine(output, LanguageTag + "-history.png")));
            using CancellationTokenSource preview = CancellationTokenSource.CreateLinkedTokenSource(token);
            BrowsePlace root = new("Mixed-اختبار", androidPath);
            var browse = new BrowseFolderDialog(RootGrid.XamlRoot, L("استعراض الهاتف", "Browse the phone"), root, null,
                (_, _) => Task.FromResult(new BrowsePage(root, null, [])), IsExpected, preview);
            await browse.NavigateAsync(root);
            if (browse.PresentedPath != androidPath || browse.FlowDirection != ReadingDirection
                || browse.PrimaryButtonText != (IsEnglish ? "Use this folder" : "استخدام هذا المجلد"))
                throw new IOException("SYNTHETIC_LANGUAGE_BROWSE");
            dialogs.Add(await CaptureSyntheticDialogAsync(browse, Path.Combine(output, LanguageTag + "-browse.png")));
        }
        await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
        {
            Status = "PASS", SyntheticOnly = true, PhoneProcessesStarted = false, PreferenceWrites = false, Languages = captions,
            SelectionsPreserved = true, DeviceDescriptorPreserved = true, ReportObjectPreserved = true, LiveUI = true, ButtonDisabledWhileBusy = true,
            MainCaptures = 4, Dialogs = dialogs,
        }, new JsonSerializerOptions { WriteIndented = true }), token);
    }
}
#endif
