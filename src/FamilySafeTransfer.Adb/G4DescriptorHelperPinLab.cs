#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;

namespace FamilySafeTransfer.Adb;

/// <summary>Exact isolated source-read ELFs, never a user-provided digest or the ordinary helper.</summary>
internal sealed class G4DescriptorHelperPinLab
{
    private G4DescriptorHelperPinLab(string abi, int bytes, string sha256, bool observesDirectories = false)
    {
        Abi = abi; Bytes = bytes; Sha256 = sha256; ObservesDirectories = observesDirectories;
    }

    internal string Abi { get; }
    internal int Bytes { get; }
    internal string Sha256 { get; }
    internal bool ObservesDirectories { get; }

    // Verify-FastSourceRead.ps1; the exact 41-case native summary is pinned in PROJECT_PROGRESS.json.
    internal static G4DescriptorHelperPinLab ForAbi(string abi) => abi switch
    {
        "arm64-v8a" => new(abi, 4944, "601e0c576ddc83eb12dae34a139a4abf19062b7242a4024a2c0d6a9fb2455bf9"),
        "armeabi-v7a" => new(abi, 6388, "7f1c88a47cc0cb34b0f6c6cea4c8cdae3a93b4e5160dccae9f8d542fbfe3861d"),
        "x86_64" => new(abi, 5168, "aa1bb5c0293e25d876ce881e66a47929c83f747cf1a2fccf79842a4a41effd0b"),
        _ => throw new AdbTransportException("FAST_DESCRIPTOR_HELPER_ABI_REFUSED"),
    };

    // Verify-FastSourceRead.ps1 -IncludeDirectoryLab; distinct, never a fallback to the earlier file-only pin.
    internal static G4DescriptorHelperPinLab ForDirectoryAbi(string abi) => abi switch
    {
        "arm64-v8a" => new(abi, 8800, "ff3df6d59483280ac0a288817464c4d6596f963189208c19bc677e4abd5dfb51", true),
        "armeabi-v7a" => new(abi, 10924, "54a8542bd3875ec6de08fcc7840a5b0396a328896b684d530c9c628a044251a2", true),
        "x86_64" => new(abi, 9296, "a9e14aa3b40947ec768a51b5ca524c19fd11a789dcafa7d448dc4e72fee29ae9", true),
        _ => throw new AdbTransportException("FAST_DESCRIPTOR_HELPER_ABI_REFUSED"),
    };

    internal void RequireExactBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Bytes
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(Sha256)))
            throw new AdbTransportException("FAST_DESCRIPTOR_HELPER_BYTES_REFUSED");
    }
}
#endif
