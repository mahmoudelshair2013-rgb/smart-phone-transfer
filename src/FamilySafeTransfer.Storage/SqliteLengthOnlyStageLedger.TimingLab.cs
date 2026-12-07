#if FST_G4_JOURNAL_LAB
using System.Diagnostics;

namespace FamilySafeTransfer.Storage;

/// <summary>Per-ledger, lab-only timings. No paths, callbacks or writes; the ledger serializes observations.</summary>
internal sealed class FastStageLedgerTimingLab
{
    internal enum Phase { PathBefore, BeginImmediate, SchemaAndScope, Predecessor, Insert, FullCommit, ReleaseSqlite, PathAfter }
    private const int Phases = (int)Phase.PathAfter + 1;
    private readonly (long Ticks, int Count)[,] _totals = new (long, int)[5, Phases];

    internal void Record(int step, Phase phase, ref long mark)
    {
        long now = Stopwatch.GetTimestamp();
        ref var total = ref _totals[step, (int)phase];
        total = (total.Ticks + now - mark, total.Count + 1);
        mark = now;
    }

    internal FastStageLedgerMutationTimingLab Read(int step, string name)
    {
        (long ticks, int count) first = _totals[step, (int)Phase.PathBefore];
        for (int phase = 0; phase < Phases; phase++)
            if (_totals[step, phase].Count != first.count) throw new InvalidOperationException("FAST_LEDGER_TIMING_INCOMPLETE");
        return new(name, first.count, Ms(Phase.PathBefore), Ms(Phase.BeginImmediate), Ms(Phase.SchemaAndScope),
            Ms(Phase.Predecessor), Ms(Phase.Insert), Ms(Phase.FullCommit), Ms(Phase.ReleaseSqlite), Ms(Phase.PathAfter));

        double Ms(Phase phase) => Stopwatch.GetElapsedTime(0, _totals[step, (int)phase].Ticks).TotalMilliseconds;
    }
}

internal sealed record FastStageLedgerMutationTimingLab(string Step, int Count, double PathBeforeMs, double BeginImmediateMs,
    double SchemaAndScopeMs, double PredecessorMs, double InsertMs, double FullCommitMs, double ReleaseSqliteMs, double PathAfterMs)
{
    public double JournalPathMs => PathBeforeMs + PathAfterMs;
    public double SqliteMs => BeginImmediateMs + SchemaAndScopeMs + PredecessorMs + InsertMs + FullCommitMs + ReleaseSqliteMs;
}

internal sealed partial class SqliteLengthOnlyStageLedger
{
    private FastStageLedgerTimingLab? _timingLab;
    private FastJournalPathTimingLab? _journalPathTimingLab;

    // Called by the opt-in local test while this new ledger is exclusively owned, before its first file.
    internal void StartMutationTimingLab(bool typedMissingSidecars = false, bool journalPathDetail = false)
    {
        if (_timingLab is not null || _active.Count != 0 || _retired || _conclusionStarted || Volatile.Read(ref _closed) != 0)
            throw new InvalidOperationException("FAST_LEDGER_TIMING_REQUIRES_FRESH_OWNER");
        if (typedMissingSidecars) _path.EnableTypedMissingSidecarsLab();
        if (journalPathDetail) _journalPathTimingLab = _path.ObserveFastJournalPathLab();
        _timingLab = new();
    }

    // Read only after successful completion and disposal. A partial trace is not a timing sample.
    internal FastStageLedgerMutationTimingLab[] ReadMutationTimingLab()
    {
        if (_timingLab is not { } profile || Volatile.Read(ref _closed) == 0 || !_conclusionStarted || _retired)
            throw new InvalidOperationException("FAST_LEDGER_TIMING_REQUIRES_SETTLED_JOB");
        return Enum.GetValues<Step>().Select(step => profile.Read((int)step, step.ToString())).ToArray();
    }

    internal FastJournalPathSampleLab[] ReadJournalPathTimingLab()
    {
        if (_journalPathTimingLab is not { } profile || Volatile.Read(ref _closed) == 0 || !_conclusionStarted || _retired)
            throw new InvalidOperationException("FAST_JOURNAL_PATH_TIMING_REQUIRES_SETTLED_JOB");
        // Before and after each of the five durable entry mutations, and twice for whole-job conclusion.
        return profile.Read(checked(_active.Count * 2 * Enum.GetValues<Step>().Length + 2));
    }
}
#endif
