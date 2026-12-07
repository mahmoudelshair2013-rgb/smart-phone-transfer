# One private create-new installation. No execution, renaming, cleanup or reuse.
[ "$#" -eq 6 ] || exit 80
job=$1 instance=$2 size=$3 limit=$4 digest=$5 challenge=$6
[ "${#job}" -eq 32 ] && [ "${#instance}" -eq 32 ] && [ "${#challenge}" -eq 32 ] && [ "${#digest}" -eq 64 ] || exit 80
case "$job$instance$digest$challenge" in *[!0-9a-f]*) exit 80;; esac
case "$size:$limit" in *[!0-9:]*) exit 80;; esac
[ "$size" -ge 1 ] && [ "$size" -le 32768 ] && [ "$limit" -eq "$((size + 1))" ] || exit 80
umask 077
tb=/system/bin/toybox
d=/data/local/tmp/.fst-selected-read-$job
"$tb" mkdir "$d" || exit 81
[ -d "$d" ] && [ ! -L "$d" ] && [ "$("$tb" stat -c '%a' "$d")" = 700 ] || exit 82
parent=$("$tb" stat -c '%d:%i:%a' "$d") || exit 82
cd -P "$d" || exit 82
[ "$(pwd -P)" = "$d" ] && [ "$("$tb" stat -c '%d:%i:%a' .)" = "$parent" ] || exit 82
t=$("$tb" mktemp ./.reader-XXXXXX) || exit 83
case "$t" in ./.reader-[a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9][a-zA-Z0-9]) ;; *) exit 83;; esac
[ -f "$t" ] && [ ! -L "$t" ] || exit 84
identity=$("$tb" stat -c '%d:%i' "$t") || exit 84
exec 3<"$t" || exit 84
[ -f /proc/self/fd/0 ] <&3 || exit 84
[ "$("$tb" stat -L -c '%d:%i:%s:%a:%h' /proc/self/fd/0 <&3)" = "$identity:0:600:1" ] || exit 84
exec 4>/proc/self/fd/3 || exit 85
[ "$("$tb" stat -L -c '%d:%i:%s:%a:%h' /proc/self/fd/0 <&4)" = "$identity:0:600:1" ] || exit 85
"$tb" dd bs=1 "count=$limit" conv=fsync status=none >&4 || exit 85
exec 4>&-
is_exact() {
    [ -f "$t" ] && [ ! -L "$t" ] &&
    [ "$("$tb" stat -c '%d:%i:%s:%a:%h' "$t")" = "$identity:$size:$1:1" ] &&
    [ "$("$tb" stat -L -c '%d:%i:%s:%a:%h' /proc/self/fd/0 <&3)" = "$identity:$size:$1:1" ]
}
is_exact 600 || exit 86
h=$("$tb" head -c "$limit" <&3 | "$tb" sha256sum) || exit 87
[ "${h%% *}" = "$digest" ] || exit 87
"$tb" chmod 500 /proc/self/fd/0 <&3 || exit 88
is_exact 500 || exit 88
[ ! -L "$d" ] && [ "$("$tb" stat -c '%d:%i:%a' "$d")" = "$parent" ] || exit 89
binding=$(printf '%s|%s' "$parent" "$identity" | "$tb" sha256sum) || exit 89
printf 'FSTSD1\0%s%s%s%s%s' "$challenge" "$job" "$instance" "${t#./}" "${binding%% *}"
