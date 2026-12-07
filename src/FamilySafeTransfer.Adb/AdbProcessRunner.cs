using System.ComponentModel;
using System.Diagnostics;

namespace FamilySafeTransfer.Adb;

public enum AdbExecutionOutcome
{
    Succeeded = 1,
    CommandFailed = 2,
    TimedOut = 3,
    OutputLimitExceeded = 4,
    StartFailed = 5,
}

public sealed record AdbExecutionResult(
    AdbCommandKind CommandKind,
    AdbExecutionOutcome Outcome,
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration,
    string EvidenceCode)
{
    public bool IsSuccess => Outcome == AdbExecutionOutcome.Succeeded && ExitCode == 0;
}

public sealed record AdbExecutionLimits
{
    public AdbExecutionLimits(
        TimeSpan deadline,
        int maximumStandardOutputCharacters,
        int maximumStandardErrorCharacters)
    {
        if (deadline <= TimeSpan.Zero
            || maximumStandardOutputCharacters is < 1 or > 4_194_304
            || maximumStandardErrorCharacters is < 1 or > 1_048_576)
        {
            throw new ArgumentOutOfRangeException(nameof(deadline), "ADB execution limits are outside the reviewed bounds.");
        }

        Deadline = deadline;
        MaximumStandardOutputCharacters = maximumStandardOutputCharacters;
        MaximumStandardErrorCharacters = maximumStandardErrorCharacters;
    }

    public TimeSpan Deadline { get; }

    public int MaximumStandardOutputCharacters { get; }

    public int MaximumStandardErrorCharacters { get; }

    public static AdbExecutionLimits For(AdbCommandKind kind) => kind switch
    {
        AdbCommandKind.ListUsbDevices => new(TimeSpan.FromSeconds(20), 1_048_576, 262_144),
        AdbCommandKind.ReadDeviceState => new(TimeSpan.FromSeconds(20), 65_536, 262_144),
        AdbCommandKind.PullFileToOwnedStage => new(TimeSpan.FromHours(24), 1_048_576, 1_048_576),
        AdbCommandKind.PushFileToOwnedStage => new(TimeSpan.FromHours(24), 1_048_576, 1_048_576),
        AdbCommandKind.ReadFileEvidence => new(TimeSpan.FromHours(24), 4096, 262_144),
#if FST_G4_JOURNAL_LAB
        AdbCommandKind.G4ReadPlanningBatch => new(TimeSpan.FromSeconds(45), G4PlanningEvidenceBatchLab.MaximumResponseCharacters, 1024),
        AdbCommandKind.G4ReadFastSourceStamp => new(TimeSpan.FromSeconds(15), G4FastDownloadSourceLab.MaximumFrameCharacters, 1024),
#endif
        AdbCommandKind.ReadDescriptorEvidence => new(TimeSpan.FromHours(24), AdbDescriptorEvidenceParser.MaximumFrameCharacters, 262_144),
        AdbCommandKind.ReadOwnedFastSourceStamp => new(TimeSpan.FromSeconds(15), AdbFastSourceStamp.MaximumFrameCharacters, 1024),
        AdbCommandKind.ListOwnedFastPlanDirectory => new(TimeSpan.FromSeconds(15), 262_144, 1024),
        AdbCommandKind.ObserveDestinationFileLength => new(TimeSpan.FromSeconds(5), AdbDestinationLengthParser.MaximumFrameCharacters, 1024),
        AdbCommandKind.ListDirectory => new(TimeSpan.FromMinutes(5), 4_194_304, 262_144),
        AdbCommandKind.NativeDestinationOperation => new(TimeSpan.FromHours(24), 1_048_576, 262_144),
        AdbCommandKind.PrepareNativeRuntime or AdbCommandKind.PushNativeHelper
            or AdbCommandKind.MakeNativeHelperExecutable or AdbCommandKind.ReadCpuAbi
            or AdbCommandKind.ReadNativeHelperEvidence
            or AdbCommandKind.ReadAvailableSpace => new(TimeSpan.FromSeconds(60), 4096, 262_144),
        _ => throw new InvalidOperationException("The ADB command kind has no reviewed execution limits."),
    };
}

public sealed class AdbProcessRunner
{
    private readonly TrustedAdbBundle _bundle;
    private readonly AdbPrivateServer _server;

    public AdbProcessRunner(TrustedAdbBundle bundle, AdbPrivateServer server)
    {
        _bundle = bundle ?? throw new ArgumentNullException(nameof(bundle));
        _server = server ?? throw new ArgumentNullException(nameof(server));
    }

    internal void StopForUnconfirmedDestination() => _server.BlockAndCloseOwnedJob(AdbUsbStopReason.DestinationUnconfirmed);

    public async ValueTask<AdbExecutionResult> ExecuteAsync(
        AdbInvocation invocation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (invocation.Kind != AdbCommandKind.ListUsbDevices
            && !_server.IsBoundToSingleUsbDevice)
        {
            throw new InvalidOperationException(
                "Device operations require an ADB server bound to one explicit USB serial.");
        }

        _server.EnsureAvailable();
        AdbExecutionLimits limits = AdbExecutionLimits.For(invocation.Kind);
        ProcessStartInfo startInfo = AdbProcessStartInfoFactory.Create(
            _bundle,
            invocation,
            _server.Endpoint);
        using Process process = new() { StartInfo = startInfo };
        Stopwatch timer = Stopwatch.StartNew();

        try
        {
            if (!_server.StartOwnedClient(process, cancellationToken))
            {
                return CreateStartFailure(invocation.Kind, timer.Elapsed, "ADB_START_RETURNED_FALSE");
            }
        }
        catch (Win32Exception)
        {
            return CreateStartFailure(invocation.Kind, timer.Elapsed, "ADB_START_WIN32_ERROR");
        }
        catch (InvalidOperationException) when (!_server.IsolationBlockedToken.IsCancellationRequested)
        {
            return CreateStartFailure(invocation.Kind, timer.Elapsed, "ADB_START_INVALID_OPERATION");
        }

        process.StandardInput.Close();
        using CancellationTokenSource deadlineSource = new(limits.Deadline);
        using CancellationTokenSource linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineSource.Token,
            _server.IsolationBlockedToken);

        using StreamReader standardOutput = process.StandardOutput;
        using StreamReader standardError = process.StandardError;
        Task<string> standardOutputTask = AdbBoundedOutput.ReadAsync(
            standardOutput,
            limits.MaximumStandardOutputCharacters,
            linkedSource.Token,
            reserveBulkOutput: AdbBoundedOutput.ReserveBulkOutput(invocation.Kind));
        Task<string> standardErrorTask = AdbBoundedOutput.ReadAsync(
            standardError,
            limits.MaximumStandardErrorCharacters,
            linkedSource.Token);
        Task exitTask = process.WaitForExitAsync(linkedSource.Token);

        try
        {
            await AdbBoundedOutput.WaitForExitAndDrainAsync(exitTask, standardOutputTask, standardErrorTask,
                linkedSource.Token).ConfigureAwait(false);

            // A successful CLI exit must not override a retired or isolation-blocked server.
            _server.EnsureAvailable();
            int exitCode = process.ExitCode;
            return new AdbExecutionResult(
                invocation.Kind,
                exitCode == 0 ? AdbExecutionOutcome.Succeeded : AdbExecutionOutcome.CommandFailed,
                exitCode,
                await standardOutputTask.ConfigureAwait(false),
                await standardErrorTask.ConfigureAwait(false),
                timer.Elapsed,
                exitCode == 0 ? "ADB_EXIT_ZERO" : "ADB_EXIT_NONZERO");
        }
        catch (AdbBoundedOutput.LimitExceededException)
        {
            linkedSource.Cancel();
            TryKillOwnedProcessTree(process);
            await ObserveTerminationAsync(process).ConfigureAwait(false);
            _server.EnsureAvailable();
            return new AdbExecutionResult(
                invocation.Kind,
                AdbExecutionOutcome.OutputLimitExceeded,
                TryReadExitCode(process),
                string.Empty,
                string.Empty,
                timer.Elapsed,
                "ADB_OUTPUT_LIMIT_EXCEEDED");
        }
        catch (OperationCanceledException) when (deadlineSource.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested && !_server.IsolationBlockedToken.IsCancellationRequested)
        {
            TryKillOwnedProcessTree(process);
            await ObserveTerminationAsync(process).ConfigureAwait(false);
            _server.EnsureAvailable();
            return new AdbExecutionResult(
                invocation.Kind,
                AdbExecutionOutcome.TimedOut,
                TryReadExitCode(process),
                string.Empty,
                string.Empty,
                timer.Elapsed,
                "ADB_DEADLINE_EXCEEDED");
        }
        catch
        {
            linkedSource.Cancel();
            TryKillOwnedProcessTree(process);
            await ObserveTerminationAsync(process).ConfigureAwait(false);
            if (_server.IsolationBlockedToken.IsCancellationRequested)
                throw new InvalidOperationException(AdbUsbIsolationBarrier.EvidenceCode);
            throw;
        }
        finally
        {
            if (!exitTask.IsCompletedSuccessfully) _ = AdbBoundedOutput.ObserveAfterAbortAsync(exitTask);
            if (!standardOutputTask.IsCompletedSuccessfully) _ = AdbBoundedOutput.ObserveAfterAbortAsync(standardOutputTask);
            if (!standardErrorTask.IsCompletedSuccessfully) _ = AdbBoundedOutput.ObserveAfterAbortAsync(standardErrorTask);
        }
    }

    private static AdbExecutionResult CreateStartFailure(
        AdbCommandKind kind,
        TimeSpan duration,
        string evidenceCode) =>
        new(
            kind,
            AdbExecutionOutcome.StartFailed,
            null,
            string.Empty,
            string.Empty,
            duration,
            evidenceCode);

    private static void TryKillOwnedProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process completed between the state check and the kill request.
        }
        catch (Win32Exception)
        {
            // The caller still receives a non-success outcome; no unrelated process is targeted.
        }
        catch (NotSupportedException)
        {
            // Process-tree cancellation is unavailable on this platform.
        }
    }

    private static async Task ObserveTerminationAsync(Process process)
    {
        try
        {
            using CancellationTokenSource observationDeadline = new(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(observationDeadline.Token).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // A process that never started has nothing to observe.
        }
        catch (OperationCanceledException)
        {
            // The bounded observation expired after a best-effort tree kill.
        }
    }

    private static int? TryReadExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

}
