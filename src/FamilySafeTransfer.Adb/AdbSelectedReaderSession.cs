using System.Security.Cryptography;
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Adb;

/// <summary>Desktop-facing selected-reader boundary. There is no file, host, port or executable argument.</summary>
public static class AdbSelectedReaderSession
{
    private static readonly Lazy<Dictionary<string, byte[]>?> VerifiedAssets = new(LoadAll);

    public static bool HasVerifiedEmbeddedReaders => VerifiedAssets.Value is not null;

    public static async ValueTask<FastDownloadPlanningSnapshot> ObservePlanAsync(FastDownloadAdmission admission,
        Func<Guid?> currentGeneration, TrustedAdbBundle bundle, AdbPrivateServer server,
        CancellationToken revoked, CancellationToken token)
    {
        _ = RequireAssets();
        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, revoked, server.IsolationBlockedToken);
        var usb = AdbFastUsbLeaseObserver.Bind(admission, currentGeneration, bundle, server);
        _ = await usb.ObserveAsync(live.Token).ConfigureAwait(false);
        var source = new AdbSelectedPlanReader(admission, usb, new AdbProcessRunner(bundle, server).ExecuteAsync);
        var plan = await BatchTransferCoordinator.ObserveAdmittedFastDownloadPlanAsync(admission, source, live.Token).ConfigureAwait(false);
        _ = FastSelectedReaderScope.Bind(admission, plan, currentGeneration, revoked, live.Token);
        _ = await usb.ObserveAsync(live.Token).ConfigureAwait(false);
        return plan;
    }

    public static async ValueTask<IFastSelectedDownloadSource> DeployAsync(FastSelectedReaderInstallApproval approval,
        FastDownloadPlanningSnapshot plan, Func<Guid?> currentGeneration, TrustedAdbBundle bundle, AdbPrivateServer server,
        IFastSelectedReaderInstallJournal journal, CancellationToken revoked, CancellationToken token)
    {
        var assets = RequireAssets();
        return await AdbSelectedReaderDeployment.DeployOwnedAsync(approval, plan, currentGeneration, bundle, server,
            abi => assets[abi], journal, revoked, token).ConfigureAwait(false);
    }

    private static Dictionary<string, byte[]> RequireAssets() => VerifiedAssets.Value
        ?? throw new AdbTransportException("FAST_SELECTED_READER_EMBEDDED_ASSETS_UNAVAILABLE");

    private static Dictionary<string, byte[]>? LoadAll()
    {
        Dictionary<string, byte[]> readers = new(StringComparer.Ordinal);
        foreach (string abi in new[] { "arm64-v8a", "armeabi-v7a", "x86_64" })
        {
            var pin = FastSelectedReaderLocation.ForAbi(abi);
            using Stream? input = typeof(AdbSelectedReaderSession).Assembly
                .GetManifestResourceStream("FamilySafeTransfer.Adb.SelectedReader." + abi);
            if (input is null || input.Length != pin.Bytes) return null;
            byte[] payload = new byte[pin.Bytes];
            input.ReadExactly(payload);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload), Convert.FromHexString(pin.Sha256))) return null;
            readers.Add(abi, payload);
        }
        return readers;
    }
}
