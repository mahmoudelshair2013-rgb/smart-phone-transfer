using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>The caller must supply a dedicated durable length-only ledger. No persisted row grants resume authority.</summary>
internal interface ILengthOnlyWindowsStageLedger
{
    // Must reject a second reservation for the same job and entry, even if proposed with another stage token.
    // Returning means the exact event was durably recorded. A successful historical row is never accepted here.
    public ValueTask BeginCreateAsync(LengthOnlyWindowsStageRequest request, CancellationToken token);
    public ValueTask ObserveCreatedAsync(LengthOnlyWindowsStageRequest request, WindowsFileObjectId identity, CancellationToken token);
    public ValueTask ObserveReceivedAsync(LengthOnlyWindowsStageRequest request, WindowsFileObjectId identity, long length, CancellationToken token);
}

/// <summary>One live retained temporary object only; this receipt is never a final name, a digest or publication authority.</summary>
internal sealed class WindowsLengthOnlyStageReceipt(WindowsFileObjectId identity, long receivedBytes)
{
    internal WindowsFileObjectId Identity { get; } = identity;
    internal long ReceivedBytes { get; } = receivedBytes;
    internal string Assurance => "LENGTH_ONLY_STAGE_CONTENT_NOT_VERIFIED";
}

/// <summary>A final-object observation from the live no-replace operation, never a content match or job-wide audit.</summary>
internal sealed class WindowsLengthOnlyPublicationReceipt(WindowsFileObjectId identity, long length)
{
    internal WindowsFileObjectId Identity { get; } = identity;
    internal long Length { get; } = length;
    internal string Assurance => "LENGTH_ONLY_PUBLISHED_CONTENT_NOT_VERIFIED";
}

/// <summary>Retains the temporary object. Only a deliberately publication-capable creation with the live ledger can rename it.</summary>
internal sealed class WindowsLengthOnlyRetainedStage : IAsyncDisposable
{
    private const int Fresh = 0, Receiving = 1, Sealed = 2, Retired = 3, Closed = 4, Publishing = 5;
    private readonly LengthOnlyWindowsStageRequest _request;
    private readonly ILengthOnlyWindowsStageLedger _ledger;
    private readonly SqliteLengthOnlyStageLedger? _publicationLedger;
    private readonly Func<CancellationToken, ValueTask> _requireCurrentLease;
    private readonly CancellationToken _leaseRevoked;
    private readonly WindowsAncestorReadLease _parent;
    private readonly FileStream _file;
    private readonly string _stagePath;
    private readonly WindowsFileObjectId _identity;
    private readonly Action? _stopOnUnconfirmedScope;
    private WindowsLengthOnlyStageReceipt? _sealed;
    private int _state;

    private WindowsLengthOnlyRetainedStage(LengthOnlyWindowsStageRequest request, ILengthOnlyWindowsStageLedger ledger,
        SqliteLengthOnlyStageLedger? publicationLedger,
        Func<CancellationToken, ValueTask> requireCurrentLease, CancellationToken leaseRevoked, WindowsAncestorReadLease parent,
        FileStream file, string stagePath, WindowsFileObjectId identity, Action? stopOnUnconfirmedScope)
    {
        _request = request; _ledger = ledger; _publicationLedger = publicationLedger; _requireCurrentLease = requireCurrentLease; _leaseRevoked = leaseRevoked;
        _parent = parent; _file = file; _stagePath = stagePath; _identity = identity; _stopOnUnconfirmedScope = stopOnUnconfirmedScope;
    }

    internal static ValueTask<WindowsLengthOnlyRetainedStage> CreateAsync(LengthOnlyWindowsStageRequest request,
        ILengthOnlyWindowsStageLedger ledger, Func<CancellationToken, ValueTask> requireCurrentLease, CancellationToken leaseRevoked,
        CancellationToken cancellationToken, Action? stopOnUnconfirmedScope = null) =>
        CreateCoreAsync(request, ledger, null, requireCurrentLease, leaseRevoked, cancellationToken, stopOnUnconfirmedScope);

    internal static ValueTask<WindowsLengthOnlyRetainedStage> CreateForPublicationAsync(LengthOnlyWindowsStageRequest request,
        SqliteLengthOnlyStageLedger ledger, Func<CancellationToken, ValueTask> requireCurrentLease, CancellationToken leaseRevoked,
        CancellationToken cancellationToken, Action? stopOnUnconfirmedScope = null) =>
        CreateCoreAsync(request, ledger, ledger, requireCurrentLease, leaseRevoked, cancellationToken, stopOnUnconfirmedScope);

    private static async ValueTask<WindowsLengthOnlyRetainedStage> CreateCoreAsync(LengthOnlyWindowsStageRequest request,
        ILengthOnlyWindowsStageLedger ledger, SqliteLengthOnlyStageLedger? publicationLedger,
        Func<CancellationToken, ValueTask> requireCurrentLease, CancellationToken leaseRevoked,
        CancellationToken cancellationToken, Action? stopOnUnconfirmedScope)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(requireCurrentLease);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The retained Fast stage requires Windows.");
        using var creating = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, leaseRevoked);
        CancellationToken token = creating.Token;
        token.ThrowIfCancellationRequested();
        publicationLedger?.RequirePublicationAdmission(request);
        string finalPath = WindowsCommitPathPolicy.ValidateFinalPath(request.ApprovedFinalPath);
        string stagePath = WindowsCommitPathPolicy.ValidateOwnedStage(request.Stage);
        string parentPath = Path.GetDirectoryName(finalPath)!;
        if (!finalPath.StartsWith(request.Admission.WindowsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(parentPath, Path.GetDirectoryName(stagePath), StringComparison.OrdinalIgnoreCase)
            || string.Equals(finalPath, stagePath, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("FAST_RETAINED_STAGE_SCOPE_NOT_BOUND");
        await requireCurrentLease(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        WindowsAncestorReadLease parent = WindowsTransferDestinationScope.Open(parentPath, stopOnUnconfirmedScope);
        FileStream? file = null;
        try
        {
            // This is a minimum per-file refusal, not a disk-space reservation or the job-wide metadata/evidence budget.
            DriveInfo volume = new(Path.GetPathRoot(parentPath)!);
            if (volume.DriveType != DriveType.Fixed || !string.Equals(volume.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new DomainException("FAST_RETAINED_STAGE_FIXED_NTFS_REQUIRED");
            if (volume.AvailableFreeSpace < request.ExpectedLength) throw new IOException("FAST_RETAINED_STAGE_SPACE_MINIMUM_UNAVAILABLE");
            request.ClaimAllocation();
            await ledger.BeginCreateAsync(request, token).ConfigureAwait(false);
            await requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ValidateParent(parent, stopOnUnconfirmedScope);
            file = publicationLedger is null
                ? WindowsNativePublication.CreateReceiveOnlyStageInParent(parent.ParentHandle, Path.GetFileName(stagePath), request.ExpectedLength)
                : WindowsNativePublication.CreateStageInParent(parent.ParentHandle, Path.GetFileName(stagePath), request.ExpectedLength);
            WindowsFileObjectId identity = CaptureLeaf(file, stagePath, stopOnUnconfirmedScope);
            if (file.Length != 0) throw new IOException("FAST_RETAINED_STAGE_NOT_EMPTY");
            file.Flush(flushToDisk: true);
            token.ThrowIfCancellationRequested();
            await ledger.ObserveCreatedAsync(request, identity, token).ConfigureAwait(false);
            await requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var stage = new WindowsLengthOnlyRetainedStage(request, ledger, publicationLedger, requireCurrentLease, leaseRevoked, parent,
                file, stagePath, identity, stopOnUnconfirmedScope);
            stage.RequireBoundObject();
            token.ThrowIfCancellationRequested();
            return stage;
        }
        catch
        {
            try { if (file is not null) await file.DisposeAsync().ConfigureAwait(false); }
            finally { parent.Dispose(); }
            throw;
        }
    }

    internal async ValueTask<WindowsLengthOnlyStageReceipt> ReceiveAsync(IFastDownloadPayload payload, CancellationToken cancellationToken,
        LengthOnlyReceiveProgress? progress = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (Interlocked.CompareExchange(ref _state, Receiving, Fresh) != Fresh)
            throw new InvalidOperationException("FAST_RETAINED_STAGE_NOT_FRESH");
        try
        {
            using var receiving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _leaseRevoked);
            CancellationToken token = receiving.Token;
            token.ThrowIfCancellationRequested();
            RequireBoundObject();
            LengthOnlyReceiveResult length = await LengthOnlyDownloadReceiver.ReceiveAsync(payload.Content, _file, _request.ExpectedLength,
                payload.RequireCompleteAsync, _requireCurrentLease, _leaseRevoked, token, progress).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _file.Flush(flushToDisk: true);
            RequireBoundObject();
            if (_file.Length != length.ReceivedBytes) throw new IOException("FAST_RETAINED_STAGE_LENGTH_CHANGED");
            await _requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await _ledger.ObserveReceivedAsync(_request, _identity, length.ReceivedBytes, token).ConfigureAwait(false);
            await _requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireBoundObject();
            WindowsLengthOnlyStageReceipt receipt = new(_identity, length.ReceivedBytes);
            _sealed = receipt;
            if (Interlocked.CompareExchange(ref _state, Sealed, Receiving) != Receiving)
                throw new IOException("FAST_RETAINED_STAGE_CLOSED_DURING_RECEIVE");
            return receipt;
        }
        catch
        {
            _ = Interlocked.CompareExchange(ref _state, Retired, Receiving);
            throw;
        }
    }

    internal async ValueTask<WindowsLengthOnlyPublicationReceipt> PublishAsync(WindowsLengthOnlyStageReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (_publicationLedger is not { } ledger) throw new InvalidOperationException("FAST_RETAINED_STAGE_RECEIVE_ONLY");
        if (Interlocked.CompareExchange(ref _state, Publishing, Sealed) != Sealed)
            throw new InvalidOperationException("FAST_RETAINED_STAGE_NOT_SEALED_OR_SPENT");
        bool renameEntered = false;
        bool confirmedCollision = false;
        try
        {
            if (!ReferenceEquals(_sealed, receipt)) throw new DomainException("FAST_PUBLICATION_RECEIPT_NOT_BOUND");
            using var publishing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _leaseRevoked);
            CancellationToken token = publishing.Token;
            await _requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireBoundObject();
            if (_file.Length != receipt.ReceivedBytes) throw new IOException("FAST_PUBLICATION_STAGE_LENGTH_CHANGED");
            await ledger.BeginPublicationAsync(_request, _identity, receipt.ReceivedBytes, token).ConfigureAwait(false);
            await _requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireBoundObject();
            if (_file.Length != receipt.ReceivedBytes) throw new IOException("FAST_PUBLICATION_STAGE_LENGTH_CHANGED");
            token.ThrowIfCancellationRequested();

            renameEntered = true;
            int? result = WindowsNativePublication.RenameNoReplace(_file.SafeFileHandle, _parent.ParentHandle, Path.GetFileName(_request.ApprovedFinalPath));
            if (result is 80 or 183)
            {
                RequireBoundObject();
                confirmedCollision = true;
                throw new IOException("FAST_PUBLICATION_FINAL_NAME_ALREADY_CLAIMED");
            }
            if (result is not null) throw new IOException("FAST_PUBLICATION_RENAME_UNCONFIRMED");

            await _requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireFinalObservation(receipt.ReceivedBytes);
            await ledger.ObserveFinalAsync(_request, _identity, receipt.ReceivedBytes, token).ConfigureAwait(false);
            await _requireCurrentLease(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireFinalObservation(receipt.ReceivedBytes);
            token.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _state, Retired, Publishing) != Publishing)
                throw new IOException("FAST_PUBLICATION_STAGE_CLOSED_DURING_COMMIT");
            return new(_identity, receipt.ReceivedBytes);
        }
        catch (Exception error) when (renameEntered && !confirmedCollision && (error is IOException or UnauthorizedAccessException
            or OperationCanceledException or InvalidOperationException or DomainException))
        {
            // Do not call the native operation again, or remove either name. The final object may exist already.
            _stopOnUnconfirmedScope?.Invoke();
            throw new IOException("FAST_PUBLICATION_EFFECT_REQUIRES_REVIEW");
        }
        finally { _ = Interlocked.CompareExchange(ref _state, Retired, Publishing); }
    }

    private void RequireFinalObservation(long length)
    {
        ValidateParent(_parent, _stopOnUnconfirmedScope);
        string path = _request.ApprovedFinalPath;
        if (WindowsNativePublication.RequireOrdinarySingleLink(_file.SafeFileHandle, path) != _identity || _file.Length != length)
            throw new IOException("FAST_PUBLICATION_FINAL_HANDLE_UNCONFIRMED");
        using FileStream independent = WindowsNativePublication.OpenReadback(path, length);
        if (WindowsNativePublication.RequireOrdinarySingleLink(independent.SafeFileHandle, path) != _identity || independent.Length != length)
            throw new IOException("FAST_PUBLICATION_FINAL_READBACK_UNCONFIRMED");
        try { using var unexpected = WindowsReadPathNative.OpenExisting(_stagePath, directory: false); }
        catch (FileNotFoundException) { return; }
        throw new IOException("FAST_PUBLICATION_OLD_STAGE_NAME_UNCONFIRMED");
    }

    private void RequireBoundObject()
    {
        ValidateParent(_parent, _stopOnUnconfirmedScope);
        if (CaptureLeaf(_file, _stagePath, _stopOnUnconfirmedScope) == _identity) return;
        _stopOnUnconfirmedScope?.Invoke();
        throw new IOException("FAST_RETAINED_STAGE_OBJECT_CHANGED");
    }

    private static void ValidateParent(WindowsAncestorReadLease parent, Action? refuse)
    {
        try { _ = parent.ValidateAndCapture(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException)
        { refuse?.Invoke(); throw; }
    }

    private static WindowsFileObjectId CaptureLeaf(FileStream file, string exactPath, Action? refuse)
    {
        try { return WindowsNativePublication.RequireOrdinarySingleLink(file.SafeFileHandle, exactPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DomainException)
        { refuse?.Invoke(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, Closed) == Closed) return;
        try { await _file.DisposeAsync().ConfigureAwait(false); }
        finally { _parent.Dispose(); }
    }
}
