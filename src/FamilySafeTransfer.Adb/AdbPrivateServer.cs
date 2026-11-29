using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FamilySafeTransfer.Adb;

internal sealed record AdbServerEndpoint
{
    internal AdbServerEndpoint(int port)
    {
        if (port is <= 0 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        Port = port;
    }

    internal int Port { get; }

    internal string Socket => $"tcp:localhost:{Port}";
}

public sealed class AdbPrivateServer : IDisposable
{
    private const int MaximumServerOutputCharacters = 262_144;
    private readonly Process _process;
    private readonly WindowsProcessJob _processJob;
    private readonly CancellationTokenSource _outputCancellation;
    private readonly string? _boundUsbSerial;
    private readonly AdbUsbIsolationBarrier _isolation;
    private readonly CancellationTokenRegistration _isolationRegistration;
    private readonly object _jobSync = new();
    private Task? _networkIsolationMonitor;
    private volatile bool _disposed;

    private AdbPrivateServer(
        Process process,
        WindowsProcessJob processJob,
        AdbServerEndpoint endpoint,
        CancellationTokenSource outputCancellation,
        string? boundUsbSerial,
        AdbUsbIsolationBarrier isolation)
    {
        _process = process;
        _processJob = processJob;
        Endpoint = endpoint;
        _outputCancellation = outputCancellation;
        _boundUsbSerial = boundUsbSerial;
        _isolation = isolation;
        _isolationRegistration = isolation.BlockedToken.UnsafeRegister(
            static state => ((AdbPrivateServer)state!).CloseOwnedJob(), this);
    }

    internal AdbServerEndpoint Endpoint { get; }

    public int OwnedProcessId => _process.Id;

    public bool IsBoundToSingleUsbDevice => _boundUsbSerial is not null;

    internal CancellationToken IsolationBlockedToken => _isolation.BlockedToken;

#if FST_G4_JOURNAL_LAB
    internal bool MatchesBoundUsbSerial(string serial) => _boundUsbSerial is not null
        && string.Equals(_boundUsbSerial, serial, StringComparison.Ordinal);
#endif

    public static ValueTask<AdbPrivateServer> StartAsync(
        TrustedAdbBundle bundle,
        CancellationToken cancellationToken) =>
        StartAsync(bundle, new AdbUsbIsolationBarrier(), cancellationToken);

    public static ValueTask<AdbPrivateServer> StartAsync(
        TrustedAdbBundle bundle,
        AdbUsbIsolationBarrier isolation,
        CancellationToken cancellationToken) =>
        StartCoreAsync(bundle, usbSerial: null, isolation, cancellationToken);

    public static ValueTask<AdbPrivateServer> StartBoundToUsbDeviceAsync(
        TrustedAdbBundle bundle,
        string usbSerial,
        CancellationToken cancellationToken) =>
        StartBoundToUsbDeviceAsync(bundle, usbSerial, new AdbUsbIsolationBarrier(), cancellationToken);

    public static ValueTask<AdbPrivateServer> StartBoundToUsbDeviceAsync(
        TrustedAdbBundle bundle,
        string usbSerial,
        AdbUsbIsolationBarrier isolation,
        CancellationToken cancellationToken)
    {
        EnsureSafeUsbSerial(usbSerial);
        return StartCoreAsync(bundle, usbSerial, isolation, cancellationToken);
    }

    private static async ValueTask<AdbPrivateServer> StartCoreAsync(
        TrustedAdbBundle bundle,
        string? usbSerial,
        AdbUsbIsolationBarrier isolation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(isolation);
        const int maximumAttempts = 5;
        AdbUsbStopReason lastReason = AdbUsbStopReason.ServerStartupUnconfirmed;

        for (int attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            isolation.RequireAllowed();
            AdbServerEndpoint endpoint;
            try { endpoint = new(AllocateLoopbackPort()); }
            catch (SocketException exception)
            {
                isolation.Block(AdbUsbStopReason.ServerStartupUnconfirmed);
                throw new InvalidOperationException(AdbUsbIsolationBarrier.EvidenceCode, exception);
            }
            AdbPrivateServer? server = TryStart(bundle, endpoint, usbSerial, isolation);
            if (server is null)
            {
                lastReason = AdbUsbStopReason.ServerStartupUnconfirmed;
                continue;
            }

            try
            {
                if (await server.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false))
                {
                    isolation.RequireAllowed();
                    server.StartNetworkIsolationMonitor();
                    return server;
                }
                lastReason = AdbUsbStopReason.PrivateListenerUnconfirmed;
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or InvalidDataException)
            {
                // Policy rejection or inability to observe endpoint ownership is not a
                // transient port conflict. Do not start another server for this owner.
                isolation.Block(ClassifyEndpointFailure(exception));
                server.Dispose();
                throw new InvalidOperationException(AdbUsbIsolationBarrier.EvidenceCode, exception);
            }
            catch
            {
                server.Dispose();
                throw;
            }
            server.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();
        isolation.Block(lastReason);
        throw new InvalidOperationException(AdbUsbIsolationBarrier.EvidenceCode);
    }

    internal void EnsureAvailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _isolation.RequireAllowed();

        if (_process.HasExited)
        {
            BlockAndCloseOwnedJob(AdbUsbStopReason.OwnedServerEnded);
            throw new InvalidOperationException(AdbUsbIsolationBarrier.EvidenceCode);
        }
    }

    internal bool StartOwnedClient(Process process, CancellationToken cancellationToken)
    {
        lock (_jobSync)
        {
            EnsureAvailable();
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start()) return false;
            try
            {
                _processJob.Add(process);
                _isolation.RequireAllowed();
                return true;
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
            {
                BlockAndCloseOwnedJob(AdbUsbStopReason.ClientOwnershipUnconfirmed);
                TryKillOwnedProcessTree(process);
                throw new InvalidOperationException(AdbUsbIsolationBarrier.EvidenceCode, exception);
            }
        }
    }

    internal void BlockAndCloseOwnedJob(AdbUsbStopReason reason = AdbUsbStopReason.LinkUnconfirmed)
    {
        lock (_jobSync)
        {
            if (_disposed) return;
            _isolation.Block(reason);
            _processJob.Dispose();
        }
    }

    private void CloseOwnedJob()
    {
        lock (_jobSync) _processJob.Dispose();
    }

    public void Dispose()
    {
        lock (_jobSync)
        {
            if (_disposed) return;
            _disposed = true;
            _outputCancellation.Cancel();
            _processJob.Dispose();
        }
        _isolationRegistration.Dispose();

        TryKillOwnedProcessTree(_process);
        try
        {
            _process.WaitForExit(milliseconds: 5000);
        }
        catch (InvalidOperationException)
        {
            // The process exited before the bounded observation.
        }

        try
        {
            _networkIsolationMonitor?.Wait(millisecondsTimeout: 1000);
        }
        catch (AggregateException)
        {
            // Cancellation/termination is already represented by disposal.
        }

        _process.Dispose();
        _outputCancellation.Dispose();
    }

    private void StartNetworkIsolationMonitor()
    {
        if (_networkIsolationMonitor is not null)
        {
            throw new InvalidOperationException("ADB network isolation monitoring is already active.");
        }

        _networkIsolationMonitor = MonitorNetworkIsolationAsync(_outputCancellation.Token);
    }

    private async Task MonitorNetworkIsolationAsync(CancellationToken cancellationToken)
    {
        AdbUsbStopReason reason = AdbUsbStopReason.LinkUnconfirmed;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                if (_process.HasExited)
                {
                    reason = AdbUsbStopReason.OwnedServerEnded;
                    return;
                }

                if (!WindowsAdbNetworkIsolationVerifier.ObserveProcessLoopbackListener(_process.Id, Endpoint.Port))
                {
                    reason = AdbUsbStopReason.PrivateListenerUnconfirmed;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal owner disposal.
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or InvalidDataException)
        {
            reason = ClassifyEndpointFailure(exception);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested) BlockAndCloseOwnedJob(reason);
        }
    }

    internal static AdbUsbStopReason ClassifyEndpointFailure(Exception exception) =>
        exception is Win32Exception or InvalidDataException ? AdbUsbStopReason.EndpointSnapshotUnavailable
            : AdbUsbStopReason.EndpointPolicyRejected;

    private static AdbPrivateServer? TryStart(
        TrustedAdbBundle bundle,
        AdbServerEndpoint endpoint,
        string? usbSerial,
        AdbUsbIsolationBarrier isolation)
    {
        ProcessStartInfo startInfo = CreateServerStartInfo(bundle, endpoint, usbSerial);
        Process process = new() { StartInfo = startInfo };
        WindowsProcessJob processJob;
        try
        {
            processJob = WindowsProcessJob.CreateKillOnClose();
        }
        catch (Win32Exception)
        {
            process.Dispose();
            return null;
        }

        try
        {
            if (!process.Start())
            {
                process.Dispose();
                processJob.Dispose();
                return null;
            }

            processJob.Add(process);
        }
        catch (Win32Exception)
        {
            TryKillOwnedProcessTree(process);
            process.Dispose();
            processJob.Dispose();
            return null;
        }
        catch (InvalidOperationException)
        {
            TryKillOwnedProcessTree(process);
            process.Dispose();
            processJob.Dispose();
            return null;
        }

        process.StandardInput.Close();
        CancellationTokenSource outputCancellation = new();
        _ = DrainBoundedAsync(process.StandardOutput, process, outputCancellation.Token);
        _ = DrainBoundedAsync(process.StandardError, process, outputCancellation.Token);
        return new AdbPrivateServer(
            process,
            processJob,
            endpoint,
            outputCancellation,
            boundUsbSerial: usbSerial,
            isolation);
    }

    internal static ProcessStartInfo CreateServerStartInfo(
        TrustedAdbBundle bundle,
        AdbServerEndpoint endpoint,
        string? usbSerial)
    {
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
        startInfo.ArgumentList.Add("-L");
        startInfo.ArgumentList.Add(endpoint.Socket);
        if (usbSerial is not null)
        {
            EnsureSafeUsbSerial(usbSerial);
            startInfo.ArgumentList.Add("--one-device");
            startInfo.ArgumentList.Add(usbSerial);
        }

        startInfo.ArgumentList.Add("server");
        startInfo.ArgumentList.Add("nodaemon");
        AdbUsbOnlyPolicy.Apply(startInfo);
        return startInfo;
    }

    private static void EnsureSafeUsbSerial(string usbSerial)
    {
        ArgumentNullException.ThrowIfNull(usbSerial);
        if (usbSerial.Length is < 1 or > 256
            || usbSerial.Any(char.IsControl)
            || usbSerial.Any(char.IsWhiteSpace)
            || LooksLikeNetworkEndpoint(usbSerial)
            || usbSerial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The ADB device selector is not an eligible USB serial.", nameof(usbSerial));
        }
    }

    private static bool LooksLikeNetworkEndpoint(string selector)
    {
        int separator = selector.LastIndexOf(':');
        return separator >= 0 && (separator == selector.Length - 1
            || selector[(separator + 1)..].All(char.IsAsciiDigit));
    }

    private async ValueTask<bool> WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(8));
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token);

        while (!linked.IsCancellationRequested)
        {
            if (_process.HasExited)
            {
                return false;
            }

            _isolation.RequireAllowed();
            if (WindowsAdbNetworkIsolationVerifier.ObserveProcessLoopbackListener(_process.Id, Endpoint.Port))
                return !_process.HasExited;

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        return false;
    }

    private static int AllocateLoopbackPort()
    {
        TcpListener reservation = new(IPAddress.Loopback, 0);
        try
        {
            reservation.Start();
            return ((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        finally
        {
            reservation.Stop();
        }
    }

    private static async Task DrainBoundedAsync(
        StreamReader reader,
        Process ownedProcess,
        CancellationToken cancellationToken)
    {
        char[] buffer = new char[4096];
        int totalCharacters = 0;
        try
        {
            while (true)
            {
                int read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                if (totalCharacters > MaximumServerOutputCharacters - read)
                {
                    TryKillOwnedProcessTree(ownedProcess);
                    return;
                }

                totalCharacters += read;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal during disposal.
        }
        catch (IOException)
        {
            // A closed owned process ends the redirected stream.
        }
        catch (ObjectDisposedException)
        {
            // Normal during disposal.
        }
    }

    private static void TryKillOwnedProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The exact owned process has already exited.
        }
        catch (Win32Exception)
        {
            // No name-based or unrelated-process fallback is permitted.
        }
        catch (NotSupportedException)
        {
            // No name-based or unrelated-process fallback is permitted.
        }
    }
}
