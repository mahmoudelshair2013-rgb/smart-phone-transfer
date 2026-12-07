using System.Globalization;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>A fixed point observation. The later Sync receive opens another Android descriptor.</summary>
internal static class AdbFastSourceStamp
{
    internal const int MaximumFrameCharacters = 256;
    internal const string OwnedScriptArgument = "smartphone-owned-fast-source-stamp";
    // No content hash, writes, unquoted paths, or caller-supplied command text. A missing realpath utility,
    // noncanonical alias, or mismatching descriptor/path observation is a refusal, not a fallback.
    internal const string OwnedFixedScript = "p=$(printf '%s' \"$1\" | toybox base64 -d 2>/dev/null) || exit 101; "
        + "[ -f \"$p\" ] && [ ! -L \"$p\" ] && [ \"$(toybox realpath \"$p\")\" = \"$p\" ] || exit 102; "
        + "exec 3<\"$p\" || exit 103; [ -f /proc/self/fd/0 ] <&3 || exit 104; "
        + "b=$(toybox stat -L -c '%d:%i:%s:%f:%Y:%Z' /proc/self/fd/0 <&3) || exit 105; "
        + "v=$(toybox stat -c '%d:%i:%s:%f:%Y:%Z' \"$p\") || exit 106; "
        + "a=$(toybox stat -L -c '%d:%i:%s:%f:%Y:%Z' /proc/self/fd/0 <&3) || exit 107; "
        + "[ \"$b\" = \"$v\" ] && [ \"$b\" = \"$a\" ] && [ ! -L \"$p\" ] && [ \"$(toybox realpath \"$p\")\" = \"$p\" ] || exit 108; "
        + "printf 'FSTFAST1\\0%s\\0' \"$b\"";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool IsCanonicalPathToken(string encoded)
    {
        const int maximumEncodedLength = 4 * ((AdbReadOnlySyncPayload.MaximumRemotePathBytes + 2) / 3);
        if (encoded.Length is 0 or > maximumEncodedLength || encoded.Any(char.IsWhiteSpace)) return false;
        try
        {
            byte[] raw = Convert.FromBase64String(encoded);
            if (raw.Length is 0 or > AdbReadOnlySyncPayload.MaximumRemotePathBytes || Convert.ToBase64String(raw) != encoded) return false;
            string path = StrictUtf8.GetString(raw);
            return path.Length != 0 && path[0] == '/' && CanonicalAndroidPath.Parse(path).Canonical == path;
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException or DomainException) { return false; }
    }

    internal static AndroidFileStamp Parse(string output)
    {
        if (output.Length > MaximumFrameCharacters) throw new InvalidDataException("FAST_SOURCE_STAMP_FRAME_INVALID");
        string[] fields = output.Split('\0');
        if (fields.Length != 3 || fields[0] != "FSTFAST1" || fields[2].Length != 0)
            throw new InvalidDataException("FAST_SOURCE_STAMP_FRAME_INVALID");
        string[] stat = fields[1].Split(':');
        if (stat.Length != 6 || !Unsigned(stat[0], out ulong device) || device == 0 || !Unsigned(stat[1], out ulong inode) || inode == 0
            || !Signed(stat[2], out long length) || length < 0
            || stat[3].Length is 0 or > 8 || !uint.TryParse(stat[3], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint mode)
            || (mode & 0xf000) != 0x8000 || !Signed(stat[4], out long modified) || !Signed(stat[5], out long changed))
            throw new InvalidDataException("FAST_SOURCE_STAMP_STAT_INVALID");
        return new(device, inode, length, modified, changed);
    }

    private static bool Unsigned(string value, out ulong number) => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number)
        && number.ToString(CultureInfo.InvariantCulture) == value;

    private static bool Signed(string value, out long number) => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)
        && number.ToString(CultureInfo.InvariantCulture) == value;
}
