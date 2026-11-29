using FamilySafeTransfer.Adb;
using FamilySafeTransfer.Domain;
using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;

namespace FamilySafeTransfer.Desktop;

public sealed record SelectedUsbSession(DeviceIdentity Device, AdbAndroidTransport Transport);

/// <summary>
/// Owns USB discovery and a separately verified one-device session. A discovery server
/// is always closed before a bound server opens, because USB interfaces are exclusive.
/// Callers hold an operation lease while using CurrentSession.
/// </summary>
public sealed class UsbDeviceSessionManager : IAsyncDisposable
{
    private readonly string _bundleDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _leaseSync = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly AdbUsbIsolationBarrier _usbIsolation = new();
    private TrustedAdbBundle? _bundle;
    private AdbPrivateServer? _boundServer;
    private AdbDeviceDiscoveryService? _boundDiscovery;
    private AdbPrivateServer? _discoveryServer;
    private AdbDeviceDiscoveryService? _discovery;
    private DeviceWatcher? _usbWatcher;
    private Task? _monitorTask;
    private IReadOnlyList<AdbDeviceDescriptor> _devices = Array.Empty<AdbDeviceDescriptor>();
    private SelectedUsbSession? _currentSession;
    private string? _preferredSerial;
    private int _topologyDirty = 1;
    private int _watcherUnavailable;
    private int _operationLeases;
    private bool _switching;
    private bool _disposed;
    private bool _started;
    private DateTimeOffset _lastFullScan;
    private string? _lastFailure;

    public UsbDeviceSessionManager(string bundleDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        _bundleDirectory = Path.GetFullPath(bundleDirectory);
    }

    public event Action<IReadOnlyList<AdbDeviceDescriptor>>? DevicesChanged;

    public event Action<SelectedUsbSession?>? SelectedSessionChanged;

    public event Action<string>? DiscoveryFailed;

    public SelectedUsbSession? CurrentSession => Volatile.Read(ref _currentSession);

    public IReadOnlyList<AdbDeviceDescriptor> Devices => Volatile.Read(ref _devices);

    internal CancellationToken UsbIsolationBlockedToken => _usbIsolation.BlockedToken;

    internal bool IsUsbIsolationBlocked => _usbIsolation.IsBlocked;

    internal AdbUsbStopReason UsbStopReason => _usbIsolation.StopReason;

    internal void BlockUsbForUnconfirmedDestination() => _usbIsolation.Block(AdbUsbStopReason.DestinationUnconfirmed);

#if FST_FAST_COPY_MAIN_WINDOW_LAB
    internal Application.IFastDownloadExecutionSource OpenFastMainWindowSource(SelectedUsbSession session)
    {
        lock (_leaseSync)
        {
            if (_disposed || _switching || _operationLeases == 0 || !ReferenceEquals(CurrentSession, session)
                || _bundle is null || _boundServer is null || Devices.Count != 1
                || Devices[0] is not { State: AdbDeviceState.Authorized, IsUsbEligible: true })
                throw new InvalidOperationException("FAST_MAIN_SINGLE_LEASED_USB_REQUIRED");
            return G4FastMainWindowFixture.Open(_bundle, _boundServer, session.Device);
        }
    }
#endif

#if FST_G2_LIVE_RECOVERY_LAB
    private bool _g2AcceptanceBoundOnly;

    internal async Task StartG2AcceptanceBoundAsync(string approvedSerial, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started) throw new InvalidOperationException("G2_LIVE_UI_SESSION_ALREADY_STARTED");
            _g2AcceptanceBoundOnly = true;
            _bundle = await AdbBundleTrustPolicy.VerifyAsync(
                _bundleDirectory, AdbBundleManifest.OfficialPlatformTools37_0_1, cancellationToken).ConfigureAwait(false);
            _started = true;
            await BindCoreAsync(approvedSerial, cancellationToken).ConfigureAwait(false);
            // Poll only this connection. No unbound discovery, fallback or reconnect.
            _monitorTask = MonitorAsync(_shutdown.Token);
        }
        finally { _gate.Release(); }
    }
#endif

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return;
            }

            _bundle = await AdbBundleTrustPolicy.VerifyAsync(
                _bundleDirectory,
                AdbBundleManifest.OfficialPlatformTools37_0_1,
                cancellationToken).ConfigureAwait(false);
            _started = true;
            StartUsbWatcher();
            _monitorTask = MonitorAsync(_shutdown.Token);
        }
        finally
        {
            _gate.Release();
        }

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdown.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        bool ownsSwitch = false;
        try
        {
            EnsureStarted();
            ownsSwitch = TryBeginSwitch();
            if (!ownsSwitch)
            {
                Interlocked.Exchange(ref _topologyDirty, 1);
                return;
            }

            await FullScanCoreAsync(linked.Token).ConfigureAwait(false);
            _lastFailure = null;
        }
        finally
        {
            if (ownsSwitch)
            {
                EndSwitch();
            }

            _gate.Release();
        }
    }

    public async Task<SelectedUsbSession> SelectAsync(string serial, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ObjectDisposedException.ThrowIf(_disposed, this);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdown.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        bool ownsSwitch = false;
        try
        {
            EnsureStarted();
            ownsSwitch = TryBeginSwitch();
            if (!ownsSwitch)
            {
                throw new InvalidOperationException("USB_SELECTION_LOCKED_BY_ACTIVE_OPERATION");
            }

            AdbDeviceDescriptor? device = Devices.FirstOrDefault(
                item => string.Equals(item.Serial, serial, StringComparison.Ordinal));
            if (device is null || !device.IsUsbEligible || device.State != AdbDeviceState.Authorized)
            {
                throw new InvalidOperationException("USB_SELECTION_NOT_AUTHORIZED");
            }

            SelectedUsbSession? current = CurrentSession;
            if (current is not null && string.Equals(current.Device.Serial, serial, StringComparison.Ordinal))
            {
                return current;
            }

            DisposeBoundSession();
            _preferredSerial = serial;
            return await BindCoreAsync(serial, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            if (ownsSwitch)
            {
                EndSwitch();
            }

            _gate.Release();
        }
    }

    /// <summary>Prevents session replacement while a browser or copy operation holds it.</summary>
    public IDisposable AcquireOperationLease()
    {
        lock (_leaseSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ThrowIfIsolationBlocked();
            if (_switching || CurrentSession is null)
            {
                throw new InvalidOperationException("USB_SESSION_NOT_READY");
            }

            _operationLeases++;
            return new OperationLease(this);
        }
    }

    public async Task<IDisposable> AcquireOperationLeaseAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return AcquireOperationLease();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_leaseSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _shutdown.Cancel();
        if (_usbWatcher is not null)
        {
            _usbWatcher.Added -= OnUsbAdded;
            _usbWatcher.Removed -= OnUsbRemoved;
            _usbWatcher.Updated -= OnUsbUpdated;
            _usbWatcher.Stopped -= OnUsbWatcherStopped;
            if (_usbWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            {
                try
                {
                    _usbWatcher.Stop();
                }
                catch (Exception exception) when (exception is InvalidOperationException or COMException)
                {
                    // The PnP watcher can already be stopping or aborted during shutdown.
                }
            }
        }

        if (_monitorTask is not null)
        {
            await _monitorTask.ConfigureAwait(false);
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            DisposeBoundSession();
            DisposeDiscovery();
        }
        finally
        {
            _gate.Release();
            _shutdown.Dispose();
        }
    }

    private async Task FullScanCoreAsync(CancellationToken cancellationToken)
    {
        ThrowIfIsolationBlocked();
#if FST_G2_LIVE_RECOVERY_LAB
        if (_g2AcceptanceBoundOnly) throw new InvalidOperationException("G2_LIVE_UI_UNBOUND_DISCOVERY_REFUSED");
#endif
        string? preferredSerial = _preferredSerial;
        DisposeBoundSession();
        Interlocked.Exchange(ref _topologyDirty, 0);
        if (_discovery is null)
        {
            _discoveryServer = await AdbPrivateServer.StartAsync(_bundle!, _usbIsolation, cancellationToken).ConfigureAwait(false);
            _discovery = new AdbDeviceDiscoveryService(new AdbProcessRunner(_bundle!, _discoveryServer));
        }

        AdbDiscoveryResult result = await _discovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
        EnsureValidDiscovery(result);
        AdbDeviceDescriptor[] devices = result.Devices
            .Where(static device => device.IsUsbEligible)
            .OrderBy(static device => device.Serial, StringComparer.Ordinal)
            .ToArray();
        PublishDevices(devices);
        _lastFullScan = DateTimeOffset.UtcNow;

        AdbDeviceDescriptor[] authorized = devices
            .Where(static device => device.State == AdbDeviceState.Authorized)
            .ToArray();
        string? serialToBind = authorized.FirstOrDefault(
            item => string.Equals(item.Serial, preferredSerial, StringComparison.Ordinal))?.Serial;
        if (serialToBind is null && preferredSerial is null && authorized.Length == 1)
        {
            serialToBind = authorized[0].Serial;
        }

        if (serialToBind is not null)
        {
            await BindCoreAsync(serialToBind, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SelectedUsbSession> BindCoreAsync(string serial, CancellationToken cancellationToken)
    {
        ThrowIfIsolationBlocked();
        DisposeDiscovery();
        AdbPrivateServer? server = null;
        try
        {
            server = await AdbPrivateServer.StartBoundToUsbDeviceAsync(
                _bundle!,
                serial,
                _usbIsolation,
                cancellationToken).ConfigureAwait(false);
            AdbProcessRunner runner = new(_bundle!, server);
            AdbDeviceDiscoveryService discovery = new(runner);
            // The local listening socket can be ready before USB enumeration finishes.
            // Wait for the selected physical transport; never use a different device.
            AdbDiscoveryResult result;
            DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6);
            do
            {
                result = await discovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
                EnsureValidDiscovery(result);
                if (result.Devices.Count != 0 || DateTimeOffset.UtcNow >= deadline)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
            while (true);
            if (result.Devices.Count != 1
                || !string.Equals(result.Devices[0].Serial, serial, StringComparison.Ordinal)
                || result.Devices[0].State != AdbDeviceState.Authorized
                || !result.Devices[0].IsUsbEligible)
            {
                throw new InvalidOperationException("USB_BOUND_IDENTITY_NOT_CONFIRMED");
            }

            SelectedUsbSession session = new(result.Devices[0].CreateBoundIdentity(), new AdbAndroidTransport(runner));
            _boundServer = server;
            _boundDiscovery = discovery;
            _preferredSerial = serial;
            server = null;
            Volatile.Write(ref _currentSession, session);
            SelectedSessionChanged?.Invoke(session);
            return session;
        }
        finally
        {
            server?.Dispose();
        }
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                bool ownsSwitch = false;
                try
                {
                    ownsSwitch = TryBeginSwitch();
                    if (!ownsSwitch)
                    {
                        continue;
                    }
                    ThrowIfIsolationBlocked();

#if FST_G2_LIVE_RECOVERY_LAB
                    if (_g2AcceptanceBoundOnly)
                    {
                        if (CurrentSession is null) return;
                        await PollSelectedCoreAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }
#endif
                    bool requiresFullScan = Volatile.Read(ref _topologyDirty) != 0
                        || _boundDiscovery is null
                        || (Volatile.Read(ref _watcherUnavailable) != 0
                            && DateTimeOffset.UtcNow - _lastFullScan >= TimeSpan.FromSeconds(12))
                        || (Devices.Any(static item => item.State != AdbDeviceState.Authorized)
                            && DateTimeOffset.UtcNow - _lastFullScan >= TimeSpan.FromSeconds(10));
                    if (requiresFullScan)
                    {
                        await FullScanCoreAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await PollSelectedCoreAsync(cancellationToken).ConfigureAwait(false);
                    }

                    _lastFailure = null;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
                {
                    Interlocked.Exchange(ref _topologyDirty, 1);
                    DisposeBoundSession();
                    DisposeDiscovery();
                    if (_usbIsolation.IsBlocked)
                    {
                        PublishDevices([]);
                        ReportFailure(AdbUsbIsolationBarrier.EvidenceCode);
                        return;
                    }
                    ReportFailure(exception is AdbTransportException transport
                        ? transport.EvidenceCode
                        : "USB_DISCOVERY_UNAVAILABLE");
                }
                finally
                {
                    if (ownsSwitch)
                    {
                        EndSwitch();
                    }

                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Owner shutdown.
        }
    }

    private async Task PollSelectedCoreAsync(CancellationToken cancellationToken)
    {
        SelectedUsbSession? current = CurrentSession;
        if (_boundDiscovery is null || current is null)
        {
            return;
        }

        AdbDiscoveryResult result = await _boundDiscovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
        EnsureValidDiscovery(result);
        if (result.Devices.Any(item => !string.Equals(item.Serial, current.Device.Serial, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("USB_BOUND_SERVER_RETURNED_DIFFERENT_DEVICE");
        }

        AdbDeviceDescriptor? selected = result.Devices.FirstOrDefault();
        if (selected is null || selected.State != AdbDeviceState.Authorized)
        {
            Interlocked.Exchange(ref _topologyDirty, 1);
            AdbDeviceDescriptor[] updated = Devices
                .Where(item => !string.Equals(item.Serial, current.Device.Serial, StringComparison.Ordinal))
                .Concat(selected is null ? Array.Empty<AdbDeviceDescriptor>() : [selected])
                .OrderBy(static item => item.Serial, StringComparer.Ordinal)
                .ToArray();
            PublishDevices(updated);
            DisposeBoundSession();
        }
    }

    private void StartUsbWatcher()
    {
        try
        {
            // Generic USB interfaces detect insertion/removal independently from ADB's
            // exclusive interface ownership. No network device watcher is created.
            _usbWatcher = DeviceInformation.CreateWatcher(
                "System.Devices.InterfaceClassGuid:=\"{A5DCBF10-6530-11D2-901F-00C04FB951ED}\"");
            _usbWatcher.Added += OnUsbAdded;
            _usbWatcher.Removed += OnUsbRemoved;
            _usbWatcher.Updated += OnUsbUpdated;
            _usbWatcher.Stopped += OnUsbWatcherStopped;
            _usbWatcher.Start();
        }
        catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException or ArgumentException or COMException)
        {
            _usbWatcher = null;
            Interlocked.Exchange(ref _watcherUnavailable, 1);
            // Periodic USB-only discovery remains available when PnP enumeration is restricted.
        }
    }

    private void OnUsbAdded(DeviceWatcher sender, DeviceInformation args) =>
        Interlocked.Exchange(ref _topologyDirty, 1);

    private void OnUsbRemoved(DeviceWatcher sender, DeviceInformationUpdate args) =>
        Interlocked.Exchange(ref _topologyDirty, 1);

    private void OnUsbUpdated(DeviceWatcher sender, DeviceInformationUpdate args) =>
        Interlocked.Exchange(ref _topologyDirty, 1);

    private void OnUsbWatcherStopped(DeviceWatcher sender, object args)
    {
        Interlocked.Exchange(ref _watcherUnavailable, 1);
        Interlocked.Exchange(ref _topologyDirty, 1);
    }

    private void PublishDevices(IReadOnlyList<AdbDeviceDescriptor> devices)
    {
        if (Devices.SequenceEqual(devices))
        {
            return;
        }

        IReadOnlyList<AdbDeviceDescriptor> snapshot = Array.AsReadOnly(devices.ToArray());
        Volatile.Write(ref _devices, snapshot);
        DevicesChanged?.Invoke(snapshot);
    }

    private void DisposeBoundSession()
    {
        bool hadSession = Interlocked.Exchange(ref _currentSession, null) is not null;
        _boundDiscovery = null;
        _boundServer?.Dispose();
        _boundServer = null;
        if (hadSession)
        {
            SelectedSessionChanged?.Invoke(null);
        }
    }

    private void DisposeDiscovery()
    {
        _discovery = null;
        _discoveryServer?.Dispose();
        _discoveryServer = null;
    }

    private bool TryBeginSwitch()
    {
        lock (_leaseSync)
        {
            if (_operationLeases != 0 || _switching)
            {
                return false;
            }

            _switching = true;
            return true;
        }
    }

    private void EndSwitch()
    {
        lock (_leaseSync)
        {
            _switching = false;
        }
    }

    private void ReleaseLease()
    {
        lock (_leaseSync)
        {
            _operationLeases--;
        }
    }

    private void EnsureStarted()
    {
        ThrowIfIsolationBlocked();
        if (!_started || _bundle is null)
        {
            throw new InvalidOperationException("USB_MANAGER_NOT_STARTED");
        }
    }

    private void ThrowIfIsolationBlocked()
    {
        if (_usbIsolation.IsBlocked) throw new InvalidOperationException(AdbUsbIsolationBarrier.EvidenceCode);
    }

    private static void EnsureValidDiscovery(AdbDiscoveryResult result)
    {
        if (!result.IsSuccess || !string.Equals(result.EvidenceCode, "ADB_DEVICE_LIST_VALID", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("USB_DEVICE_LIST_INVALID");
        }
    }

    private void ReportFailure(string code)
    {
        if (!string.Equals(code, _lastFailure, StringComparison.Ordinal))
        {
            _lastFailure = code;
            DiscoveryFailed?.Invoke(code);
        }
    }

    private sealed class OperationLease : IDisposable
    {
        private UsbDeviceSessionManager? _owner;

        internal OperationLease(UsbDeviceSessionManager owner) => _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseLease();
    }
}
