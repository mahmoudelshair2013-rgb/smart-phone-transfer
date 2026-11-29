using FamilySafeTransfer.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

internal enum ConflictReviewBasis { DifferentContent, OccupiedName }

/// <summary>Collects choices only. The coordinator still validates the mapping and the no-replacement policy.</summary>
internal sealed class ConflictReviewDialog : ContentDialog
{
    private const int PageSize = 5;
    private readonly BatchFileConflict[] _conflicts;
    private readonly HashSet<int> _keepBoth;
    private readonly Dictionary<int, RadioButtons> _visibleChoices = [];
    private readonly StackPanel _pageRows = new() { Spacing = 12 };
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _summary = Text("");
    private readonly TextBlock _pageLabel = Text("");
    private readonly Button _previous = new() { Content = L("السابق", "Previous") };
    private readonly Button _next = new() { Content = L("التالي", "Next") };
    private int _page;
    private int PageCount => (_conflicts.Length + PageSize - 1) / PageSize;

    internal ConflictReviewDialog(XamlRoot root, IReadOnlyList<BatchFileConflict> conflicts, IReadOnlyCollection<int> prior,
        ConflictReviewBasis basis, string primary)
    {
        if (conflicts.Count == 0) throw new ArgumentException("No conflicts to review.", nameof(conflicts));
        _conflicts = conflicts.ToArray();
        _keepBoth = prior.ToHashSet();
        _keepBoth.IntersectWith(_conflicts.Select(row => row.EntryIndex));
        XamlRoot = root;
        Language = LanguageTag;
        FlowDirection = ReadingDirection;
        Title = _conflicts.Length == 1 ? L("ملف بنفس الاسم موجود", "File name already exists") : L("ملفات بنفس الأسماء موجودة", "File names already exist");
        PrimaryButtonText = primary;
        CloseButtonText = L("رجوع", "Back");
        DefaultButton = ContentDialogButton.Primary;
        string explanation = basis == ConflictReviewBasis.DifferentContent
            ? L("الملف الموجود مختلف ولن يُستبدل.", "The existing file differs and won't be replaced.")
            : L("لم يُفحص المحتوى. الملف الموجود لن يُستبدل.", "Content wasn't compared. Existing files won't be replaced.");
        if (_conflicts.Length > 1)
            explanation = basis == ConflictReviewBasis.DifferentContent
                ? L("الملفات الموجودة مختلفة ولن تُستبدل.", "Existing files differ and won't be replaced.")
                : L("لم يُفحص المحتوى. الملفات الموجودة لن تُستبدل.", "Content wasn't compared. Existing files won't be replaced.");
        Explanation = Text(explanation);
        StackPanel body = new() { Spacing = 8, Children = { Explanation } };
        if (_conflicts.Length > 1)
        {
            AutomationProperties.SetLiveSetting(_summary, AutomationLiveSetting.Polite);
            body.Children.Add(_summary);
            body.Children.Add(BuildBulkMenu());
        }
        if (PageCount > 1)
        {
            StackPanel nav = new() { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { _previous, _pageLabel, _next } };
            _pageLabel.VerticalAlignment = VerticalAlignment.Center;
            _previous.Click += (_, _) => ShowPage(_page - 1);
            _next.Click += (_, _) => ShowPage(_page + 1);
            body.Children.Add(nav);
        }
        body.Children.Add(_pageRows);
        _scroll = RecoveryReviewDialog.ScrollBody(body, root);
        void Resize() => _scroll.MaxHeight = Math.Clamp(root.Size.Height - 210, 104, 540);
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();
        _scroll.Loaded += (_, _) => { root.Changed -= RootChanged; root.Changed += RootChanged; Resize(); };
        _scroll.Unloaded += (_, _) => root.Changed -= RootChanged;
        Resize();
        Content = _scroll;
        ShowPage(0);
    }

    internal TextBlock Explanation { get; }
    internal TextBlock? VisibleAlternateName { get; private set; }
    internal RadioButtons FirstVisibleChoice => _visibleChoices[_conflicts[_page * PageSize].EntryIndex];
    internal DropDownButton? BulkMenu { get; private set; }

    private DropDownButton BuildBulkMenu()
    {
        MenuFlyout menu = new();
        MenuFlyoutItem skip = new() { Text = L("تخطّي الكل", "Skip all") };
        MenuFlyoutItem keep = new() { Text = L("الاحتفاظ بالنسختين للكل", "Keep both for all") };
        skip.Click += (_, _) => ApplyToAll(keepBoth: false);
        keep.Click += (_, _) => ApplyToAll(keepBoth: true);
        menu.Items.Add(skip);
        menu.Items.Add(keep);
        return BulkMenu = new DropDownButton { Content = L("طبّق على الكل", "Apply to all"), Flyout = menu };
    }

    internal void ApplyToAll(bool keepBoth)
    {
        _keepBoth.Clear();
        if (keepBoth) foreach (BatchFileConflict row in _conflicts) _keepBoth.Add(row.EntryIndex);
        foreach (RadioButtons group in _visibleChoices.Values) group.SelectedIndex = keepBoth ? 1 : 0;
        UpdateSummary();
    }

    internal void ShowPage(int page)
    {
        ReadVisibleChoices();
        _page = Math.Clamp(page, 0, PageCount - 1);
        _visibleChoices.Clear();
        _pageRows.Children.Clear();
        foreach (BatchFileConflict row in _conflicts.Skip(_page * PageSize).Take(PageSize))
        {
            TextBlock original = PathText(row.OriginalRelativePath);
            original.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            RadioButtons choice = new() { MaxColumns = 2,
                ItemsSource = new[] { L("تخطّي هذا الملف", "Skip this file"), L("الاحتفاظ بالنسختين", "Keep both") },
                SelectedIndex = _keepBoth.Contains(row.EntryIndex) ? 1 : 0 };
            AutomationProperties.SetName(choice, L($"التعامل مع {row.OriginalRelativePath}", $"Action for {row.OriginalRelativePath}"));
            choice.SelectionChanged += (_, _) =>
            {
                if (!_visibleChoices.TryGetValue(row.EntryIndex, out var current) || current != choice) return;
                RecordChoice(row.EntryIndex, choice.SelectedIndex);
                UpdateSummary();
            };
            _visibleChoices.Add(row.EntryIndex, choice);
            TextBlock alternate = PathText(row.AlternateRelativePath);
            VisibleAlternateName = alternate;
            _pageRows.Children.Add(new StackPanel { Spacing = 3,
                Children = { original, choice, Text(L("الاسم المقترح للنسخة الجديدة:", "Suggested name for the new copy:")), alternate } });
        }
        _previous.IsEnabled = _page > 0;
        _next.IsEnabled = _page + 1 < PageCount;
        _pageLabel.Text = L($"صفحة {_page + 1:N0} من {PageCount:N0}", $"Page {_page + 1:N0} of {PageCount:N0}");
        if (_scroll.IsLoaded) _scroll.ChangeView(null, 0, null, true);
        UpdateSummary();
    }

    internal int[]? ChoicesFor(ContentDialogResult action)
    {
        if (action != ContentDialogResult.Primary) return null;
        ReadVisibleChoices();
        return _conflicts.Where(row => _keepBoth.Contains(row.EntryIndex)).Select(row => row.EntryIndex).ToArray();
    }

    private void ReadVisibleChoices()
    {
        foreach ((int index, RadioButtons choice) in _visibleChoices) RecordChoice(index, choice.SelectedIndex);
    }

    private void RecordChoice(int index, int selection)
    {
        if (selection == 1) _keepBoth.Add(index);
        else if (selection == 0) _keepBoth.Remove(index);
    }

    private void UpdateSummary() => _summary.Text = L(
        $"الاحتفاظ بالنسختين: {_keepBoth.Count:N0} · تخطّي: {_conflicts.Length - _keepBoth.Count:N0}",
        $"Keep both: {_keepBoth.Count:N0} · Skip: {_conflicts.Length - _keepBoth.Count:N0}");

    private static TextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };

    private static TextBlock PathText(string value)
    {
        TextBlock text = Text(value);
        text.FlowDirection = FlowDirection.LeftToRight;
        text.TextReadingOrder = TextReadingOrder.UseFlowDirection;
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.MaxLines = 1;
        text.IsTextSelectionEnabled = true;
        ToolTipService.SetToolTip(text, value);
        return text;
    }
}
