using System.Buffers;

namespace FamilySafeTransfer.Application;

/// <summary>A presentation counter for acknowledged writes, never a reception or publication receipt.</summary>
public sealed class LengthOnlyReceiveProgress
{
    private long _written;
    public long WrittenBytes => Volatile.Read(ref _written);
    internal void ObserveWritten(long written) => Volatile.Write(ref _written, written);
}

/// <summary>Completed stream reception only: no content comparison, storage flush or publication evidence.</summary>
public sealed class LengthOnlyReceiveResult
{
    internal LengthOnlyReceiveResult(long receivedBytes) => ReceivedBytes = receivedBytes;

    public long ReceivedBytes { get; }
    public string Assurance => "LENGTH_ONLY_RECEIVE_CONTENT_NOT_VERIFIED";
}

/// <summary>
/// Receives into a caller-owned, exclusively retained, initially empty private stream.
/// This helper does not establish stream ownership, source/session authorization or filesystem identity.
/// It leaves both streams open and grants no publication, replay, cleanup or strict-verification authority.
/// </summary>
public static class LengthOnlyDownloadReceiver
{
    private const int BufferBytes = 256 * 1024;

    public static async ValueTask<LengthOnlyReceiveResult> ReceiveAsync(Stream payload, Stream privateDestination,
        long expectedLength, Func<CancellationToken, ValueTask> requireTransportReceipt,
        Func<CancellationToken, ValueTask> requireActiveLease, CancellationToken leaseRevoked,
        CancellationToken cancellationToken, LengthOnlyReceiveProgress? progress = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(privateDestination);
        ArgumentNullException.ThrowIfNull(requireTransportReceipt);
        ArgumentNullException.ThrowIfNull(requireActiveLease);
        if (expectedLength < 0) throw new ArgumentOutOfRangeException(nameof(expectedLength));
        if (ReferenceEquals(payload, privateDestination) || !payload.CanRead || !privateDestination.CanWrite
            || !privateDestination.CanSeek)
            throw new ArgumentException("Length-only reception requires separate readable and empty seekable writable streams.");

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, leaseRevoked);
        CancellationToken token = linked.Token;
        token.ThrowIfCancellationRequested();
        RequireEmptyDestination(privateDestination);
        await requireActiveLease(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // The asynchronous lease check may have yielded. Refuse unexpected stream use before writing.
        RequireEmptyDestination(privateDestination);

        byte[] rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            long remaining = expectedLength;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int asked = (int)Math.Min(BufferBytes, remaining);
                int read = await payload.ReadAsync(rented.AsMemory(0, asked), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (read is < 1 || read > asked) throw new IOException("LENGTH_ONLY_PAYLOAD_SHORT_OR_INVALID");
                await privateDestination.WriteAsync(rented.AsMemory(0, read), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                remaining -= read;
                progress?.ObserveWritten(expectedLength - remaining);
            }

            token.ThrowIfCancellationRequested();
            int extra = await payload.ReadAsync(rented.AsMemory(0, 1), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (extra != 0) throw new IOException("LENGTH_ONLY_PAYLOAD_EXCESS");
            await requireTransportReceipt(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await requireActiveLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (privateDestination.Position != expectedLength || privateDestination.Length != expectedLength)
                throw new IOException("LENGTH_ONLY_DESTINATION_LENGTH_UNCONFIRMED");
            token.ThrowIfCancellationRequested();
            return new(expectedLength);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private static void RequireEmptyDestination(Stream destination)
    {
        if (destination.Position != 0 || destination.Length != 0)
            throw new IOException("LENGTH_ONLY_DESTINATION_NOT_EMPTY");
    }
}
