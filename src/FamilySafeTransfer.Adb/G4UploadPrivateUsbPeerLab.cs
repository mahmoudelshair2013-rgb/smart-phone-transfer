#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

internal sealed class G4UploadHelperPin
{
    private G4UploadHelperPin(string abi, int length, string sha256)
    {
        Abi = abi;
        Length = length;
        Sha256 = sha256;
    }

    internal string Abi { get; }
    internal int Length { get; }
    internal string Sha256 { get; }

    // Verified against the isolated ELF builds recorded in the identity milestone.
    // Do not embed or substitute the stock strict helper in this lab path.
    internal static G4UploadHelperPin ForAbi(string abi) => abi switch
    {
        "arm64-v8a" => new(abi, 12728, "793e93f9f754f61627c70c7afbad356ff747be054a3b84a32871ff463f923ccc"),
        "armeabi-v7a" => new(abi, 13244, "7d2be2195458ebac251559f132993b2d094cee82d8ec97a301deff0ce957684f"),
        "x86_64" => new(abi, 11952, "4fb30d32b024e1ac79002a6f2f8224bca5b2f471aafd1472b305ba2e607a0acf"),
        _ => throw new AdbTransportException("FAST_UPLOAD_HELPER_ABI_UNSUPPORTED"),
    };

    internal async ValueTask<byte[]> ReadVerifiedBytesAsync(Stream source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        var bytes = new byte[Length];
        try { await source.ReadExactlyAsync(bytes.AsMemory(), token).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw new AdbTransportException("FAST_UPLOAD_HELPER_LENGTH_MISMATCH"); }
        var extra = new byte[1];
        if (await source.ReadAsync(extra.AsMemory(), token).ConfigureAwait(false) != 0)
            throw new AdbTransportException("FAST_UPLOAD_HELPER_LENGTH_MISMATCH");
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(Sha256)))
            throw new AdbTransportException("FAST_UPLOAD_HELPER_DIGEST_MISMATCH");
        return bytes;
    }
}

/// <summary>A real private-server factory, deliberately observation-only until atomic publication is qualified.</summary>
internal sealed partial class G4UploadPrivateUsbPeerLab : IG4UploadStagePeer, IDisposable
{
    private readonly Action _requireServer;
    private readonly Func<CancellationToken, ValueTask<AdbDiscoveryResult>> _discover;
    private readonly Func<CancellationToken, ValueTask<AdbExecutionResult>> _readAbi;
    private readonly Func<CancellationToken, ValueTask<Stream>> _connect;
    private readonly CancellationTokenSource _retirement = new();
    private readonly CancellationToken _retired;
    private int _disposed;

    internal static G4UploadPrivateUsbPeerLab Bind(TrustedAdbBundle bundle, AdbPrivateServer server, JobId job,
        DeviceIdentity selected, CanonicalAndroidPath syntheticRoot)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(selected);
        if (!server.MatchesBoundUsbSerial(selected.Serial))
            throw new AdbTransportException("FAST_UPLOAD_PRIVATE_USB_SELECTOR_MISMATCH");
        server.EnsureAvailable();
        var runner = new AdbProcessRunner(bundle, server);
        var discovery = new AdbDeviceDiscoveryService(runner);
        return new(new(job, selected, Guid.NewGuid(), syntheticRoot), server.EnsureAvailable, discovery.DiscoverAsync,
            token => runner.ExecuteAsync(AdbInvocation.ReadCpuAbi(selected), token),
            token => G4FastAdbReceiveLab.OpenOwnedConnectionAsync(server, token));
    }

    // Injected only by the local lab; the live entry point uses the exact selected private USB server above.
    internal G4UploadPrivateUsbPeerLab(G4UploadUsbScope scope, Action requireServer,
        Func<CancellationToken, ValueTask<AdbDiscoveryResult>> discover,
        Func<CancellationToken, ValueTask<AdbExecutionResult>> readAbi, Func<CancellationToken, ValueTask<Stream>> connect)
    {
        G4UploadStageAddress.ValidateScope(scope);
        Scope = scope;
        _requireServer = requireServer;
        _discover = discover;
        _readAbi = readAbi;
        _connect = connect;
        _retired = _retirement.Token;
    }

    internal G4UploadUsbScope Scope { get; }
    public string ExecutableName
    {
        get
        {
            RequireLive();
            return (Volatile.Read(ref _confirmedInstall)
                ?? throw new AdbTransportException("FAST_UPLOAD_HELPER_INSTALL_PROOF_REQUIRED")).ExecutableName;
        }
    }

    public async ValueTask<G4UploadUsbScope> ObserveCurrentAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireLive();
        using CancellationTokenSource active = CancellationTokenSource.CreateLinkedTokenSource(token, _retired);
        try
        {
            AdbDiscoveryResult result = await _discover(active.Token).ConfigureAwait(false);
            if (!result.IsSuccess || result.EvidenceCode != "ADB_DEVICE_LIST_VALID" || result.Devices.Count != 1
                || result.Devices[0] is not { State: AdbDeviceState.Authorized, IsUsbEligible: true } single
                || single.Serial != Scope.Device.Serial || single.TransportId != Scope.Device.TransportId)
                throw new AdbTransportException("FAST_UPLOAD_PRIVATE_USB_DEVICE_CHANGED");
            RequireLive();
            active.Token.ThrowIfCancellationRequested();
            return Scope;
        }
        catch { Retire(); throw; }
    }

    public async ValueTask<G4UploadWireLease> ConnectOwnedAsync(G4UploadWirePurpose purpose, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // No physical payload or publication, even with a valid installed receiver. A separate reviewed
        // gate is needed for proven atomic no-replace, durable action intents and a retained Windows source.
        if (purpose != G4UploadWirePurpose.ObserveIdentity)
            throw new AdbTransportException("FAST_UPLOAD_PHYSICAL_PAYLOAD_NOT_ADMITTED");
        string executableName = ExecutableName;
        using CancellationTokenSource active = CancellationTokenSource.CreateLinkedTokenSource(token, _retired);
        try
        {
            CancellationToken live = active.Token;
            _ = await ObserveCurrentAsync(live).ConfigureAwait(false);
            G4UploadHelperPin pin = await ReadPinAsync(live).ConfigureAwait(false);
            await using (Stream proof = await _connect(live).ConfigureAwait(false))
                await G4FastUploadStageChannelLab.RequireInstalledHelperAsync(proof, Scope, executableName, pin, live).ConfigureAwait(false);
            _ = await ObserveCurrentAsync(live).ConfigureAwait(false);
            Stream wire = await _connect(live).ConfigureAwait(false);
            try
            {
                RequireLive();
                live.ThrowIfCancellationRequested();
                return new(Scope, wire, _retired);
            }
            catch { await wire.DisposeAsync().ConfigureAwait(false); throw; }
        }
        catch { Retire(); throw; }
    }

    private async ValueTask<G4UploadHelperPin> ReadPinAsync(CancellationToken token)
    {
        AdbExecutionResult abi = await _readAbi(token).ConfigureAwait(false);
        if (abi.CommandKind != AdbCommandKind.ReadCpuAbi || !abi.IsSuccess || abi.StandardError.Length != 0
            || abi.StandardOutput.Length > 32)
            throw new AdbTransportException("FAST_UPLOAD_HELPER_ABI_UNCONFIRMED");
        return G4UploadHelperPin.ForAbi(abi.StandardOutput.TrimEnd('\r', '\n'));
    }

    private void RequireLive()
    {
        if (_retired.IsCancellationRequested) throw new AdbTransportException("FAST_UPLOAD_PRIVATE_USB_RETIRED");
        try { _requireServer(); }
        catch { Retire(); throw; }
    }

    private void Retire()
    {
        try { _retirement.Cancel(); }
        catch (ObjectDisposedException) { /* Concurrent owner disposal already retired this scope. */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Retire();
        _retirement.Dispose();
    }
}

internal static partial class G4FastUploadStageChannelLab
{
    private static readonly string VerifyScript =
        "p=$1; d=${p%/*}; [ -d \"$d\" ] && [ ! -L \"$d\" ] && [ -f \"$p\" ] && [ ! -L \"$p\" ] || exit 90; " +
        "f='%d:%i:%a:%s:%f:%Y:%Z'; db=$(toybox stat -c \"$f\" \"$d\") || exit 91; " +
        "[ \"$(toybox stat -c '%a' \"$d\")\" = 700 ] || exit 92; exec 3<\"$p\" || exit 93; " +
        "[ -f /proc/self/fd/0 ] <&3 || exit 94; b=$(toybox stat -L -c \"$f\" /proc/self/fd/0 <&3) || exit 95; " +
        "[ \"$(toybox stat -L -c '%a:%s' /proc/self/fd/0 <&3)\" = \"700:$2\" ] || exit 96; " +
        "v=$(toybox stat -c \"$f\" \"$p\") || exit 97; [ \"$b\" = \"$v\" ] && [ ! -L \"$p\" ] || exit 98; " +
        "h=$(toybox head -c \"$3\" <&3 | toybox sha256sum) || exit 99; " +
        "a=$(toybox stat -L -c \"$f\" /proc/self/fd/0 <&3) || exit 100; v=$(toybox stat -c \"$f\" \"$p\") || exit 101; " +
        "da=$(toybox stat -c \"$f\" \"$d\") || exit 102; [ \"$b\" = \"$a\" ] && [ \"$a\" = \"$v\" ] && [ \"$db\" = \"$da\" ] " +
        "&& [ ! -L \"$d\" ] && [ ! -L \"$p\" ] || exit 103; printf '%s' \"${h%% *}\"";

    internal static async ValueTask RequireInstalledHelperAsync(Stream wire, G4UploadUsbScope scope,
        string executableName, G4UploadHelperPin pin, CancellationToken token)
    {
        G4UploadStageAddress.ValidateScope(scope);
        string path = G4UploadStageAddress.RequireExecutablePath(scope, executableName);
        string quoted = "'" + VerifyScript.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        string service = FormattableString.Invariant(
            $"shell,v2,raw:sh -c {quoted} fst-receiver-check {path} {pin.Length} {pin.Length + 1}");
        await RequestAsync(wire, "host:transport-id:" + scope.Device.TransportId, token).ConfigureAwait(false);
        await RequestAsync(wire, service, token).ConfigureAwait(false);
        byte[] digest = await ReadPositiveExitAsync(wire, 64, null, token).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(digest, Encoding.ASCII.GetBytes(pin.Sha256)))
            throw new AdbTransportException("FAST_UPLOAD_REMOTE_HELPER_DIGEST_MISMATCH");
    }

}
#endif
