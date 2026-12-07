using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Adb;

/// <summary>Technical installation for an explicitly accepted Fast copy, through its already-owned USB session.
/// On an uncertain effect it retains the pending evidence and never retries, resumes or deletes.</summary>
internal static class AdbSelectedReaderDeployment
{
    private const int InstallHeaderBytes = 103;
    private const string Readback = "[ \"$#\" -eq 6 ] || exit 80; " + AdbDescriptorWireCommands.VerifyExecutable
        + AdbSelectedReaderChannel.VerifyBoundObject + "printf 'FSTSD2\\0%s' \"$6\"";
    private static readonly Lazy<string> Installer = new(LoadInstaller);

    internal static ValueTask<AdbSelectedReaderChannel> DeployOwnedAsync(FastSelectedReaderInstallApproval approval,
        FastDownloadPlanningSnapshot plan, Func<Guid?> currentLease, TrustedAdbBundle bundle, AdbPrivateServer server,
        Func<string, ReadOnlyMemory<byte>> candidateAsset, IFastSelectedReaderInstallJournal journal,
        CancellationToken leaseRevoked, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var admission = approval.Review.Review.Admission;
        var observer = AdbFastUsbLeaseObserver.Bind(admission, currentLease, bundle, server);
        var runner = new AdbProcessRunner(bundle, server);
        return DeployAsync(approval, plan, currentLease, observer, ct => runner.ExecuteAsync(AdbInvocation.ReadCpuAbi(admission.Device), ct),
            ct => AdbFastOwnedLoopbackConnector.OpenAsync(server, admission, currentLease, ct),
            candidateAsset, journal, leaseRevoked, server.IsolationBlockedToken, token);
    }

    // The framed-transport seam is also used by deterministic tests without a device.
    internal static async ValueTask<AdbSelectedReaderChannel> DeployAsync(FastSelectedReaderInstallApproval approval,
        FastDownloadPlanningSnapshot plan, Func<Guid?> currentLease, AdbFastUsbLeaseObserver observer,
        Func<CancellationToken, ValueTask<AdbExecutionResult>> readAbi, Func<CancellationToken, ValueTask<Stream>> connectOwned,
        Func<string, ReadOnlyMemory<byte>> candidateAsset, IFastSelectedReaderInstallJournal journal,
        CancellationToken leaseRevoked, CancellationToken serverRevoked, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(observer);
        ArgumentNullException.ThrowIfNull(readAbi);
        ArgumentNullException.ThrowIfNull(connectOwned);
        ArgumentNullException.ThrowIfNull(candidateAsset);
        ArgumentNullException.ThrowIfNull(journal);
        var review = approval.Review.Review;
        if (!ReferenceEquals(review.Plan, plan.Plan)) throw Refused("FAST_SELECTED_INSTALL_PLAN_REFUSED");
        observer.RequireAdmission(review.Admission);

        using var live = CancellationTokenSource.CreateLinkedTokenSource(token, leaseRevoked, serverRevoked);
        live.CancelAfter(TimeSpan.FromSeconds(60));
        CancellationToken ct = live.Token;
        _ = FastSelectedReaderScope.Bind(review.Admission, plan, currentLease, leaseRevoked, ct);
        approval.Claim();
        await CheckOwnerAsync().ConfigureAwait(false);
        var result = await readAbi(ct).ConfigureAwait(false);
        await CheckOwnerAsync().ConfigureAwait(false);
        if (result.CommandKind != AdbCommandKind.ReadCpuAbi || !result.IsSuccess || result.StandardError.Length != 0
            || result.StandardOutput.Length is < 1 or > 32)
            throw Refused("FAST_SELECTED_INSTALL_ABI_UNCONFIRMED");
        string abi = result.StandardOutput.TrimEnd('\r', '\n');
        var pin = FastSelectedReaderLocation.ForAbi(abi);
        // Remote name and namespace-binding digest have fixed widths. A placeholder is used only
        // to bound all planned requests before any journal mutation or device write.
        var frameCheck = new FastSelectedReaderLocation(review.Admission, plan, abi, ".reader-AAAAAA", new string('0', 64));
        AdbSelectedReaderChannel.Compose(frameCheck, currentLease, observer, connectOwned, leaseRevoked, serverRevoked, ct,
            approval.Review).RequireInstallablePlanFrames(approval.Review, ct);
        ReadOnlyMemory<byte> bytes = candidateAsset(abi);
        if (bytes.Length != pin.Bytes) throw Refused("FAST_SELECTED_INSTALL_BINARY_REFUSED");
        byte[] exact = bytes.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(exact), Convert.FromHexString(pin.Sha256)))
            throw Refused("FAST_SELECTED_INSTALL_BINARY_REFUSED");
        var intent = new FastSelectedReaderInstallIntent(approval, plan, Guid.NewGuid(), abi, pin.Bytes, pin.Sha256);

        Guid installNonce = Guid.NewGuid();
        string installService = Service(Installer.Value, "fst-selected-install") +
            FormattableString.Invariant($"{intent.Job} {intent.Instance:N} {intent.Bytes} {intent.Bytes + 1} {intent.Sha256} {installNonce:N}");
        AdbDescriptorWireCommands.RequireFrameable(installService, allowFixedScriptLineFeeds: true);
        ct.ThrowIfCancellationRequested();
        journal.Begin(intent);
        byte[] receipt;
        await using (Stream wire = await OpenAsync(installService, multiline: true).ConfigureAwait(false))
        {
            byte[] frame = new byte[5 + exact.Length + 5]; // one stdin packet, one close-stdin packet
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1), (uint)exact.Length);
            exact.CopyTo(frame, 5);
            frame[5 + exact.Length] = 4;
            observer.RequireCurrent(ct);
            await wire.WriteAsync(frame.AsMemory(), ct).ConfigureAwait(false);
            receipt = await AdbDescriptorReadWire.ReadFixedOutputAsync(wire, InstallHeaderBytes + FastSelectedReaderInstallIntent.NameLength + 64, ct)
                .ConfigureAwait(false);
        }
        byte[] prefix = Encoding.ASCII.GetBytes($"FSTSD1\0{installNonce:N}{intent.Job}{intent.Instance:N}");
        if (!receipt.AsSpan(0, InstallHeaderBytes).SequenceEqual(prefix)) throw Refused("FAST_SELECTED_INSTALL_RECEIPT_REFUSED");
        string name = Encoding.ASCII.GetString(receipt.AsSpan(InstallHeaderBytes, FastSelectedReaderInstallIntent.NameLength));
        string objectBinding = Encoding.ASCII.GetString(receipt.AsSpan(InstallHeaderBytes + FastSelectedReaderInstallIntent.NameLength));
        var location = new FastSelectedReaderLocation(review.Admission, plan, abi, name, objectBinding);
        Guid readbackNonce = Guid.NewGuid();
        string readbackService = Service(Readback, "fst-selected-readback") +
            FormattableString.Invariant($"{location.Path} {pin.Bytes} {pin.Bytes + 1} {pin.Sha256} {objectBinding} {readbackNonce:N}");
        AdbDescriptorWireCommands.RequireFrameable(readbackService);
        byte[] confirmation;
        await using (Stream wire = await OpenAsync(readbackService, multiline: false).ConfigureAwait(false))
            confirmation = await AdbDescriptorReadWire.ReadFixedOutputAsync(wire, 39, ct).ConfigureAwait(false);
        if (!confirmation.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes($"FSTSD2\0{readbackNonce:N}")))
            throw Refused("FAST_SELECTED_INSTALL_READBACK_REFUSED");
        await CheckOwnerAsync().ConfigureAwait(false);
        journal.ConfirmReadback(intent, name, objectBinding);
        await CheckOwnerAsync().ConfigureAwait(false);
        return AdbSelectedReaderChannel.Compose(location, currentLease, observer, connectOwned, leaseRevoked, serverRevoked, ct, approval.Review);

        async ValueTask CheckOwnerAsync()
        {
            var seen = await observer.ObserveAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!seen.AuthorizedUsb || seen.Device != review.Admission.Device || seen.LeaseGeneration != review.Admission.LeaseGeneration)
                throw Refused("FAST_SELECTED_INSTALL_USB_UNCONFIRMED");
        }

        async ValueTask<Stream> OpenAsync(string service, bool multiline)
        {
            await CheckOwnerAsync().ConfigureAwait(false);
            Stream wire = await connectOwned(ct).ConfigureAwait(false);
            try
            {
                observer.RequireCurrent(ct);
                if (!wire.CanRead || !wire.CanWrite) throw Refused("FAST_SELECTED_INSTALL_WIRE_NOT_DUPLEX");
                await AdbDescriptorWireCommands.SendAsync(wire, "host:transport-id:" + intent.Device.TransportId, ct).ConfigureAwait(false);
                observer.RequireCurrent(ct);
                await AdbDescriptorWireCommands.SendAsync(wire, service, ct, allowFixedScriptLineFeeds: multiline).ConfigureAwait(false);
                observer.RequireCurrent(ct);
                return wire;
            }
            catch { await wire.DisposeAsync().ConfigureAwait(false); throw; }
        }
    }

    private static string Service(string script, string label) =>
        "shell,v2,raw:/system/bin/sh -c '" + script.Replace("'", "'\\''", StringComparison.Ordinal) + "' " + label + ' ';

    private static string LoadInstaller()
    {
        using var stream = typeof(AdbSelectedReaderDeployment).Assembly
            .GetManifestResourceStream("FamilySafeTransfer.Adb.Native.install_selected_reader.sh")
            ?? throw Refused("FAST_SELECTED_INSTALL_SCRIPT_MISSING");
        if (stream.Length is < 1 or > 3072) throw Refused("FAST_SELECTED_INSTALL_SCRIPT_REFUSED");
        using StreamReader reader = new(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static AdbTransportException Refused(string code) => new(code);
}
