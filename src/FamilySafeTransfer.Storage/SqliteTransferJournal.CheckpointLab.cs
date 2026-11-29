using System.Diagnostics;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
#if FST_G4_JOURNAL_LAB
    private static readonly AsyncLocal<Action<string, double>?> CheckpointLabSink = new();
    private static readonly AsyncLocal<bool?> PipelineClosePolicy = new();

    // Compiled into the isolated local test artifact only. No file paths, contents, or external observer.
    public static Action<string, double>? G4CheckpointLabObserver
    {
        get => CheckpointLabSink.Value;
        set => CheckpointLabSink.Value = value;
    }

    // null is the normal path. false/true select the two arms of the isolated pipeline lab only.
    public static bool? G4PipelineLabDeferCheckpointOnClose
    {
        get => PipelineClosePolicy.Value;
        set => PipelineClosePolicy.Value = value;
    }
#endif

    [Conditional("FST_G4_JOURNAL_LAB")]
    private static void RecordPipelineLabCommit()
    {
#if FST_G4_JOURNAL_LAB
        if (G4PipelineLabDeferCheckpointOnClose.HasValue) G4CheckpointLabObserver?.Invoke("pipelineCommit", 0);
#endif
    }

    [Conditional("FST_G4_JOURNAL_LAB")]
    internal static void StartWindowsPipelineLab(ref long started)
    {
#if FST_G4_JOURNAL_LAB
        if (G4PipelineLabDeferCheckpointOnClose.HasValue) StartCheckpointLab(ref started);
#endif
    }

    [Conditional("FST_G4_JOURNAL_LAB")]
    internal static void RecordWindowsPipelineLab(ref long started, string phase)
    {
#if FST_G4_JOURNAL_LAB
        if (G4PipelineLabDeferCheckpointOnClose.HasValue) RecordCheckpointLab(ref started, phase);
#endif
    }

    [Conditional("FST_G4_JOURNAL_LAB")]
    private static void StartCheckpointLab(ref long started, bool measure = true)
    {
#if FST_G4_JOURNAL_LAB
        if (measure && G4CheckpointLabObserver is not null) started = Stopwatch.GetTimestamp();
#endif
    }

    [Conditional("FST_G4_JOURNAL_LAB")]
    private static void RecordCheckpointLab(ref long started, string phase, bool measure = true)
    {
#if FST_G4_JOURNAL_LAB
        if (measure && G4CheckpointLabObserver is { } observer)
        {
            long end = Stopwatch.GetTimestamp();
            observer(phase, Stopwatch.GetElapsedTime(started, end).TotalMilliseconds);
            started = Stopwatch.GetTimestamp();
        }
#endif
    }
}
