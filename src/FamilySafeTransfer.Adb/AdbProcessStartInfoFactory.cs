using System.Diagnostics;
using System.Text;

namespace FamilySafeTransfer.Adb;

internal static class AdbProcessStartInfoFactory
{
    internal static ProcessStartInfo Create(
        TrustedAdbBundle bundle,
        AdbInvocation invocation,
        AdbServerEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(endpoint);
        AdbReleaseCommandPolicy.EnsureInvocationAllowed(invocation);

        string executablePath = Path.GetFullPath(bundle.ExecutablePath);
        string expectedExecutable = Path.Combine(Path.GetFullPath(bundle.RootDirectory), "adb.exe");
        if (!string.Equals(executablePath, expectedExecutable, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Trusted ADB evidence does not point to the verified executable.");
        }

        ProcessStartInfo startInfo = new()
        {
            FileName = executablePath,
            WorkingDirectory = bundle.RootDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (string argument in invocation.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        AdbUsbOnlyPolicy.Apply(startInfo);
        startInfo.Environment["ADB_SERVER_SOCKET"] = endpoint.Socket;
        return startInfo;
    }
}
