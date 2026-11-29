using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FamilySafeTransfer.Desktop;

internal sealed record BrowsePlace(string Name, string? Path);
internal sealed record BrowsePage(BrowsePlace Location, BrowsePlace? Parent, IReadOnlyList<BrowsePlace> Folders);

/// <summary>One read-only folder picker. Only the caller can adopt an explicitly confirmed path.</summary>
internal sealed class BrowseFolderDialog : ContentDialog
{
    private readonly TextBlock _path = new()
    {
        FlowDirection = FlowDirection.LeftToRight, TextReadingOrder = TextReadingOrder.UseFlowDirection,
        TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
        IsTextSelectionEnabled = true,
    };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _up = new() { Content = L("المجلد الأعلى", "Up one folder"), IsEnabled = false };
    private readonly ListView _folders = new()
    {
        SelectionMode = ListViewSelectionMode.Single, DisplayMemberPath = nameof(BrowsePlace.Name), IsItemClickEnabled = true,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly Func<BrowsePlace, CancellationToken, Task<BrowsePage>> _read;
    private readonly Func<Exception, bool> _expected;
    private readonly BrowsePlace _initial;
    private readonly BrowsePlace? _initialFallback;
    private readonly CancellationTokenSource _session;
    private BrowsePage? _page;
    private Task _pending = Task.CompletedTask;
    private bool _ended;

    internal BrowseFolderDialog(XamlRoot root, string title, BrowsePlace initial, BrowsePlace? initialFallback,
        Func<BrowsePlace, CancellationToken, Task<BrowsePage>> read, Func<Exception, bool> expected, CancellationTokenSource session)
    {
        _initial = initial; _initialFallback = initialFallback; _read = read; _expected = expected; _session = session;
        XamlRoot = root;
        FlowDirection = ReadingDirection;
        Language = LanguageTag;
        Title = title;
        PrimaryButtonText = L("استخدام هذا المجلد", "Use this folder");
        CloseButtonText = L("إلغاء", "Cancel");
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;
        _status.Text = L("جارٍ قراءة المجلد…", "Reading folder…");
        Layout(root);
        _up.Click += (_, _) =>
        {
            if ((_page is null ? _initialFallback : _page.Parent) is { } parent) Start(parent);
        };
        _folders.ItemClick += (_, e) => { if (e.ClickedItem is BrowsePlace place) Start(place); };
        _folders.KeyDown += OnFoldersKeyDown;
    }

    internal string? SelectedPath => IsPrimaryButtonEnabled ? _page?.Location.Path : null;
    internal string PresentedPath => _path.Text;
    internal int FolderCount => _folders.Items.Count;
    internal bool CanGoUp => _up.IsEnabled;

    private void Layout(XamlRoot root)
    {
        Grid panel = new() { RowSpacing = 8 };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(_path, 0); Grid.SetRow(_up, 1); Grid.SetRow(_folders, 2); Grid.SetRow(_status, 3);
        panel.Children.Add(_path); panel.Children.Add(_up); panel.Children.Add(_folders); panel.Children.Add(_status);
        ScrollViewer.SetHorizontalScrollBarVisibility(_folders, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_folders, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_path, L("الموقع الحالي", "Current location"));
        AutomationProperties.SetName(_folders, L("المجلدات المتاحة", "Available folders"));
        void Resize()
        {
            // A long Windows path should not make one dialog wider than the other.
            panel.Width = Math.Clamp(root.Size.Width - 96, 130, 440);
            panel.Height = Math.Clamp(root.Size.Height - 208, 120, 340);
        }
        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();
        panel.Loaded += (_, _) => { root.Changed -= OnRootChanged; root.Changed += OnRootChanged; Resize(); };
        panel.Unloaded += (_, _) => root.Changed -= OnRootChanged;
        Resize();
        Content = panel;
    }

    private void OnFoldersKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter && _folders.SelectedItem is BrowsePlace place)
        { args.Handled = true; Start(place); }
    }

    private void Start(BrowsePlace place)
    {
        if (!_ended && _pending.IsCompleted) _pending = NavigateAsync(place);
    }

    internal async Task<string?> PickAsync(Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> show)
    {
        void OpenedHandler(ContentDialog sender, ContentDialogOpenedEventArgs args) => Start(_initial);
        Opened += OpenedHandler;
        try
        {
            ContentDialogResult result = await show(this, _session.Token);
            return result == ContentDialogResult.Primary ? SelectedPath : null;
        }
        finally
        {
            _ended = true;
            Opened -= OpenedHandler;
            _session.Cancel();
            await _pending;
        }
    }

    internal async Task NavigateAsync(BrowsePlace place)
    {
        IsPrimaryButtonEnabled = false;
        _folders.IsEnabled = _up.IsEnabled = false;
        _folders.ItemsSource = null;
        _path.Text = place.Path ?? place.Name;
        ToolTipService.SetToolTip(_path, _path.Text);
        _status.Text = L("جارٍ قراءة المجلد…", "Reading folder…");
        BrowsePlace? fallback = _page?.Location ?? _initialFallback;
        try
        {
            BrowsePage page = await _read(place, _session.Token);
            if (_ended || _session.IsCancellationRequested) return;
            _page = page;
            _folders.ItemsSource = page.Folders;
            _status.Text = page.Folders.Count == 0 ? L("لا توجد مجلدات فرعية.", "No subfolders.") : L("افتح مجلدًا، أو اختر الموقع الحالي.", "Open a folder, or choose the current location.");
            IsPrimaryButtonEnabled = page.Location.Path is not null;
        }
        catch (OperationCanceledException) when (_session.IsCancellationRequested) { }
        catch (Exception error) when (_expected(error))
        {
            if (!_ended && !_session.IsCancellationRequested)
            {
                _page = new(place, fallback == place ? _initialFallback : fallback, []);
                _status.Text = L("تعذّر فتح هذا الموقع. راجع الاتصال أو الصلاحيات.", "Could not open this location. Check the connection or permissions.");
            }
        }
        finally
        {
            if (!_ended && !_session.IsCancellationRequested)
            {
                _folders.IsEnabled = true;
                _up.IsEnabled = _page?.Parent is not null;
            }
        }
    }
}
