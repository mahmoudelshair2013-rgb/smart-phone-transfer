using System.Globalization;
using System.Text;

namespace FamilySafeTransfer.Adb;

internal static class AdbDescriptorWireCommands
{
    internal const int MaximumServiceCharacters = 4096;

    // Use the same open descriptor for hashing and exec, never a second name-based exec.
    internal const string VerifyExecutable =
        "p=$1; d=${p%/*}; " +
        "[ -d \"$d\" ] && [ ! -L \"$d\" ] && [ -f \"$p\" ] && [ ! -L \"$p\" ] || exit 82; " +
        "db=$(/system/bin/toybox stat -c '%d:%i:%a' \"$d\") && [ \"${db##*:}\" = 700 ] || exit 83; " +
        "exec 3<\"$p\" || exit 84; [ -f /proc/self/fd/0 ] <&3 || exit 85; " +
        "f='%d:%i:%f:%s:%h:%Y:%Z'; b=$(/system/bin/toybox stat -L -c \"$f\" /proc/self/fd/0 <&3) || exit 86; " +
        "m=$(/system/bin/toybox stat -L -c '%a:%s:%h' /proc/self/fd/0 <&3) && [ \"$m\" = \"500:$2:1\" ] || exit 87; " +
        "h=$(/system/bin/toybox head -c \"$3\" <&3 | /system/bin/toybox sha256sum) && [ \"${h%% *}\" = \"$4\" ] || exit 88; " +
        "a=$(/system/bin/toybox stat -L -c \"$f\" /proc/self/fd/0 <&3) && v=$(/system/bin/toybox stat -c \"$f\" \"$p\") || exit 89; " +
        "da=$(/system/bin/toybox stat -c '%d:%i:%a' \"$d\") && [ \"$b\" = \"$a\" ] && [ \"$a\" = \"$v\" ] && [ \"$da\" = \"$db\" ] " +
        "&& [ ! -L \"$p\" ] && [ ! -L \"$d\" ] || exit 90; ";

    internal static void RequireFrameable(string service, bool allowFixedScriptLineFeeds = false)
    {
        if (service.Length is 0 or > MaximumServiceCharacters ||
            service.Any(character => (character is < ' ' or > '~') && !(allowFixedScriptLineFeeds && character == '\n')))
            throw new AdbTransportException("FAST_DESCRIPTOR_SERVICE_LIMIT");
    }

    internal static async ValueTask SendAsync(Stream wire, string service, CancellationToken token, bool allowFixedScriptLineFeeds = false)
    {
        RequireFrameable(service, allowFixedScriptLineFeeds);
        byte[] frame = Encoding.ASCII.GetBytes(service.Length.ToString("X4", CultureInfo.InvariantCulture) + service);
        await wire.WriteAsync(frame.AsMemory(), token).ConfigureAwait(false);
        var reply = new byte[4];
        await wire.ReadExactlyAsync(reply.AsMemory(), token).ConfigureAwait(false);
        if (!reply.AsSpan().SequenceEqual("OKAY"u8)) throw new AdbTransportException("FAST_DESCRIPTOR_SERVICE_REFUSED");
    }
}
