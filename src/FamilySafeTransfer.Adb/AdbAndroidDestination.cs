using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

public sealed partial class AdbAndroidTransport : IJobActionBoundAndroidDestination
{
    private readonly SemaphoreSlim _nativeGate = new(1, 1);
    private readonly Dictionary<string, StageHandle> _ownedAndroidStages = new(StringComparer.Ordinal);
    private string? _nativeHelperPath;
    private string? _nativeHelperDeviceSerial;
    private string? _nativeHelperTransportId;
    private string? _nativeHelperSha256;
    private readonly Dictionary<JobId, (TransferManifest Manifest, IJobActionJournal Journal)> _jobActions = [];
    private readonly HashSet<JobId> _helperReadyJobs = [];

    public void BindJobActions(TransferManifest manifest, IJobActionJournal journal)
    {
        ArgumentNullException.ThrowIfNull(manifest); ArgumentNullException.ThrowIfNull(journal);
        if (manifest.Plan.Destination.Kind != EndpointKind.Android || manifest.Plan.Destination.Device is null
            || _preflightRoots.Keys.Any(key => key.StartsWith(manifest.Plan.JobId + "|", StringComparison.Ordinal))
            || !_jobActions.TryAdd(manifest.Plan.JobId, (manifest, journal)))
            throw new DomainException("ANDROID_JOB_ACTION_BINDING_REFUSED");
    }

    public async ValueTask EnsureDirectoryAsync(JobId jobId, DeviceIdentity device,
        CanonicalAndroidPath path, CancellationToken cancellationToken)
    {
        EnsurePreflightedDestination(jobId, device, path);
        string helper = await EnsureNativeHelperAsync(jobId, device, cancellationToken).ConfigureAwait(false);
        AdbExecutionResult result = await ExecuteNativeDestinationAsync(
            device, helper, "--mkdir", path, null, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result);
    }

    public async ValueTask<StageHandle> CreateStageAsync(JobId jobId, DeviceIdentity device,
        CanonicalAndroidPath finalPath, CancellationToken cancellationToken)
    {
        EnsurePreflightedDestination(jobId, device, finalPath);
        string helper = await EnsureNativeHelperAsync(jobId, device, cancellationToken).ConfigureAwait(false);
        int slash = finalPath.Canonical.LastIndexOf('/');
        CanonicalAndroidPath parent = CanonicalAndroidPath.Parse(finalPath.Canonical[..slash]);

        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        CanonicalAndroidPath stagePath = CanonicalAndroidPath.Parse(
            parent.Canonical + $"/.fst-stage-{jobId}-{token}.part");
        AdbExecutionResult allocated = await ExecuteNativeDestinationAsync(
            device, helper, "--stage", stagePath, null, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(allocated);
        StageHandle stage = new(jobId, EndpointKind.Android, stagePath.Canonical, token);
        _ownedAndroidStages.Add(stagePath.Canonical, stage);
        return stage;
    }

    public async ValueTask<StageHandle> CreateReservedStageAsync(DeviceIdentity device,
        StageCreationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Stage.Endpoint != EndpointKind.Android || request.Manifest.Plan.Destination.Device != device)
            throw new DomainException("Android reservation is bound to a different endpoint or device.");
        StageCreationRequest.ValidateObservation(request.Manifest, request.EntryIndex, request.Stage);
        CanonicalAndroidPath final = CanonicalAndroidPath.Parse(request.ApprovedFinalPath);
        EnsurePreflightedDestination(request.Stage.JobId, device, final);
        string helper = await EnsureNativeHelperAsync(request.Stage.JobId, device, cancellationToken).ConfigureAwait(false);
        AdbExecutionResult allocated = await ExecuteNativeDestinationAsync(device, helper, "--stage",
            CanonicalAndroidPath.Parse(request.Stage.OpaquePath), null, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(allocated);
        _ownedAndroidStages.Add(request.Stage.OpaquePath, request.Stage);
        return request.Stage;
    }

    public async ValueTask<CommitResult> PublishAsync(JobId jobId, DeviceIdentity device, StageHandle stage,
        CanonicalAndroidPath finalPath, FileEvidence expected, CancellationToken cancellationToken)
    {
        EnsurePreflightedDestination(jobId, device, finalPath);
        if (stage.JobId != jobId || stage.Endpoint != EndpointKind.Android
            || !_ownedAndroidStages.TryGetValue(stage.OpaquePath, out StageHandle? owned) || owned != stage)
        {
            _runner.StopForUnconfirmedDestination();
            throw new DomainException("Android publication has no matching runtime stage ownership.");
        }

        string helper = await EnsureNativeHelperAsync(jobId, device, cancellationToken).ConfigureAwait(false);
        FileEvidence staged = await ReadEvidenceAsync(jobId, device,
            CanonicalAndroidPath.Parse(stage.OpaquePath), cancellationToken).ConfigureAwait(false);
        if (staged.Length != expected.Length || staged.Digest != expected.Digest)
        {
            return new(CommitOutcome.Uncertain, "ANDROID_STAGE_CHANGED_BEFORE_COMMIT");
        }

        bool exclusive = _publicationPolicies[$"{jobId}|{device.Serial}|{device.TransportId}"]
            == AndroidPublicationPolicy.ExplicitExclusiveCreate;
        AdbExecutionResult result = await ExecuteNativeDestinationAsync(
            device, helper, exclusive ? "--exclusive" : "--commit", CanonicalAndroidPath.Parse(stage.OpaquePath), finalPath, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return new(result.ExitCode == 17 ? CommitOutcome.Conflict :
                result.ExitCode == 95 ? CommitOutcome.Unsupported : CommitOutcome.Uncertain,
                result.ExitCode == 17 ? "ANDROID_FINAL_CLAIMED_CONCURRENTLY" :
                result.EvidenceCode == "ANDROID_NATIVE_RESULT_UNCONFIRMED" ? result.EvidenceCode :
                "ANDROID_ATOMIC_COMMIT_UNAVAILABLE_OR_UNCERTAIN");
        }

        FileEvidence final = await ReadEvidenceAsync(jobId, device, finalPath, cancellationToken).ConfigureAwait(false);
        if (final.Length != expected.Length || final.Digest != expected.Digest)
        {
            return new(CommitOutcome.Uncertain, "ANDROID_FINAL_READBACK_MISMATCH");
        }

        if (!exclusive) _ownedAndroidStages.Remove(stage.OpaquePath);
        return new(CommitOutcome.Published, exclusive
            ? "ANDROID_EXCLUSIVE_CREATE_PUBLISHED_AND_READ_BACK"
            : "ANDROID_RENAMEAT2_NOREPLACE_PUBLISHED_AND_READ_BACK");
    }

    public async ValueTask ReleaseVerifiedStageAsync(JobId jobId, DeviceIdentity device, StageHandle stage,
        CanonicalAndroidPath finalPath, FileEvidence expected, CancellationToken cancellationToken)
    {
        EnsurePreflightedDestination(jobId, device, finalPath);
        if (!_ownedAndroidStages.TryGetValue(stage.OpaquePath, out StageHandle? owned)) return;
        if (stage != owned || stage.JobId != jobId) throw new DomainException("Stage cleanup is not owned by this job.");
        FileEvidence final = await ReadEvidenceAsync(jobId, device, finalPath, cancellationToken).ConfigureAwait(false);
        if (final.Length != expected.Length || final.Digest != expected.Digest)
            throw new AdbTransportException("ANDROID_FINAL_CHANGED_STAGE_RETAINED");
        string helper = await EnsureNativeHelperAsync(jobId, device, cancellationToken).ConfigureAwait(false);
        AdbExecutionResult release = await ExecuteNativeDestinationAsync(device, helper, "--release-stage",
            CanonicalAndroidPath.Parse(stage.OpaquePath), null, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(release);
        _ownedAndroidStages.Remove(stage.OpaquePath);
    }

    private async ValueTask<string> EnsureNativeHelperAsync(JobId jobId, DeviceIdentity device, CancellationToken cancellationToken)
    {
        await _nativeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_nativeHelperPath is not null)
            {
                if (!string.Equals(_nativeHelperDeviceSerial, device.Serial, StringComparison.Ordinal)
                    || _nativeHelperTransportId != device.TransportId)
                {
                    throw new DomainException("Native runtime cannot change its bound USB device.");
                }
                if (!_helperReadyJobs.Contains(jobId) && _jobActions.TryGetValue(jobId, out var cachedContext))
                {
                    if (cachedContext.Manifest.Plan.Destination.Device != device) throw new DomainException("ANDROID_HELPER_DEVICE_CHANGED");
                    string cachedToken = _nativeHelperPath["/data/local/tmp/fst-helper-".Length..^"/commit".Length];
                    JobActionRequest request = JobActionRequest.Helper(cachedContext.Manifest, cachedToken, _nativeHelperSha256!);
                    _ = await JobActionRunner.RunAsync(cachedContext.Journal, request,
                        token => ObserveHelperAsync(device, _nativeHelperPath, _nativeHelperSha256!, token),
                        digest => ("HELPER_CONTENT_AND_MODE_OBSERVED", JobActionRunner.PostconditionDigest(request, digest + ":700")), cancellationToken).ConfigureAwait(false);
                    _helperReadyJobs.Add(jobId);
                }
                return _nativeHelperPath;
            }

            AdbExecutionResult abiResult = await _runner.ExecuteAsync(AdbInvocation.ReadCpuAbi(device), cancellationToken).ConfigureAwait(false);
            EnsureSuccess(abiResult);
            NativeCommitHelperAsset asset = NativeCommitHelperAssets.ForAbi(abiResult.StandardOutput.Trim());
            byte[] bytes = asset.ReadVerifiedBytes();
            string ownershipToken = Guid.NewGuid().ToString("N");
            string runtime = "/data/local/tmp/fst-helper-" + ownershipToken;
            string helper = runtime + "/commit";
            async ValueTask<string> InstallAndObserve(CancellationToken token)
            {
                string localDirectory = Path.Combine(Path.GetTempPath(), "SmartPhoneTransfer", "native", ownershipToken);
                Directory.CreateDirectory(localDirectory);
                string localPath = Path.Combine(localDirectory, "commit.bin");
                await using (FileStream target = new(localPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await target.WriteAsync(bytes, token).ConfigureAwait(false);
                    await target.FlushAsync(token).ConfigureAwait(false);
                }
                AdbExecutionResult created = await _runner.ExecuteAsync(AdbInvocation.PrepareNativeRuntime(device, runtime), token).ConfigureAwait(false);
                EnsureSuccess(WithNativeOutcome(created));
                AdbExecutionResult pushed = await _runner.ExecuteAsync(AdbInvocation.PushNativeHelper(device, localPath, helper), token).ConfigureAwait(false);
                EnsureSuccess(pushed);
                AdbExecutionResult executable = await _runner.ExecuteAsync(AdbInvocation.MakeNativeHelperExecutable(device, helper), token).ConfigureAwait(false);
                EnsureSuccess(WithNativeOutcome(executable));
                return await ObserveHelperAsync(device, helper, asset.Sha256, token).ConfigureAwait(false);
            }
            if (_jobActions.TryGetValue(jobId, out var context))
            {
                if (context.Manifest.Plan.Destination.Device != device) throw new DomainException("ANDROID_HELPER_DEVICE_CHANGED");
                JobActionRequest request = JobActionRequest.Helper(context.Manifest, ownershipToken, asset.Sha256);
                _ = await JobActionRunner.RunAsync(context.Journal, request, InstallAndObserve,
                    digest => ("HELPER_CONTENT_AND_MODE_OBSERVED", JobActionRunner.PostconditionDigest(request, digest + ":700")), cancellationToken).ConfigureAwait(false);
                _helperReadyJobs.Add(jobId);
            }
            else _ = await InstallAndObserve(cancellationToken).ConfigureAwait(false); // Legacy direct API: no action/recovery qualification.
            _nativeHelperPath = helper;
            _nativeHelperDeviceSerial = device.Serial;
            _nativeHelperTransportId = device.TransportId;
            _nativeHelperSha256 = asset.Sha256;
            return helper;
        }
        finally
        {
            _nativeGate.Release();
        }
    }

    private async ValueTask<string> ObserveHelperAsync(DeviceIdentity device, string helper, string expectedDigest, CancellationToken token)
    {
        AdbExecutionResult remote = await _runner.ExecuteAsync(AdbInvocation.ReadNativeHelperEvidence(device, helper), token).ConfigureAwait(false);
        EnsureSuccess(remote);
        if (!string.Equals(remote.StandardOutput, expectedDigest, StringComparison.OrdinalIgnoreCase))
            throw new AdbTransportException("NATIVE_HELPER_REMOTE_SHA256_OR_MODE_MISMATCH");
        return expectedDigest;
    }

    private async ValueTask<AdbExecutionResult> ExecuteNativeDestinationAsync(DeviceIdentity device,
        string helper, string operation, CanonicalAndroidPath first, CanonicalAndroidPath? second,
        CancellationToken cancellationToken)
    {
        AdbExecutionResult execution = await _runner.ExecuteAsync(AdbInvocation.NativeDestinationOperation(
            device, helper, operation, first, second), cancellationToken).ConfigureAwait(false);
        AdbExecutionResult confirmed = WithNativeOutcome(execution);
        // ENOTDIR / ELOOP: an expected path component is not an ordinary directory,
        // or the descriptor-based helper refused to follow a symlink.
        if (confirmed.ExitCode is 20 or 40)
        {
            _runner.StopForUnconfirmedDestination();
            throw new AdbTransportException(AdbUsbIsolationBarrier.EvidenceCode);
        }
        return confirmed;
    }

    internal static AdbExecutionResult WithNativeOutcome(AdbExecutionResult execution)
    {
        // The local exec-out process status is not a remote helper exit code.
        if (!execution.IsSuccess) return execution with { ExitCode = null };
        int exitCode;
        try { exitCode = AdbNativeResultParser.Parse(execution.StandardOutput); }
        catch (InvalidDataException)
        {
            return execution with
            {
                Outcome = AdbExecutionOutcome.CommandFailed,
                ExitCode = null,
                StandardOutput = string.Empty,
                StandardError = string.Empty,
                EvidenceCode = "ANDROID_NATIVE_RESULT_UNCONFIRMED",
            };
        }
        return execution with
        {
            ExitCode = exitCode,
            Outcome = exitCode == 0 ? AdbExecutionOutcome.Succeeded : AdbExecutionOutcome.CommandFailed,
            EvidenceCode = exitCode == 0 ? "ANDROID_NATIVE_EXIT_ZERO" : "ANDROID_NATIVE_EXIT_" + exitCode,
        };
    }
}

public static class AdbNativeResultParser
{
    public static int Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        const string heartbeat = "FSTH1\0";
        int offset = 0;
        while (output.AsSpan(offset).StartsWith(heartbeat, StringComparison.Ordinal)) offset += heartbeat.Length;
        if (offset != 0) output = output[offset..];
        string[] fields = output.Split('\0');
        if (fields.Length != 3 || fields[0] != "FSTC1" || fields[2].Length != 0
            || !int.TryParse(fields[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int exitCode)
            || exitCode is < 0 or > 255)
        {
            throw new InvalidDataException("Android native outcome is missing its exact exit-status frame.");
        }
        return exitCode;
    }
}
