using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private bool _layoutAcceptanceActive;
    // Explicit developer acceptance mode; normal launches never capture images or write diagnostics.
    private async Task<bool> RunLayoutAcceptanceIfRequestedAsync()
    {
        string? argument = Environment.GetCommandLineArgs().FirstOrDefault(v => v.StartsWith("--layout-acceptance=", StringComparison.Ordinal));
        if (argument is null) return false;
        _layoutAcceptanceActive = true;
        string output = Path.GetFullPath(argument["--layout-acceptance=".Length..]);
        Directory.CreateDirectory(output);
        DeviceSummaryTitle.Text = "هاتف تجريبي — ••••TEST";
        DeviceSummarySubtitle.Text = "بيانات عرض اصطناعية — اختبار التخطيط فقط";
        WindowsDestinationTextBox.Text = @"C:\Synthetic Data\مثال طويل 😀";
        AndroidPathTextBox.Text = "/storage/emulated/0/مثال طويل 😀";
        _windowsItems = Enumerable.Range(0, 100).Select(i => new WindowsBrowserItem(
            $"{i:D3} — ملف اصطناعي باسم عربي طويل للغاية لاختبار عدم التداخل 😀.bin",
            $@"C:\Synthetic Data\{i:D3}.bin", WindowsBrowserItemKind.File, 2048 + i, DateTimeOffset.UtcNow)).ToArray();
        _androidItems = Enumerable.Range(0, 100).Select(i => new AndroidBrowserItem(new AndroidDirectoryEntry(
            CanonicalAndroidPath.Parse($"/storage/emulated/0/{i:D3} — ملف اصطناعي طويل للغاية لاختبار النص 😀.bin"),
            AndroidDirectoryEntryKind.File))).ToArray();
        ApplyWindowsFilter(); ApplyAndroidFilter();
        WindowsEntriesList.SelectAll(); AndroidEntriesList.SelectAll();
        if (WindowsEntriesList.SelectedItems.Count != 100 || AndroidEntriesList.SelectedItems.Count != 100)
            throw new InvalidOperationException("Native multi-selection acceptance failed.");
        OperationStageText.Text = "مثال اصطناعي لتقدم مرحلة النقل والتحقق";
        OperationDetailText.Text = "بيانات عرض فقط — لا يُنفّذ نقل أثناء فحص التصميم";
        SetJobProgress(42);
        CancelTransferButton.Visibility = ReportButton.Visibility = Visibility.Visible;
        List<object> results = [];
        (int Width, int Height, bool Phone)[] sizes = [(1360, 720, false), (1000, 720, false),
            (600, 720, false), (440, 720, false), (600, 480, false), (440, 400, true)];
        foreach (ElementTheme theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            foreach (var size in sizes)
            {
                RootGrid.RequestedTheme = theme;
                // RenderTargetBitmap captures XAML only; use Mica's solid fallback for the capture.
                RootGrid.Background = new SolidColorBrush(theme == ElementTheme.Dark
                    ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 243, 243, 243));
                _showAndroidPane = size.Phone;
                double scale = RootGrid.XamlRoot.RasterizationScale;
                AppWindow.Resize(new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale)));
                await Task.Delay(900);
                UpdateLayoutForWidth(RootGrid.ActualWidth);
                UploadButton.IsEnabled = DownloadButton.IsEnabled = true;
                RootGrid.UpdateLayout();
                RenderTargetBitmap bitmap = new();
                await bitmap.RenderAsync(RootGrid);
                byte[] bytes = (await bitmap.GetPixelsAsync()).ToArray();
                await using FileStream file = File.Create(Path.Combine(output, $"{theme}-{size.Width}x{size.Height}-{size.Phone}.png"));
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
                await encoder.FlushAsync();
                List<string> outside = [];
                foreach (FrameworkElement element in new FrameworkElement[] { DeviceSelector, WindowsCard, AndroidCard, DownloadButton, UploadButton, OperationStageText })
                {
                    if (!IsVisibleInTree(element)) continue;
                    var bounds = element.TransformToVisual(RootGrid).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                    if (bounds.X < -1 || bounds.Y < -1 || bounds.Right > RootGrid.ActualWidth + 1 || bounds.Bottom > RootGrid.ActualHeight + 1)
                        outside.Add(element.Name);
                }
                results.Add(new
                {
                    Theme = theme.ToString(),
                    Width = RootGrid.ActualWidth,
                    Height = RootGrid.ActualHeight,
                    Scale = scale,
                    Outside = outside,
                    WindowsVisible = WindowsCard.Visibility == Visibility.Visible,
                    AndroidVisible = AndroidCard.Visibility == Visibility.Visible
                });
            }
        double activeFooterHeight = OperationFooter.ActualHeight;
        CancelTransferButton.Visibility = ReportButton.Visibility = Visibility.Collapsed;
        _devices.BlockUsbForUnconfirmedDestination();
        ShowUsbDiscoveryFailure(FamilySafeTransfer.Adb.AdbUsbIsolationBarrier.EvidenceCode);
        PresentDevices([]); // A late discovery callback must not restore the waiting text or old serial.
        RootGrid.UpdateLayout();
        if (DeviceSummaryTitle.Text != L("اتصال USB متوقف", "USB connection stopped")
            || AndroidEmptyTitle.Text != L("تصفّح الهاتف متوقف", "Phone browsing stopped")
            || !OperationDetailText.Text.Contains(L("الوجهة المختارة", "approved destination"), StringComparison.Ordinal)
            || AndroidPathTextBox.Text.Length != 0 || DeviceSelector.IsEnabled
            || OperationMeter.Visibility != Visibility.Collapsed || OperationMeterRow.ActualHeight > 0.5
            || OperationFooter.ActualHeight >= activeFooterHeight)
            throw new IOException("SYNTHETIC_USB_STOP_OR_COMPACT_FOOTER");
        await File.WriteAllTextAsync(Path.Combine(output, "layout-result.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        Close();
        return true;
    }

    private static bool IsVisibleInTree(FrameworkElement element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement ui && ui.Visibility != Visibility.Visible) return false;
        return true;
    }
}
