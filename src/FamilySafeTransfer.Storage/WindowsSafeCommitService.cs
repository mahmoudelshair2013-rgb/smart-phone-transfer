using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

/// <summary>Pins the selected ordinary local directory chain while the caller holds the scope.</summary>
public static class WindowsTransferDestinationScope
{
    public static IDisposable Hold(string approvedDirectory, Action? stopOnUnconfirmedScope = null)
        => Open(approvedDirectory, stopOnUnconfirmedScope);

    internal static WindowsAncestorReadLease Open(string approvedDirectory, Action? stopOnUnconfirmedScope)
    {
        try { return OpenCore(approvedDirectory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DomainException or ArgumentException)
        {
            stopOnUnconfirmedScope?.Invoke();
            throw;
        }
    }

    private static WindowsAncestorReadLease OpenCore(string approvedDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedDirectory);
        if (!Path.IsPathFullyQualified(approvedDirectory) || approvedDirectory.StartsWith("\\\\", StringComparison.Ordinal)
            || approvedDirectory.Any(char.IsControl))
            throw new DomainException("The transfer destination must be a fully qualified local directory.");
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedDirectory));
        string root = Path.GetPathRoot(fullPath)!;
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new DomainException("The transfer destination must be on an admitted local volume.");
        return WindowsAncestorReadLease.OpenDirectoryChain(fullPath, transferWrites: true);
    }
}

public sealed class WindowsStageAllocator(Action? stopOnUnconfirmedScope = null) : IReservedWindowsStageAllocator,
    IWindowsDestinationSpaceReader, IWindowsDestinationScopeGuard, IRetainedWindowsStageFactory
{
    private const int MaximumAllocationAttempts = 10;

    public IDisposable HoldDestinationDirectory(string approvedDirectory) =>
        WindowsTransferDestinationScope.Hold(approvedDirectory, stopOnUnconfirmedScope);

    public ValueTask<DestinationSpaceObservation> ReadDestinationSpaceAsync(TransferManifest manifest, CancellationToken cancellationToken)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(WindowsDestinationSpace.Read(manifest)); }

    async ValueTask<IRetainedWindowsStage> IRetainedWindowsStageFactory.CreateRetainedAsync(
        StageCreationRequest request, CancellationToken cancellationToken) =>
        await CreateRetainedAsync(request, cancellationToken).ConfigureAwait(false);

    public async ValueTask<WindowsRetainedStage> CreateRetainedAsync(StageCreationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Manifest.Plan.Direction != TransferDirection.AndroidToWindows || request.Stage.Endpoint != EndpointKind.Windows)
            throw new DomainException("A retained Windows stage requires an approved download entry.");
        StageCreationRequest.ValidateObservation(request.Manifest, request.EntryIndex, request.Stage);
        string finalPath = WindowsCommitPathPolicy.ValidateFinalPath(request.ApprovedFinalPath);
        string stagePath = WindowsCommitPathPolicy.ValidateOwnedStage(request.Stage);
        string parentPath = Path.GetDirectoryName(finalPath)!;
        if (!string.Equals(parentPath, Path.GetDirectoryName(stagePath), StringComparison.OrdinalIgnoreCase))
            throw new DomainException("The retained stage is not a sibling of the approved destination.");
        WindowsAncestorReadLease parent = WindowsTransferDestinationScope.Open(parentPath, stopOnUnconfirmedScope);
        FileStream? file = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            file = WindowsNativePublication.CreateStageInParent(parent.ParentHandle, Path.GetFileName(stagePath), request.Entry.Length);
            WindowsFileObjectId identity = WindowsNativePublication.RequireOrdinarySingleLink(file.SafeFileHandle, stagePath);
            if (file.Length != 0) throw new IOException("WINDOWS_RETAINED_NEW_STAGE_NONEMPTY");
            file.Flush(flushToDisk: true);
            cancellationToken.ThrowIfCancellationRequested();
            return new WindowsRetainedStage(request, file, stagePath, finalPath, identity, parent, stopOnUnconfirmedScope);
        }
        catch (Exception exception)
        {
            try { if (file is not null) await file.DisposeAsync().ConfigureAwait(false); }
            finally { parent.Dispose(); }
            if (exception is IOException or UnauthorizedAccessException) stopOnUnconfirmedScope?.Invoke();
            throw;
        }
    }

    public async ValueTask<StageHandle> CreateReservedAsync(StageCreationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Stage.Endpoint != EndpointKind.Windows)
            throw new DomainException("A Windows allocator cannot create an Android reservation.");
        StageCreationRequest.ValidateObservation(request.Manifest, request.EntryIndex, request.Stage);
        string finalPath = WindowsCommitPathPolicy.ValidateFinalPath(request.ApprovedFinalPath);
        string stagePath = WindowsCommitPathPolicy.ValidateOwnedStage(request.Stage);
        using IDisposable destination = HoldDestinationDirectory(Path.GetDirectoryName(finalPath)!);
        // Never substitute a fresh name here: a different path requires a new durable intent.
        long stageLab = 0;
        SqliteTransferJournal.StartWindowsPipelineLab(ref stageLab);
        await using FileStream stream = new(stagePath, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
        SqliteTransferJournal.RecordWindowsPipelineLab(ref stageLab, "windowsCreateAndFlushStage");
        return request.Stage;
    }

    public async ValueTask<StageHandle> CreateAsync(
        JobId jobId,
        string approvedFinalPath,
        CancellationToken cancellationToken)
    {
        string finalPath = WindowsCommitPathPolicy.ValidateFinalPath(approvedFinalPath);
        string parentPath = Path.GetDirectoryName(finalPath)
            ?? throw new DomainException("The Windows destination has no parent directory.");
        using IDisposable destination = HoldDestinationDirectory(parentPath);

        for (int attempt = 1; attempt <= MaximumAllocationAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string ownershipToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            string stagePath = Path.Combine(
                parentPath,
                $".fst-stage-{jobId}-{ownershipToken}.part");
            try
            {
                await using FileStream stream = new(
                    stagePath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.Read | FileShare.Delete,
                    bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
                return new StageHandle(jobId, EndpointKind.Windows, stagePath, ownershipToken);
            }
            catch (IOException) when (attempt < MaximumAllocationAttempts)
            {
                // An exclusive-name collision receives a fresh cryptographic token.
            }
        }

        throw new IOException("Could not allocate an exclusive Windows staging file.");
    }
}

public sealed class WindowsSafeCommitService(Action? stopOnUnconfirmedScope = null) : ISafeCommitService
{
    public async ValueTask<CommitResult> PublishNoClobberAsync(
        CommitRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Direction != TransferDirection.AndroidToWindows
            || request.Stage.Endpoint != EndpointKind.Windows)
        {
            return new CommitResult(
                CommitOutcome.Unsupported,
                "WINDOWS_COMMIT_WRONG_ENDPOINT",
                "This service publishes only Android-to-Windows staging files.");
        }

        if (request.ExpectedLength < 0 || request.Stage.JobId != request.JobId)
        {
            throw new DomainException("The Windows commit request is not bound to its job evidence.");
        }

        string finalPath = WindowsCommitPathPolicy.ValidateFinalPath(request.ApprovedFinalPath);
        string stagePath = WindowsCommitPathPolicy.ValidateOwnedStage(request.Stage);
        string finalParent = Path.GetDirectoryName(finalPath)
            ?? throw new DomainException("The Windows destination has no parent directory.");
        string stageParent = Path.GetDirectoryName(stagePath)
            ?? throw new DomainException("The Windows stage has no parent directory.");
        if (!string.Equals(finalParent, stageParent, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException("The Windows stage must be a sibling of the approved destination.");
        }

        using WindowsAncestorReadLease destination = WindowsTransferDestinationScope.Open(finalParent, stopOnUnconfirmedScope);
        if (File.Exists(finalPath) || Directory.Exists(finalPath))
        {
            return new CommitResult(
                CommitOutcome.Conflict,
                "WINDOWS_FINAL_ALREADY_EXISTS",
                "The destination appeared before publication and was not overwritten.");
        }

        FileStream source;
        try { source = WindowsNativePublication.OpenStage(stagePath, request.ExpectedLength); }
        catch (IOException)
        {
            stopOnUnconfirmedScope?.Invoke();
            return new CommitResult(
                CommitOutcome.Uncertain,
                "WINDOWS_STAGE_MISSING_OR_REDIRECTED",
                "The staged file could not be opened with exclusive mutation ownership.");
        }

        await using FileStream stageStream = source;
        WindowsFileObjectId stageIdentity;
        try { stageIdentity = WindowsNativePublication.RequireOrdinarySingleLink(stageStream.SafeFileHandle, stagePath); }
        catch (IOException)
        {
            stopOnUnconfirmedScope?.Invoke();
            return new(CommitOutcome.Uncertain, "WINDOWS_STAGE_OBJECT_UNCONFIRMED",
                "The opened staged file is not an ordinary, single-name file in the approved folder.");
        }
        return await PublishOpenedAsync(request, stageStream, stageIdentity, destination, stagePath, finalPath,
            stopOnUnconfirmedScope, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<CommitResult> PublishOpenedAsync(CommitRequest request, FileStream stageStream,
        WindowsFileObjectId stageIdentity, WindowsAncestorReadLease destination, string stagePath, string finalPath,
        Action? stopOnUnconfirmedScope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (stageStream.Length != request.ExpectedLength)
        {
            return new CommitResult(
                CommitOutcome.Uncertain,
                "WINDOWS_STAGE_LENGTH_MISMATCH",
                "The staged length does not match the approved evidence.");
        }

        long publishLab = 0;
        SqliteTransferJournal.StartWindowsPipelineLab(ref publishLab);
        Sha256Digest stageDigest = await HashOpenStreamAsync(stageStream, cancellationToken).ConfigureAwait(false);
        SqliteTransferJournal.RecordWindowsPipelineLab(ref publishLab, "windowsPublishStageHash");
        if (stageDigest != request.ExpectedDigest || stageStream.Length != request.ExpectedLength
            || stageStream.Position != request.ExpectedLength)
        {
            return new CommitResult(
                CommitOutcome.Uncertain,
                "WINDOWS_STAGE_HASH_MISMATCH",
                "The staged SHA-256 does not match the approved evidence.");
        }

        stageStream.Flush(flushToDisk: true);
        SqliteTransferJournal.RecordWindowsPipelineLab(ref publishLab, "windowsPublishFlush");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _ = destination.ValidateAndCapture();
            if (WindowsNativePublication.RequireOrdinarySingleLink(stageStream.SafeFileHandle, stagePath) != stageIdentity)
                throw new IOException("WINDOWS_STAGE_OBJECT_CHANGED");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            stopOnUnconfirmedScope?.Invoke();
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
        int? error = WindowsNativePublication.RenameNoReplace(stageStream.SafeFileHandle,
            destination.ParentHandle, Path.GetFileName(finalPath));
        SqliteTransferJournal.RecordWindowsPipelineLab(ref publishLab, "windowsPublishMove");
        if (error is 80 or 183)
            return new(CommitOutcome.Conflict, "WINDOWS_FINAL_CLAIMED_CONCURRENTLY",
                "Another actor claimed the destination; the verified stage was retained.");
        if (error is not null)
        {
            stopOnUnconfirmedScope?.Invoke();
            return new(CommitOutcome.Uncertain, "WINDOWS_COMMIT_HANDLE_RENAME_UNCONFIRMED",
                FormattableString.Invariant($"Windows did not confirm object-bound publication (error {error}). Recovery inspection is required."));
        }

        Sha256Digest finalDigest;
        long finalLength;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = destination.ValidateAndCapture();
            if (WindowsNativePublication.RequireOrdinarySingleLink(stageStream.SafeFileHandle, finalPath) != stageIdentity)
                throw new IOException("WINDOWS_PUBLISHED_OBJECT_UNCONFIRMED");
            await using FileStream finalStream = WindowsNativePublication.OpenReadback(finalPath, request.ExpectedLength);
            if (WindowsNativePublication.RequireOrdinarySingleLink(finalStream.SafeFileHandle, finalPath) != stageIdentity)
                throw new IOException("WINDOWS_FINAL_IS_NOT_PUBLISHED_OBJECT");
            finalLength = finalStream.Length;
            finalDigest = await HashOpenStreamAsync(finalStream, cancellationToken).ConfigureAwait(false);
            if (finalStream.Length != finalLength || finalStream.Position != finalLength
                || WindowsNativePublication.RequireOrdinarySingleLink(finalStream.SafeFileHandle, finalPath) != stageIdentity)
                throw new IOException("WINDOWS_FINAL_OBJECT_CHANGED_DURING_READBACK");
            SqliteTransferJournal.RecordWindowsPipelineLab(ref publishLab, "windowsPublishFinalRead");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            stopOnUnconfirmedScope?.Invoke();
            return new CommitResult(
                CommitOutcome.Uncertain,
                "WINDOWS_FINAL_READBACK_FAILED",
                "The final path was published but could not be read back safely.");
        }

        if (finalLength != request.ExpectedLength || finalDigest != request.ExpectedDigest)
        {
            return new CommitResult(
                CommitOutcome.Uncertain,
                "WINDOWS_FINAL_READBACK_MISMATCH",
                "The final path readback did not match the approved stage.");
        }

        return new CommitResult(
            CommitOutcome.Published,
            "WINDOWS_NO_CLOBBER_PUBLISHED_AND_READ_BACK",
            "The sibling stage was published without replacement and the final bytes were read back.");
    }

    internal static async ValueTask<Sha256Digest> HashOpenStreamAsync(
        FileStream stream,
        CancellationToken cancellationToken)
    {
        stream.Position = 0;
        byte[] digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return new Sha256Digest(Convert.ToHexString(digest));
    }
}

public sealed class WindowsFileEvidenceReader : IWindowsFileEvidenceReader
{
    public async ValueTask<FileEvidence> ReadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        string fullPath = WindowsCommitPathPolicy.ValidateFinalPath(path);
        WindowsCommitPathPolicy.EnsureExistingLocalDirectoryChain(Path.GetDirectoryName(fullPath)
            ?? throw new DomainException("The evidence file has no local parent."));
        FileInfo info = new(fullPath);
        if (!info.Exists
            || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || info.Attributes.HasFlag(FileAttributes.Directory)
            || info.Attributes.HasFlag(FileAttributes.Offline))
        {
            throw new IOException("The evidence path is not an ordinary local file.");
        }

        await using FileStream stream = new(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: WindowsHashReadBuffer.ForLengthHint(info.Length),
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long lengthBefore = stream.Length;
        byte[] digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        long lengthAfter = stream.Length;
        if (lengthBefore != lengthAfter || stream.Position != lengthAfter)
        {
            throw new IOException("The file changed while SHA-256 evidence was being captured.");
        }

        return new FileEvidence(
            lengthAfter,
            new Sha256Digest(Convert.ToHexString(digest)),
            DateTimeOffset.UtcNow,
            "WindowsFileHandle/SHA-256");
    }
}

internal static class WindowsHashReadBuffer
{
    private const int MinimumBytes = 4 * 1024;
    private const int MaximumBytes = 1024 * 1024;

    // The pathname's length is an allocation hint only. SHA-256 still reads the opened stream to EOF, and the
    // caller's existing stream length, digest, durability and publication checks do not use this hint as evidence.
    internal static int ForLengthHint(long length) => (int)Math.Clamp(length, MinimumBytes, MaximumBytes);
}

internal static class WindowsCommitPathPolicy
{
    internal static string ValidateFinalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path)
            || path.StartsWith("\\\\", StringComparison.Ordinal)
            || path.Any(char.IsControl))
        {
            throw new DomainException("The Windows destination must be a fully qualified local path.");
        }

        string fullPath = Path.GetFullPath(path);
        string? fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new DomainException("The Windows destination must name a file.");
        }

        WindowsPathPolicy.ValidateSegment(fileName);
        return fullPath;
    }

    internal static string ValidateOwnedStage(StageHandle stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        if (stage.Endpoint != EndpointKind.Windows
            || stage.OwnershipToken.Length != 32
            || stage.OwnershipToken.Any(static character => !Uri.IsHexDigit(character)))
        {
            throw new DomainException("The Windows stage has invalid ownership evidence.");
        }

        string stagePath = ValidateFinalPath(stage.OpaquePath);
        string expectedFileName = $".fst-stage-{stage.JobId}-{stage.OwnershipToken}.part";
        if (!string.Equals(Path.GetFileName(stagePath), expectedFileName, StringComparison.Ordinal))
        {
            throw new DomainException("The Windows stage path does not match its ownership evidence.");
        }

        return stagePath;
    }

    internal static void EnsureExistingLocalDirectoryChain(string directoryPath)
    {
        string fullPath = Path.GetFullPath(directoryPath);
        string root = Path.GetPathRoot(fullPath)
            ?? throw new DomainException("The Windows destination has no local volume root.");
        if (root.StartsWith("\\\\", StringComparison.Ordinal))
        {
            throw new DomainException("Network destinations are outside the local-only release scope.");
        }

        DirectoryInfo? current = new(fullPath);
        List<DirectoryInfo> chain = [];
        while (current is not null
            && !string.Equals(current.FullName, root, StringComparison.OrdinalIgnoreCase))
        {
            chain.Add(current);
            current = current.Parent;
        }

        chain.Reverse();
        foreach (DirectoryInfo directory in chain)
        {
            directory.Refresh();
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new DomainException("The Windows destination contains a missing or redirected ancestor.");
            }
        }
    }
}
