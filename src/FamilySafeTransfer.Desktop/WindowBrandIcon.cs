using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace FamilySafeTransfer.Desktop;

internal static class WindowBrandIcon
{
    private const uint SetIconMessage = 0x0080;
    private const int SmallIcon = 0;
    private const int LargeIcon = 1;

    internal static bool TryApplyFromExecutable(Window window)
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable)
            || string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        nint hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == 0) return false;

        // The standalone host already carries ApplicationIcon. Its containing directory
        // need not also contain the assets extracted by .NET.
        uint extracted = ExtractIconEx(executable, 0, out nint large, out nint small, 1);
        if (extracted is 0 or uint.MaxValue || large == 0 || small == 0)
        {
            Release(large, small);
            return false;
        }

        // ExtractIconEx gives owned handles. Keep both alive while Windows holds them.
        window.Closed += (_, _) =>
        {
            if (IsWindow(hwnd))
            {
                _ = SendMessage(hwnd, SetIconMessage, SmallIcon, 0);
                _ = SendMessage(hwnd, SetIconMessage, LargeIcon, 0);
            }
            Release(large, small);
        };
        _ = SendMessage(hwnd, SetIconMessage, SmallIcon, small);
        _ = SendMessage(hwnd, SetIconMessage, LargeIcon, large);
        // The shell may distinguish the taskbar icon from the ordinary window icon.
        window.AppWindow.SetTaskbarIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(large));
        return true;
    }

    private static void Release(nint large, nint small)
    {
        if (small != 0 && small != large) _ = DestroyIcon(small);
        if (large != 0) _ = DestroyIcon(large);
    }

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ExtractIconEx(string file, int index, out nint large, out nint small, uint count);

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
