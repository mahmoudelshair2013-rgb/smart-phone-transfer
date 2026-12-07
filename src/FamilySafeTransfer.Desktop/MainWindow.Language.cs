using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    // Only current view labels are retained; no text or filenames are written as language state.
    private readonly Dictionary<TextBlock, UiPhrase> _localizedLabels = [];

    private string LanguageShortcut => IsEnglish ? "AR" : "EN";
    private string LanguageAction => L("Switch to English", "التبديل إلى العربية");
    private string Label(string arabic, string english) => L(arabic, english);

    private void OnLanguageToggleClicked(object sender, RoutedEventArgs e)
    {
        if (!TryToggleInterfaceLanguage()) return;
#if !FST_FAST_COPY_MAIN_WINDOW_LAB
        if (!SaveLocalPreference())
            ToolTipService.SetToolTip(LanguageToggleButton, L(
                "تغيّرت اللغة لهذه الجلسة فقط؛ تعذّر حفظ الاختيار.",
                "Language changed for this session; the preference could not be saved."));
#endif
    }

    private bool TryToggleInterfaceLanguage()
    {
        if (_closed || _transferInProgress || _dialogOpen || _deviceSwitchInProgress || _androidBrowseInProgress || _windowsBrowseInProgress)
            return false;
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        if (_fastMainLive || _fastMainRoot is null) return false;
#endif
        SetLanguage(IsEnglish ? InterfaceLanguage.Arabic : InterfaceLanguage.English);
        ApplyInterfaceLanguage();
        foreach (AndroidBrowserItem item in _androidItems) item.RefreshLanguage();
        foreach (WindowsBrowserItem item in _windowsItems) item.RefreshLanguage();
        RefreshDeviceChoiceLabels();
        UpdateSelectionSummaries();
        if (_lastReport?.Outcome == Domain.JobOutcome.Verified && OperationProgressBar.Value == 100)
            SetJobProgress(100, verified: true);
        else if (_lastSelectedFastCopy is not null && OperationProgressBar.Value == 100)
            ShowSelectedFastCompletionProgress();
        return true;
    }

    private void ApplyInterfaceLanguage()
    {
        RootGrid.Language = LanguageTag;
        RootGrid.FlowDirection = WindowsCard.FlowDirection = AndroidCard.FlowDirection = ConnectionStrip.FlowDirection = ReadingDirection;
        Bindings.Update();
        foreach (var (element, phrase) in _localizedLabels) element.Text = phrase.Value;
        if (_localizedLabels.TryGetValue(OperationStageText, out UiPhrase stage))
            ToolTipService.SetToolTip(OperationStageText, stage.Value);
        if (_localizedLabels.TryGetValue(OperationDetailText, out UiPhrase detail))
            ToolTipService.SetToolTip(OperationDetailText, detail.Value);
        UpdateLayoutForWidth(RootGrid.ActualWidth);
    }

    private void SetLocalizedLabel(TextBlock label, UiPhrase phrase)
    {
        _localizedLabels[label] = phrase;
        label.Text = phrase.Value;
    }

    private void RefreshDeviceChoiceLabels()
    {
        if (DeviceSelector.ItemsSource is not DeviceChoice[] previous) return;
        DeviceChoice? choice = DeviceSelector.SelectedItem as DeviceChoice;
        _updatingDevices = true;
        try
        {
            DeviceChoice[] labels = previous.Select(item => new DeviceChoice(item.Descriptor)).ToArray();
            DeviceSelector.ItemsSource = labels;
            DeviceSelector.SelectedItem = labels.FirstOrDefault(item => item.Descriptor.Serial == choice?.Descriptor.Serial);
        }
        finally { _updatingDevices = false; }
    }
}
