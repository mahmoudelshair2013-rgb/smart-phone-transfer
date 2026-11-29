#if FST_G4_JOURNAL_LAB
using System.Globalization;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Read-only synthetic source in a non-distributable build. Bound to one serial, transport, root and job.</summary>
internal sealed class G4FastDownloadSourceLab : IFastDownloadExecutionSource
{
    internal const int MaximumFrameCharacters = 256;
    internal const string FixedScript = "p=$(printf '%s' \"$1\" | toybox base64 -d 2>/dev/null) || exit 101; [ -f \"$p\" ] && [ ! -L \"$p\" ] || exit 102; exec 3<\"$p\" || exit 103; [ -f /proc/self/fd/0 ] <&3 || exit 104; b=$(toybox stat -L -c '%d:%i:%s:%f:%Y:%Z' /proc/self/fd/0 <&3) || exit 105; a=$(toybox stat -c '%d:%i:%s:%f:%Y:%Z' \"$p\") || exit 106; [ \"$b\" = \"$a\" ] && [ ! -L \"$p\" ] || exit 107; printf 'FSTFAST1\\0%s\\0' \"$b\"";

    private readonly Func<CancellationToken, ValueTask<AdbDiscoveryResult>> _discover;
    private readonly Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> _execute;
    private readonly Func<CancellationToken, ValueTask<Stream>> _connect;
    private readonly Action _requireAvailable;
    private readonly DeviceIdentity _device;
    private readonly G4FastDownloadScopeLab _scope;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _plannedLengths = new(StringComparer.Ordinal);
    private JobId? _job;
    private bool _busy;
    private bool _retired;
    private bool _observed;

    internal static G4FastDownloadSourceLab Bind(TrustedAdbBundle bundle, AdbPrivateServer server, DeviceIdentity device, G4FastDownloadScopeLab scope)
        => BindCore(bundle, server, device, scope, useLocalStampChannel: false);

    internal static G4FastDownloadSourceLab BindWithLocalStampChannelLab(TrustedAdbBundle bundle, AdbPrivateServer server,
        DeviceIdentity device, G4FastDownloadScopeLab scope)
        => BindCore(bundle, server, device, scope, useLocalStampChannel: true);

    private static G4FastDownloadSourceLab BindCore(TrustedAdbBundle bundle, AdbPrivateServer server, DeviceIdentity device,
        G4FastDownloadScopeLab scope, bool useLocalStampChannel)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!server.IsBoundToSingleUsbDevice) throw new InvalidOperationException("FAST_SYNC_REQUIRES_BOUND_USB_SERVER");
        server.EnsureAvailable();
        AdbProcessRunner runner = new(bundle, server);
        AdbDeviceDiscoveryService discovery = new(runner);
        ValueTask<Stream> ConnectOwned(CancellationToken token) => G4FastAdbReceiveLab.OpenOwnedConnectionAsync(server, token);
        return new(device, scope, discovery.DiscoverAsync, useLocalStampChannel
            ? UseLocalStampChannelLab(runner.ExecuteAsync, ConnectOwned) : runner.ExecuteAsync, ConnectOwned, server.EnsureAvailable);
    }

    internal static Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> UseLocalStampChannelLab(
        Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> baseline,
        Func<CancellationToken, ValueTask<Stream>> connectOwned) => (command, token) =>
            command.Kind == AdbCommandKind.G4ReadFastSourceStamp
                ? G4FastAdbStampChannelLab.ExecuteAsync(connectOwned, command, token)
                : baseline(command, token);

    internal G4FastDownloadSourceLab(DeviceIdentity device, G4FastDownloadScopeLab scope,
        Func<CancellationToken, ValueTask<AdbDiscoveryResult>> discover,
        Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> execute,
        Func<CancellationToken, ValueTask<Stream>> connect, Action requireAvailable)
    {
        _device = device;
        _scope = scope;
        _discover = discover;
        _execute = execute;
        _connect = connect;
        _requireAvailable = requireAvailable;
    }

    public async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token)
    {
        _scope.RequireDirectory(directory);
        Begin(job, device);
        try
        {
            await EnsureObservedAsync(token).ConfigureAwait(false);
            AdbExecutionResult result = await RunAsync(AdbInvocation.ListDirectory(device, directory), token).ConfigureAwait(false);
            var rows = _scope.RequireExactListing(directory, AdbDirectoryListParser.Parse(directory, result.StandardOutput));
            End(healthy: true);
            return rows;
        }
        catch { End(healthy: false); throw; }
    }

    public async ValueTask<AndroidFileStamp> ReadSourceStampAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath root, CanonicalAndroidPath file, CancellationToken token)
    {
        RequireExactRoot(root);
        _scope.RequireFile(file);
        Begin(job, device);
        try
        {
            await EnsureObservedAsync(token).ConfigureAwait(false);
            AdbExecutionResult capture = await RunAsync(AdbInvocation.ReadG4FastSourceStamp(device, root, file), token).ConfigureAwait(false);
            AndroidFileStamp stamp = Parse(capture.StandardOutput);
            _plannedLengths.TryAdd(file.Canonical, stamp.Length);
            End(healthy: true);
            return stamp;
        }
        catch { End(healthy: false); throw; }
    }

    public async ValueTask RequireSessionAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CancellationToken token)
    {
        RequireExactRoot(root);
        Begin(job, device);
        try { await ObserveSessionAsync(token).ConfigureAwait(false); End(healthy: true); }
        catch { End(healthy: false); throw; }
    }

    public async ValueTask<IFastDownloadPayload> OpenPayloadAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath root, CanonicalAndroidPath file, long expectedLength, CancellationToken token)
    {
        RequireExactRoot(root);
        _scope.RequireFile(file);
        Begin(job, device);
        try
        {
            if (!_plannedLengths.TryGetValue(file.Canonical, out long planned) || planned != expectedLength)
                throw new DomainException("FAST_SYNC_LENGTH_NOT_BOUND_TO_PLANNING");
            await EnsureObservedAsync(token).ConfigureAwait(false);
            return await G4FastAdbReceiveLab.OpenAsync(_connect, device, root, file, expectedLength, End, token).ConfigureAwait(false);
        }
        catch { End(healthy: false); throw; }
    }

    private void RequireExactRoot(CanonicalAndroidPath root)
    {
        if (_scope.Root.Canonical != root.Canonical) throw new DomainException("FAST_SYNC_ROOT_CHANGED");
    }

    private void Begin(JobId job, DeviceIdentity device)
    {
        lock (_gate)
        {
            if (job.Value == Guid.Empty || device != _device || (_job is { } bound && bound != job))
                throw new DomainException("FAST_SYNC_JOB_OR_DEVICE_CHANGED");
            if (_retired || _busy) throw new InvalidOperationException("FAST_SYNC_SOURCE_RETIRED_OR_BUSY");
            _job ??= job;
            _busy = true;
        }
    }

    private void End(bool healthy)
    {
        lock (_gate) { _busy = false; _retired |= !healthy; }
    }

    private async ValueTask EnsureObservedAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_observed) await ObserveSessionAsync(token).ConfigureAwait(false);
        _requireAvailable();
    }

    private async ValueTask ObserveSessionAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _requireAvailable();
        AdbDiscoveryResult result = await _discover(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!result.IsSuccess || result.Execution.CommandKind != AdbCommandKind.ListUsbDevices || result.Execution.StandardError.Length != 0
            || result.EvidenceCode != "ADB_DEVICE_LIST_VALID" || result.Devices.Count != 1
            || result.Devices[0] is not { IsUsbEligible: true, State: AdbDeviceState.Authorized } row || row.CreateBoundIdentity() != _device)
            throw new AdbTransportException("FAST_SYNC_USB_SESSION_UNCONFIRMED");
        _requireAvailable();
        _observed = true;
    }

    private async ValueTask<AdbExecutionResult> RunAsync(AdbInvocation command, CancellationToken token)
    {
        AdbExecutionResult result = await _execute(command, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _requireAvailable();
        if (!result.IsSuccess || command.Kind != result.CommandKind || result.StandardError.Length != 0
            || result.StandardOutput.Length > AdbExecutionLimits.For(command.Kind).MaximumStandardOutputCharacters)
            throw new AdbTransportException("FAST_SYNC_TYPED_COMMAND_REFUSED");
        return result;
    }

    internal static AndroidFileStamp Parse(string output)
    {
        if (output.Length > MaximumFrameCharacters) throw new InvalidDataException("FAST_SOURCE_STAMP_FRAME_INVALID");
        string[] fields = output.Split('\0');
        if (fields.Length != 3 || fields[0] != "FSTFAST1" || fields[2].Length != 0)
            throw new InvalidDataException("FAST_SOURCE_STAMP_FRAME_INVALID");
        string[] stat = fields[1].Split(':');
        if (stat.Length != 6 || !Unsigned(stat[0], out ulong device) || device == 0 || !Unsigned(stat[1], out ulong inode) || inode == 0
            || !Signed(stat[2], out long length) || length < 0
            || stat[3].Length is 0 or > 8 || !uint.TryParse(stat[3], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint mode)
            || (mode & 0xf000) != 0x8000 || !Signed(stat[4], out long modified) || !Signed(stat[5], out long changed))
            throw new InvalidDataException("FAST_SOURCE_STAMP_STAT_INVALID");
        return new(device, inode, length, modified, changed);
    }

    private static bool Unsigned(string value, out ulong number) => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number)
        && number.ToString(CultureInfo.InvariantCulture) == value;

    private static bool Signed(string value, out long number) => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)
        && number.ToString(CultureInfo.InvariantCulture) == value;

    public ValueTask<FileEvidence> ReadEvidenceAsync(JobId jobId, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) =>
        throw new NotSupportedException("FAST_PLANNING_HAS_NO_CONTENT_READ");

    public ValueTask PullToOwnedStageAsync(JobId jobId, DeviceIdentity device, CanonicalAndroidPath source, StageHandle stage, CancellationToken token) =>
        throw new NotSupportedException("FAST_SYNC_NO_PATH_WRITER");

    public ValueTask PushToOwnedStageAsync(JobId jobId, DeviceIdentity device, string source, StageHandle stage, CancellationToken token) =>
        throw new NotSupportedException("FAST_PLANNING_HAS_NO_PAYLOAD_EXECUTOR");
}
#endif
