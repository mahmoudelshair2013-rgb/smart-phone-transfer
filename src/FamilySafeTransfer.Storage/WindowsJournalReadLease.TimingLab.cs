#if FST_G4_JOURNAL_LAB
using System.Diagnostics;

namespace FamilySafeTransfer.Storage;

/// <summary>Timing samples for one new lab journal; contains no paths or file or device identities.</summary>
internal sealed class FastJournalPathTimingLab
{
    internal enum Part { DriveGate, HeldHandles, WalHeader, Sidecars, MainSingleLink, HeldIdentity, HeldOpenedPath }
    private readonly (long Ticks, int Count)[] _observations = new (long, int)[(int)Part.HeldOpenedPath + 1];

    internal long Start() => Stopwatch.GetTimestamp();

    internal void Mark(Part part, ref long start)
    {
        long end = Stopwatch.GetTimestamp();
        ref var observation = ref _observations[(int)part];
        observation = (observation.Ticks + end - start, observation.Count + 1);
        start = end;
    }

    internal FastJournalPathSampleLab[] Read(int expectedAdmissions)
    {
        if (expectedAdmissions <= 0 || Enum.GetValues<Part>().Take((int)Part.MainSingleLink + 1)
                .Any(part => _observations[(int)part].Count != expectedAdmissions))
            throw new InvalidOperationException("FAST_JOURNAL_PATH_TIMING_INCOMPLETE");
        int identities = _observations[(int)Part.HeldIdentity].Count;
        if (identities < expectedAdmissions || identities % expectedAdmissions != 0
            || _observations[(int)Part.HeldOpenedPath].Count != identities)
            throw new InvalidOperationException("FAST_JOURNAL_PATH_TIMING_HANDLE_COUNTS_CHANGED");
        return Enum.GetValues<Part>().Select(part =>
        {
            var (ticks, count) = _observations[(int)part];
            return new FastJournalPathSampleLab(part.ToString(), count, Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds);
        }).ToArray();
    }
}

internal sealed record FastJournalPathSampleLab(string Part, int Count, double Milliseconds);

public sealed partial class WindowsJournalReadLease
{
    private FastJournalPathTimingLab? _fastPathTimingLab;

    internal FastJournalPathTimingLab ObserveFastJournalPathLab()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_writer || _fastPathTimingLab is not null) throw new InvalidOperationException("FAST_JOURNAL_PATH_TIMING_NOT_ADMITTED");
        return _fastPathTimingLab = new();
    }
}
#endif
