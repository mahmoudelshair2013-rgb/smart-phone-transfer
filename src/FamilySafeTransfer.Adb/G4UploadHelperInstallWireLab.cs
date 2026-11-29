#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

internal sealed partial class G4UploadPrivateUsbPeerLab
{
    private int _installStarted;
    private G4ReceiverInstallProof? _confirmedInstall;

    // No call site in the ordinary UI. An attended synthetic experiment must supply
    // its preselected server, exact job, pinned ELF stream and durable Windows journal.
    internal async ValueTask<G4ReceiverInstallProof> DeployHelperAsync(TransferPlan plan, Stream helper,
        IG4ReceiverInstallJournal journal, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(journal);
        token.ThrowIfCancellationRequested();
        if (plan.JobId != Scope.Job || plan.Direction != TransferDirection.WindowsToAndroid || plan.Mode != OperationMode.Copy
            || plan.VerificationPolicy != VerificationPolicy.ExplicitSizeOnlyUnverified
            || plan.AndroidPublicationPolicy != AndroidPublicationPolicy.AtomicNoReplace
            || plan.Destination.Device != Scope.Device || plan.Destination.Root != Scope.Root.Canonical)
            throw new TransferJournalException("FAST_UPLOAD_HELPER_INSTALL_PLAN_REFUSED");
        if (Interlocked.Exchange(ref _installStarted, 1) != 0)
            throw new TransferJournalException("FAST_UPLOAD_HELPER_INSTALL_ALREADY_ATTEMPTED");
        using CancellationTokenSource active = CancellationTokenSource.CreateLinkedTokenSource(token, _retired);
        active.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            _ = await ObserveCurrentAsync(active.Token).ConfigureAwait(false);
            G4UploadHelperPin pin = await ReadPinAsync(active.Token).ConfigureAwait(false);
            var transport = new OwnedInstaller(this, pin);
            G4ReceiverInstallProof proof = await G4UploadPinnedHelperDeploymentLab.DeployAsync(plan, Scope, pin.Abi, helper,
                transport, journal, active.Token).ConfigureAwait(false);
            Volatile.Write(ref _confirmedInstall, proof);
            return proof;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Retire();
            throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_DEADLINE_OR_SESSION_LOST");
        }
        catch { Retire(); throw; }
    }

    private sealed class OwnedInstaller(G4UploadPrivateUsbPeerLab owner, G4UploadHelperPin pin) : IG4ReceiverInstallTransport
    {
        public async ValueTask<G4ReceiverSession> ObserveSessionAsync(CancellationToken token)
        {
            G4UploadUsbScope scope = await owner.ObserveCurrentAsync(token).ConfigureAwait(false);
            return new(scope.Job, scope.Device, scope.Root, scope.Generation);
        }

        public async ValueTask<G4ReceiverInstallEffect> InstallNewAsync(G4ReceiverInstallIntent intent, ReadOnlyMemory<byte> bytes,
            CancellationToken token)
        {
            RequireIntent(intent, token);
            await using Stream wire = await owner._connect(token).ConfigureAwait(false);
            string executableName = await G4FastUploadStageChannelLab.InstallPinnedReceiverAsync(wire, owner.Scope, pin, bytes, token).ConfigureAwait(false);
            owner.RequireLive();
            token.ThrowIfCancellationRequested();
            return new(intent.Session, executableName, G4ReceiverInstallOutcome.CreatedNew);
        }

        public async ValueTask<G4ReceiverInstallObservation> ReadBackAsync(G4ReceiverInstallIntent intent, string executableName, CancellationToken token)
        {
            RequireIntent(intent, token);
            await using Stream wire = await owner._connect(token).ConfigureAwait(false);
            await G4FastUploadStageChannelLab.RequireInstalledHelperAsync(wire, owner.Scope, executableName, pin, token).ConfigureAwait(false);
            owner.RequireLive();
            token.ThrowIfCancellationRequested();
            // The independent fixed operation checks exact size, pin, type and mode on this job-specific path.
            return new(intent.Session, executableName, pin.Length, pin.Sha256, Mode: 448,
                RegularNoFollow: true, ParentIsPrivate: true);
        }

        private void RequireIntent(G4ReceiverInstallIntent intent, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            owner.RequireLive();
            G4UploadUsbScope scope = owner.Scope;
            if (intent.Session != new G4ReceiverSession(scope.Job, scope.Device, scope.Root, scope.Generation)
                || intent.Abi != pin.Abi || intent.Bytes != pin.Length || intent.Sha256 != pin.Sha256)
                throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_INTENT_UNBOUND");
        }
    }
}

internal static partial class G4FastUploadStageChannelLab
{
    private const int InstallReceiptPrefixLength = 71;
    private const int InstallReceiptLength = InstallReceiptPrefixLength + G4ReceiverInstallIntent.ExecutableNameLength;
    private static readonly Lazy<string> FixedInstallScript = new(LoadInstallScript);

    internal static async ValueTask<string> InstallPinnedReceiverAsync(Stream wire, G4UploadUsbScope scope, G4UploadHelperPin pin,
        ReadOnlyMemory<byte> helper, CancellationToken token)
    {
        G4UploadStageAddress.ValidateScope(scope);
        byte[] bytes = helper.ToArray();
        if (bytes.Length != pin.Length || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(pin.Sha256)))
            throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_BYTES_REFUSED");
        string challenge = Guid.NewGuid().ToString("N");
        string quoted = "'" + FixedInstallScript.Value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        string service = FormattableString.Invariant($"shell,v2,raw:sh -c {quoted} fst-receiver-install {scope.Job} {pin.Length} {pin.Length + 1} {pin.Sha256} {challenge}");
        if (service.Length > 4096) throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_SERVICE_TOO_LONG");

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        TimeSpan inactivity = TimeSpan.FromSeconds(30);
        stop.CancelAfter(inactivity);
        CancellationToken active = stop.Token;
        await RequestAsync(wire, "host:transport-id:" + scope.Device.TransportId, active).ConfigureAwait(false);
        await RequestAsync(wire, service, active).ConfigureAwait(false);
        var closure = new StdinClosure();
        Task<byte[]> reader = ReadPositiveExitAsync(wire, InstallReceiptLength, closure, active, reportInstallerExit: true);
        using var source = new MemoryStream(bytes, writable: false);
        Task writer = SendContentAsync(wire, source, pin.Length, closure, stop, inactivity);
        await CompleteDuplexAsync(reader, writer, stop).ConfigureAwait(false);
        byte[] receipt = await reader.ConfigureAwait(false);
        byte[] expected = Encoding.ASCII.GetBytes("FSTRI2\0" + challenge + scope.Job);
        string executableName = Encoding.ASCII.GetString(receipt.AsSpan(InstallReceiptPrefixLength));
        if (!receipt.AsSpan(0, InstallReceiptPrefixLength).SequenceEqual(expected)
            || !G4ReceiverInstallIntent.IsExecutableName(executableName))
            throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_RECEIPT_MISMATCH");
        active.ThrowIfCancellationRequested();
        return executableName;
    }

    private static string LoadInstallScript()
    {
        using Stream resource = typeof(G4FastUploadStageChannelLab).Assembly.GetManifestResourceStream(
            "FamilySafeTransfer.Adb.Native.install_receiver_lab.sh")
            ?? throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_SCRIPT_MISSING");
        if (resource.Length is < 1 or > 3072) throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_SCRIPT_LENGTH");
        using StreamReader reader = new(resource, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        string value = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        if (value.Any(static c => c is '\r' or '\0' || c > 127))
            throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_SCRIPT_INVALID");
        return value;
    }
}
#endif
