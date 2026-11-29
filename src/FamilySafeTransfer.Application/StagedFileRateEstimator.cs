namespace FamilySafeTransfer.Application;

public sealed record StagedFileRate(double BytesPerSecond, TimeSpan EstimatedRemaining);

/// <summary>Estimates only the remainder of the active, measurably growing stage. Recreate for each file.</summary>
public sealed class StagedFileRateEstimator
{
    private static readonly TimeSpan MinimumWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(2);
    private long? _firstBytes;
    private long _lastBytes;
    private TimeSpan _firstAt, _lastGrowthAt, _observedAt;
    private int _increases;

    public StagedFileRate? Observe(long? stagedBytes, long plannedBytes, TimeSpan elapsed)
    {
        if (stagedBytes is not long bytes || bytes < 0 || bytes >= plannedBytes || elapsed < TimeSpan.Zero)
        {
            _firstBytes = null;
            return null;
        }
        if (_firstBytes is null || bytes < _lastBytes || elapsed <= _observedAt || elapsed - _lastGrowthAt >= StaleAfter)
        {
            _firstBytes = _lastBytes = bytes;
            _firstAt = _lastGrowthAt = _observedAt = elapsed;
            _increases = 0;
            return null;
        }
        _observedAt = elapsed;
        if (bytes > _lastBytes) { _lastBytes = bytes; _lastGrowthAt = elapsed; _increases++; }
        TimeSpan window = elapsed - _firstAt;
        if (window < MinimumWindow || _increases < 2) return null;
        double rate = (bytes - _firstBytes.Value) / window.TotalSeconds;
        double seconds = (plannedBytes - bytes) / rate;
        if (!double.IsFinite(seconds) || seconds >= TimeSpan.MaxValue.TotalSeconds / 2) return null;
        return new(rate, TimeSpan.FromSeconds(seconds));
    }
}
