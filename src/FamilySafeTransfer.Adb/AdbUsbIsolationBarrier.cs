namespace FamilySafeTransfer.Adb;

public enum AdbUsbStopReason
{
    None = 0,
    LinkUnconfirmed = 1,
    DestinationUnconfirmed = 2,
    EndpointSnapshotUnavailable = 3,
    EndpointPolicyRejected = 4,
    PrivateListenerUnconfirmed = 5,
    OwnedServerEnded = 6,
    ClientOwnershipUnconfirmed = 7,
    ServerStartupUnconfirmed = 8,
}

/// <summary>One-way decision for the lifetime of an application USB owner.</summary>
public sealed class AdbUsbIsolationBarrier
{
    public const string EvidenceCode = "USB_ISOLATION_BLOCKED";

    private readonly CancellationTokenSource _blocked = new();
    private int _reason;

    public AdbUsbStopReason StopReason => (AdbUsbStopReason)Volatile.Read(ref _reason);

    public bool IsBlocked => StopReason != AdbUsbStopReason.None;

    public CancellationToken BlockedToken => _blocked.Token;

    // Mark cancellation synchronously, but do not let callbacks delay closing the owned OS job.
    public void Block(AdbUsbStopReason reason = AdbUsbStopReason.LinkUnconfirmed)
    {
        if (reason == AdbUsbStopReason.None || !Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));
        _ = Interlocked.CompareExchange(ref _reason, (int)reason, (int)AdbUsbStopReason.None);
        _ = _blocked.CancelAsync();
    }

    internal void RequireAllowed()
    {
        if (IsBlocked) throw new InvalidOperationException(EvidenceCode);
    }
}
