using System.Security.Cryptography;

namespace FamilySafeTransfer.Adb;

public sealed record NativeCommitHelperAsset(string ResourceName, int Length, string Sha256)
{
    public byte[] ReadVerifiedBytes()
    {
        using Stream stream = typeof(NativeCommitHelperAssets).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("The Android publication helper resource is missing.");
        if (stream.Length != Length)
        {
            throw new InvalidDataException("The Android publication helper length is not trusted.");
        }

        byte[] bytes = new byte[Length];
        stream.ReadExactly(bytes);
        byte[] expected = Convert.FromHexString(Sha256);
        byte[] actual = SHA256.HashData(bytes);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
        {
            throw new InvalidDataException("The Android publication helper SHA-256 is not trusted.");
        }

        return bytes;
    }
}

public static class NativeCommitHelperAssets
{
    public static NativeCommitHelperAsset ForAbi(string abi) => abi.Trim() switch
    {
        "arm64-v8a" => new NativeCommitHelperAsset(
            "FamilySafeTransfer.Adb.Native.safe-commit-arm64.bin",
            8904,
            "8b15c9a2378fa0f5a3beabef094f09b844335de05ab9ebb707cce5dcd5eae27c"),
        "armeabi-v7a" or "armeabi" => new NativeCommitHelperAsset(
            "FamilySafeTransfer.Adb.Native.safe-commit-arm.bin",
            8688,
            "dfe3aeb07ea6628c4224c41b724261dc3f49bddb5062da5ab0613b412c38509a"),
        "x86_64" => new NativeCommitHelperAsset(
            "FamilySafeTransfer.Adb.Native.safe-commit-x64.bin",
            8240,
            "65604538bf7ebe77d0b14f5c0f6763060426b98d2c1db1a5bdf697447bd93242"),
        _ => throw new NotSupportedException("This Android ABI has no reviewed no-clobber publication helper."),
    };
}
