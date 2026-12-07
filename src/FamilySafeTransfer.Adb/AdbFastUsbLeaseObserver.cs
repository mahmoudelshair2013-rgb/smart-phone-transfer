using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Adb;

/// <summary>Re-observes an already-owned private USB server. The caller supplies a live lease check;
/// it must not be a constant, remembered discovery result, or reconstruction from a saved report.</summary>
internal sealed class AdbFastUsbLeaseObserver(FastDownloadAdmission admission, Func<Guid?> currentLease,
    Action requireAvailable, Func<CancellationToken, ValueTask<AdbDiscoveryResult>> discover)
{
    internal static AdbFastUsbLeaseObserver Bind(FastDownloadAdmission admission, Func<Guid?> currentLease,
        TrustedAdbBundle bundle, AdbPrivateServer server)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(currentLease);
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(server);
        if (!server.MatchesBoundUsbSerial(admission.Device.Serial))
            throw new AdbTransportException("FAST_OWNER_SERVER_NOT_BOUND");
        server.EnsureAvailable();
        var discovery = new AdbDeviceDiscoveryService(new AdbProcessRunner(bundle, server));
        return new(admission, currentLease, server.EnsureAvailable, discovery.DiscoverAsync);
    }

    internal async ValueTask<FastDownloadUsbObservation> ObserveAsync(CancellationToken token)
    {
        RequireCurrent(token);
        AdbDiscoveryResult result = await discover(token).ConfigureAwait(false);
        RequireCurrent(token);
        if (!result.IsSuccess || result.Execution.CommandKind != AdbCommandKind.ListUsbDevices
            || result.Execution.StandardError.Length != 0 || result.EvidenceCode != "ADB_DEVICE_LIST_VALID"
            || result.Devices.Count != 1 || result.Devices[0] is not { IsUsbEligible: true, State: AdbDeviceState.Authorized } row
            || string.IsNullOrEmpty(row.TransportId) || row.CreateBoundIdentity() != admission.Device)
            throw new AdbTransportException("FAST_OWNER_USB_NOT_CONFIRMED");
        return new(admission.LeaseGeneration, admission.Device, AuthorizedUsb: true);
    }

    internal void RequireCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (currentLease() != admission.LeaseGeneration) throw new AdbTransportException("FAST_OWNER_LEASE_NOT_CURRENT");
        requireAvailable();
        token.ThrowIfCancellationRequested();
    }

    internal void RequireAdmission(FastDownloadAdmission expected)
    {
        if (!ReferenceEquals(admission, expected))
            throw new AdbTransportException("FAST_OWNER_LEASE_SCOPE_NOT_BOUND");
    }
}
