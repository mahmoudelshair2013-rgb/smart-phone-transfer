#if FST_G3_REPORT_LAB
using System.Text.Json;
using FamilySafeTransfer.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private const double LayoutFixtureScale = 1.75;
    private const double ReportFixtureFontMultiplier = 1.5;

    private async Task CheckReportAccessibilityAsync(string output, BatchTransferReport report, CancellationToken token)
    {
        double scale = RootGrid.XamlRoot.RasterizationScale;
        AppWindow.Resize(new SizeInt32((int)(1000 * scale), (int)(720 * scale)));
        await Task.Delay(350, token);
        _showAndroidPane = true;
        ReflowWindow(RootGrid.ActualWidth, 1);
        CheckAccess(WindowsCard.Visibility == Visibility.Visible && AndroidCard.Visibility == Visibility.Visible,
            "WIDE_LAYOUT");
        ReflowWindow(RootGrid.ActualWidth, LayoutFixtureScale);
        RootGrid.UpdateLayout();
        CheckAccess(WindowsCard.Visibility == Visibility.Collapsed && AndroidCard.Visibility == Visibility.Visible
            && AndroidPaneTab.IsChecked is true && PaneTabs.Visibility == Visibility.Visible
            && Grid.GetRow(ConnectionActions) == 1 && Grid.GetColumnSpan(ConnectionActions) == 3,
            "LARGE_TEXT_REFLOW");
        ReflowWindow(RootGrid.ActualWidth, 1);
        CheckAccess(WindowsCard.Visibility == Visibility.Visible && AndroidCard.Visibility == Visibility.Visible, "RESTORE_LAYOUT");

        AppWindow.Resize(new SizeInt32((int)(440 * scale), (int)(400 * scale)));
        await Task.Delay(350, token);
        List<object> captures = [];
        for (int i = 0; i < 2; i++)
        {
            if (i > 0) CheckAccess(TryToggleInterfaceLanguage() && IsEnglish, "LANGUAGE");
            RootGrid.RequestedTheme = i == 0 ? ElementTheme.Dark : ElementTheme.Light;
            string locale = LanguageTag;

            BatchReportDialog keyboard = CreateExpandedReport();
            RecoveryPagedList entries = keyboard.EntriesView!;
            await ExerciseReportKeyboardAsync(keyboard, entries, token);

            BatchReportDialog visual = CreateExpandedReport(page: 1);
            RecoveryPagedList final = visual.EntriesView!;
            captures.Add(await CaptureSyntheticDialogAsync(visual, Path.Combine(output, $"{locale}-large-type-report.png"),
                reveal: final.Navigation));
        }
        await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
        {
            Status = "PASS", SyntheticOnly = true, Scope = "G3 app-owned layout and focus; OS settings unchanged",
            DisplayScale = scale, LayoutFixtureScale, ReportFixtureFontMultiplier,
            ReflowAndRestoration = true, KeyboardFocusAndInvokeCases = 2, Captures = captures,
            WindowsTextScaleSettingChanged = false, WindowsContrastThemeChanged = false, Usb = "NOT_RUN",
        }, new JsonSerializerOptions { WriteIndented = true }), token);

        BatchReportDialog CreateExpandedReport(int page = 0)
        {
            var dialog = new BatchReportDialog(RootGrid.XamlRoot, report, savedPath: null) { RequestedTheme = RootGrid.ActualTheme };
            CheckAccess(!dialog.EntryDetails.IsExpanded && dialog.EntriesView is null, "INITIAL_DISCLOSURE");
            CheckAccess(dialog.EntryDetails.Header is TextBlock { TextWrapping: TextWrapping.WrapWholeWords }
                && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(dialog.EntryDetails)), "DISCLOSURE_NAME");
            dialog.EntryDetails.IsExpanded = true;
            if (page != 0) dialog.EntriesView!.ShowPage(page);
            ScaleReportText((FrameworkElement)dialog.Content, ReportFixtureFontMultiplier);
            return dialog;
        }
    }

    private async Task ExerciseReportKeyboardAsync(BatchReportDialog dialog, RecoveryPagedList entries, CancellationToken token)
    {
        Exception? error = null;
        dialog.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(220, token);
                var pager = entries.Navigation;
                var previous = (Button)pager.Children[0];
                var page = (NumberBox)pager.Children[1];
                var next = (Button)pager.Children[2];
                CheckAccess(pager.Visibility == Visibility.Visible && !previous.IsEnabled && next.IsEnabled && page.Value == 1
                    && AutomationProperties.GetName(next) == L("الصفحة التالية", "Next page")
                    && !string.IsNullOrEmpty(AutomationProperties.GetName(page)), "PAGER_INITIAL");
                ScrollViewer viewport = (ScrollViewer)dialog.Content;
                var bounds = pager.TransformToVisual(viewport).TransformBounds(new(0, 0, pager.ActualWidth, pager.ActualHeight));
                viewport.ChangeView(null, Math.Clamp(viewport.VerticalOffset + bounds.Y - 4, 0, viewport.ScrollableHeight), null, true);
                await Task.Delay(130, token);
                CheckAccess(next.Focus(FocusState.Keyboard) && ReferenceEquals(FocusManager.GetFocusedElement(RootGrid.XamlRoot), next),
                    "PAGER_NEXT_FOCUS");
                if (FrameworkElementAutomationPeer.CreatePeerForElement(next)?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
                    throw new IOException("SYNTHETIC_ACCESS_PAGER_INVOKE_UNAVAILABLE");
                invoke.Invoke();
                await Task.Delay(180, token);
                CheckAccess(page.Value == 2 && entries.DisplayedItems == 5 && previous.IsEnabled && !next.IsEnabled,
                    "PAGER_NEXT_CONTENT");
                CheckAccess(!IsEnglish || page.Text == "2", "PAGER_ENGLISH_DIGITS");
                CheckAccess(Grid.GetRow(pager) == 1 && ((TextBlock)entries.Children[0]).Text == entries.RangeText,
                    "PAGER_AHEAD_OF_RESULTS");
                object? focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
                CheckAccess(focused is DependencyObject current && IsWithin(current, page), "PAGER_FOCUS_CONTINUITY");
            }
            catch (Exception caught) { error = caught; }
            finally { dialog.Hide(); }
        };
        await dialog.ShowAsync();
        if (error is not null) throw new IOException("SYNTHETIC_ACCESS_KEYBOARD_TEST", error);
    }

    private static bool IsWithin(DependencyObject node, DependencyObject container)
    {
        for (DependencyObject? current = node; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, container)) return true;
        return false;
    }

    // In the fixture only: stress measuring/wrapping without changing global Windows preferences.
    private static void ScaleReportText(FrameworkElement node, double factor)
    {
        switch (node)
        {
            case TextBlock text: text.FontSize *= factor; break;
            case NumberBox number: number.FontSize *= factor; break;
            case Expander expander:
                if (expander.Header is FrameworkElement header) ScaleReportText(header, factor);
                if (expander.Content is FrameworkElement expanded) ScaleReportText(expanded, factor);
                break;
            case Panel panel:
                foreach (FrameworkElement child in panel.Children.OfType<FrameworkElement>()) ScaleReportText(child, factor);
                break;
            case ListView list:
                foreach (FrameworkElement row in list.Items.OfType<FrameworkElement>()) ScaleReportText(row, factor);
                break;
            case ContentControl { Content: FrameworkElement content }: ScaleReportText(content, factor); break;
        }
    }

    private static void CheckAccess(bool condition, string key)
    {
        if (!condition) throw new IOException("SYNTHETIC_ACCESS_" + key);
    }
}
#endif
