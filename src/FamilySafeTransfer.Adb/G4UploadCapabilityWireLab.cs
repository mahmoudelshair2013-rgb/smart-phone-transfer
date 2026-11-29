#if FST_G4_JOURNAL_LAB
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Adb;

internal enum G4UploadAtomicObservation { ObservedNoReplace = 1, NotEstablishedExit95 = 2 }
internal sealed record G4UploadRootStamp(G4UploadUsbScope Scope, ulong Volume, ulong Inode)
{
    internal string WireIdentity => FormattableString.Invariant($"{Volume}:{Inode}");
}

internal sealed partial class G4UploadPrivateUsbPeerLab
{
    private int _probeStarted;

    // The attended harness flushes an installation/probe plan with both named
    // sentinels before this composite experiment. No transfer payload is admitted.
    internal async ValueTask<G4UploadAtomicObservation> RunAtomicCapabilityExperimentAsync(G4ReceiverInstallProof installProof,
        Guid probeToken, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (installProof is null || !ReferenceEquals(Volatile.Read(ref _confirmedInstall), installProof) || probeToken == Guid.Empty)
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_INSTALL_PROOF_REQUIRED");
        if (Interlocked.Exchange(ref _probeStarted, 1) != 0)
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_PROBE_ALREADY_ATTEMPTED");
        using CancellationTokenSource active = CancellationTokenSource.CreateLinkedTokenSource(token, _retired);
        active.CancelAfter(TimeSpan.FromSeconds(60));
        CancellationToken live = active.Token;
        try
        {
            _ = await ObserveCurrentAsync(live).ConfigureAwait(false);
            G4UploadHelperPin pin = await ReadPinAsync(live).ConfigureAwait(false);
            await using (Stream verification = await _connect(live).ConfigureAwait(false))
                await G4FastUploadStageChannelLab.RequireInstalledHelperAsync(verification, Scope, installProof.ExecutableName, pin, live).ConfigureAwait(false);
            _ = await ObserveCurrentAsync(live).ConfigureAwait(false);

            G4UploadRootStamp stamp;
            await using (Stream create = await _connect(live).ConfigureAwait(false))
                stamp = await G4FastUploadStageChannelLab.CreateCapabilityRootAsync(create, Scope, live).ConfigureAwait(false);
            _ = await ObserveCurrentAsync(live).ConfigureAwait(false);

            G4UploadAtomicObservation result;
            await using (Stream probe = await _connect(live).ConfigureAwait(false))
                result = await G4FastUploadStageChannelLab.RunNamedAtomicProbeAsync(probe, stamp, probeToken, installProof.ExecutableName, live).ConfigureAwait(false);
            _ = await ObserveCurrentAsync(live).ConfigureAwait(false);
            if (result == G4UploadAtomicObservation.ObservedNoReplace)
            {
                await using Stream residual = await _connect(live).ConfigureAwait(false);
                await G4FastUploadStageChannelLab.RequireNamedProbeAbsentAsync(residual, stamp, probeToken, live).ConfigureAwait(false);
                _ = await ObserveCurrentAsync(live).ConfigureAwait(false);
            }
            live.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Retire();
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_PROBE_DEADLINE_OR_SESSION_LOST");
        }
        catch { Retire(); throw; }
    }
}

internal static partial class G4FastUploadStageChannelLab
{
    private const string CreateProbeRootScript =
        "[ -d /storage/emulated/0 ] && [ ! -L /storage/emulated/0 ] || exit 80; " +
        "umask 077; toybox mkdir \"$1\" || exit 81; [ -d \"$1\" ] && [ ! -L \"$1\" ] || exit 82; " +
        "s=$(toybox stat -c '%d:%i' \"$1\") || exit 82; printf 'FSTUR1\\0%s\\0%s\\0' \"$2\" \"$s\"";
    private const string RunAtomicProbeScript =
        "[ -d \"$1\" ] && [ ! -L \"$1\" ] && [ \"$(toybox stat -c '%d:%i' \"$1\")\" = \"$2\" ] || exit 66; " +
        "exec \"$3\" --probe-named \"$4\" \"$5\"";
    private const string VerifyProbeNamesScript =
        "[ -d \"$1\" ] && [ -r \"$1\" ] && [ -x \"$1\" ] && [ ! -L \"$1\" ] " +
        "&& [ \"$(toybox stat -c '%d:%i' \"$1\")\" = \"$2\" ] || exit 66; " +
        "for p in \"$1/.fst-probe-${3}s\" \"$1/.fst-probe-${3}f\"; do [ ! -e \"$p\" ] && [ ! -L \"$p\" ] || exit 74; done; " +
        "[ ! -L \"$1\" ] && [ \"$(toybox stat -c '%d:%i' \"$1\")\" = \"$2\" ] || exit 66; printf 'FSTUA1\\0%s' \"$3\"";

    internal static async ValueTask<G4UploadRootStamp> CreateCapabilityRootAsync(Stream wire, G4UploadUsbScope scope, CancellationToken token)
    {
        G4UploadStageAddress.ValidateScope(scope);
        var reply = await CapabilityRequestAsync(wire, scope, CreateProbeRootScript, "fst-atomic-create",
            $"{scope.Root.Canonical} {scope.Job}", 128, token).ConfigureAwait(false);
        if (reply.Exit != 0) throw new AdbTransportException("FAST_UPLOAD_ATOMIC_ROOT_NOT_CREATED");
        string[] fields = Encoding.ASCII.GetString(reply.Stdout).Split('\0');
        if (fields.Length != 4 || fields[0] != "FSTUR1" || fields[1] != scope.Job.ToString() || fields[3].Length != 0)
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_ROOT_RECEIPT_INVALID");
        string[] tuple = fields[2].Split(':');
        if (tuple.Length != 2 || !ParseWord(tuple[0], out ulong volume) || !ParseWord(tuple[1], out ulong inode) || inode == 0)
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_ROOT_RECEIPT_INVALID");
        return new(scope, volume, inode);
    }

    internal static async ValueTask<G4UploadAtomicObservation> RunNamedAtomicProbeAsync(Stream wire, G4UploadRootStamp root,
        Guid probeToken, string executableName, CancellationToken token)
    {
        ValidateProbe(root, probeToken);
        G4UploadUsbScope scope = root.Scope;
        string base64 = Convert.ToBase64String(Encoding.ASCII.GetBytes(scope.Root.Canonical));
        string path = G4UploadStageAddress.RequireExecutablePath(scope, executableName);
        byte[] expected = Encoding.ASCII.GetBytes(
            $"FSTP1\0{probeToken:N}\0atomic\0COLLISION_PRESERVED\0PUBLISHED_READBACK\0ARTIFACTS_ABSENT\0");
        var reply = await CapabilityRequestAsync(wire, scope, RunAtomicProbeScript, "fst-atomic-probe",
            $"{scope.Root.Canonical} {root.WireIdentity} {path} {base64} {probeToken:N}", expected.Length, token).ConfigureAwait(false);
        if (reply.Exit == 95 && reply.Stdout.Length == 0) return G4UploadAtomicObservation.NotEstablishedExit95;
        if (reply.Exit != 0 || !reply.Stdout.AsSpan().SequenceEqual(expected))
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_CAPABILITY_UNCONFIRMED");
        return G4UploadAtomicObservation.ObservedNoReplace;
    }

    internal static async ValueTask RequireNamedProbeAbsentAsync(Stream wire, G4UploadRootStamp root, Guid probeToken, CancellationToken token)
    {
        ValidateProbe(root, probeToken);
        byte[] expected = Encoding.ASCII.GetBytes($"FSTUA1\0{probeToken:N}");
        var reply = await CapabilityRequestAsync(wire, root.Scope, VerifyProbeNamesScript, "fst-atomic-recheck",
            $"{root.Scope.Root.Canonical} {root.WireIdentity} {probeToken:N}", expected.Length, token).ConfigureAwait(false);
        if (reply.Exit != 0 || !reply.Stdout.AsSpan().SequenceEqual(expected))
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_PROBE_RESIDUAL_UNCONFIRMED");
    }

    private static void ValidateProbe(G4UploadRootStamp root, Guid probeToken)
    {
        G4UploadStageAddress.ValidateScope(root.Scope);
        if (root.Inode == 0 || probeToken == Guid.Empty)
            throw new AdbTransportException("FAST_UPLOAD_ATOMIC_PROBE_SCOPE_INVALID");
    }

    private static bool ParseWord(string text, out ulong value) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
        && text == value.ToString(CultureInfo.InvariantCulture);

    // Separate bounded reader: only this experiment can classify a positively
    // reported nonzero remote exit. Raw stderr and ambiguous EOF never count.
    private static async ValueTask<(byte Exit, byte[] Stdout)> CapabilityRequestAsync(Stream wire, G4UploadUsbScope scope,
        string script, string label, string typedArguments, int maximumBytes, CancellationToken token)
    {
        string quoted = "'" + script.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        await RequestAsync(wire, "host:transport-id:" + scope.Device.TransportId, token).ConfigureAwait(false);
        await RequestAsync(wire, $"shell,v2,raw:sh -c {quoted} {label} {typedArguments}", token).ConfigureAwait(false);
        byte[] header = new byte[5], data = new byte[maximumBytes];
        int used = 0;
        while (true)
        {
            await wire.ReadExactlyAsync(header.AsMemory(), token).ConfigureAwait(false);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1));
            if (header[0] == 1 && n > 0 && n <= (uint)(data.Length - used))
            {
                await wire.ReadExactlyAsync(data.AsMemory(used, (int)n), token).ConfigureAwait(false);
                used += (int)n;
                continue;
            }
            if (header[0] != 3 || n != 1) throw new AdbTransportException("FAST_UPLOAD_ATOMIC_FRAME_REFUSED");
            await wire.ReadExactlyAsync(header.AsMemory(0, 1), token).ConfigureAwait(false);
            byte exit = header[0];
            if (await wire.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new AdbTransportException("FAST_UPLOAD_ATOMIC_TRAILING_DATA");
            return (exit, data[..used]);
        }
    }
}
#endif
