using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Two matching observations of a proposed read-only directory reply, not a held Linux descriptor.</summary>
internal sealed class AdbDescriptorDirectoryReceipt
{
    // tag, nonce, SHA-256 of the canonical directory request, chain digest, dev/ino, ctime, count/bytes.
    internal const int HeaderBytes = 128;
    private const int MaxEntries = 100, MaxNameBytes = 255, MaxBodyBytes = MaxEntries * (3 + MaxNameBytes);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private AdbDescriptorDirectoryReceipt(CanonicalAndroidPath directory, DirectoryIdentity identity,
        IReadOnlyList<AndroidDirectoryEntry> children) => (Directory, Identity, Children) = (directory, identity, children);

    internal CanonicalAndroidPath Directory { get; }
    internal DirectoryIdentity Identity { get; }
    internal IReadOnlyList<AndroidDirectoryEntry> Children { get; }

    internal readonly record struct DirectoryIdentity(ulong Device, ulong Inode,
        long ChangeSeconds, ulong ChangeNanoseconds, string AncestorDigest);
    internal readonly record struct Header(DirectoryIdentity Identity, int Count, int BodyBytes);

    internal static Header ParseHeader(ReadOnlySpan<byte> raw, CanonicalAndroidPath directory, Guid challenge)
    {
        byte[] address;
        try { address = StrictUtf8.GetBytes(directory.Canonical); }
        catch (EncoderFallbackException) { throw Refused("FAST_DIRECTORY_SCOPE_REFUSED"); }
        if (address.Length > 1024 || raw.Length != HeaderBytes || challenge == Guid.Empty ||
            !raw[..8].SequenceEqual("FSTDR1H!"u8) || !raw.Slice(8, 16).SequenceEqual(challenge.ToByteArray(bigEndian: true)) ||
            !raw.Slice(24, 32).SequenceEqual(SHA256.HashData(address)))
            throw Refused("FAST_DIRECTORY_OBSERVATION_NOT_BOUND");

        var ancestors = raw.Slice(56, 32);
        ulong device = BinaryPrimitives.ReadUInt64LittleEndian(raw[88..]);
        ulong inode = BinaryPrimitives.ReadUInt64LittleEndian(raw[96..]);
        long seconds = BinaryPrimitives.ReadInt64LittleEndian(raw[104..]);
        ulong nanoseconds = BinaryPrimitives.ReadUInt64LittleEndian(raw[112..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(raw[120..]);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(raw[124..]);
        if (device == 0 || inode == 0 || nanoseconds >= 1_000_000_000 || ancestors.IndexOfAnyExcept((byte)0) < 0)
            throw Refused("FAST_DIRECTORY_IDENTITY_UNCONFIRMED");
        if (count > MaxEntries || size > MaxBodyBytes || size < 4 * count || size > (3 + MaxNameBytes) * count)
            throw Refused("FAST_DIRECTORY_LIST_LIMIT");

        return new(new(device, inode, seconds, nanoseconds, Convert.ToHexStringLower(ancestors)), (int)count, (int)size);
    }

    internal static AdbDescriptorDirectoryReceipt ParseBody(CanonicalAndroidPath directory, Header header,
        ReadOnlySpan<byte> first, ReadOnlySpan<byte> body, ReadOnlySpan<byte> last)
    {
        if (last.Length != HeaderBytes || first.Length != HeaderBytes || !last[..8].SequenceEqual("FSTDR1T!"u8) ||
            !last[8..].SequenceEqual(first[8..]) || body.Length != header.BodyBytes)
            throw Refused("FAST_DIRECTORY_END_OBSERVATION_CHANGED");

        var rows = new AndroidDirectoryEntry[header.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Length; i++)
        {
            if (body.Length < 3) throw Refused("FAST_DIRECTORY_CHILD_INVALID");
            var kind = body[0] switch
            {
                1 => AndroidDirectoryEntryKind.File,
                2 => AndroidDirectoryEntryKind.Directory,
                _ => throw Refused("FAST_DIRECTORY_CHILD_INVALID"),
            };
            int length = BinaryPrimitives.ReadUInt16LittleEndian(body[1..]);
            if (length is < 1 or > MaxNameBytes || length > body.Length - 3) throw Refused("FAST_DIRECTORY_CHILD_INVALID");
            try
            {
                string name = StrictUtf8.GetString(body.Slice(3, length));
                if (name.Contains('/') || name.Contains('\\') || !seen.Add(name)) throw Refused("FAST_DIRECTORY_CHILD_INVALID");
                rows[i] = new(CanonicalAndroidPath.Parse(directory.Canonical + "/" + name), kind);
            }
            catch (Exception exception) when (exception is DomainException or DecoderFallbackException)
            { throw Refused("FAST_DIRECTORY_CHILD_INVALID"); }
            body = body[(3 + length)..];
        }
        if (!body.IsEmpty) throw Refused("FAST_DIRECTORY_CHILD_INVALID");
        return new(directory, header.Identity, Array.AsReadOnly(rows));
    }

    internal void RequireSameDirectory(AdbDescriptorDirectoryReceipt observed)
    {
        if (Directory.Canonical != observed.Directory.Canonical || Identity != observed.Identity)
            throw Refused("FAST_DIRECTORY_IDENTITY_CHANGED");
    }

    private static AdbTransportException Refused(string reason) => new(reason);
}
