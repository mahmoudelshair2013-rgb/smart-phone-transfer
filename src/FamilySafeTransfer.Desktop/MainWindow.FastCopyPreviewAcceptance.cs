#if FST_FAST_COPY_MAIN_WINDOW_LAB
using System.Runtime.InteropServices.WindowsRuntime;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private async Task CaptureFastPreviewChoicesAsync(string root, List<object> captures, CancellationToken token)
    {
        CopyModeOffer offer = CopyModeOffer.ScopedLab(TransferDirection.AndroidToWindows, admittedDestination: true);
        await SizeFastPreviewAsync(ElementTheme.Light, 1000, 720, token);
        captures.Add(await CaptureFastPreviewWindowAsync(Path.Combine(root, "ar-preview.png")));
        using CancellationTokenSource preview = CancellationTokenSource.CreateLinkedTokenSource(token);
        var (browsePhone, phoneRoot, _) = CreateSyntheticPreviewFolderDialog(phone: true, preview);
        await browsePhone.NavigateAsync(phoneRoot);
        captures.Add(await CaptureSyntheticDialogAsync(browsePhone, Path.Combine(root, "ar-browse-preview-phone.png")));
        var (arabic, full, quick) = CreateFastMainModeDialog(offer);
        CheckFastMain(full.IsChecked == true && quick.IsEnabled && !UploadButton.IsEnabled
            && ConfirmCopyMode(offer, full.IsChecked == true, quick.IsChecked == true) == VerificationPolicy.StrictSha256,
            "PREVIEW_DEFAULT_OR_REVERSE");
        var (_, deniedFull, deniedQuick) = CreateFastMainModeDialog(CopyModeOffer.Ordinary(TransferDirection.AndroidToWindows));
        CheckFastMain(deniedFull.IsChecked == true && !deniedQuick.IsEnabled && deniedQuick.IsChecked == false,
            "PREVIEW_UNAVAILABLE_ROUTE");
        CheckRejected(offer, false, false, "COPY_OFFER_EXACTLY_ONE_MODE_REQUIRED");
        CheckRejected(offer, true, true, "COPY_OFFER_EXACTLY_ONE_MODE_REQUIRED");
        CheckRejected(CopyModeOffer.Ordinary(TransferDirection.AndroidToWindows), false, true, "COPY_OFFER_MODE_NOT_AVAILABLE");
        captures.Add(await CaptureSyntheticDialogAsync(arabic, Path.Combine(root, "ar-route-choice.png"), visibleWithoutScrolling: [full, quick]));

        CheckFastMain(TryToggleInterfaceLanguage(), "PREVIEW_LANGUAGE_TO_EN");
        await SizeFastPreviewAsync(ElementTheme.Dark, 440, 400, token);
        var (english, fullEn, quickEn) = CreateFastMainModeDialog(offer);
        CheckFastMain(Equals(english.Title, "Choose a copy mode") && fullEn.IsChecked == true, "PREVIEW_EN_ROUTE");
        quickEn.IsChecked = true;
        CheckFastMain(fullEn.IsChecked != true && quickEn.IsChecked == true && full.IsChecked == true
            && ConfirmCopyMode(offer, fullEn.IsChecked == true, quickEn.IsChecked == true) == VerificationPolicy.ExplicitSizeOnlyUnverified,
            "PREVIEW_ROUTE_EXCLUSIVE");
        captures.Add(await CaptureSyntheticDialogAsync(english, Path.Combine(root, "en-route-choice.png"), visibleWithoutScrolling: [fullEn, quickEn]));
        CheckFastMain(TryToggleInterfaceLanguage() && !IsEnglish, "PREVIEW_LANGUAGE_TO_AR");

        static void CheckRejected(CopyModeOffer offer, bool full, bool quick, string errorCode)
        {
            try { _ = ConfirmCopyMode(offer, full, quick); }
            catch (DomainException error) when (error.Message == errorCode) { return; }
            throw new IOException("FAST_MAIN_PREVIEW_UNAPPROVED_MODE");
        }
    }

    private async Task CaptureFastConflictReviewAsync(string root, List<object> captures, CancellationToken token)
    {
        BatchFileConflict[] single = [new(7, "02-conflict.bin", "02-conflict (2).bin")];
        await SizeFastPreviewAsync(ElementTheme.Light, 440, 400, token);
        var arabic = new ConflictReviewDialog(RootGrid.XamlRoot, single, [], ConflictReviewBasis.DifferentContent, "ابدأ النسخ");
        CheckFastMain(arabic.BulkMenu is null && arabic.FirstVisibleChoice.SelectedIndex == 0
            && arabic.ChoicesFor(ContentDialogResult.Primary) is { Length: 0 }
            && arabic.Explanation.Text.Contains("مختلف", StringComparison.Ordinal)
            && arabic.VisibleAlternateName?.Text == single[0].AlternateRelativePath, "CONFLICT_SINGLE_DEFAULT");
        captures.Add(await CaptureSyntheticDialogAsync(arabic, Path.Combine(root, "ar-conflict-single.png"),
            visibleWithoutScrolling: [arabic.FirstVisibleChoice, arabic.VisibleAlternateName!]));

        CheckFastMain(TryToggleInterfaceLanguage(), "CONFLICT_LANGUAGE_TO_EN");
        await SizeFastPreviewAsync(ElementTheme.Dark, 440, 400, token);
        var english = new ConflictReviewDialog(RootGrid.XamlRoot, single, [7], ConflictReviewBasis.OccupiedName, "Start copy");
        CheckFastMain(english.FirstVisibleChoice.SelectedIndex == 1 && english.Explanation.Text.StartsWith("Content wasn't compared", StringComparison.Ordinal)
            && english.ChoicesFor(ContentDialogResult.Primary) is [7]
            && english.ChoicesFor(ContentDialogResult.None) is null, "CONFLICT_SINGLE_PRIOR_OR_CANCEL");
        captures.Add(await CaptureSyntheticDialogAsync(english, Path.Combine(root, "en-conflict-single.png"),
            visibleWithoutScrolling: [english.FirstVisibleChoice, english.VisibleAlternateName!]));

        CheckFastMain(TryToggleInterfaceLanguage() && !IsEnglish, "CONFLICT_LANGUAGE_TO_AR");
        await SizeFastPreviewAsync(ElementTheme.Dark, 1000, 720, token);
        BatchFileConflict[] multiple = Enumerable.Range(0, 7)
            .Select(i => new BatchFileConflict(i + 10, $"demo-{i:00}.bin", $"demo-{i:00} (2).bin")).ToArray();
        var group = new ConflictReviewDialog(RootGrid.XamlRoot, multiple, [], ConflictReviewBasis.DifferentContent, "ابدأ النسخ");
        CheckFastMain(group.BulkMenu?.Flyout is MenuFlyout { Items.Count: 2 }, "CONFLICT_BULK_MENU");
        Task<ContentDialogResult> showing = group.ShowAsync().AsTask();
        try
        {
            await Task.Delay(180, token);
            group.ApplyToAll(true);
            CheckFastMain(group.ChoicesFor(ContentDialogResult.Primary) is { Length: 7 }, "CONFLICT_BULK_KEEP");
            group.ShowPage(1);
            await Task.Delay(100, token);
            CheckFastMain(group.FirstVisibleChoice.SelectedIndex == 1, "CONFLICT_KEEP_PAGE");
            group.FirstVisibleChoice.SelectedIndex = 0;
            CheckFastMain(group.ChoicesFor(ContentDialogResult.Primary) is [10, 11, 12, 13, 14, 16], "CONFLICT_CHOICE_CHANGE");
            group.ShowPage(0);
            group.ShowPage(1);
            await Task.Delay(100, token);
            CheckFastMain(group.FirstVisibleChoice.SelectedIndex == 0, "CONFLICT_PAGE_RESTORE");
            CheckFastMain(group.ChoicesFor(ContentDialogResult.Primary) is [10, 11, 12, 13, 14, 16], "CONFLICT_PAGE_RESULTS");
            CheckFastMain(group.ChoicesFor(ContentDialogResult.None) is null, "CONFLICT_BACK");
            group.ApplyToAll(false);
            CheckFastMain(group.ChoicesFor(ContentDialogResult.Primary) is { Length: 0 }, "CONFLICT_BULK_SKIP");
            group.ApplyToAll(true);
            group.FirstVisibleChoice.SelectedIndex = 0;
        }
        finally { group.Hide(); await showing; }
        captures.Add(await CaptureSyntheticDialogAsync(group, Path.Combine(root, "ar-conflict-multiple.png"),
            visibleWithoutScrolling: [group.BulkMenu!, group.FirstVisibleChoice]));
    }

    private async Task CheckFastPreviewManualSelectionAsync(string root, CancellationToken token)
    {
        // Exercise the same list, clear action and handler used in the interactive app.
        AndroidBrowserItem existing = _androidItems.Single(item => item.Name == FastCopySyntheticSource.EqualName);
        AndroidBrowserItem fresh = _androidItems.Single(item => item.Name == FastCopySyntheticSource.NewName);
        OnClearAndroidSelectionClicked(AndroidClearSelectionButton, new RoutedEventArgs());
        CheckFastMain(AndroidEntriesList.SelectedItems.Count == 0 && !DownloadButton.IsEnabled && !AndroidClearSelectionButton.IsEnabled, "PREVIEW_CLEAR_SELECTION");
        int priorAttempts = Directory.EnumerateDirectories(root, "copy-*").Count();
        await StartCopyAsync(TransferDirection.AndroidToWindows);
        CheckFastMain(Directory.EnumerateDirectories(root, "copy-*").Count() == priorAttempts, "PREVIEW_EMPTY_SELECTION_EFFECT");

        AndroidEntriesList.SelectedItems.Add(fresh);
        CheckFastMain(DownloadButton.IsEnabled && AndroidClearSelectionButton.IsEnabled, "PREVIEW_MANUAL_SELECT");
        _fastMainScript = new(FastMainMode.Fast, false);
        await StartCopyAsync(TransferDirection.AndroidToWindows);
        CheckFastMain(_lastReport is null && _fastMainReport?.Items is { Count: 1 } one
            && one[0].DestinationRelativePath == fresh.Name && one[0].State == FastDownloadLabItemState.CopiedLengthChecked, "PREVIEW_SINGLE_FILE_PLAN");

        AndroidEntriesList.SelectedItems.Add(existing);
        _fastMainScript = new(FastMainMode.Strict, false);
        await StartCopyAsync(TransferDirection.AndroidToWindows);
        CheckFastMain(_fastMainReport is null && _lastReport is { Outcome: JobOutcome.Verified, Counts: { Files: 2, Copied: 1, Existing: 1 } }, "PREVIEW_MULTI_FILE_PLAN");
        foreach (bool phone in new[] { true, false })
        {
            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var (dialog, scope, folder) = CreateSyntheticPreviewFolderDialog(phone, lifetime);
            await dialog.NavigateAsync(scope);
            CheckFastMain(dialog.FolderCount == 1 && dialog.SelectedPath is null && folder?.Path is not null, "PREVIEW_BROWSE_ROOT");
            await dialog.NavigateAsync(folder!);
            CheckFastMain(dialog.SelectedPath == folder!.Path && dialog.CanGoUp, "PREVIEW_BROWSE_SCOPE");
            await dialog.NavigateAsync(new BrowsePlace("refused", "outside-fixture"));
            CheckFastMain(dialog.SelectedPath is null && !dialog.IsPrimaryButtonEnabled, "PREVIEW_BROWSE_OUTSIDE_ACCEPTED");
        }
    }

    private async Task CaptureFastPreviewReportAsync(string root, List<object> captures, FastMainScript script, CancellationToken token)
    {
        if (script.Mode == FastMainMode.Strict)
        {
            await SizeFastPreviewAsync(ElementTheme.Light, 1000, 720, token);
            BatchTransferReport report = _lastReport ?? throw new IOException("FAST_MAIN_PREVIEW_REPORT_MISSING");
            captures.Add(await CaptureSyntheticDialogAsync(new BatchReportDialog(RootGrid.XamlRoot, report, _lastReportPath),
                Path.Combine(root, "ar-verified-report.png")));
            captures.Add(await CaptureFastPreviewWindowAsync(Path.Combine(root, "ar-verified-result.png")));
            return;
        }
        await SizeFastPreviewAsync(ElementTheme.Dark, 440, 400, token);
        FastDownloadLabReport fast = _fastMainReport ?? throw new IOException("FAST_MAIN_PREVIEW_FAST_REPORT_MISSING");
        if (!script.KeepBoth)
        {
            captures.Add(await CaptureSyntheticDialogAsync(CreateFastMainReportDialog(fast), Path.Combine(root, "ar-fast-report.png")));
            return;
        }
        CheckFastMain(TryToggleInterfaceLanguage() && IsEnglish, "PREVIEW_FAST_RESULT_LANGUAGE");
        ContentDialog english = CreateFastMainReportDialog(fast);
        CheckFastMain(Equals(english.Title, "Fast copy report")
            && OperationDetailText.Text.Contains("content not checked", StringComparison.Ordinal)
            && OperationMeter.Visibility == Visibility.Collapsed, "PREVIEW_FAST_EN_PROOF");
        Expander details = DetailsOf(english);
        CheckFastMain(!details.IsExpanded && details.Content is null, "PREVIEW_FAST_DETAILS_INITIAL_STATE");
        captures.Add(await CaptureSyntheticDialogAsync(english, Path.Combine(root, "en-fast-report.png"),
            visibleWithoutScrolling: [details]));
        ContentDialog expanded = CreateFastMainReportDialog(fast);
        details = DetailsOf(expanded);
        details.IsExpanded = true;
        if (details.Content is not RecoveryPagedList { DisplayedItems: 3 } entries || entries.Navigation.Visibility != Visibility.Collapsed)
            throw new IOException("FAST_MAIN_PREVIEW_FAST_DETAILS_CONTENT");
        captures.Add(await CaptureSyntheticDialogAsync(expanded, Path.Combine(root, "en-fast-details.png"), reveal: entries));
        captures.Add(await CaptureFastPreviewWindowAsync(Path.Combine(root, "en-fast-result.png")));
        CheckFastMain(TryToggleInterfaceLanguage() && !IsEnglish, "PREVIEW_RESTORE_LANGUAGE");

        static Expander DetailsOf(ContentDialog dialog) => dialog.Content is ScrollViewer { Content: StackPanel body }
            ? body.Children.OfType<Expander>().Single()
            : throw new IOException("FAST_MAIN_PREVIEW_FAST_DETAILS_MISSING");
    }

    private async Task SizeFastPreviewAsync(ElementTheme theme, int width, int height, CancellationToken token)
    {
        RootGrid.RequestedTheme = theme;
        RootGrid.Background = new SolidColorBrush(theme == ElementTheme.Dark
            ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 243, 243, 243));
        double scale = RootGrid.XamlRoot.RasterizationScale;
        AppWindow.Resize(new SizeInt32((int)(width * scale), (int)(height * scale)));
        await Task.Delay(350, token);
        UpdateLayoutForWidth(RootGrid.ActualWidth);
        RootGrid.UpdateLayout();
    }

    private async Task<object> CaptureFastPreviewWindowAsync(string path)
    {
        RenderTargetBitmap target = new();
        await target.RenderAsync(RootGrid);
        byte[] data = (await target.GetPixelsAsync()).ToArray();
        CheckFastMain(target.PixelWidth > 0 && target.PixelHeight > 0 && data.Length > 0, "PREVIEW_EMPTY_IMAGE");
        await using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)target.PixelWidth, (uint)target.PixelHeight, 96, 96, data);
        await encoder.FlushAsync();
        return new { File = Path.GetFileName(path), target.PixelWidth, target.PixelHeight };
    }
}
#endif
