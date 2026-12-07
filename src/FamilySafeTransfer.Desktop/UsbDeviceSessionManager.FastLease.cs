using FamilySafeTransfer.Adb;
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Desktop;

public sealed partial class UsbDeviceSessionManager
{
    private FastOperationLease? _fastOperation;

    internal bool CanOfferFastRead(SelectedUsbSession expected)
    {
        lock (_leaseSync)
            return !_disposed && !_usbIsolation.IsBlocked && !_switching && _operationLeases == 0 && _fastOperation is null
                && IsFastTopologyKnown() && ReferenceEquals(CurrentSession, expected) && _bundle is not null
                && _boundServer is { IsBoundToSingleUsbDevice: true };
    }

    /// <summary>Captures an exclusive, freshly issued grant on the already selected session.</summary>
    internal async Task<FastOperationLease> AcquireFastReadLeaseAsync(SelectedUsbSession expected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_leaseSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ThrowIfIsolationBlocked();
                token.ThrowIfCancellationRequested();
                if (_switching || _operationLeases != 0 || _fastOperation is not null || !IsFastTopologyKnown()
                    || !ReferenceEquals(CurrentSession, expected) || _bundle is not { } bundle
                    || _boundServer is not { IsBoundToSingleUsbDevice: true } server)
                    throw new InvalidOperationException("FAST_USB_LEASE_NOT_AVAILABLE");

                var lease = new FastOperationLease(this, expected, server, bundle, token);
                Volatile.Write(ref _fastOperation, lease);
                _operationLeases++;
                // A watcher event before publication still invalidates this grant via the topology marker.
                if (!IsFastTopologyKnown()) lease.Revoke();
                return lease;
            }
        }
        finally { _gate.Release(); }
    }

    private bool IsFastTopologyKnown() => Volatile.Read(ref _topologyDirty) == 0 && Volatile.Read(ref _watcherUnavailable) == 0;

    private void MarkDeviceTopologyDirty()
    {
        Interlocked.Exchange(ref _topologyDirty, 1);
        Volatile.Read(ref _fastOperation)?.Revoke();
    }

    private Guid? ReadCurrentFastGeneration(FastOperationLease lease)
    {
        lock (_leaseSync)
            return !_disposed && !_usbIsolation.IsBlocked && !_switching && _operationLeases == 1 && IsFastTopologyKnown()
                && ReferenceEquals(_fastOperation, lease) && ReferenceEquals(_boundServer, lease.Server)
                && ReferenceEquals(CurrentSession, lease.Session) ? lease.ReadGeneration() : null;
    }

    private void ReleaseFastOperation(FastOperationLease lease)
    {
        lock (_leaseSync)
        {
            if (!ReferenceEquals(_fastOperation, lease)) return;
            Volatile.Write(ref _fastOperation, null);
            _operationLeases--;
        }
    }

    internal sealed class FastOperationLease : IAsyncDisposable
    {
        private UsbDeviceSessionManager? _owner;
        private readonly FastReadLeaseLifetime _lifetime;

        internal FastOperationLease(UsbDeviceSessionManager owner, SelectedUsbSession session, AdbPrivateServer server,
            TrustedAdbBundle bundle, CancellationToken token)
        {
            _owner = owner;
            _lifetime = new(token, owner._shutdown.Token, owner._usbIsolation.BlockedToken);
            Session = session;
            Server = server;
            Bundle = bundle;
        }

        internal SelectedUsbSession Session { get; }
        internal AdbPrivateServer Server { get; }
        internal TrustedAdbBundle Bundle { get; }
        internal Guid Generation => _lifetime.Generation;
        internal CancellationToken RevocationToken => _lifetime.RevocationToken;
        internal Guid? ReadCurrentGeneration() => Volatile.Read(ref _owner)?.ReadCurrentFastGeneration(this);
        internal Guid? ReadGeneration() => _lifetime.ReadCurrentGeneration();
        internal void Revoke() => _lifetime.Revoke();

        public async ValueTask DisposeAsync()
        {
            UsbDeviceSessionManager? owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            try { await _lifetime.DisposeAsync().ConfigureAwait(false); }
            finally { owner.ReleaseFastOperation(this); }
        }
    }
}
