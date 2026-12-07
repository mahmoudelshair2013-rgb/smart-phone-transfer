using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace FamilySafeTransfer.Desktop;

/// <summary>Read-only view of the already frozen destination mapping. No inventory or file I/O.</summary>
internal sealed class CopyPlanPathsView : StackPanel
{
    private const int PageSize = 40;
    private readonly IReadOnlyList<TransferEntry> _entries;
    private readonly TextBox _search = new() { MaxLength = 1024, MinWidth = 120 };
    private readonly Button _find = new() { Content = L("بحث", "Search") };
    private readonly TextBlock _status = RecoveryReviewDialog.Label("");
    private int[]? _matches;
    private CancellationTokenSource? _searching;
    private Task<int[]>? _searchWork;

    internal RecoveryPagedList Paths { get; }

    internal CopyPlanPathsView(IReadOnlyList<TransferEntry> entries)
    {
        _entries = entries;
        Spacing = 8;
        _search.PlaceholderText = L("بحث في المسارات المخططة", "Search planned paths");
        AutomationProperties.SetName(_search, _search.PlaceholderText);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Grid controls = new() { ColumnSpacing = 8 };
        controls.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        controls.Children.Add(_search);
        Grid.SetColumn(_find, 1);
        controls.Children.Add(_find);
        Children.Add(controls);
        Children.Add(_status);
        Paths = new(ReadPage, L("المسارات المخططة في الوجهة", "Planned destination paths"));
        Children.Add(Paths);
        _find.Click += async (_, _) => await ApplySearchAsync(_search.Text);
        _search.KeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            await ApplySearchAsync(_search.Text);
        };
        Unloaded += (_, _) => _searching?.Cancel();
    }

    internal async Task ApplySearchAsync(string text)
    {
        if (_searching is not null) return;
        string query = text.Trim();
        if (query.Length == 0)
        {
            _matches = null;
            _status.Text = "";
            Paths.ShowPage(0);
            return;
        }

        using CancellationTokenSource search = new();
        _searching = search;
        _find.IsEnabled = _search.IsEnabled = false;
        _status.Text = L("بحث في الخطة فقط…", "Searching the plan only…");
        try
        {
            Task<int[]> work = Task.Run(() => FindMatches(_entries, query, search.Token), search.Token);
            _searchWork = work;
            int[] matches = await work;
            if (search.IsCancellationRequested) return;
            _matches = matches;
            _status.Text = L("نتائج البحث في الخطة؛ لم يتغير الاختيار.", "Results from the plan; your selection is unchanged.");
            Paths.ShowPage(0);
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { _status.Text = ""; }
        finally
        {
            _searching = null;
            _searchWork = null;
            _find.IsEnabled = _search.IsEnabled = true;
        }
    }

    internal async Task FinishSearchAsync()
    {
        _searching?.Cancel();
        if (_searchWork is not { } work) return;
        try { await work; }
        catch (OperationCanceledException) { }
    }

    private (IReadOnlyList<string>, int, int, int, int) ReadPage(int page)
    {
        int total = _matches?.Length ?? _entries.Count;
        int pages = Math.Max(1, (total + PageSize - 1) / PageSize);
        int offset = Math.Clamp(page, 0, pages - 1) * PageSize;
        string[] rows = new string[Math.Min(PageSize, total - offset)];
        for (int i = 0; i < rows.Length; i++)
        {
            TransferEntry entry = _entries[_matches is { } matches ? matches[offset + i] : offset + i];
            rows[i] = entry.DestinationRelativePath.Value;
        }
        return (rows, total, rows.Length == 0 ? 0 : offset + 1, offset + rows.Length, pages);
    }

    private static int[] FindMatches(IReadOnlyList<TransferEntry> entries, string query, CancellationToken token)
    {
        List<int> matches = [];
        for (int i = 0; i < entries.Count; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            if (entries[i].DestinationRelativePath.Value.Contains(query, StringComparison.OrdinalIgnoreCase)) matches.Add(i);
        }
        token.ThrowIfCancellationRequested();
        return matches.ToArray();
    }
}
