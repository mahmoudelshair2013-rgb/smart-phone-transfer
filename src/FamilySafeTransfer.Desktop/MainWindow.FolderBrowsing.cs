using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private static BrowsePlace LocalDrives => new(L("الأقراص المحلية", "Local drives"), null);
    private static BrowsePlace PhoneStorage => new(L("ذاكرة الهاتف", "Phone storage"), "/storage/emulated/0");
    private const int PickerFolderLimit = 100_000;

    private bool CanOpenFolderBrowser => !_layoutAcceptanceActive && !_dialogOpen && !_transferInProgress
        && !_androidBrowseInProgress && !_windowsBrowseInProgress && !_deviceSwitchInProgress && !_closed;

    private async void OnChooseFolderClicked(object sender, RoutedEventArgs e)
    {
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        await BrowseSyntheticPreviewAsync(phone: false);
#else
        if (!CanOpenFolderBrowser) return;
        using CancellationTokenSource preview = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        BrowsePlace initial = _currentWindowsPath is { } current ? WindowsPlace(current) : LocalDrives;
        var dialog = new BrowseFolderDialog(RootGrid.XamlRoot, L("استعراض الكمبيوتر", "Browse this PC"), initial,
            initial.Path is null ? null : LocalDrives,
            (place, token) => Task.Run(() => ReadWindowsFolderPage(place, token), token), IsExpected, preview);
        try
        {
            if (await dialog.PickAsync(ShowRecoveryDialogAsync) is { } path)
                await LoadWindowsDirectoryAsync(path, resetRoot: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (IsExpected(exception))
        { ShowStatus(P("استعراض الكمبيوتر غير متاح", "PC browsing is unavailable"), P("اختر مجلدًا محليًا تستطيع الوصول إليه.", "Choose a local folder you can access."), true); }
#endif
    }

    private async void OnBrowseAndroidClicked(object sender, RoutedEventArgs e)
    {
#if FST_FAST_COPY_MAIN_WINDOW_LAB
        await BrowseSyntheticPreviewAsync(phone: true);
#else
        if (!CanOpenFolderBrowser) return;
        if (_devices.CurrentSession is null)
        { DeviceSelector.Focus(FocusState.Programmatic); DeviceSelector.IsDropDownOpen = true; return; }
        _dialogOpen = true;
        UpdateActions();
        try
        {
            using IDisposable lease = await _devices.AcquireOperationLeaseAsync(_lifetimeCancellation.Token);
            SelectedUsbSession session = _devices.CurrentSession ?? throw new InvalidOperationException("USB_SESSION_NOT_READY");
            using CancellationTokenSource preview = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            BrowsePlace initial = AndroidPlace(_currentAndroidPath);
            var dialog = new BrowseFolderDialog(RootGrid.XamlRoot, L("استعراض الهاتف", "Browse the phone"), initial,
                initial.Path == PhoneStorage.Path ? null : PhoneStorage, ReadPhonePageAsync, IsExpected, preview);
            if (await dialog.PickAsync(ShowRecoveryDialogAsync) is { } path)
            {
                // Keep the original lease until the selected directory is adopted.
                RequireSameDevice();
                await LoadAndroidDirectoryAsync(CanonicalAndroidPath.Parse(path));
            }

            async Task<BrowsePage> ReadPhonePageAsync(BrowsePlace place, CancellationToken token)
            {
                RequireSameDevice();
                CanonicalAndroidPath target = CanonicalAndroidPath.Parse(place.Path ?? throw new InvalidOperationException("PHONE_PATH_REQUIRED"));
                var entries = await Task.Run(async () => await session.Transport.InventoryAsync(
                    _browserSessionJobId, session.Device, target, token), token);
                RequireSameDevice();
                BrowsePlace? parent = target.Canonical == PhoneStorage.Path ? null
                    : AndroidPlace(CanonicalAndroidPath.Parse(target.Canonical[..target.Canonical.LastIndexOf('/')]));
                return new(AndroidPlace(target), parent, entries.Where(v => v.Kind == AndroidDirectoryEntryKind.Directory)
                    .Select(v => AndroidPlace(v.Path)).OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
            }

            void RequireSameDevice()
            {
                if (!ReferenceEquals(_devices.CurrentSession, session))
                    throw new InvalidOperationException("USB_BROWSER_SESSION_CHANGED");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (IsExpected(exception))
        { ShowStatus(P("استعراض الهاتف غير متاح", "Phone browsing is unavailable"), P("اختر هاتف USB مصرحًا وحاول مجددًا.", "Choose an authorized USB phone and try again."), true); }
        finally { _dialogOpen = false; if (!_closed) UpdateActions(); }
#endif
    }

    private static bool IsSupportedBrowserDrive(DriveInfo drive) => drive.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram;

    private static BrowsePlace WindowsPlace(string path) => new(new DirectoryInfo(path).Name, path);
    private static BrowsePlace AndroidPlace(CanonicalAndroidPath path) => path.Canonical == PhoneStorage.Path
        ? PhoneStorage : new(path.Canonical[(path.Canonical.LastIndexOf('/') + 1)..], path.Canonical);

    private static BrowsePage ReadWindowsFolderPage(BrowsePlace place, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (place.Path is not { } path)
        {
            // Do not probe readiness or volume metadata on mapped or unsupported drives.
            BrowsePlace[] drives = DriveInfo.GetDrives().Where(d => IsSupportedBrowserDrive(d) && d.IsReady)
                .Select(d => new BrowsePlace(d.Name, d.Name)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            return new(LocalDrives, null, drives);
        }
        if (!TryValidateLocalFolder(path, out string reason)) throw new DomainException(reason);
        DirectoryInfo directory = new(Path.GetFullPath(path));
        List<BrowsePlace> folders = [];
        int visited = 0;
        foreach (DirectoryInfo child in directory.EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            if (++visited > PickerFolderLimit) throw new InvalidDataException("PICKER_FOLDER_LIMIT");
            var attributes = child.Attributes;
            if ((attributes & (System.IO.FileAttributes.ReparsePoint | System.IO.FileAttributes.Offline | System.IO.FileAttributes.Device)) == 0)
                folders.Add(new(child.Name, child.FullName));
        }
        if (!TryValidateLocalFolder(directory.FullName, out reason)) throw new DomainException(reason);
        return new(WindowsPlace(directory.FullName), directory.Parent is { } parent ? WindowsPlace(parent.FullName) : LocalDrives,
            folders.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
    }
}
