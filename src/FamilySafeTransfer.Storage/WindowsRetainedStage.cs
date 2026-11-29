using System.Buffers;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>One live receive and at most one publication; disposal retains unresolved staging for inspection.</summary>
public sealed class WindowsRetainedStage : IRetainedWindowsStage
{
    private const int Fresh = 0, Receiving = 1, Sealed = 2, Spent = 3, Closed = 4;
    private const int ChunkBytes = 256 * 1024;
    private readonly StageCreationRequest _creation;
    private readonly FileStream _file;
    private readonly string _stagePath;
    private readonly string _finalPath;
    private readonly WindowsFileObjectId _identity;
    private readonly WindowsAncestorReadLease _parent;
    private readonly Action? _stopOnUnconfirmedScope;
    private int _state;
    private long _written;
    private FileEvidence? _evidence;

    internal WindowsRetainedStage(StageCreationRequest creation, FileStream file, string stagePath, string finalPath,
        WindowsFileObjectId identity, WindowsAncestorReadLease parent, Action? stopOnUnconfirmedScope)
    {
        _creation = creation; _file = file; _stagePath = stagePath; _finalPath = finalPath;
        _identity = identity; _parent = parent; _stopOnUnconfirmedScope = stopOnUnconfirmedScope;
    }

    public StageHandle Stage => _creation.Stage;
    public long WrittenBytes => Interlocked.Read(ref _written);

    public async ValueTask<FileEvidence> ReceiveAsync(Stream payload, Func<CancellationToken, ValueTask> requireReceipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(requireReceipt);
        if (Interlocked.CompareExchange(ref _state, Receiving, Fresh) != Fresh)
            throw new InvalidOperationException("WINDOWS_RETAINED_STAGE_NOT_FRESH");
        byte[]? rented = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireStage();
            FileEvidence anchor = _creation.Manifest.SourceEvidence[_creation.Entry.SourcePath];
            rented = ArrayPool<byte>.Shared.Rent(ChunkBytes);
            long remaining = anchor.Length;
            while (remaining != 0)
            {
                int requested = (int)Math.Min(ChunkBytes, remaining);
                int observed = await payload.ReadAsync(rented.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
                if (observed < 1 || observed > requested) throw new IOException("WINDOWS_RETAINED_PAYLOAD_LENGTH_UNCONFIRMED");
                cancellationToken.ThrowIfCancellationRequested();
                await _file.WriteAsync(rented.AsMemory(0, observed), cancellationToken).ConfigureAwait(false);
                remaining -= observed;
                Interlocked.Add(ref _written, observed);
            }
            if (await payload.ReadAsync(rented.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
                throw new IOException("WINDOWS_RETAINED_PAYLOAD_EXCESS");
            await requireReceipt(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _file.Flush(flushToDisk: true);
            RequireStage();
            Sha256Digest digest = await WindowsSafeCommitService.HashOpenStreamAsync(_file, cancellationToken).ConfigureAwait(false);
            if (_file.Length != anchor.Length || _file.Position != anchor.Length || digest != anchor.Digest)
                throw new IOException("WINDOWS_RETAINED_PAYLOAD_HASH_OR_LENGTH_MISMATCH");
            RequireStage();
            cancellationToken.ThrowIfCancellationRequested();
            FileEvidence evidence = new(anchor.Length, digest, DateTimeOffset.UtcNow, "WindowsRetainedHandle/SHA-256");
            _evidence = evidence;
            if (Interlocked.CompareExchange(ref _state, Sealed, Receiving) != Receiving)
                throw new IOException("WINDOWS_RETAINED_STAGE_CLOSED");
            return evidence;
        }
        catch
        {
            _ = Interlocked.CompareExchange(ref _state, Spent, Receiving);
            throw;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    public ValueTask<CommitResult> PublishAsync(PublicationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Interlocked.CompareExchange(ref _state, Spent, Sealed) != Sealed)
            throw new InvalidOperationException("WINDOWS_RETAINED_STAGE_NOT_SEALED_OR_ALREADY_USED");
        if (!ReferenceEquals(request.Creation, _creation) || !Equals(request.Staged, _evidence))
            throw new DomainException("Publication does not match the retained stage and its current evidence.");
        return WindowsSafeCommitService.PublishOpenedAsync(new(Stage.JobId, TransferDirection.AndroidToWindows, Stage,
            _finalPath, request.Staged.Digest, request.Staged.Length), _file, _identity, _parent, _stagePath, _finalPath,
            _stopOnUnconfirmedScope, cancellationToken);
    }

    private void RequireStage()
    {
        try
        {
            _ = _parent.ValidateAndCapture();
            if (WindowsNativePublication.RequireOrdinarySingleLink(_file.SafeFileHandle, _stagePath) != _identity)
                throw new IOException("WINDOWS_RETAINED_STAGE_IDENTITY_CHANGED");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _stopOnUnconfirmedScope?.Invoke();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, Closed) == Closed) return;
        try { await _file.DisposeAsync().ConfigureAwait(false); }
        finally { _parent.Dispose(); }
    }
}
