namespace FamilySafeTransfer.Adb;

internal static class AdbFixedScripts
{
    internal const string NativeDestinationResult = "if [ \"$#\" -eq 4 ]; then \"$1\" \"$2\" \"$3\" \"$4\"; else \"$1\" \"$2\" \"$3\"; fi; r=$?; printf 'FSTC1\\0%s\\0' \"$r\"";
    internal const string AvailableSpace = "p=$(printf '%s' \"$1\" | toybox base64 -d 2>/dev/null) || exit 94; [ -d \"$p\" ] && [ ! -L \"$p\" ] || exit 95; s=$(toybox stat -f -c '%a:%S' \"$p\") || exit 96; printf 'FSTS1\\0%s\\0' \"$s\"";
    internal const string PrepareNativeRuntime = "umask 077; mkdir \"$1\"; r=$?; printf 'FSTC1\\0%s\\0' \"$r\"";
    internal const string MakeNativeHelperExecutable = "chmod 700 \"$1\"; r=$?; printf 'FSTC1\\0%s\\0' \"$r\"";
    internal const string NativeHelperEvidence = "[ -f \"$1\" ] && [ ! -L \"$1\" ] || exit 92; m=$(toybox stat -c '%a' \"$1\") || exit 93; [ \"$m\" = 700 ] || exit 94; h=$(toybox sha256sum \"$1\") || exit 95; h=${h%% *}; [ -f \"$1\" ] && [ ! -L \"$1\" ] || exit 96; m=$(toybox stat -c '%a' \"$1\") || exit 97; [ \"$m\" = 700 ] || exit 98; printf '%s' \"$h\"";
    internal const string StableFileEvidence = "p=$(printf '%s' \"$1\" | toybox base64 -d 2>/dev/null) || exit 71; [ -f \"$p\" ] || exit 72; [ ! -L \"$p\" ] || exit 73; b=$(toybox stat -c '%s:%Y' \"$p\") || exit 74; h=$(toybox sha256sum \"$p\") || exit 75; h=${h%% *}; a=$(toybox stat -c '%s:%Y' \"$p\") || exit 76; [ \"$b\" = \"$a\" ] || exit 77; printf 'FST1\\0%s\\0%s\\0' \"$a\" \"$h\"";
    // Keep FD 3 in the shell; explicitly pass it as stdin to every descriptor consumer.
    // Some Android shells do not inherit extra FDs in external utilities. This is not a lock or O_NOFOLLOW open.
    internal const string DescriptorFileEvidence = "p=$(printf '%s' \"$1\" | toybox base64 -d 2>/dev/null) || exit 101; [ -f \"$p\" ] && [ ! -L \"$p\" ] || exit 102; exec 3<\"$p\" || exit 103; [ -f /proc/self/fd/0 ] <&3 || exit 104; b=$(toybox stat -L -c '%d:%i:%s:%f:%Y:%Z' /proc/self/fd/0 <&3) || exit 105; v=$(toybox stat -c '%d:%i:%s:%f:%Y:%Z' \"$p\") || exit 106; [ \"$b\" = \"$v\" ] && [ ! -L \"$p\" ] || exit 107; h=$(toybox sha256sum <&3) || exit 108; h=${h%% *}; a=$(toybox stat -L -c '%d:%i:%s:%f:%Y:%Z' /proc/self/fd/0 <&3) || exit 109; v=$(toybox stat -c '%d:%i:%s:%f:%Y:%Z' \"$p\") || exit 110; [ \"$b\" = \"$a\" ] && [ \"$a\" = \"$v\" ] && [ ! -L \"$p\" ] || exit 111; printf 'FSTD1\\0%s\\0%s\\0%s\\0' \"$b\" \"$a\" \"$h\"";

    internal const string ListDirectory = "p=$(printf '%s' \"$1\" | toybox base64 -d 2>/dev/null) || exit 81; [ -d \"$p\" ] || exit 82; [ ! -L \"$p\" ] || exit 83; printf 'FSTL1\\0A\\0'; toybox find \"$p\" -mindepth 1 -maxdepth 1 -print0 || exit 84; printf 'D\\0'; toybox find \"$p\" -mindepth 1 -maxdepth 1 -type d -print0 || exit 85; printf 'F\\0'; toybox find \"$p\" -mindepth 1 -maxdepth 1 -type f -print0 || exit 86; printf 'END\\0'";

    // A point sample of length, not a content/identity observation or proof of an absent path on failure.
    internal const string DestinationLength = "p=$(printf '%s' \"$1\" | toybox base64 -d 2>/dev/null) || exit 112; [ ! -L \"$p\" ] && [ -f \"$p\" ] || exit 113; n=$(toybox stat -c '%s' \"$p\") || exit 114; [ ! -L \"$p\" ] && [ -f \"$p\" ] || exit 115; printf 'FSTLEN1\\0%s\\0' \"$n\"";
}
