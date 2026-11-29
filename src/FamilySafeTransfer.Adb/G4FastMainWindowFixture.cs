#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Read-only entrance for the exact previous synthetic USB fixture, not a general source factory.</summary>
public static class G4FastMainWindowFixture
{
    private const string FixtureId = "abe91daa6be8d5f3a9e2bea79fcb6003";
    public static CanonicalAndroidPath Root { get; } = CanonicalAndroidPath.Parse("/storage/emulated/0/SmartPhoneTransfer-batch-test-" + FixtureId);
    private static readonly AndroidDirectoryEntry[] Expected = Enumerable.Range(0, 100).Select(index => new AndroidDirectoryEntry(
        CanonicalAndroidPath.Parse(Root.Canonical + "/" + FormattableString.Invariant($"many-{index:D3}.bin")), AndroidDirectoryEntryKind.File)).ToArray();
    private static readonly string[] Digests = ["3480c628976ec15ea2ea2b3d8f24e2a7fd624c73c9f70b51d392b1d11c516a2f",
        "97c7f5d14ba50e445b6690c9fdb46f798d32034221f58c86364214b4a99b28b0", "363a9f01958940b0cb0563bc935f5e70e9859dcb5f60d52b322f3da8b44d47f5"];
    public static IReadOnlyList<AndroidDirectoryEntry> Selection { get; } = Array.AsReadOnly(Expected[..3]);

    public static IFastDownloadExecutionSource Open(TrustedAdbBundle bundle, AdbPrivateServer server, DeviceIdentity device) =>
        G4FastDownloadSourceLab.BindWithLocalStampChannelLab(bundle, server, device,
            G4FastDownloadScopeLab.FromExistingSyntheticComparison(Root, FixtureId, Selection));

    public static IAndroidTransport RestrictStrictSource(IAndroidTransport source, DeviceIdentity device) => new StrictScope(source, device);

    public static async Task RequireExactSourceAsync(IAndroidTransport source, DeviceIdentity device, CancellationToken token)
    {
        JobId admission = JobId.New();
        Scope().RequireExactListing(Root, await source.InventoryAsync(admission, device, Root, token).ConfigureAwait(false));
        for (int i = 0; i < Selection.Count; ++i)
        {
            FileEvidence actual = await source.ReadEvidenceAsync(admission, device, Selection[i].Path, token).ConfigureAwait(false);
            if (actual.Length != 256 * 1024 || actual.Digest.Value != Digests[i])
                throw new IOException("FAST_MAIN_USB_EXACT_SYNTHETIC_SOURCE_MISMATCH");
        }
    }

    public static string ExpectedDigest(int index) => Digests[index];

    private static G4FastDownloadScopeLab Scope() => G4FastDownloadScopeLab.FromExistingSyntheticComparison(Root, FixtureId, Expected);

    private sealed class StrictScope(IAndroidTransport source, DeviceIdentity device) : IAndroidTransport
    {
        public async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity selected, CanonicalAndroidPath directory, CancellationToken token)
        {
            if (selected != device || directory.Canonical != Root.Canonical) throw new DomainException("FAST_MAIN_STRICT_DIRECTORY_NOT_SCOPED");
            return Scope().RequireExactListing(directory, await source.InventoryAsync(job, selected, directory, token).ConfigureAwait(false));
        }

        public ValueTask<FileEvidence> ReadEvidenceAsync(JobId job, DeviceIdentity selected, CanonicalAndroidPath file, CancellationToken token)
        {
            RequireFile(selected, file);
            return source.ReadEvidenceAsync(job, selected, file, token);
        }

        public ValueTask PullToOwnedStageAsync(JobId job, DeviceIdentity selected, CanonicalAndroidPath file, StageHandle stage, CancellationToken token)
        {
            RequireFile(selected, file);
            return source.PullToOwnedStageAsync(job, selected, file, stage, token);
        }

        public ValueTask PushToOwnedStageAsync(JobId job, DeviceIdentity selected, string sourcePath, StageHandle stage, CancellationToken token) =>
            throw new NotSupportedException("FAST_MAIN_PHONE_IS_READ_ONLY");

        private void RequireFile(DeviceIdentity selected, CanonicalAndroidPath file)
        {
            if (selected != device || !Selection.Any(row => row.Path.Canonical == file.Canonical))
                throw new DomainException("FAST_MAIN_STRICT_FILE_NOT_SCOPED");
        }
    }
}
#endif
