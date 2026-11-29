#if FST_G4_JOURNAL_LAB
using System.Diagnostics;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

internal sealed record G4UsbPlanningSample(IReadOnlyList<G4PlanningObservation> Observations, int Commands,
    TimeSpan ReadAndParseDuration, int? GroupedWireBytesUpperBound);

// A single non-distributable planning experiment bound to the original private server. No rebind or retry.
internal sealed class G4UsbPlanningEvidenceSession(
    JobId job, DeviceIdentity device,
    Func<CancellationToken, ValueTask<AdbDiscoveryResult>> discover,
    Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> execute)
{
    private int _inFlight;
    private bool _retired;

    internal static G4UsbPlanningEvidenceSession Bind(TrustedAdbBundle bundle, AdbPrivateServer server,
        JobId job, DeviceIdentity device)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!server.IsBoundToSingleUsbDevice)
            throw new InvalidOperationException("G4_USB_PLANNING_REQUIRES_ONE_USB_PRIVATE_SERVER");
        server.EnsureAvailable();
        AdbProcessRunner existing = new(bundle, server);
        AdbDeviceDiscoveryService discovery = new(existing);
        return new(job, device, discovery.DiscoverAsync, existing.ExecuteAsync);
    }

    internal async ValueTask<G4UsbPlanningSample> ObserveAsync(G4PlanningEvidenceBatchLab request, bool grouped, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            throw new InvalidOperationException("G4_USB_PLANNING_SAMPLE_ALREADY_ACTIVE");
        try
        {
            if (_retired) throw new InvalidOperationException("G4_USB_PLANNING_SESSION_RETIRED");
            token.ThrowIfCancellationRequested();
            request.ConsumeForUsbSample(job, device);
            await RequireSameUsbDeviceAsync(token).ConfigureAwait(false);

            long start = Stopwatch.GetTimestamp();
            IReadOnlyList<G4PlanningObservation> rows;
            int calls;
            int? wireBytes = null;
            if (grouped)
            {
                AdbInvocation command = AdbInvocation.ReadG4PlanningBatch(request);
                wireBytes = G4PlanningEvidenceBatchLab.UsbWireCommandUpperBound(command.Arguments);
                AdbExecutionResult capture = await ReadCompleteCaptureAsync(command, token).ConfigureAwait(false);
                rows = request.RequireCompleteResponse(job, device, request.Root, capture.ExitCode!.Value,
                    capture.StandardOutput, capture.StandardError);
                calls = 1;
            }
            else
            {
                G4PlanningObservation[] singles = new G4PlanningObservation[request.Paths.Count];
                for (int i = 0; i < singles.Length; i++)
                {
                    CanonicalAndroidPath path = request.Paths[i];
                    AdbExecutionResult capture = await ReadCompleteCaptureAsync(AdbInvocation.ReadFileEvidence(device, path), token).ConfigureAwait(false);
                    singles[i] = new(path, AdbFileEvidenceParser.Parse(capture.StandardOutput));
                }
                rows = Array.AsReadOnly(singles);
                calls = singles.Length;
            }
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);

            await RequireSameUsbDeviceAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(rows, calls, elapsed, wireBytes);
        }
        catch
        {
            // The next sample must not retry, rebind or inherit any prefix of an ambiguous read.
            _retired = true;
            throw;
        }
        finally { Volatile.Write(ref _inFlight, 0); }
    }

    private async ValueTask<AdbExecutionResult> ReadCompleteCaptureAsync(AdbInvocation invocation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        AdbExecutionResult observed = await execute(invocation, token).ConfigureAwait(false);
        if (!observed.IsSuccess || observed.CommandKind != invocation.Kind || observed.StandardError != string.Empty
            || observed.StandardOutput.Length > AdbExecutionLimits.For(invocation.Kind).MaximumStandardOutputCharacters)
            throw new InvalidDataException("G4_USB_PLANNING_CAPTURE_REFUSED");
        return observed;
    }

    private async ValueTask RequireSameUsbDeviceAsync(CancellationToken token)
    {
        AdbDiscoveryResult observation = await discover(token).ConfigureAwait(false);
        if (!observation.IsSuccess || observation.Execution.CommandKind != AdbCommandKind.ListUsbDevices
            || observation.EvidenceCode != "ADB_DEVICE_LIST_VALID" || observation.Devices.Count != 1
            || !observation.Devices[0].IsUsbEligible || observation.Devices[0].State != AdbDeviceState.Authorized
            || observation.Devices[0].CreateBoundIdentity() != device)
            throw new InvalidDataException("G4_USB_PLANNING_TRANSPORT_UNCONFIRMED");
    }
}
#endif
