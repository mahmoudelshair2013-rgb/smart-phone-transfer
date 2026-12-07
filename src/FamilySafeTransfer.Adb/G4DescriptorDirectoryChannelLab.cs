#if FST_G4_JOURNAL_LAB
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Exact selected-directory observations through an already-approved, installed private USB peer.</summary>
internal sealed class G4DescriptorDirectoryChannelLab
{
    internal const string VerifyAndRunDirectory = "[ \"$#\" -eq 7 ] || exit 80; " +
        "case \"$5\" in --observe-directory-lab) ;; *) exit 81 ;; esac; " + G4DescriptorSourceChannelLab.VerifyHelper +
        "exec /proc/self/fd/3 \"$5\" \"$6\" \"$7\" </dev/null";
    internal static readonly string VerifiedDirectoryServicePrefix = "shell,v2,raw:/system/bin/sh -c '" +
        VerifyAndRunDirectory.Replace("'", "'\\''", StringComparison.Ordinal) + "' fst-source-directory ";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly G4DescriptorSourceScope _scope;
    private readonly IG4DescriptorSourcePeer _peer;
    private readonly G4DescriptorHelperPinLab _pin;
    private readonly Dictionary<string, string> _approved;
    private readonly Dictionary<string, AdbDescriptorDirectoryReceipt.DirectoryIdentity> _baseline = new(StringComparer.Ordinal);
    private int _busy, _retired;

    internal G4DescriptorDirectoryChannelLab(FastDescriptorPlanningSnapshotLab approved, G4DescriptorSourceScope scope,
        IG4DescriptorSourcePeer peer)
    {
        _scope = scope;
        _peer = peer;
        _pin = peer.Pin;
        if (!_pin.ObservesDirectories) throw Refused("FAST_DIRECTORY_HELPER_VARIANT_REQUIRED");
        _approved = ApprovedPaths(approved, scope);
    }

    internal static Dictionary<string, string> ApprovedPaths(FastDescriptorPlanningSnapshotLab approved, G4DescriptorSourceScope scope)
    {
        G4DescriptorSourceChannelLab.RequireFixture(scope);
        FastDownloadAdmission admission = approved.Admission;
        var plan = approved.Snapshot.Plan;
        admission.RequireObservedPlan(plan);
        string transport = scope.Device.TransportId;
        if (scope.Job != plan.JobId || scope.Device != admission.Device || scope.Generation != admission.LeaseGeneration ||
            scope.Root != admission.SourceRoot.Canonical || !ulong.TryParse(transport, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ||
            id == 0 || transport != id.ToString(CultureInfo.InvariantCulture)) throw Refused("FAST_DIRECTORY_PLAN_SCOPE_REFUSED");

        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in plan.Entries.Where(static row => row.Kind == TransferEntryKind.Directory)
                     .Select(static row => row.SourcePath).Prepend(scope.Root))
        {
            if (paths.Count == 15 || CanonicalAndroidPath.Parse(path).Canonical != path ||
                path != scope.Root && (!path.StartsWith(scope.Root + '/', StringComparison.Ordinal) ||
                    path.AsSpan(scope.Root.Length).Count('/') > 14)) throw Refused("FAST_DIRECTORY_PLAN_SCOPE_REFUSED");
            byte[] bytes;
            try { bytes = StrictUtf8.GetBytes(path); }
            catch (EncoderFallbackException) { throw Refused("FAST_DIRECTORY_PLAN_SCOPE_REFUSED"); }
            if (bytes.Length > 1024 || !paths.TryAdd(path, Convert.ToHexStringLower(bytes)))
                throw Refused("FAST_DIRECTORY_PLAN_SCOPE_REFUSED");
        }
        return paths;
    }

    internal void RequireUsable(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _peer.Revoked.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _retired) != 0) throw Refused("FAST_DIRECTORY_CHANNEL_RETIRED");
    }

    internal async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token)
    {
        RequireUsable(token);
        if (job != _scope.Job || device != _scope.Device || !_approved.TryGetValue(directory.Canonical, out string? encoded))
            throw Refused("FAST_DIRECTORY_REQUEST_NOT_IN_PLAN");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw Refused("FAST_DIRECTORY_CONCURRENT_REQUEST");

        try
        {
            RequireUsable(token);
            using var live = CancellationTokenSource.CreateLinkedTokenSource(token, _peer.Revoked);
            live.CancelAfter(TimeSpan.FromSeconds(15));
            await RequireOwnerAsync(live.Token).ConfigureAwait(false);
            string executable = _peer.ExecutableName;
            if (!G4SourceReaderInstallIntent.IsExecutableName(executable)) throw Refused("FAST_DIRECTORY_INSTALL_UNCONFIRMED");
            Guid challenge = Guid.NewGuid();
            string service = VerifiedDirectoryServicePrefix + FormattableString.Invariant(
                $"/data/local/tmp/.fst-fast-read-{_scope.Job}/{executable} {_pin.Bytes} {_pin.Bytes + 1} {_pin.Sha256} --observe-directory-lab {encoded} {challenge:N}");
            AdbDescriptorDirectoryReceipt receipt;
            await using (Stream wire = await _peer.ConnectOwnedAsync(live.Token).ConfigureAwait(false))
            {
                live.Token.ThrowIfCancellationRequested();
                if (!wire.CanRead || !wire.CanWrite) throw Refused("FAST_DIRECTORY_WIRE_NOT_DUPLEX");
                await G4DescriptorSourceChannelLab.SendAsync(wire, "host:transport-id:" + _scope.Device.TransportId, live.Token).ConfigureAwait(false);
                await G4DescriptorSourceChannelLab.SendAsync(wire, service, live.Token).ConfigureAwait(false);
                receipt = await AdbDescriptorReadWire.ObserveDirectoryAsync(wire, _scope, directory, challenge, live.Token).ConfigureAwait(false);
            }
            await RequireOwnerAsync(live.Token).ConfigureAwait(false);
            if (_baseline.TryGetValue(directory.Canonical, out var earlier) && earlier != receipt.Identity)
                throw Refused("FAST_DIRECTORY_IDENTITY_CHANGED");
            _baseline[directory.Canonical] = receipt.Identity;
            return receipt.Children;
        }
        catch (Exception failure)
        {
            Volatile.Write(ref _retired, 1);
            if (failure is OperationCanceledException && !token.IsCancellationRequested && !_peer.Revoked.IsCancellationRequested)
                throw Refused("FAST_DIRECTORY_CHANNEL_TIMEOUT");
            if (failure is IOException and not AdbTransportException or SocketException)
                throw Refused("FAST_DIRECTORY_CHANNEL_LOST");
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private async ValueTask RequireOwnerAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = await _peer.ConfirmCurrentAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (current != _scope || !ReferenceEquals(_pin, _peer.Pin)) throw Refused("FAST_DIRECTORY_OWNER_CHANGED");
    }

    private static AdbTransportException Refused(string reason) => new(reason);
}
#endif
