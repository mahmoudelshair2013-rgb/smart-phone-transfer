#if FST_G3_REPORT_LAB
using System.Text.Json;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private async Task RunFolderPickerFixtureAsync()
    {
        if (_layoutAcceptanceActive) return;
        _layoutAcceptanceActive = true;
        string? output = null;
        try
        {
            output = RequireG3LabRoot();
            string synthetic = Directory.CreateDirectory(Path.Combine(output, "fixture")).FullName;
            string child = Directory.CreateDirectory(Path.Combine(synthetic, "مختبر — Synthetic A")).FullName;
            Directory.CreateDirectory(Path.Combine(synthetic, "Synthetic B"));
            await File.WriteAllBytesAsync(Path.Combine(synthetic, "ignored.bin"), [17, 19]);
            using CancellationTokenSource proof = new();
            if (TryValidateLocalFolder(@"\\invalid.example\share", out _)
                || TryValidateLocalFolder("relative/path", out _))
                throw new IOException("SYNTHETIC_PICKER_NONLOCAL_PATH_ACCEPTED");
            BrowsePage diskPage = ReadWindowsFolderPage(WindowsPlace(synthetic), proof.Token);
            if (diskPage.Folders.Count != 2 || !diskPage.Folders.Any(folder => folder.Path == child))
                throw new IOException("SYNTHETIC_PICKER_WINDOWS_PAGE");

            const string phoneRoot = "/storage/emulated/0";
            BrowsePlace phonePage = new("ذاكرة الهاتف", phoneRoot);
            BrowsePlace phoneChild = new("مختبر — Synthetic A", phoneRoot + "/Synthetic-A");
            BrowsePlace phoneOther = new("Synthetic B", phoneRoot + "/Synthetic-B");
            Task<BrowsePage> ReadFakePhoneAsync(BrowsePlace place, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (place == phonePage) return Task.FromResult(new BrowsePage(phonePage, null, [phoneChild, phoneOther]));
                if (place == phoneChild) return Task.FromResult(new BrowsePage(phoneChild, phonePage, []));
                throw new IOException("SYNTHETIC_PHONE_DIRECTORY_REFUSED");
            }

            List<object> captures = [];
            foreach (ElementTheme theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            foreach (var size in new[] { (Width: 1000, Height: 720), (Width: 440, Height: 400) })
            {
                RootGrid.RequestedTheme = theme;
                double scale = RootGrid.XamlRoot.RasterizationScale;
                AppWindow.Resize(new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale)));
                await Task.Delay(350, proof.Token);
                BrowsePlace windowPage = WindowsPlace(synthetic);
                var desktop = new BrowseFolderDialog(RootGrid.XamlRoot, "استعراض الكمبيوتر", windowPage, LocalDrives,
                    (place, token) => place == LocalDrives
                        ? Task.FromResult(new BrowsePage(LocalDrives, null, [windowPage]))
                        : Task.Run(() => ReadWindowsFolderPage(place, token), token), IsExpected, proof);
                var phone = new BrowseFolderDialog(RootGrid.XamlRoot, "استعراض الهاتف", phonePage, null, ReadFakePhoneAsync, IsExpected, proof);
                await desktop.NavigateAsync(windowPage);
                await phone.NavigateAsync(phonePage);
                if (desktop.PresentedPath != synthetic || desktop.SelectedPath != synthetic || desktop.FolderCount != 2 || !desktop.CanGoUp
                    || phone.PresentedPath != phoneRoot || phone.SelectedPath != phoneRoot || phone.FolderCount != 2 || phone.CanGoUp)
                    throw new IOException("SYNTHETIC_PICKER_READY_STATE");
                string prefix = $"{theme}-{size.Width}x{size.Height}";
                captures.Add(await CaptureSyntheticDialogAsync(desktop, Path.Combine(output, prefix + "-computer.png")));
                captures.Add(await CaptureSyntheticDialogAsync(phone, Path.Combine(output, prefix + "-phone.png")));
                await desktop.NavigateAsync(WindowsPlace(child));
                await phone.NavigateAsync(phoneChild);
                if (desktop.SelectedPath != child || phone.SelectedPath != phoneChild.Path || !phone.CanGoUp || !desktop.CanGoUp)
                    throw new IOException("SYNTHETIC_PICKER_CHILD_STATE");
                await phone.NavigateAsync(phoneOther);
                await desktop.NavigateAsync(WindowsPlace(Path.Combine(synthetic, "missing")));
                if (phone.IsPrimaryButtonEnabled || phone.SelectedPath is not null || !phone.CanGoUp
                    || desktop.IsPrimaryButtonEnabled || desktop.SelectedPath is not null || !desktop.CanGoUp)
                    throw new IOException("SYNTHETIC_PICKER_STALE_CHOICE");
                await desktop.NavigateAsync(LocalDrives);
                if (desktop.IsPrimaryButtonEnabled || desktop.SelectedPath is not null || desktop.FolderCount == 0)
                    throw new IOException("SYNTHETIC_PICKER_DRIVES_NOT_A_DESTINATION");
            }

            using CancellationTokenSource preview = new();
            var cancel = new BrowseFolderDialog(RootGrid.XamlRoot, "استعراض الهاتف", phonePage, null, async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new IOException("SYNTHETIC_PICKER_CANCEL_NOT_HONORED");
            }, IsExpected, preview);
            Task pending = cancel.NavigateAsync(phonePage);
            preview.Cancel();
            await pending;
            if (cancel.SelectedPath is not null || !(await File.ReadAllBytesAsync(Path.Combine(synthetic, "ignored.bin"))).SequenceEqual(new byte[] { 17, 19 }))
                throw new IOException("SYNTHETIC_PICKER_CANCEL_OR_PAYLOAD_CHANGED");
            await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
            {
                Status = "PASS", SyntheticOnly = true, PhoneProcessesStarted = false,
                Captures = captures, CaptureCount = captures.Count, ConfirmedNonLocalInputRefused = true,
                FailedReadNeverAdmitted = true, CanceledReadNeverAdmitted = true, DirectoryOnlySelection = true,
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            if (output is not null)
                await File.WriteAllTextAsync(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new
                {
                    Status = "FAIL", Type = error.GetType().Name, error.HResult,
                    Evidence = error.Message.StartsWith("SYNTHETIC_", StringComparison.Ordinal) ? error.Message : "SYNTHETIC_PICKER_FAILED",
                    Inner = error.InnerException?.Message is { } inner && inner.StartsWith("SYNTHETIC_", StringComparison.Ordinal) ? inner : null,
                }));
        }
        finally { Close(); }
    }
}
#endif
