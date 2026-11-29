using FamilySafeTransfer.Adb;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;
using FileAttributes = System.IO.FileAttributes;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly UISettings _viewSettings = new();
    private readonly JobId _browserSessionJobId = JobId.New();
    private readonly UsbDeviceSessionManager _devices;
    private IReadOnlyList<AndroidBrowserItem> _androidItems = [];
    private IReadOnlyList<WindowsBrowserItem> _windowsItems = [];
    private CanonicalAndroidPath _currentAndroidPath = CanonicalAndroidPath.Parse("/storage/emulated/0");
    private string? _windowsBrowseRoot;
    private string? _currentWindowsPath;
    private string? _displayedSerial;
    private bool _updatingDevices;
    private bool _deviceSwitchInProgress;
    private bool _androidBrowseInProgress;
    private bool _windowsBrowseInProgress;
    private bool _showAndroidPane;
    private bool _closed;
    private bool _dialogOpen;
    private bool _transferInProgress;

    public MainWindow()
    {
        InitializeComponent();
        ApplyInterfaceLanguage();
        _viewSettings.TextScaleFactorChanged += OnWindowsTextScaleChanged;
#if FST_FAST_COPY_MAIN_WINDOW_LAB || FST_G2_LIVE_RECOVERY_LAB
        LanguageToggleButton.Visibility = Visibility.Collapsed;
#endif
        Title = "Smart phone transfer";
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();
        Activated += (_, args) => BrandIdentity.Opacity = args.WindowActivationState == WindowActivationState.Deactivated ? 0.65 : 1;
        if (!WindowBrandIcon.TryApplyFromExecutable(this))
        {
            string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "SmartPhoneTransfer.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
        }
        DisplayArea display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        RectInt32 area = display.WorkArea;
        int width = Math.Min(1360, area.Width), height = Math.Min(860, area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
        _devices = new UsbDeviceSessionManager(Path.Combine(AppContext.BaseDirectory, "tools", "adb"));
#if !FST_FAST_COPY_MAIN_WINDOW_LAB
        _devices.DevicesChanged += snapshot => DispatcherQueue.TryEnqueue(() => PresentDevices(snapshot));
        _devices.SelectedSessionChanged += session => DispatcherQueue.TryEnqueue(() => OnSessionChanged(session));
        _devices.DiscoveryFailed += code => DispatcherQueue.TryEnqueue(() => ShowUsbDiscoveryFailure(code));
#endif
        Closed += OnWindowClosed;
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        ConfigureMinimumWindowSize();
        UpdateLayoutForWidth(RootGrid.ActualWidth);
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        await InitializeFastMainWindowLabAsync();
#elif FST_G3_REPORT_LAB
        string[] labArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (labArgs.SequenceEqual(["--self-test-copy-review"]))
            await RunCopyReviewFixtureAsync();
        else if (labArgs.SequenceEqual(["--self-test-folder-picker"]))
            await RunFolderPickerFixtureAsync();
        else if (labArgs.SequenceEqual(["--self-test-interface-language"]))
            await RunG3ReportLabAsync(checkLanguage: true);
        else if (labArgs.SequenceEqual(["--self-test-report-accessibility"]))
            await RunG3ReportLabAsync(checkAccessibility: true);
        else await RunG3ReportLabAsync();
#else
#if FST_G2_LIVE_RECOVERY_LAB
        if (await RunG2LiveRecoveryLabAsync()) return;
#endif
        if (await RunRecoveryUiAcceptanceIfRequestedAsync()) return;
        if (await RunLayoutAcceptanceIfRequestedAsync()) return;
        try { await Task.Run(() => _devices.StartAsync(_lifetimeCancellation.Token)); PresentDevices(_devices.Devices); }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (IsExpected(exception))
        { ShowUsbDiscoveryFailure(exception.Message); }
#endif
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutForWidth(e.NewSize.Width);
    private void OnWindowsTextScaleChanged(UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed) UpdateLayoutForWidth(RootGrid.ActualWidth);
        });
    private void OnTitleBarLoaded(object sender, RoutedEventArgs e) => UpdateTitleBarInsets();
    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarInsets();

    private void UpdateTitleBarInsets()
    {
        double scale = AppTitleBar.XamlRoot?.RasterizationScale ?? 1;
        TitleBarLeftInsetColumn.Width = new GridLength(AppWindow.TitleBar.LeftInset / Math.Max(1, scale));
        // The Windows caption buttons are native; reserve their inset and a small drag area.
        TitleBarRightInsetColumn.Width = new GridLength(AppWindow.TitleBar.RightInset / Math.Max(1, scale) + 24);
    }

    private void UpdateLayoutForWidth(double width) => ReflowWindow(width, _viewSettings.TextScaleFactor);

    private void ReflowWindow(double width, double textScale)
    {
        if (width <= 0 || WorkspaceGrid is null) return;
        // Windows/WinUI scale the font. Adjust breakpoints, not the font scale a second time.
        double allowance = double.IsFinite(textScale) ? Math.Clamp(textScale, 1, 1.6) : 1;
        double readingWidth = width / allowance;
        bool narrow = readingWidth < 920;
        WindowsPaneTab.IsChecked = !_showAndroidPane;
        AndroidPaneTab.IsChecked = _showAndroidPane;
        PaneTabs.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        AndroidPaneColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(AndroidCard, narrow ? 0 : 1);
        WindowsCard.Visibility = !narrow || !_showAndroidPane ? Visibility.Visible : Visibility.Collapsed;
        AndroidCard.Visibility = !narrow || _showAndroidPane ? Visibility.Visible : Visibility.Collapsed;
        EndpointsGrid.ColumnSpacing = narrow ? 0 : 12;
        WorkspaceGrid.Margin = width < 600 ? new Thickness(8, 0, 8, 8) : new Thickness(20, 0, 20, 12);
        bool compact = readingWidth < 680;
        double readingHeight = RootGrid.ActualHeight / Math.Min(allowance, 1.25);
        bool shortWindow = readingHeight is > 0 and < 520;
        bool veryShortWindow = readingHeight is > 0 and < 440;
        if (veryShortWindow) compact = false;
        DeviceDetailRow.Height = compact ? GridLength.Auto : new GridLength(0);
        Grid.SetRow(ConnectionActions, compact ? 1 : 0);
        Grid.SetColumn(ConnectionActions, compact ? 0 : 2);
        Grid.SetColumnSpan(ConnectionActions, compact ? 3 : 1);
        ConnectionStrip.Padding = width < 600 ? new Thickness(8, 4, 8, 8) : new Thickness(20, 4, 20, 12);
        DeviceSelector.HorizontalAlignment = HorizontalAlignment.Stretch;
        DeviceSelector.MaxWidth = compact ? double.PositiveInfinity : veryShortWindow ? Math.Clamp(width - 162, 120, 320) : 320;
        DeviceSelector.MinWidth = compact || veryShortWindow ? 0 : 200;
        DeviceSummaryStack.Visibility = veryShortWindow ? Visibility.Collapsed : Visibility.Visible;
        DeviceSummarySubtitle.Visibility = readingWidth < 480 || shortWindow ? Visibility.Collapsed : Visibility.Visible;
        AndroidSearchRow.Visibility = WindowsSearchRow.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        AndroidCardContent.Padding = WindowsCardContent.Padding = shortWindow ? new Thickness(8) : new Thickness(14);
        AndroidCardContent.RowSpacing = WindowsCardContent.RowSpacing = shortWindow ? 4 : 8;
        OperationFooter.Padding = shortWindow ? new Thickness(12, 4, 12, 4) : new Thickness(20, 10, 20, 10);
        OperationFooterGrid.RowSpacing = shortWindow ? 2 : 6;
        bool compactProgress = shortWindow || readingWidth < 640;
        FileMetricsColumn.Width = compactProgress ? new GridLength(0) : new GridLength(3, GridUnitType.Star);
        FileProgressText.Visibility = compactProgress ? Visibility.Collapsed : Visibility.Visible;
        BrandTitle.FontSize = width < 480 && allowance == 1 ? 13 : 14;
        UpdateTitleBarInsets();
    }

    private void ConfigureMinimumWindowSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
        RectInt32 area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        presenter.PreferredMinimumWidth = Math.Min(area.Width, (int)(400 * scale));
        presenter.PreferredMinimumHeight = Math.Min(area.Height, (int)(360 * scale));
    }

    private void OnWindowsPaneTabClicked(object sender, RoutedEventArgs e)
    {
        _showAndroidPane = false;
        WindowsPaneTab.IsChecked = true; AndroidPaneTab.IsChecked = false;
        UpdateLayoutForWidth(RootGrid.ActualWidth);
    }
    private void OnAndroidPaneTabClicked(object sender, RoutedEventArgs e)
    {
        _showAndroidPane = true;
        WindowsPaneTab.IsChecked = false; AndroidPaneTab.IsChecked = true;
        UpdateLayoutForWidth(RootGrid.ActualWidth);
    }

    private sealed record DeviceChoice(AdbDeviceDescriptor Descriptor)
    {
        public string Label => $"{Descriptor.Model ?? "Android"} — {Descriptor.MaskedSerial} · {Descriptor.State switch
        {
            AdbDeviceState.Authorized => L("مصرح", "Authorized"),
            AdbDeviceState.Unauthorized => L("موافقة مطلوبة", "Approval required"),
            AdbDeviceState.Offline => L("غير متاح", "Unavailable"),
            _ => L("غير جاهز", "Not ready")
        }}";
    }

    private void PresentDevices(IReadOnlyList<AdbDeviceDescriptor> snapshot)
    {
#if FST_G2_LIVE_RECOVERY_LAB
        if (UseG2LiveRecoveryLab) return;
#endif
        if (_closed) return;
        if (_devices.IsUsbIsolationBlocked)
        {
            PresentStoppedUsb();
            return;
        }
        string? selected = _devices.CurrentSession?.Device.Serial;
        _updatingDevices = true;
        DeviceChoice[] choices = snapshot.Select(d => new DeviceChoice(d)).ToArray();
        DeviceSelector.ItemsSource = choices;
        DeviceSelector.SelectedItem = choices.FirstOrDefault(c => c.Descriptor.Serial == selected);
        _updatingDevices = false;
        if (selected is null)
        {
            SetLocalizedLabel(DeviceSummaryTitle, snapshot.Count == 0 ? P("لا يوجد هاتف USB متصل", "No USB phone connected") : P($"تم اكتشاف {snapshot.Count} هاتف — اختر الهاتف", $"Phones found: {snapshot.Count} — select a phone"));
            SetLocalizedLabel(DeviceSummarySubtitle, snapshot.Any(d => d.State == AdbDeviceState.Unauthorized)
                ? P("افتح الهاتف ووافق على رسالة تصحيح USB؛ يُحدّث الاتصال تلقائيًا.", "Unlock the phone and allow USB debugging. The connection updates automatically.")
                : P("اختر هاتفًا مصرحًا من القائمة. لن تنتقل المهمة إلى هاتف آخر.", "Choose an authorized phone from the list. A job never switches to another phone."));
            SetConnectionIcon("ConnectionWaitingIconStyle");
        }
        UpdateActions();
    }

    private async void OnDeviceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDevices || _transferInProgress || _deviceSwitchInProgress || DeviceSelector.SelectedItem is not DeviceChoice choice) return;
        _deviceSwitchInProgress = true;
        AndroidEntriesList.SelectedItems.Clear();
        UpdateActions();
        try { await Task.Run(() => _devices.SelectAsync(choice.Descriptor.Serial, _lifetimeCancellation.Token)); }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (IsExpected(exception))
        {
            if (_devices.IsUsbIsolationBlocked) { ShowUsbDiscoveryFailure(AdbUsbIsolationBarrier.EvidenceCode); return; }
            PresentDevices(_devices.Devices);
            ShowStatus(P("الهاتف غير جاهز", "The phone is not ready"), P("افتح الهاتف وامنح تصحيح USB، ثم اختره من القائمة.", "Unlock the phone, allow USB debugging, then select it in the list."), true);
        }
        finally { _deviceSwitchInProgress = false; UpdateActions(); }
    }

    private async void OnSessionChanged(SelectedUsbSession? session)
    {
#if FST_G2_LIVE_RECOVERY_LAB
        if (UseG2LiveRecoveryLab) { await PrepareG2LiveRecoverySessionAsync(session); return; }
#endif
        if (_closed) return;
        if (_devices.IsUsbIsolationBlocked) { PresentStoppedUsb(); return; }
        if (session is null)
        {
            if (_recoveryInProgress) _transferCancellation?.Cancel();
            bool stillListed = _devices.Devices.Any(d => d.Serial == _displayedSerial && d.State == AdbDeviceState.Authorized);
            if (!stillListed)
            {
                _displayedSerial = null;
                _androidItems = [];
                AndroidEntriesList.ItemsSource = null;
                AndroidEmptyState.Visibility = Visibility.Visible;
                SetLocalizedLabel(AndroidEmptyTitle, P("اختر هاتف USB مصرحًا", "Select an authorized USB phone"));
            }
            AndroidUpButton.IsEnabled = AndroidDirectoryRefreshButton.IsEnabled = false;
            PresentDevices(_devices.Devices);
            return;
        }
        PresentDevices(_devices.Devices);
        SetLocalizedLabel(DeviceSummaryTitle, $"{session.Device.Model} — {session.Device.MaskedSerial}");
        SetLocalizedLabel(DeviceSummarySubtitle, P("USB متصل • مكونات النقل موثقة • الاحتفاظ بالأصول", "USB connected • Transfer components verified • Originals kept"));
        SetConnectionIcon("ConnectionReadyIconStyle");
        if (_displayedSerial != session.Device.Serial)
        {
            _displayedSerial = session.Device.Serial;
            _currentAndroidPath = CanonicalAndroidPath.Parse("/storage/emulated/0");
            await LoadAndroidDirectoryAsync(_currentAndroidPath);
        }
        UpdateActions();
    }

    private async Task LoadAndroidDirectoryAsync(CanonicalAndroidPath path)
    {
        if (_devices.IsUsbIsolationBlocked || _layoutAcceptanceActive || _androidBrowseInProgress || _transferInProgress || _closed) return;
        _androidBrowseInProgress = true;
        SetBrowserLoading(true, true);
        UpdateActions();
        try
        {
            using IDisposable lease = await _devices.AcquireOperationLeaseAsync(_lifetimeCancellation.Token);
            SelectedUsbSession session = _devices.CurrentSession ?? throw new InvalidOperationException("USB_SESSION_NOT_READY");
            var entries = await Task.Run(async () => await session.Transport.InventoryAsync(
                _browserSessionJobId, session.Device, path, _lifetimeCancellation.Token));
            if (_closed) return;
            if (_devices.IsUsbIsolationBlocked) { PresentStoppedUsb(); return; }
            _currentAndroidPath = path;
            AndroidPathTextBox.Text = path.Canonical;
            _androidItems = entries.OrderBy(e => e.Kind != AndroidDirectoryEntryKind.Directory)
                .ThenBy(e => e.Path.Canonical, StringComparer.CurrentCultureIgnoreCase)
                .Select(e => new AndroidBrowserItem(e)).ToArray();
            ApplyAndroidFilter();
            SetLocalizedLabel(AndroidEmptyTitle, P("المجلد فارغ", "Folder is empty"));
            SetLocalizedLabel(AndroidEmptyDetail, P("لا توجد عناصر مطابقة للعرض.", "No matching items to show."));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (IsExpected(exception))
        {
            _androidItems = []; AndroidEntriesList.ItemsSource = null;
            AndroidEmptyState.Visibility = Visibility.Visible;
            SetLocalizedLabel(AndroidEmptyTitle, P("تعذر فتح المجلد", "Could not open the folder"));
            SetLocalizedLabel(AndroidEmptyDetail, P("تحقق من الاتصال وصلاحيات المجلد ثم حدّث العرض.", "Check the connection and folder permissions, then refresh."));
            ShowStatus(P("تصفح الهاتف متوقف", "Phone browsing stopped"), P("تعذر قراءة هذا المجلد عبر USB. لم تُعدّل ملفات الهاتف.", "Could not read this folder over USB. No phone files were changed."), true);
        }
        finally { _androidBrowseInProgress = false; SetBrowserLoading(true, false); UpdateActions(); }
    }

    private void SetBrowserLoading(bool android, bool loading)
    {
        ProgressRing ring = android ? AndroidBrowseProgress : WindowsBrowseProgress;
        ring.IsActive = loading; ring.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (loading)
        {
            (android ? AndroidEmptyState : WindowsEmptyState).Visibility = Visibility.Visible;
            SetLocalizedLabel(android ? AndroidEmptyTitle : WindowsEmptyTitle, P("جارٍ قراءة المجلد…", "Reading folder…"));
            SetLocalizedLabel(android ? AndroidEmptyDetail : WindowsEmptyDetail, P("قد يستغرق المجلد الكبير وقتًا أطول.", "Large folders may take longer to load."));
        }
    }

    private void ApplyAndroidFilter()
    {
        if (AndroidSearchBox is null) return;
        string query = AndroidSearchBox.Text.Trim();
        var visible = _androidItems.Where(i => i.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        AndroidEntriesList.ItemsSource = visible;
        AndroidEmptyState.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectionSummaries();
    }
    private void ApplyWindowsFilter()
    {
        if (WindowsSearchBox is null) return;
        string query = WindowsSearchBox.Text.Trim();
        var visible = _windowsItems.Where(i => i.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        WindowsEntriesList.ItemsSource = visible;
        WindowsEmptyState.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectionSummaries();
    }
    private void OnAndroidSearchChanged(object sender, TextChangedEventArgs e) => ApplyAndroidFilter();
    private void OnWindowsSearchChanged(object sender, TextChangedEventArgs e) => ApplyWindowsFilter();
    private void OnAndroidSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionSummaries();
    private void OnWindowsSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionSummaries();
    private void UpdateSelectionSummaries()
    {
        if (AndroidEntriesList is null || WindowsEntriesList is null) return;
        AndroidSelectionSummary.Text = L($"{_androidItems.Count:N0} عنصر • {AndroidEntriesList.SelectedItems.Count:N0} محدد", $"Items: {_androidItems.Count:N0} • Selected: {AndroidEntriesList.SelectedItems.Count:N0}");
        WindowsSelectionSummary.Text = L($"{_windowsItems.Count:N0} عنصر • {WindowsEntriesList.SelectedItems.Count:N0} محدد", $"Items: {_windowsItems.Count:N0} • Selected: {WindowsEntriesList.SelectedItems.Count:N0}");
        UpdateActions();
    }
    private void UpdateActions()
    {
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        if (UseFastMainWindowLab) { UpdateFastMainWindowActions(); return; }
#endif
#if FST_G2_LIVE_RECOVERY_LAB
        if (UseG2LiveRecoveryLab) { UpdateG2LiveRecoveryButton(); return; }
#endif
        if (DownloadButton is null || _devices is null) return;
        bool idle = !_transferInProgress && !_androidBrowseInProgress && !_windowsBrowseInProgress && !_deviceSwitchInProgress && !_dialogOpen;
        bool ready = idle && !_devices.IsUsbIsolationBlocked && _devices.CurrentSession is not null && _currentWindowsPath is not null;
        SavedJobsButton.IsEnabled = idle && !_layoutAcceptanceActive;
        SavedJobsButton.Visibility = _transferInProgress ? Visibility.Collapsed : Visibility.Visible;
        ReportHistoryButton.IsEnabled = idle && !_layoutAcceptanceActive;
        ReportHistoryButton.Visibility = SavedJobsButton.Visibility;
        LanguageToggleButton.IsEnabled = idle;
        ReportButton.IsEnabled = idle;
        DownloadButton.IsEnabled = ready && AndroidEntriesList.SelectedItems.Count > 0;
        UploadButton.IsEnabled = ready && WindowsEntriesList.SelectedItems.Count > 0;
        DeviceSelector.IsEnabled = !_devices.IsUsbIsolationBlocked && !_transferInProgress && !_androidBrowseInProgress && !_deviceSwitchInProgress && !_dialogOpen;
        ChooseAndroidFolderButton.IsEnabled = idle && !_devices.IsUsbIsolationBlocked;
        ChooseWindowsFolderButton.IsEnabled = idle;
        AndroidDirectoryRefreshButton.IsEnabled = idle && !_devices.IsUsbIsolationBlocked && _devices.CurrentSession is not null;
        AndroidUpButton.IsEnabled = AndroidDirectoryRefreshButton.IsEnabled && _currentAndroidPath.Canonical != "/storage/emulated/0";
        WindowsDirectoryRefreshButton.IsEnabled = idle && _currentWindowsPath is not null;
        WindowsUpButton.IsEnabled = WindowsDirectoryRefreshButton.IsEnabled
            && !string.Equals(_currentWindowsPath, _windowsBrowseRoot, StringComparison.OrdinalIgnoreCase);
        AndroidEntriesList.IsEnabled = WindowsEntriesList.IsEnabled = !_transferInProgress;
        AndroidSearchBox.IsEnabled = WindowsSearchBox.IsEnabled = !_transferInProgress;
        UpdateSelectionActions(idle);
    }

    private void OnSelectAllAndroidClicked(object sender, RoutedEventArgs e) => AndroidEntriesList.SelectAll();
    private void OnSelectAllWindowsClicked(object sender, RoutedEventArgs e) => WindowsEntriesList.SelectAll();
    private void OnClearAndroidSelectionClicked(object sender, RoutedEventArgs e) => AndroidEntriesList.SelectedItems.Clear();
    private void OnClearWindowsSelectionClicked(object sender, RoutedEventArgs e) => WindowsEntriesList.SelectedItems.Clear();

    private void UpdateSelectionActions(bool allowed)
    {
        AndroidSelectAllButton.IsEnabled = allowed && AndroidEntriesList.Items.Count > 0;
        WindowsSelectAllButton.IsEnabled = allowed && WindowsEntriesList.Items.Count > 0;
        AndroidClearSelectionButton.IsEnabled = allowed && AndroidEntriesList.SelectedItems.Count > 0;
        WindowsClearSelectionButton.IsEnabled = allowed && WindowsEntriesList.SelectedItems.Count > 0;
    }
    private async void OnAndroidDirectoryRefreshClicked(object sender, RoutedEventArgs e) => await LoadAndroidDirectoryAsync(_currentAndroidPath);
    private async void OnWindowsDirectoryRefreshClicked(object sender, RoutedEventArgs e) { if (_currentWindowsPath is not null) await LoadWindowsDirectoryAsync(_currentWindowsPath); }
    private async void OnAndroidUpClicked(object sender, RoutedEventArgs e)
    {
        if (_currentAndroidPath.Canonical != "/storage/emulated/0")
            await LoadAndroidDirectoryAsync(CanonicalAndroidPath.Parse(_currentAndroidPath.Canonical[.._currentAndroidPath.Canonical.LastIndexOf('/')]));
    }
    private async void OnWindowsUpClicked(object sender, RoutedEventArgs e)
    {
        if (_currentWindowsPath is not null && _windowsBrowseRoot is not null
            && !string.Equals(_currentWindowsPath, _windowsBrowseRoot, StringComparison.OrdinalIgnoreCase)
            && Directory.GetParent(_currentWindowsPath) is DirectoryInfo parent)
            await LoadWindowsDirectoryAsync(parent.FullName);
    }
    private async void OnAndroidEntryDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is AndroidBrowserItem item && item.Entry.Kind == AndroidDirectoryEntryKind.Directory)
            await LoadAndroidDirectoryAsync(item.Entry.Path);
    }
    private async void OnWindowsEntryDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is WindowsBrowserItem item && item.Kind == WindowsBrowserItemKind.Directory)
            await LoadWindowsDirectoryAsync(item.FullPath);
    }
    private async void OnAndroidListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && AndroidEntriesList.SelectedItems.Count == 1
            && AndroidEntriesList.SelectedItem is AndroidBrowserItem item && item.Entry.Kind == AndroidDirectoryEntryKind.Directory)
        { e.Handled = true; await LoadAndroidDirectoryAsync(item.Entry.Path); }
    }
    private async void OnWindowsListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && WindowsEntriesList.SelectedItems.Count == 1
            && WindowsEntriesList.SelectedItem is WindowsBrowserItem item && item.Kind == WindowsBrowserItemKind.Directory)
        { e.Handled = true; await LoadWindowsDirectoryAsync(item.FullPath); }
    }

    private async Task LoadWindowsDirectoryAsync(string path, bool resetRoot = false)
    {
        if (_layoutAcceptanceActive || _windowsBrowseInProgress || _transferInProgress || _closed) return;
        _windowsBrowseInProgress = true;
        SetBrowserLoading(false, true); UpdateActions();
        try
        {
            var items = await Task.Run(() =>
            {
                if (!TryValidateLocalFolder(path, out string reason)) throw new DomainException(reason);
                return EnumerateWindowsDirectory(path, _lifetimeCancellation.Token);
            }, _lifetimeCancellation.Token);
            if (_closed) return;
            _currentWindowsPath = Path.GetFullPath(path);
            if (resetRoot) _windowsBrowseRoot = Path.GetPathRoot(_currentWindowsPath);
            WindowsDestinationTextBox.Text = _currentWindowsPath;
            _windowsItems = items;
            ApplyWindowsFilter();
            SetLocalizedLabel(WindowsEmptyTitle, P("المجلد فارغ", "Folder is empty"));
            SetLocalizedLabel(WindowsEmptyDetail, P("لا توجد عناصر مطابقة للعرض.", "No matching items to show."));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (IsExpected(exception))
        {
            _windowsItems = []; WindowsEntriesList.ItemsSource = null;
            WindowsEmptyState.Visibility = Visibility.Visible;
            SetLocalizedLabel(WindowsEmptyTitle, P("تعذر فتح المجلد", "Could not open the folder"));
            SetLocalizedLabel(WindowsEmptyDetail, P("لا توجد صلاحية قراءة أو تغيّر المجلد أثناء الجرد.", "Read permission is missing, or the folder changed while being listed."));
            ShowStatus(P("تعذر قراءة مجلد الكمبيوتر", "Could not read the PC folder"), P("اختر مجلدًا محليًا لديك صلاحية الوصول إليه.", "Choose a local folder you can access."), true);
        }
        finally { _windowsBrowseInProgress = false; SetBrowserLoading(false, false); UpdateActions(); }
    }

    private static IReadOnlyList<WindowsBrowserItem> EnumerateWindowsDirectory(string path, CancellationToken token)
    {
        List<WindowsBrowserItem> result = [];
        foreach (FileSystemInfo entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= 100_000) throw new InvalidDataException("DIRECTORY_ENTRY_LIMIT");
            FileAttributes attributes = entry.Attributes;
            bool unsupported = (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0;
            bool directory = attributes.HasFlag(FileAttributes.Directory);
            WindowsBrowserItemKind kind = unsupported ? WindowsBrowserItemKind.Unsupported : directory ? WindowsBrowserItemKind.Directory : WindowsBrowserItemKind.File;
            result.Add(new WindowsBrowserItem(entry.Name, entry.FullName, kind,
                kind == WindowsBrowserItemKind.File ? ((FileInfo)entry).Length : null, entry.LastWriteTimeUtc));
        }
        return result.OrderBy(i => i.Kind != WindowsBrowserItemKind.Directory)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static bool TryValidateLocalFolder(string path, out string reason)
    {
        reason = L("اختر مجلدًا على قرص محلي دون روابط أو ملفات سحابية.", "Choose a folder on a local drive, without links or cloud-only files.");
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)) return false;
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (!IsSupportedBrowserDrive(new DriveInfo(Path.GetPathRoot(fullPath)!))) return false;
            var chain = new Stack<DirectoryInfo>();
            for (DirectoryInfo? current = new(fullPath); current is not null; current = current.Parent) chain.Push(current);
            foreach (DirectoryInfo folder in chain)
                if (!folder.Exists || (folder.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0) return false;
            return true;
        }
        catch (Exception exception) when (IsExpected(exception)) { return false; }
    }

    private void ShowStatus(UiPhrase title, UiPhrase detail, bool error = false)
    {
        if (_closed) return;
        SetLocalizedLabel(OperationStageText, title);
        SetLocalizedLabel(OperationDetailText, detail);
        ToolTipService.SetToolTip(OperationStageText, title.Value);
        ToolTipService.SetToolTip(OperationDetailText, detail.Value);
        if (error) SetConnectionIcon("ConnectionErrorIconStyle");
    }

    private void ShowUsbDiscoveryFailure(string evidenceCode)
    {
        if (_closed) return;
        if (evidenceCode == AdbUsbIsolationBarrier.EvidenceCode)
        {
            PresentStoppedUsb();
            HideJobProgress();
            HideFileProgress();
            UiPhrase detail = _devices.UsbStopReason switch
            {
                AdbUsbStopReason.DestinationUnconfirmed => P("تعذّر تأكيد نطاق الوجهة المختارة (USB-02).", "The approved destination could not be confirmed (USB-02)."),
                AdbUsbStopReason.EndpointSnapshotUnavailable => P("تعذّر على Windows قراءة حالة الاتصالات المحلية (USB-03).", "Windows could not read the local connection state (USB-03)."),
                AdbUsbStopReason.EndpointPolicyRejected => P("حالة قناة USB لم تطابق قواعد العزل المحلي (USB-04).", "The USB channel did not meet the local isolation rules (USB-04)."),
                AdbUsbStopReason.PrivateListenerUnconfirmed => P("لم تظهر قناة USB المحلية المتوقعة (USB-05).", "The expected local USB channel was not found (USB-05)."),
                AdbUsbStopReason.OwnedServerEnded => P("انتهت خدمة USB الخاصة بالتطبيق قبل المتوقع (USB-06).", "The app's USB service ended unexpectedly (USB-06)."),
                AdbUsbStopReason.ClientOwnershipUnconfirmed => P("تعذّر تأكيد ملكية التطبيق لأمر النقل (USB-07).", "The app could not confirm ownership of the USB command (USB-07)."),
                AdbUsbStopReason.ServerStartupUnconfirmed => P("تعذّر تشغيل خدمة USB الخاصة بالتطبيق (USB-08).", "The app's private USB service could not start (USB-08)."),
                _ => P("تعذّر تأكيد عزل قناة USB المحلية (USB-01).", "Local USB isolation could not be confirmed (USB-01)."),
            };
            ShowStatus(P("أُوقف اتصال USB احترازيًا", "USB connection stopped as a precaution"), detail, true);
        }
        else
        {
            UpdateActions();
            ShowStatus(P("تعذّر اكتشاف USB", "USB discovery failed"),
                P("تحقق من كابل البيانات وتصريح تصحيح USB. قد يلزم التحقق من مكونات النقل.", "Check the data cable and USB debugging approval. The transfer components may need verification."), true);
        }
    }

    private void PresentStoppedUsb()
    {
        _displayedSerial = null;
        _androidItems = [];
        _updatingDevices = true;
        try
        {
            DeviceSelector.ItemsSource = null;
            AndroidEntriesList.ItemsSource = null;
            AndroidPathTextBox.Text = string.Empty;
        }
        finally { _updatingDevices = false; }
        AndroidEmptyState.Visibility = Visibility.Visible;
        SetLocalizedLabel(DeviceSummaryTitle, P("اتصال USB متوقف", "USB connection stopped"));
        SetLocalizedLabel(DeviceSummarySubtitle, P("لن يُستأنف الاكتشاف في هذه الجلسة.", "Discovery will not restart in this session."));
        SetLocalizedLabel(AndroidEmptyTitle, P("تصفّح الهاتف متوقف", "Phone browsing stopped"));
        SetLocalizedLabel(AndroidEmptyDetail, P("راجع سبب الإيقاف في الشريط السفلي.", "See the reason in the status bar below."));
        SetConnectionIcon("ConnectionErrorIconStyle");
        UpdateActions();
    }

    private void SetConnectionIcon(string style) => ConnectionStatusIcon.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources[style];

    private static bool IsExpected(Exception exception) => exception is IOException or UnauthorizedAccessException
        or InvalidOperationException or ArgumentException or AdbTransportException or DomainException
        or NotSupportedException or Microsoft.Data.Sqlite.SqliteException or System.Runtime.InteropServices.COMException;

    private async void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _viewSettings.TextScaleFactorChanged -= OnWindowsTextScaleChanged;
        _transferCancellation?.Cancel();
        _lifetimeCancellation.Cancel();
        await _devices.DisposeAsync();
    }
}
