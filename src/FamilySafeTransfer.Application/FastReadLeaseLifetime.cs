namespace FamilySafeTransfer.Application;

/// <summary>One in-memory revocation marker. It supports, but cannot substitute for, an owned live USB lease.</summary>
public sealed class FastReadLeaseLifetime : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenRegistration[] _linked;
    private readonly object _gate = new();
    private Task? _stopping;
    private Task? _disposal;
    private int _revoked;

    public FastReadLeaseLifetime(CancellationToken operation, CancellationToken shutdown, CancellationToken usbIsolation)
    {
        RevocationToken = _stop.Token;
        _linked = [Link(operation), Link(shutdown), Link(usbIsolation)];
    }

    public Guid Generation { get; } = Guid.NewGuid();
    public CancellationToken RevocationToken { get; }

    public Guid? ReadCurrentGeneration() => Volatile.Read(ref _revoked) == 0 ? Generation : null;

    public void Revoke()
    {
        lock (_gate) { _ = BeginStop(); }
    }

    private CancellationTokenRegistration Link(CancellationToken token) =>
        token.UnsafeRegister(static (state, _) => ((FastReadLeaseLifetime)state!).Revoke(), this);

    private Task BeginStop()
    {
        Volatile.Write(ref _revoked, 1);
        // Mark cancelled synchronously, but never run a consumer's callback inside the owner's locks.
        return _stopping ??= _stop.CancelAsync();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposal is not null) return new(_disposal);
            Task stopped = BeginStop();
            // Retirement of the source registrations can wait for their callbacks. Do not do so under _gate.
            _disposal = Task.Run(async () =>
            {
                try { await stopped.ConfigureAwait(false); }
                finally
                {
                    foreach (CancellationTokenRegistration registration in _linked) registration.Dispose();
                    _stop.Dispose();
                }
            });
            return new(_disposal);
        }
    }
}
