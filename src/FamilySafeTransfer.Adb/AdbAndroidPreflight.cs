using System.Globalization;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

public sealed partial class AdbAndroidTransport : IPlannedAndroidPreflight, IRecordedAndroidPreflight
{
    private readonly Dictionary<string, CanonicalAndroidPath> _preflightRoots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AndroidPublicationPolicy> _publicationPolicies = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<JobId, byte> _recordedPreflightAttempts = new();

    // Legacy direct API: does not invent named-probe/action qualification.
    public ValueTask<DestinationSpaceObservation> PreflightAsync(TransferManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (_jobActions.ContainsKey(manifest.Plan.JobId)) throw new DomainException("ANDROID_RECORDED_PROBE_REQUIRED");
        return PlannedPreflightAsync(manifest, null, cancellationToken);
    }

    public async ValueTask<DestinationSpaceObservation> PreflightAsync(JobActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Kind != JobActionKind.NamedProbePreflight
            || !_jobActions.TryGetValue(request.Manifest.Plan.JobId, out var context)
            || context.Manifest.Digest != request.Manifest.Digest)
            throw new DomainException("ANDROID_NAMED_PROBE_BINDING_REQUIRED");
        JobActionScopeObservation? scope = await context.Journal.ReadJobActionScopeAsync(request.Manifest, cancellationToken).ConfigureAwait(false);
        JobActionObservation? pending = scope?.Actions.SingleOrDefault(row => row.ActionKey == request.ActionKey);
        if (pending is null || pending.IntentDigest != request.Digest || pending.Confirmed || scope!.AuditConclusionDigest is not null
            || scope.Actions.Count(static row => row.Kind is JobActionKind.DestinationPreflight or JobActionKind.NamedProbePreflight) != 1
            || !_recordedPreflightAttempts.TryAdd(request.Manifest.Plan.JobId, 0))
            throw new DomainException("ANDROID_NAMED_PROBE_FRESH_DURABLE_INTENT_REQUIRED");
        return await PlannedPreflightAsync(request.Manifest, request, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<DestinationSpaceObservation> PlannedPreflightAsync(TransferManifest manifest, JobActionRequest? probeRequest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Plan.Destination.Kind != EndpointKind.Android || manifest.Plan.Destination.Device is not { } device)
            throw new DomainException("ANDROID_SPACE_ENDPOINT_REQUIRED");
        CanonicalAndroidPath root = CanonicalAndroidPath.Parse(manifest.Plan.Destination.Root);
        AdbExecutionResult space = await _runner.ExecuteAsync(AdbInvocation.ReadAvailableSpace(device, root), cancellationToken).ConfigureAwait(false);
        EnsureSuccess(space);
        (long available, long unit) = AdbAvailableSpaceParser.ParseDetailed(space.StandardOutput);
        PeakSpaceBudget budget = PeakSpaceBudget.Create(manifest, unit);
        new DestinationSpaceObservation(budget, available, DateTimeOffset.UtcNow).RequireFor(manifest);
        (long finalAvailable, long finalUnit) = await PreflightCoreAsync(manifest.Plan.JobId, device, root, budget.RequiredDestinationBytes,
            manifest.Plan.AndroidPublicationPolicy, reserveIncluded: true, probeRequest, cancellationToken).ConfigureAwait(false);
        if (finalUnit != unit) throw new AdbTransportException("ANDROID_SPACE_ALLOCATION_UNIT_CHANGED");
        DestinationSpaceObservation observed = new(budget, finalAvailable, DateTimeOffset.UtcNow);
        observed.RequireFor(manifest);
        RecordPreflight(manifest.Plan.JobId, device, root, manifest.Plan.AndroidPublicationPolicy);
        return observed;
    }

    public async ValueTask PreflightAsync(JobId jobId, DeviceIdentity device,
        CanonicalAndroidPath root, long requiredBytes, AndroidPublicationPolicy publicationPolicy, CancellationToken cancellationToken)
    {
        if (_jobActions.ContainsKey(jobId)) throw new DomainException("ANDROID_RECORDED_PROBE_REQUIRED");
        _ = await PreflightCoreAsync(jobId, device, root, requiredBytes, publicationPolicy, reserveIncluded: false, null, cancellationToken).ConfigureAwait(false);
        RecordPreflight(jobId, device, root, publicationPolicy);
    }

    private async ValueTask<(long AvailableBytes, long AllocationUnitBytes)> PreflightCoreAsync(JobId jobId, DeviceIdentity device,
        CanonicalAndroidPath root, long requiredBytes, AndroidPublicationPolicy publicationPolicy, bool reserveIncluded,
        JobActionRequest? probeRequest, CancellationToken cancellationToken)
    {
        if (requiredBytes < 0 || !Enum.IsDefined(publicationPolicy))
        {
            throw new DomainException("Required destination space cannot be negative.");
        }

        string helper = await EnsureNativeHelperAsync(jobId, device, cancellationToken).ConfigureAwait(false);
        if (probeRequest is not null)
        {
            AdbExecutionResult execution = await _runner.ExecuteAsync(
                AdbInvocation.NamedDestinationProbe(device, helper, probeRequest), cancellationToken).ConfigureAwait(false);
            RequireNamedProbeCompletion(execution, probeRequest);
        }
        else
        {
            AdbExecutionResult probe = await ExecuteNativeDestinationAsync(device, helper,
                publicationPolicy == AndroidPublicationPolicy.ExplicitExclusiveCreate ? "--probe-exclusive" : "--probe",
                root, null, cancellationToken).ConfigureAwait(false);
            if (!probe.IsSuccess)
                throw new AdbTransportException("ANDROID_SAFE_COMMIT_UNAVAILABLE_EXIT_" + (probe.ExitCode ?? 255));
        }

        AdbExecutionResult space = await _runner.ExecuteAsync(
            AdbInvocation.ReadAvailableSpace(device, root), cancellationToken).ConfigureAwait(false);
        if (!space.IsSuccess)
        {
            throw new AdbTransportException("ANDROID_DESTINATION_SPACE_UNKNOWN");
        }

        (long available, long unit) = AdbAvailableSpaceParser.ParseDetailed(space.StandardOutput);
        long reserve = reserveIncluded ? 0 : Math.Max(64L * 1024 * 1024, requiredBytes / 100);
        if (requiredBytes > long.MaxValue - reserve || available < requiredBytes + reserve)
        {
            throw new AdbTransportException("ANDROID_DESTINATION_INSUFFICIENT_SPACE");
        }

        return (available, unit);
    }

    private void RecordPreflight(JobId jobId, DeviceIdentity device, CanonicalAndroidPath root, AndroidPublicationPolicy policy)
    {
        _preflightRoots[$"{jobId}|{device.Serial}|{device.TransportId}"] = root;
        _publicationPolicies[$"{jobId}|{device.Serial}|{device.TransportId}"] = policy;
    }

    internal static int ReadNamedProbeExitCode(AdbExecutionResult execution, JobActionRequest request)
    {
        EnsureSuccess(execution);
        try { return AdbNamedProbeResultParser.Parse(execution.StandardOutput, request); }
        catch (InvalidDataException) { throw new AdbTransportException(NamedDestinationProbeRefusalException.UnconfirmedCode); }
    }

    internal static void RequireNamedProbeCompletion(AdbExecutionResult execution, JobActionRequest request)
    {
        int status;
        try { status = ReadNamedProbeExitCode(execution, request); }
        catch (AdbTransportException) { throw new NamedDestinationProbeRefusalException(NamedDestinationProbeRefusal.ObservationUnconfirmed); }
        if (status == 0) return;

        // 95 is the helper's explicit unavailable status, not the ADB client's exit code.
        // Other failure frames, and any unexpected stderr, cannot establish that diagnosis.
        bool unavailable = status == 95 && execution.CommandKind == AdbCommandKind.NativeDestinationOperation
            && execution.StandardError.Length == 0
            && request.Manifest.Plan.AndroidPublicationPolicy == AndroidPublicationPolicy.AtomicNoReplace;
        throw new NamedDestinationProbeRefusalException(unavailable
            ? NamedDestinationProbeRefusal.AtomicPublicationUnavailable : NamedDestinationProbeRefusal.ObservationUnconfirmed);
    }

    private void EnsurePreflightedDestination(JobId jobId, DeviceIdentity device, CanonicalAndroidPath path)
    {
        if (!_preflightRoots.TryGetValue($"{jobId}|{device.Serial}|{device.TransportId}", out CanonicalAndroidPath? root)
            || !root.Contains(path))
        {
            _runner.StopForUnconfirmedDestination();
            throw new DomainException("Android destination requires a successful job-bound space and publication preflight.");
        }
    }
}

public static class AdbAvailableSpaceParser
{
    public static long Parse(string output) => ParseDetailed(output).AvailableBytes;

    public static (long AvailableBytes, long AllocationUnitBytes) ParseDetailed(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        string[] records = output.Split('\0');
        if (records.Length != 3 || records[0] != "FSTS1" || records[2].Length != 0)
        {
            throw new InvalidDataException("Android free-space response has invalid framing.");
        }

        string[] fields = records[1].Split(':');
        if (fields.Length != 2
            || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out long blocks)
            || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long blockSize)
            || blocks < 0 || blockSize <= 0 || blocks > long.MaxValue / blockSize)
        {
            throw new InvalidDataException("Android free-space response is outside signed 64-bit bounds.");
        }

        return (blocks * blockSize, blockSize);
    }
}
