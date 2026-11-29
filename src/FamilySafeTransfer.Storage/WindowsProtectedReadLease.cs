using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

public sealed record WindowsProtectedReadObservation(FileEvidence File, FileObjectIdentityEvidence Identity, FileNamespaceEvidence Namespace);

/// <summary>Owns one read-only file handle. Protection ends on disposal; returned evidence is never a live lease.</summary>
public sealed class WindowsProtectedReadLease : IAsyncDisposable
{
    private readonly ReconciliationTarget _target;
    private readonly FileStream _stream;
    private readonly IWindowsHandleInformationReader _informationReader;
    private readonly WindowsHandleInformation _opened;
    private readonly WindowsAncestorReadLease _ancestors;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    private WindowsProtectedReadLease(ReconciliationTarget target, FileStream stream, IWindowsHandleInformationReader reader,
        WindowsHandleInformation opened, WindowsAncestorReadLease ancestors)
    { _target = target; _stream = stream; _informationReader = reader; _opened = opened; _ancestors = ancestors; }

    public static WindowsProtectedReadLease Open(ReconciliationTarget target, IWindowsHandleInformationReader? informationReader = null,
        IWindowsHandleInformationReader? ancestorInformationReader = null, IWindowsOpenedPathReader? openedPathReader = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("A protected Windows read requires Windows.");
        if (target.Endpoint.Kind != EndpointKind.Windows) throw new DomainException("A Windows read lease cannot inspect an Android mapping.");
        string path = WindowsCommitPathPolicy.ValidateFinalPath(target.Path);
        if (path != target.Path) throw new DomainException("The read lease target is not canonical.");
        WindowsAncestorReadLease ancestors = WindowsAncestorReadLease.Open(target,
            ancestorInformationReader ?? new WindowsHandleInformationReader(), openedPathReader ?? new WindowsOpenedPathReader());
        FileStream? stream = null;
        Microsoft.Win32.SafeHandles.SafeFileHandle? handle = null;
        try
        {
            handle = WindowsReadPathNative.OpenExisting(path, directory: false);
            // The stream retains this safe-handle object and closes it on disposal.
            stream = new FileStream(handle, FileAccess.Read, 1024 * 1024, isAsync: true);
            IWindowsHandleInformationReader reader = informationReader ?? new WindowsHandleInformationReader();
            WindowsHandleInformation opened = reader.Read(stream.SafeFileHandle);
            RequireOrdinary(opened); ancestors.RequirePath(stream.SafeFileHandle, path);
            return new(target, stream, reader, opened, ancestors);
        }
        catch { stream?.Dispose(); handle?.Dispose(); ancestors.Dispose(); throw; }
    }

    public async ValueTask<WindowsProtectedReadObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this); cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset started = DateTimeOffset.UtcNow;
            _ = _ancestors.ValidateAndCapture(); _ancestors.RequirePath(_stream.SafeFileHandle, _target.Path);
            WindowsHandleInformation before = _informationReader.Read(_stream.SafeFileHandle);
            RequireSame(_opened, before);
            _stream.Position = 0;
            long length = _stream.Length;
            byte[] bytes = await SHA256.HashDataAsync(_stream, cancellationToken).ConfigureAwait(false);
            if (_stream.Length != length || _stream.Position != length) throw new IOException("WINDOWS_HANDLE_LENGTH_CHANGED_DURING_READ");
            WindowsHandleInformation after = _informationReader.Read(_stream.SafeFileHandle);
            RequireSame(before, after); _ancestors.RequirePath(_stream.SafeFileHandle, _target.Path);
            IReadOnlyList<WindowsDirectoryAnchor> anchors = _ancestors.ValidateAndCapture(); cancellationToken.ThrowIfCancellationRequested();
            FileEvidence file = new(length, new(Convert.ToHexStringLower(bytes)), DateTimeOffset.UtcNow, "WindowsReadHandle/SHA-256");
            DateTimeOffset completed = DateTimeOffset.UtcNow;
            FileObjectIdentityEvidence identity = after.Identity is { } id
                ? FileObjectIdentityEvidence.WindowsRead(_target, file, id.VolumeHex, id.FileIdHex, started, completed)
                : FileObjectIdentityEvidence.Unavailable(_target, file, "WINDOWS_NATIVE_FILE_ID_UNAVAILABLE");
            FileNamespaceEvidence binding = FileNamespaceEvidence.WindowsRead(_target, file, anchors, started, completed);
            return new(file, identity, binding);
        }
        finally { _gate.Release(); }
    }

    private static void RequireOrdinary(WindowsHandleInformation information)
    {
        if (information is null) throw new IOException("WINDOWS_HANDLE_INFORMATION_MISSING");
        if ((information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
            throw new IOException("WINDOWS_OPEN_HANDLE_TYPE_UNSUPPORTED");
    }
    private static void RequireSame(WindowsHandleInformation before, WindowsHandleInformation after)
    {
        RequireOrdinary(before); RequireOrdinary(after);
        if (before.Identity != after.Identity) throw new IOException("WINDOWS_HANDLE_ID_CHANGED_OR_UNAVAILABLE");
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            try { await _stream.DisposeAsync().ConfigureAwait(false); }
            finally { _ancestors.Dispose(); }
        }
        finally { _gate.Release(); }
    }
}
