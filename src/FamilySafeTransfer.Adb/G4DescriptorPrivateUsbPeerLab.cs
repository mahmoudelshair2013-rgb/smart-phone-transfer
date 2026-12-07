#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Adb;

/// <summary>Uses only the already-owned USB-only private server. Installation is a separate, explicitly called lab operation.</summary>
internal sealed class G4DescriptorPrivateUsbPeerLab : IG4DescriptorSourcePeer, IDisposable
{
    private readonly G4DescriptorSourceScope _scope;
    private readonly AdbFastUsbLeaseObserver _observer;
    private readonly Func<CancellationToken, ValueTask<Stream>> _connect;
    private readonly CancellationTokenSource _lifetime;
    private readonly G4SourceReaderInstallIntent _installIntent;
    private G4SourceReaderInstallProof? _installed;
    private int _installStarted;
    private int _disposed;

    private G4DescriptorPrivateUsbPeerLab(G4DescriptorSourceScope scope, G4DescriptorHelperPinLab pin,
        AdbFastUsbLeaseObserver observer, Func<CancellationToken, ValueTask<Stream>> connect, CancellationTokenSource lifetime,
        G4SourceReaderInstallIntent installIntent)
    {
        _scope = scope; Pin = pin; _observer = observer; _connect = connect; _lifetime = lifetime; Revoked = lifetime.Token;
        _installIntent = installIntent;
    }

    public CancellationToken Revoked { get; }
    public G4DescriptorHelperPinLab Pin { get; }
    public string ExecutableName
    {
        get
        {
            Revoked.ThrowIfCancellationRequested();
            return (Volatile.Read(ref _installed) ?? throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_PROOF_REQUIRED")).ExecutableName;
        }
    }

    internal static ValueTask<G4DescriptorPrivateUsbPeerLab> BindAsync(FastDescriptorPlanningSnapshotLab approved,
        Guid helperInstance, Func<Guid?> currentLease, TrustedAdbBundle bundle, AdbPrivateServer server,
        CancellationToken leaseRevoked, CancellationToken token) =>
        BindVariantAsync(approved, helperInstance, currentLease, bundle, server, leaseRevoked, token, false);

    internal static ValueTask<G4DescriptorPrivateUsbPeerLab> BindDirectoryAsync(FastDescriptorPlanningSnapshotLab approved,
        Guid helperInstance, Func<Guid?> currentLease, TrustedAdbBundle bundle, AdbPrivateServer server,
        CancellationToken leaseRevoked, CancellationToken token) =>
        BindVariantAsync(approved, helperInstance, currentLease, bundle, server, leaseRevoked, token, true);

    private static ValueTask<G4DescriptorPrivateUsbPeerLab> BindVariantAsync(FastDescriptorPlanningSnapshotLab approved,
        Guid helperInstance, Func<Guid?> currentLease, TrustedAdbBundle bundle, AdbPrivateServer server,
        CancellationToken leaseRevoked, CancellationToken token, bool observeDirectories)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(server);
        FastDownloadAdmission admission = approved.Admission;
        var observer = AdbFastUsbLeaseObserver.Bind(admission, currentLease, bundle, server);
        var runner = new AdbProcessRunner(bundle, server);
        return ComposeAsync(approved, helperInstance, observer,
            ct => runner.ExecuteAsync(AdbInvocation.ReadCpuAbi(admission.Device), ct),
            ct => AdbFastOwnedLoopbackConnector.OpenAsync(server, admission, currentLease, ct),
            leaseRevoked, server.IsolationBlockedToken, token, observeDirectories);
    }

    internal static async ValueTask<G4DescriptorPrivateUsbPeerLab> ComposeAsync(FastDescriptorPlanningSnapshotLab approved,
        Guid helperInstance, AdbFastUsbLeaseObserver observer, Func<CancellationToken, ValueTask<AdbExecutionResult>> readAbi,
        Func<CancellationToken, ValueTask<Stream>> connect, CancellationToken leaseRevoked, CancellationToken serverRevoked,
        CancellationToken token, bool observeDirectories = false)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(observer);
        ArgumentNullException.ThrowIfNull(readAbi);
        ArgumentNullException.ThrowIfNull(connect);
        FastDownloadAdmission admission = approved.Admission;
        observer.RequireAdmission(admission);
        var scope = new G4DescriptorSourceScope(approved.Snapshot.Plan.JobId, admission.Device, admission.LeaseGeneration,
            admission.SourceRoot.Canonical, helperInstance);
        G4DescriptorSourceChannelLab.RequireFixture(scope);
        if (observeDirectories) _ = G4DescriptorDirectoryChannelLab.ApprovedPaths(approved, scope);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(leaseRevoked, serverRevoked);
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            CancellationToken live = opening.Token;
            await RequireObservedOwnerAsync(observer, scope, live).ConfigureAwait(false);
            var result = await readAbi(live).ConfigureAwait(false);
            observer.RequireCurrent(live);
            if (result.CommandKind != AdbCommandKind.ReadCpuAbi || !result.IsSuccess || result.StandardError.Length != 0
                || result.StandardOutput.Length is 0 or > 32)
                throw new AdbTransportException("FAST_DESCRIPTOR_HELPER_ABI_UNCONFIRMED");
            string abi = result.StandardOutput.TrimEnd('\r', '\n');
            var pin = observeDirectories ? G4DescriptorHelperPinLab.ForDirectoryAbi(abi) : G4DescriptorHelperPinLab.ForAbi(abi);
            return new(scope, pin, observer, connect, lifetime,
                new G4SourceReaderInstallIntent(approved, helperInstance, pin.Abi, pin.Bytes, pin.Sha256));
        }
        catch { lifetime.Dispose(); throw; }
    }

    public async ValueTask<G4DescriptorSourceScope> ConfirmCurrentAsync(CancellationToken token)
    {
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, Revoked);
        try
        {
            await RequireObservedOwnerAsync(_observer, _scope, live.Token).ConfigureAwait(false);
            return _scope;
        }
        catch { Retire(); throw; }
    }

    public ValueTask<Stream> ConnectOwnedAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _ = ExecutableName;
        return OpenOwnedAsync(token);
    }

    internal async ValueTask<G4SourceReaderInstallProof> DeployHelperAsync(ReadOnlyMemory<byte> localBytes,
        IG4SourceReaderInstallJournal journal, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (Interlocked.Exchange(ref _installStarted, 1) != 0)
            throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_ATTEMPT_CONSUMED");
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, Revoked);
        live.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            G4SourceReaderInstallProof proof = await G4SourceReaderInstallationLab.ExecuteAsync(_installIntent, localBytes,
                new Installer(this), journal, live.Token).ConfigureAwait(false);
            live.Token.ThrowIfCancellationRequested();
            Volatile.Write(ref _installed, proof);
            return proof;
        }
        catch { Retire(); throw; }
    }

    private async ValueTask<Stream> OpenOwnedAsync(CancellationToken token)
    {
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, Revoked);
        try
        {
            _observer.RequireCurrent(live.Token);
            Stream wire = await _connect(live.Token).ConfigureAwait(false);
            try { _observer.RequireCurrent(live.Token); return wire; }
            catch { await wire.DisposeAsync().ConfigureAwait(false); throw; }
        }
        catch { Retire(); throw; }
    }

    private sealed class Installer(G4DescriptorPrivateUsbPeerLab peer) : IG4SourceReaderInstallTransport
    {
        public async ValueTask RequireCurrentAsync(G4SourceReaderInstallIntent intent, CancellationToken token)
        {
            if (!ReferenceEquals(intent, peer._installIntent))
                throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_INTENT_UNBOUND");
            _ = await peer.ConfirmCurrentAsync(token).ConfigureAwait(false);
        }

        public async ValueTask<string> InstallAsync(G4SourceReaderInstallIntent intent, ReadOnlyMemory<byte> verifiedBytes,
            CancellationToken token)
        {
            peer.Pin.RequireExactBytes(verifiedBytes.Span);
            await using Stream wire = await peer.OpenOwnedAsync(token).ConfigureAwait(false);
            return await G4SourceReaderInstallWireLab.InstallAsync(wire, intent, verifiedBytes, token).ConfigureAwait(false);
        }

        public async ValueTask RequireReadbackAsync(G4SourceReaderInstallIntent intent, string name, CancellationToken token)
        {
            await using Stream wire = await peer.OpenOwnedAsync(token).ConfigureAwait(false);
            await G4SourceReaderInstallWireLab.RequireReadbackAsync(wire, intent, name, token).ConfigureAwait(false);
        }
    }

    private static async ValueTask RequireObservedOwnerAsync(AdbFastUsbLeaseObserver observer, G4DescriptorSourceScope scope,
        CancellationToken token)
    {
        var current = await observer.ObserveAsync(token).ConfigureAwait(false);
        if (!current.AuthorizedUsb || current.Device != scope.Device || current.LeaseGeneration != scope.Generation)
            throw new AdbTransportException("FAST_DESCRIPTOR_OWNER_CHANGED");
        token.ThrowIfCancellationRequested();
    }

    private void Retire()
    {
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { /* Already stopped by the owning caller. */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Retire();
        _lifetime.Dispose();
    }
}
#endif
