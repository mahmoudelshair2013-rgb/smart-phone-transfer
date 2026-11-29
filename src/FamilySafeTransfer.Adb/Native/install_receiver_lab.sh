# Fixed bootstrap for the pinned experimental helper only; invoked via shell-v2.
[ "$#" -eq 5 ] || exit 80
job=$1 size=$2 limit=$3 digest=$4 challenge=$5
[ "${#job}" -eq 32 ] && [ "${#challenge}" -eq 32 ] && [ "${#digest}" -eq 64 ] || exit 80
case "$job$challenge$digest" in *[!0-9a-f]*) exit 80;; esac
case "$size:$limit" in *[!0-9:]*) exit 80;; esac
[ "$size" -ge 1 ] && [ "$size" -le 32768 ] && [ "$limit" -eq "$((size + 1))" ] || exit 80

# Return bounded phase exit codes; no raw utility diagnostics leave this command.
exec 2>/dev/null
umask 077
d=/data/local/tmp/fst-upload-stage-$job
# No mkdir -p and no adoption of a previous directory or its contents.
toybox mkdir "$d" || exit 81
[ -d "$d" ] && [ ! -L "$d" ] && [ "$(toybox stat -c '%a' "$d")" = 700 ] || exit 82
parent=$(toybox stat -c '%d:%i:%a' "$d") || exit 82
cd -P "$d" || exit 82
[ "$(toybox stat -c '%d:%i:%a' .)" = "$parent" ] || exit 82
t=$(toybox mktemp ./.receiver-XXXXXX) || exit 83
case "$t" in ./.receiver-[a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9]) ;; *) exit 83;; esac
[ -f "$t" ] && [ ! -L "$t" ] && [ "$(toybox stat -c '%a:%s' "$t")" = 600:0 ] || exit 84
identity=$(toybox stat -c '%d:%i' "$t") || exit 84
# Open the empty mktemp object, prove the descriptor identity, then reopen that
# retained descriptor for writing. Never reopen the temporary name for writing.
exec 3< "$t" || exit 84
[ -f /proc/self/fd/0 ] <&3 || exit 84
[ "$(toybox stat -L -c '%d:%i:%s:%a' /proc/self/fd/0 <&3)" = "$identity:0:600" ] || exit 84
exec 4> /proc/self/fd/3 || exit 85
[ "$(toybox stat -L -c '%d:%i:%s:%a' /proc/self/fd/0 <&4)" = "$identity:0:600" ] || exit 85
# With one-byte blocks, standard count bounds the helper to size + 1 bytes.
toybox dd bs=1 "count=$limit" conv=fsync status=none >&4 || exit 85
exec 4>&-
exec 3<&-
[ -f "$t" ] && [ ! -L "$t" ] && [ "$(toybox stat -c '%d:%i:%s' "$t")" = "$identity:$size" ] || exit 86
h=$(toybox sha256sum "$t") || exit 87
[ "${h%% *}" = "$digest" ] || exit 87
toybox chmod 700 "$t" || exit 88
[ -f "$t" ] && [ ! -L "$t" ] && [ "$(toybox stat -c '%d:%i:%s:%a' "$t")" = "$identity:$size:700" ] || exit 88
# Keep the same create-new name in the job-private directory. Windows must
# independently recheck this exact name before it can be used.
[ ! -L "$d" ] && [ "$(toybox stat -c '%d:%i:%a' "$d")" = "$parent" ] || exit 89
printf 'FSTRI2\0%s%s%s' "$challenge" "$job" "${t#./}"
