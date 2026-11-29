using System.Diagnostics;

namespace FamilySafeTransfer.Adb;

/// <summary>
/// Locks the bundled ADB host process to the Windows native USB backend.
/// These variables are read by the official ADB server during startup.
/// </summary>
internal static class AdbUsbOnlyPolicy
{
    internal static void Apply(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        // ADB source-level transport gates. Wireless discovery and emulator TCP
        // scanning must stay disabled even if the parent process environment says otherwise.
        startInfo.Environment["ADB_MDNS"] = "0";
        startInfo.Environment["ADB_MDNS_AUTO_CONNECT"] = "0";
        startInfo.Environment["ADB_EMU"] = "0";
        startInfo.Environment["ADB_USB"] = "1";

        // AOSP's Windows-native USB backend is the reviewed production path;
        // libusb on Windows is documented as experimental.
        startInfo.Environment["ADB_LIBUSB"] = "0";

        // Keep experimental throughput behavior and inherited diagnostics off.
        startInfo.Environment["ADB_BURST_MODE"] = "0";
        startInfo.Environment["ADB_REJECT_KILL_SERVER"] = "1";
        startInfo.Environment.Remove("ADB_TRACE");
        startInfo.Environment.Remove("ADB_MDNS_OPENSCREEN");
        startInfo.Environment.Remove("ADB_LOCAL_TRANSPORT_MAX_PORT");

        // An inherited override could load keys or state from a path the user did not
        // select for this app (including a UNC path). Keep normal Android authorization.
        startInfo.Environment.Remove("ADB_VENDOR_KEYS");
        startInfo.Environment.Remove("ANDROID_USER_HOME");
        startInfo.Environment.Remove("ANDROID_SDK_HOME");

        // Never inherit target/server routing from Android SDK tools or the shell.
        startInfo.Environment.Remove("ANDROID_SERIAL");
        startInfo.Environment.Remove("ANDROID_ADB_SERVER_ADDRESS");
        startInfo.Environment.Remove("ANDROID_ADB_SERVER_PORT");
        startInfo.Environment.Remove("ADB_SERVER_SOCKET");
    }
}
