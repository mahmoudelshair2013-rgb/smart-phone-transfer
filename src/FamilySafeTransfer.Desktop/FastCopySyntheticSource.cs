#if FST_FAST_COPY_UI_LAB || FST_FAST_COPY_MAIN_WINDOW_LAB
using System.Security.Cryptography;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Desktop;

internal sealed class FastCopySyntheticSource : IFastDownloadExecutionSource, IAndroidDestination
{
    internal static readonly DeviceIdentity Device = new("SYNTHETIC-UI", "17", "Synthetic USB selection");
    internal static readonly CanonicalAndroidPath Root = CanonicalAndroidPath.Parse("/storage/emulated/0/SmartPhoneTransfer-SyntheticUI");
    internal const string EqualName = "01-existing.bin";
    internal const string DifferentName = "02-conflict.bin";
    internal const string NewName = "03-new.bin";
    internal static readonly byte[] Existing = "same"u8.ToArray();
    internal static readonly byte[] OldConflict = "old!"u8.ToArray();
    private readonly Dictionary<string, (long Index, byte[] Bytes)> _files = new(StringComparer.Ordinal);
    internal int ContentReads { get; private set; }
    internal int StrictPayloads { get; private set; }
    internal int FastPayloads { get; private set; }
    internal Action? BeforeFastReceipt { get; set; }

    internal FastCopySyntheticSource()
    {
        var payload = new byte[2 * 1024 * 1024 + 7];
        new Random(1173).NextBytes(payload);
        _files.Add(Root.Canonical + "/" + EqualName, (1, Existing));
        _files.Add(Root.Canonical + "/" + DifferentName, (2, "new!"u8.ToArray()));
        _files.Add(Root.Canonical + "/" + NewName, (3, payload));
    }

    internal AndroidDirectoryEntry[] Selection() => _files.Keys.Select(path => new AndroidDirectoryEntry(
        CanonicalAndroidPath.Parse(path), AndroidDirectoryEntryKind.File)).ToArray();

    internal byte[] Bytes(string name) => _files[Root.Canonical + "/" + name].Bytes;

    private static void Confirm(JobId job, DeviceIdentity device, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (job.Value == Guid.Empty || device != Device) throw new DomainException("SYNTHETIC_FAST_UI_IDENTITY_CHANGED");
    }

    public ValueTask RequireSessionAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CancellationToken token)
    {
        Confirm(job, device, token);
        if (root.Canonical != Root.Canonical) throw new DomainException("SYNTHETIC_FAST_UI_ROOT_CHANGED");
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CancellationToken token)
    {
        Confirm(job, device, token);
        if (root.Canonical != Root.Canonical) throw new DomainException("SYNTHETIC_FAST_UI_ROOT_CHANGED");
        return ValueTask.FromResult<IReadOnlyList<AndroidDirectoryEntry>>(Selection());
    }

    public ValueTask<AndroidFileStamp> ReadSourceStampAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CanonicalAndroidPath file, CancellationToken token)
    {
        _ = RequireSessionAsync(job, device, root, token);
        var data = _files[file.Canonical];
        return ValueTask.FromResult(new AndroidFileStamp(1, (ulong)data.Index, data.Bytes.LongLength, 10, 11));
    }

    public ValueTask<FileEvidence> ReadEvidenceAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token)
    {
        Confirm(job, device, token);
        ContentReads++;
        byte[] bytes = _files[path.Canonical].Bytes;
        return ValueTask.FromResult(new FileEvidence(bytes.LongLength, new(Convert.ToHexStringLower(SHA256.HashData(bytes))), DateTimeOffset.UtcNow, "Synthetic/SHA256"));
    }

    public async ValueTask PullToOwnedStageAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, StageHandle stage, CancellationToken token)
    {
        Confirm(job, device, token);
        StrictPayloads++;
        await using FileStream output = new(stage.OpaquePath, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite);
        await output.WriteAsync(_files[path.Canonical].Bytes, token);
    }

    public ValueTask<IFastDownloadPayload> OpenPayloadAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CanonicalAndroidPath file, long expectedLength, CancellationToken token)
    {
        _ = RequireSessionAsync(job, device, root, token);
        byte[] data = _files[file.Canonical].Bytes;
        if (expectedLength != data.LongLength) throw new IOException("SYNTHETIC_FAST_UI_BAD_LENGTH");
        FastPayloads++;
        return ValueTask.FromResult<IFastDownloadPayload>(new Payload(data, BeforeFastReceipt));
    }

    public ValueTask PushToOwnedStageAsync(JobId job, DeviceIdentity device, string path, StageHandle stage, CancellationToken token) => throw ReadOnly();
    public ValueTask PreflightAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, long size, AndroidPublicationPolicy policy, CancellationToken token) => throw ReadOnly();
    public ValueTask EnsureDirectoryAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw ReadOnly();
    public ValueTask<StageHandle> CreateStageAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw ReadOnly();
    public ValueTask<CommitResult> PublishAsync(JobId job, DeviceIdentity device, StageHandle stage, CanonicalAndroidPath path, FileEvidence expected, CancellationToken token) => throw ReadOnly();

    private static InvalidOperationException ReadOnly() => new("SYNTHETIC_FAST_UI_ANDROID_IS_READ_ONLY");

    private sealed class Payload(byte[] bytes, Action? onReceipt) : IFastDownloadPayload
    {
        public Stream Content { get; } = new MemoryStream(bytes, writable: false);
        public ValueTask RequireCompleteAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); onReceipt?.Invoke(); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => Content.DisposeAsync();
    }
}
#endif
