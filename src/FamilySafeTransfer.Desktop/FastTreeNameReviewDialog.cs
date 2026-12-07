using FamilySafeTransfer.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

/// <summary>Collects explicit actions only for the fixed review passed by the protected Windows owner.</summary>
internal sealed class FastTreeNameReviewDialog : ContentDialog
{
    private readonly FastCopyNameProposal[] _conflicts;
    private readonly Dictionary<int, ComboBox> _controls = [];
    private readonly TextBlock _summary = Label("");
    private readonly ScrollViewer _scroll;

    internal FastTreeNameReviewDialog(XamlRoot root, IReadOnlyList<FastCopyNameProposal> conflicts)
    {
        if (conflicts.Count is < 1 or > FastCopyNameReview.MaximumEntries
            || conflicts.Select(static row => row.EntryIndex).Distinct().Count() != conflicts.Count)
            throw new ArgumentException("Invalid reviewed-name set.", nameof(conflicts));
        _conflicts = conflicts.ToArray();
        XamlRoot = root;
        Title = L("مراجعة تعارضات الأسماء", "Review name conflicts");
        Language = LanguageTag;
        FlowDirection = ReadingDirection;
        PrimaryButtonText = L("ابدأ النسخ", "Start copy");
        CloseButtonText = L("رجوع", "Back");
        DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_summary, "FastTreeDecisionSummary");
        var rows = new StackPanel { Spacing = 12 };
        foreach (var conflict in _conflicts)
        {
            TextBlock original = PathLabel(conflict.OriginalRelativePath);
            original.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            ComboBox choices = new()
            {
                PlaceholderText = L("اختر إجراءً لهذا الملف", "Choose an action for this file"),
                MaxDropDownHeight = 220,
            };
            choices.Items.Add(L("تخطّي هذا الملف", "Skip this file"));
            if (conflict.AlternateRelativePath is not null) choices.Items.Add(L("الاحتفاظ بالنسختين", "Keep both"));
            AutomationProperties.SetName(choices, L($"الإجراء لـ {conflict.OriginalRelativePath}", $"Action for {conflict.OriginalRelativePath}"));
            AutomationProperties.SetAutomationId(choices, "FastTreeAction-" + conflict.EntryIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
            choices.SelectionChanged += (_, _) => Refresh();
            _controls.Add(conflict.EntryIndex, choices);
            var row = new StackPanel { Spacing = 4, Children = { original, choices } };
            if (conflict.AlternateRelativePath is { } alternate)
            {
                row.Children.Add(Label(L("اسم النسخة الجديدة:", "New copy name:")));
                row.Children.Add(PathLabel(alternate));
            }
            else row.Children.Add(Label(L("لا يتوفر اسم بديل لهذا الملف.", "No alternate name is available for this file.")));
            rows.Children.Add(row);
        }
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(Label(L("لم يُفحص المحتوى. لن تُستبدل الملفات الموجودة.", "Content wasn't compared. Existing files won't be replaced.")));
        body.Children.Add(_summary);
        if (_conflicts.Length > 1)
        {
            MenuFlyout menu = new();
            MenuFlyoutItem skip = new() { Text = L("تخطّي الباقي", "Skip remaining") };
            MenuFlyoutItem keep = new() { Text = L("الاحتفاظ بالنسختين للباقي", "Keep both for remaining") };
            skip.Click += (_, _) => ApplyRemaining(keepBoth: false);
            keep.Click += (_, _) => ApplyRemaining(keepBoth: true);
            menu.Items.Add(skip);
            menu.Items.Add(keep);
            DropDownButton bulk = new() { Content = L("طبّق على الباقي", "Apply to remaining"), Flyout = menu };
            AutomationProperties.SetAutomationId(bulk, "FastTreeApplyRemaining");
            body.Children.Add(bulk);
        }
        body.Children.Add(rows);
        _scroll = RecoveryReviewDialog.ScrollBody(body, root);
        void Resize() => _scroll.MaxHeight = Math.Clamp(root.Size.Height - 216, 104, 520);
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();
        _scroll.Loaded += (_, _) => { root.Changed -= RootChanged; root.Changed += RootChanged; Resize(); };
        _scroll.Unloaded += (_, _) => root.Changed -= RootChanged;
        Resize();
        Content = _scroll;
        Refresh();
    }

    internal void ApplyRemaining(bool keepBoth)
    {
        foreach (var choice in _controls.Values)
            if (choice.SelectedIndex < 0 && (!keepBoth || choice.Items.Count == 2)) choice.SelectedIndex = keepBoth ? 1 : 0;
        Refresh();
    }

    internal FastCopyNameChoice[]? ChoicesFor(ContentDialogResult result) =>
        result == ContentDialogResult.Primary && _controls.Values.All(static choice => choice.SelectedIndex >= 0)
            ? _conflicts.Select(row => new FastCopyNameChoice(row.EntryIndex,
                _controls[row.EntryIndex].SelectedIndex == 1 ? FastCopyNameAction.KeepBoth : FastCopyNameAction.Skip)).ToArray()
            : null;

#if FST_FAST_COPY_UI_LAB
    internal ComboBox ChoiceFor(int entryIndex) => _controls[entryIndex];
    internal TextBlock DecisionSummary => _summary;
#endif

    private void Refresh()
    {
        int unanswered = _controls.Values.Count(static choice => choice.SelectedIndex < 0);
        int kept = _controls.Values.Count(static choice => choice.SelectedIndex == 1);
        int skipped = _controls.Count - unanswered - kept;
        IsPrimaryButtonEnabled = unanswered == 0 && _controls.Count == _conflicts.Length;
        _summary.Text = L($"بانتظار القرار: {unanswered:N0} · تخطّي: {skipped:N0} · احتفاظ بالنسختين: {kept:N0}",
            $"Undecided: {unanswered:N0} · Skip: {skipped:N0} · Keep both: {kept:N0}");
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static TextBlock PathLabel(string path)
    {
        TextBlock text = Label(path);
        text.FlowDirection = FlowDirection.LeftToRight;
        text.TextReadingOrder = TextReadingOrder.UseFlowDirection;
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.IsTextSelectionEnabled = true;
        ToolTipService.SetToolTip(text, path);
        return text;
    }
}
