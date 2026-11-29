using System.Collections.ObjectModel;
using System.Security.Cryptography;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

public sealed record AdbAssetFingerprint(string FileName, long Length, Sha256Digest Digest)
{
    public AdbAssetFingerprint(string fileName, long length, string sha256)
        : this(fileName, length, new Sha256Digest(sha256))
    {
    }
}

public sealed class AdbBundleManifest
{
    public AdbBundleManifest(string version, IEnumerable<AdbAssetFingerprint> assets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(assets);
        Version = version.Trim();

        Dictionary<string, AdbAssetFingerprint> copiedAssets = new(StringComparer.OrdinalIgnoreCase);
        foreach (AdbAssetFingerprint asset in assets)
        {
            ArgumentNullException.ThrowIfNull(asset);
            if (Path.GetFileName(asset.FileName) != asset.FileName
                || asset.FileName.Any(char.IsControl)
                || asset.Length < 0
                || !copiedAssets.TryAdd(asset.FileName, asset))
            {
                throw new DomainException("ADB bundle manifest contains an invalid asset entry.");
            }
        }

        if (!copiedAssets.ContainsKey("adb.exe"))
        {
            throw new DomainException("ADB bundle manifest must identify adb.exe.");
        }

        Assets = new ReadOnlyDictionary<string, AdbAssetFingerprint>(copiedAssets);
    }

    public string Version { get; }

    public IReadOnlyDictionary<string, AdbAssetFingerprint> Assets { get; }

    public static AdbBundleManifest OfficialPlatformTools37_0_1 { get; } = new(
        "37.0.1",
        [
            new("adb.exe", 8_273_560, "b4a6b455702684652cccf7b46258b29e653538904359a58fd4931cf3ef286b3f"),
            new("AdbWinApi.dll", 108_184, "c1d653030b4bde65d3e07e4d0b0979e17be56df1436cdd15528630f27808050d"),
            new("AdbWinUsbApi.dll", 73_368, "0710e894d9b40f71a670c13c694079d564c92c1279da382cfe4850983aaebe1b"),
        ]);
}

public sealed class TrustedAdbBundle
{
    internal TrustedAdbBundle(
        string rootDirectory,
        string executablePath,
        string version,
        DateTimeOffset verifiedAtUtc)
    {
        RootDirectory = rootDirectory;
        ExecutablePath = executablePath;
        Version = version;
        VerifiedAtUtc = verifiedAtUtc;
    }

    public string RootDirectory { get; }

    public string ExecutablePath { get; }

    public string Version { get; }

    public DateTimeOffset VerifiedAtUtc { get; }
}

public static class AdbBundleTrustPolicy
{
    public static async ValueTask<TrustedAdbBundle> VerifyAsync(
        string bundleDirectory,
        AdbBundleManifest manifest,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentNullException.ThrowIfNull(manifest);
        string root = Path.GetFullPath(bundleDirectory);

        DirectoryInfo directory = new(root);
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException("ADB bundle directory is missing or redirected.");
        }

        foreach (AdbAssetFingerprint asset in manifest.Assets.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(root, asset.FileName);
            FileInfo file = new(path);
            if (!file.Exists
                || file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || file.Length != asset.Length)
            {
                throw new InvalidOperationException($"ADB asset '{asset.FileName}' failed structural verification.");
            }

            byte[] actualDigest;
            await using (FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                actualDigest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            }

            byte[] expectedDigest = Convert.FromHexString(asset.Digest.Value);
            if (!CryptographicOperations.FixedTimeEquals(expectedDigest, actualDigest))
            {
                throw new InvalidOperationException($"ADB asset '{asset.FileName}' failed SHA-256 verification.");
            }
        }

        return new TrustedAdbBundle(
            root,
            Path.Combine(root, "adb.exe"),
            manifest.Version,
            DateTimeOffset.UtcNow);
    }
}
