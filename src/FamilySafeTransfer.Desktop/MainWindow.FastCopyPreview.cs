#if FST_FAST_COPY_MAIN_WINDOW_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private string? _fastPreviewResultRoot;

    private void InitializeSyntheticPreview()
    {
        LanguageToggleButton.Visibility = Visibility.Visible;
        var source = new FastCopySyntheticSource();
        _androidItems = source.Selection().Select(entry => new AndroidBrowserItem(entry)).ToArray();
        AndroidEntriesList.ItemsSource = _androidItems;
        AndroidEmptyState.Visibility = Visibility.Collapsed;
        UpdateSelectionSummaries();
        _showAndroidPane = true;
        UpdateLayoutForWidth(RootGrid.ActualWidth);
    }

    private async Task PresentSyntheticPreviewOutputAsync(string path)
    {
        try
        {
            var items = await Task.Run(() =>
            {
                if (!TryValidateLocalFolder(path, out _)) throw new IOException("FAST_PREVIEW_OUTPUT_UNAVAILABLE");
                return EnumerateWindowsDirectory(path, _lifetimeCancellation.Token);
            }, _lifetimeCancellation.Token);
            if (_closed) return;
            _fastPreviewResultRoot = path;
            WindowsDestinationTextBox.Text = path;
            _windowsItems = items;
            WindowsEntriesList.ItemsSource = items;
            WindowsEmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _showAndroidPane = false;
            UpdateLayoutForWidth(RootGrid.ActualWidth);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (IsExpected(error) || error is InvalidDataException)
        {
            if (_closed) return;
            // A listing failure never clears or reclassifies the actual copy report.
            WindowsDestinationTextBox.Text = path;
            _windowsItems = [];
            WindowsEntriesList.ItemsSource = _windowsItems;
            WindowsEmptyState.Visibility = Visibility.Visible;
            SetLocalizedLabel(WindowsEmptyTitle, P("تعذّر عرض مجلد الاختبار", "Could not list the test folder"));
            SetLocalizedLabel(WindowsEmptyDetail, P("التقرير ما زال متاحًا.", "The report remains available."));
        }
        if (!_closed) UpdateSelectionSummaries();
    }

    private async Task BrowseSyntheticPreviewAsync(bool phone)
    {
        if (_closed || _fastMainLive || _fastMainRoot is null || _dialogOpen || _transferInProgress) return;
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        var (dialog, _, folder) = CreateSyntheticPreviewFolderDialog(phone, lifetime);
        try
        {
            if (await dialog.PickAsync(ShowRecoveryDialogAsync) is not { } path
                || !string.Equals(path, folder?.Path, StringComparison.Ordinal)) return;
            if (phone)
            {
                _showAndroidPane = true;
                UpdateLayoutForWidth(RootGrid.ActualWidth);
            }
            else
            {
                // The synthetic result path comes only from an executed fixture, never from user input.
                await PresentSyntheticPreviewOutputAsync(path);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private (BrowseFolderDialog Dialog, BrowsePlace Root, BrowsePlace? Folder) CreateSyntheticPreviewFolderDialog(
        bool phone, CancellationTokenSource lifetime)
    {
        BrowsePlace root = new(phone ? L("هاتف المعاينة", "Preview phone") : L("نتائج المعاينة", "Preview results"), null);
        BrowsePlace? folder = phone
            ? new(L("ملفات الاختبار", "Test files"), FastCopySyntheticSource.Root.Canonical)
            : _fastPreviewResultRoot is { } resultPath ? new(L("آخر نتيجة", "Latest result"), resultPath) : null;
        BrowseFolderDialog dialog = new(RootGrid.XamlRoot,
            phone ? L("استعراض هاتف المعاينة", "Browse preview phone") : L("استعراض نتائج المعاينة", "Browse preview results"),
            root, null, ReadScopeAsync, IsExpected, lifetime);
        return (dialog, root, folder);

        Task<BrowsePage> ReadScopeAsync(BrowsePlace place, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (place == root) return Task.FromResult(new BrowsePage(root, null, folder is null ? [] : [folder]));
            if (folder is not null && folder == place) return Task.FromResult(new BrowsePage(folder, root, []));
            throw new IOException("FAST_MAIN_PREVIEW_BROWSE_OUTSIDE_FIXTURE");
        }
    }

    private (ContentDialog Dialog, RadioButton Full, RadioButton Quick) CreateFastMainModeDialog(CopyModeOffer offer)
    {
        StackPanel body = new() { Spacing = 6 };
        body.Children.Add(CopyReviewText(_fastMainLive
            ? L("ثلاثة ملفات اختبار مثبّتة فقط.", "Only three pinned test files.")
            : L("ثلاثة ملفات تجريبية · بلا هاتف.", "Three test files · no phone connection.")));
        RadioButton full = MakeChoice(
            L("نسخ موثّق · SHA-256", "Verified copy · SHA-256"),
            L("يقارن المحتوى ويتخطّى المطابق.", "Checks content and skips matches."));
        full.IsChecked = true;
        RadioButton quick = MakeChoice(
            L("نسخ سريع · فحص الطول فقط", "Fast copy · Length check only"),
            L("يفحص الطول، دون مقارنة المحتوى.", "Checks length without comparing content."));
        quick.IsEnabled = offer.CanSelectLengthOnly;
        body.Children.Add(full);
        body.Children.Add(quick);
        body.Children.Add(CopyReviewText(L("الأصول تبقى · لا استبدال.", "Keeps originals · no replacement.")));
        ContentDialog dialog = FastMainDialog(L("اختَر طريقة النسخ", "Choose a copy mode"), L("متابعة", "Continue"), body);
        dialog.DefaultButton = ContentDialogButton.Primary;
        return (dialog, full, quick);

        static RadioButton MakeChoice(string title, string details)
        {
            StackPanel content = new() { Spacing = 1 };
            content.Children.Add(BatchReportDialog.Heading(title, 14));
            TextBlock description = CopyReviewText(details);
            description.FontSize = 12;
            content.Children.Add(description);
            RadioButton choice = new() { Content = content, GroupName = "FastMainMode", HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(choice, title);
            AutomationProperties.SetHelpText(choice, details);
            return choice;
        }
    }

    private static UiPhrase FastPreviewOutcome(FastDownloadLabOutcome outcome) => outcome switch
    {
        FastDownloadLabOutcome.CompletedWithoutContentCheck => P("اكتمل النسخ السريع", "Fast copy complete"),
        FastDownloadLabOutcome.CompletedWithSkips => P("اكتمل النسخ السريع مع التخطي", "Fast copy complete with skips"),
        FastDownloadLabOutcome.Cancelled => P("أُلغي النسخ السريع", "Fast copy canceled"),
        _ => P("النسخ السريع يحتاج مراجعة", "Fast copy needs review"),
    };

    private static UiPhrase FastMainSummary(FastDownloadLabReport report)
    {
        int copied = report.Items.Count(item => item.State == FastDownloadLabItemState.CopiedLengthChecked);
        int skipped = report.Items.Count(item => item.State == FastDownloadLabItemState.SkippedExistingUncompared);
        return P($"{copied:N0} نُسخ وفُحص طوله • {skipped:N0} تخطٍّ بلا مقارنة • لم يُفحص المحتوى.",
            $"{copied:N0} copied and length-checked • {skipped:N0} skipped without comparison • content not checked.");
    }

    private ContentDialog CreateFastMainReportDialog(FastDownloadLabReport report)
    {
        int Count(FastDownloadLabItemState state) => report.Items.Count(item => item.State == state && item.Kind == TransferEntryKind.File);
        StackPanel body = new() { Spacing = 12 };
        body.Children.Add(BatchReportDialog.Heading(FastPreviewOutcome(report.Outcome).Value, 18));
        body.Children.Add(CopyReviewText(L("فحص الطول فقط. لم تُقارن بصمات المحتوى.", "Length check only. Content hashes were not compared.")));
        List<(string Label, int Value)> metrics =
        [
            (L("ملف في الخطة", "Files planned"), report.Items.Count(item => item.Kind == TransferEntryKind.File)),
            (L("نُسخ وفُحص طوله", "Copied and length-checked"), Count(FastDownloadLabItemState.CopiedLengthChecked)),
        ];
        AddIssue(FastDownloadLabItemState.SkippedExistingUncompared, L("تخطٍّ بلا مقارنة", "Skipped without comparison"));
        AddIssue(FastDownloadLabItemState.Unconfirmed, L("غير مؤكّد", "Unconfirmed"));
        AddIssue(FastDownloadLabItemState.NotStarted, L("لم يبدأ", "Not started"));
        body.Children.Add(BatchReportDialog.CountGrid(metrics.ToArray()));
        body.Children.Add(ReportDisclosure.Create(L("تفاصيل الملفات والمجلدات", "File and folder details"), () => new RecoveryPagedList(page =>
        {
            const int pageSize = BatchTransferReport.PageSize;
            int offset = page * pageSize;
            string[] rows = report.Items.Skip(offset).Take(pageSize).Select(DescribeFastResult).ToArray();
            return (rows, report.Items.Count, rows.Length == 0 ? 0 : offset + 1, offset + rows.Length,
                Math.Max(1, (report.Items.Count + pageSize - 1) / pageSize));
        }, L("نتائج النسخ السريع", "Fast copy results"))));
        return new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, Title = L("تقرير النسخ السريع", "Fast copy report"),
            FlowDirection = ReadingDirection, Language = LanguageTag, Content = ReportDisclosure.CreateBody(body, RootGrid.XamlRoot),
            CloseButtonText = L("إغلاق", "Close"), DefaultButton = ContentDialogButton.Close,
        };

        void AddIssue(FastDownloadLabItemState state, string label)
        {
            int value = Count(state);
            if (value > 0) metrics.Add((label, value));
        }
    }

    private static string DescribeFastResult(FastDownloadLabItem row)
    {
        string state = row.State switch
        {
            FastDownloadLabItemState.CopiedLengthChecked => L("نُسخ وفُحص طوله", "Copied and length-checked"),
            FastDownloadLabItemState.SkippedExistingUncompared => L("تخطٍّ بسبب الاسم بلا مقارنة", "Skipped by name without comparison"),
            FastDownloadLabItemState.DirectoryReady => L("مجلد جاهز", "Folder ready"),
            FastDownloadLabItemState.NotStarted => L("لم يبدأ", "Not started"),
            _ => L("لم يتم تأكيده", "Not confirmed"),
        };
        return $"{row.DestinationRelativePath}\n{state}";
    }
}
#endif
