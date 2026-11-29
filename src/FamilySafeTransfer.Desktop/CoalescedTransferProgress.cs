using FamilySafeTransfer.Application;
using Microsoft.UI.Dispatching;

namespace FamilySafeTransfer.Desktop;

/// <summary>At most one pending UI snapshot, regardless of inventory size.</summary>
internal sealed class CoalescedTransferProgress : IProgress<BatchTransferProgress>, IDisposable
{
    private readonly DispatcherQueueTimer _timer;
    private readonly Action<BatchTransferProgress> _present;
    private BatchTransferProgress? _latest;
    private int _disposed;

    public CoalescedTransferProgress(DispatcherQueue dispatcher, Action<BatchTransferProgress> present)
    {
        _present = present;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(120);
        _timer.IsRepeating = true;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    public void Report(BatchTransferProgress value)
    {
        if (Volatile.Read(ref _disposed) == 0) Interlocked.Exchange(ref _latest, value);
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        BatchTransferProgress? value = Interlocked.Exchange(ref _latest, null);
        if (value is not null && Volatile.Read(ref _disposed) == 0) _present(value);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Stop();
        _timer.Tick -= OnTick;
        Interlocked.Exchange(ref _latest, null);
    }
}
