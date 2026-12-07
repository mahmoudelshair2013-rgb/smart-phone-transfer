/* Isolated synthetic read helper. Its build excludes every publication/write command from safe_commit.c.
 * Linux statx UAPI, fixed 256-byte layout. No network, source writes or path reopen for reading bytes. */
typedef unsigned long long fst_read_u64;
typedef long long fst_read_i64;

#define FST_READ_PATH_BYTES 1024
#define FST_READ_DIR_LIMIT 16
#define FST_READ_O_PATH (1 << 21)
#define FST_READ_AT_EMPTY_PATH 0x1000
#define FST_READ_DIR_MASK 0x101u /* TYPE | INO */
#define FST_READ_FILE_MASK 0x3c5u /* TYPE | NLINK | MTIME | CTIME | INO | SIZE */
#if defined(__arm__)
#define FST_READ_O_LARGEFILE (1 << 17)
#else
#define FST_READ_O_LARGEFILE 0
#endif

struct fst_read_time { fst_read_i64 seconds; unsigned int nanos, reserved; };
struct fst_read_statx
{
    unsigned int mask, block_size;
    fst_read_u64 attributes;
    unsigned int links, uid, gid;
    unsigned short mode, spare;
    fst_read_u64 inode, size, blocks, attributes_mask;
    struct fst_read_time accessed, born, changed, modified;
    unsigned int special_major, special_minor, device_major, device_minor;
    unsigned char tail[112];
};
_Static_assert(sizeof(struct fst_read_statx) == 256, "statx buffer size");
_Static_assert(__builtin_offsetof(struct fst_read_statx, inode) == 32, "statx inode");
_Static_assert(__builtin_offsetof(struct fst_read_statx, changed) == 96, "statx ctime");
_Static_assert(__builtin_offsetof(struct fst_read_statx, modified) == 112, "statx mtime");
_Static_assert(__builtin_offsetof(struct fst_read_statx, device_major) == 136, "statx dev");

struct fst_read_anchor { fst_read_u64 device, inode; };
struct fst_read_chain { struct fst_read_anchor dirs[FST_READ_DIR_LIMIT]; usize count; };
struct fst_read_stamp
{
    struct fst_read_anchor id;
    fst_read_u64 size;
    struct fst_read_time modified, changed;
};

static unsigned char fst_read_buffer[65536];

static unsigned int fst_read_digit(char c) { return (unsigned int)(c <= '9' ? c - '0' : c - 'a' + 10); }

static int fst_read_hex_bytes(const char *text, unsigned char *output, usize count)
{
    for (usize i = 0; i < count; ++i)
    {
        char high = text[2*i];
        if (!hex(high)) return 0;
        char low = text[2*i + 1];
        if (!hex(low)) return 0;
        output[i] = (unsigned char)((fst_read_digit(high) << 4) | fst_read_digit(low));
    }
    return text[2*count] == 0;
}

static int fst_read_word(const char *text, fst_read_u64 *value)
{
    unsigned char bytes[8];
    if (!fst_read_hex_bytes(text, bytes, sizeof(bytes))) return 0;
    fst_read_u64 word = 0;
    for (usize i = 0; i < sizeof(bytes); ++i) word = (word << 8) | bytes[i];
    *value = word;
    return 1;
}

#ifndef FST_FAST_SELECTED_READER_CANDIDATE
static usize fst_read_path(const char *encoded, char path[FST_READ_PATH_BYTES + 1])
{
    const char fixture[] = "/SmartPhoneTransfer-FastRead-";
    const usize token_start = sizeof(root) + sizeof(fixture) - 2;
    usize count = length(encoded);
    if ((count & 1) || count > 2 * FST_READ_PATH_BYTES || !fst_read_hex_bytes(encoded, (unsigned char *)path, count / 2)) return 0;
    count /= 2;
    path[count] = 0;
    if (length(path) != count || count < token_start + 34 || !valid_path(path)
        || !prefix(path + sizeof(root) - 1, fixture) || path[token_start + 32] != '/') return 0;
    int nonzero = 0;
    for (usize i = token_start; i < token_start + 32; ++i)
    {
        if (!hex(path[i])) return 0;
        nonzero |= path[i] != '0';
    }
    if (!nonzero) return 0;
    usize leaf = count;
    while (leaf && path[leaf - 1] != '/') --leaf;
    return leaf;
}
#endif

static int fst_read_stat(isize fd, unsigned int mask, unsigned int type, struct fst_read_statx *info)
{
    return syscall6(NR_STATX, fd, (isize)"", FST_READ_AT_EMPTY_PATH, mask, (isize)info, 0) == 0
        && (info->mask & mask) == mask && (info->mode & 0170000u) == type && info->inode != 0;
}

static struct fst_read_anchor fst_read_anchor(const struct fst_read_statx *info)
{
    return (struct fst_read_anchor){ ((fst_read_u64)info->device_major << 32) | info->device_minor, info->inode };
}

static int fst_read_same_id(struct fst_read_anchor a, struct fst_read_anchor b)
{ return a.device == b.device && a.inode == b.inode; }

static int fst_read_file_stamp(isize fd, struct fst_read_stamp *stamp)
{
    struct fst_read_statx info;
    if (!fst_read_stat(fd, FST_READ_FILE_MASK, 0100000u, &info) || info.links != 1
        || info.modified.nanos > 999999999 || info.changed.nanos > 999999999
        || info.size > 0x7fffffffffffffffULL) return 0;
    *stamp = (struct fst_read_stamp){ fst_read_anchor(&info), info.size, info.modified, info.changed };
    return 1;
}

static int fst_read_same_stamp(struct fst_read_stamp a, struct fst_read_stamp b)
{
    return fst_read_same_id(a.id, b.id) && a.size == b.size
        && a.modified.seconds == b.modified.seconds && a.modified.nanos == b.modified.nanos
        && a.changed.seconds == b.changed.seconds && a.changed.nanos == b.changed.nanos;
}

static isize fst_read_parent(const char *path, usize leaf, struct fst_read_chain *chain, int recheck)
{
    /* The fixed OS path to Android's shared root is trusted; every component below it is no-follow. */
    const isize flags = FST_READ_O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC;
    isize directory = open_at(AT_FDCWD, root, flags);
    usize depth = 0, offset = sizeof(root);
    for (;;)
    {
        struct fst_read_statx info;
        if (directory < 0) return -1;
        if (depth == FST_READ_DIR_LIMIT || !fst_read_stat(directory, FST_READ_DIR_MASK, 0040000u, &info))
            break;
        struct fst_read_anchor actual = fst_read_anchor(&info);
        if (recheck)
        {
            if (depth >= chain->count || !fst_read_same_id(actual, chain->dirs[depth])) break;
        }
        else chain->dirs[depth] = actual;
        ++depth;
        if (offset == leaf)
        {
            if (recheck && depth != chain->count) break;
            if (!recheck) chain->count = depth;
            return directory;
        }
        char segment[256];
        usize n = 0;
        while (offset < leaf && path[offset] != '/') segment[n++] = path[offset++];
        segment[n] = 0;
        ++offset;
        isize next = open_at(directory, segment, flags);
        close_fd(directory);
        directory = next;
    }
    close_fd(directory);
    return -1;
}

static void fst_read_proc_fd(char path[25], unsigned int fd)
{
    memcpy(path, "/proc/self/fd/", 14);
    char digits[10];
    usize n = 0, cursor = 14;
    do { digits[n++] = (char)('0' + fd % 10); fd /= 10; } while (fd);
    while (n) path[cursor++] = digits[--n];
    path[cursor] = 0;
}

static int fst_read_match_name(const char *path, usize leaf, struct fst_read_chain *chain, struct fst_read_stamp expected)
{
    isize parent = fst_read_parent(path, leaf, chain, 1);
    if (parent < 0) return 0;
    isize file = open_at(parent, path + leaf, FST_READ_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    struct fst_read_stamp actual;
    int same = file >= 0 && fst_read_file_stamp(file, &actual) && fst_read_same_stamp(expected, actual);
    close_fd(file);
    close_fd(parent);
    return same;
}

static int fst_read_emit(const unsigned char *buffer, usize count)
{
    while (count)
    {
        isize wrote = syscall6(NR_WRITE, 1, (isize)buffer, count, 0, 0, 0);
        if (wrote == -4) continue;
        if (wrote <= 0 || (usize)wrote > count) return 0;
        buffer += wrote;
        count -= (usize)wrote;
    }
    return 1;
}

static void fst_read_little_endian(unsigned char *output, fst_read_u64 word)
{
    for (usize i = 0; i < 8; ++i) { output[i] = (unsigned char)word; word >>= 8; }
}

static void fst_read_stamp_bytes(unsigned char output[56], struct fst_read_stamp stamp)
{
    fst_read_little_endian(output, stamp.id.device);
    fst_read_little_endian(output + 8, stamp.id.inode);
    fst_read_little_endian(output + 16, stamp.size);
    fst_read_little_endian(output + 24, (fst_read_u64)stamp.modified.seconds);
    fst_read_little_endian(output + 32, stamp.modified.nanos);
    fst_read_little_endian(output + 40, (fst_read_u64)stamp.changed.seconds);
    fst_read_little_endian(output + 48, stamp.changed.nanos);
}

static int fst_read_stamp_matches(const unsigned char expected[56], struct fst_read_stamp stamp)
{
    unsigned char actual[56];
    fst_read_stamp_bytes(actual, stamp);
    for (usize i = 0; i < sizeof(actual); ++i) if (expected[i] != actual[i]) return 0;
    return 1;
}

static int fst_read_frame(const char *tag, const unsigned char challenge[16], struct fst_read_stamp stamp)
{
    unsigned char frame[80];
    memcpy(frame, tag, 8);
    memcpy(frame + 8, challenge, 16);
    fst_read_stamp_bytes(frame + 24, stamp);
    return fst_read_emit(frame, sizeof(frame));
}

static isize fst_read_data(isize fd, usize count)
{
    isize got;
    do { got = syscall6(NR_READ, fd, (isize)fst_read_buffer, count, 0, 0, 0); } while (got == -4);
    return got;
}

static int fst_read_observe(const char *path, usize leaf, fst_read_u64 size, const unsigned char challenge[16])
{
    struct fst_read_chain chain;
    isize parent = fst_read_parent(path, leaf, &chain, 0);
    if (parent < 0) return 66;
    isize file = open_at(parent, path + leaf, FST_READ_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    struct fst_read_stamp before, after;
    int status = 67;
    if (file >= 0 && fst_read_file_stamp(file, &before) && before.id.device != 0 && before.size == size
        && fst_read_match_name(path, leaf, &chain, before) && fst_read_file_stamp(file, &after)
        && fst_read_same_stamp(before, after))
        status = fst_read_frame("FSTFD1O!", challenge, after) ? 0 : 74;
    close_fd(file);
    close_fd(parent);
    return status;
}

static int fst_read_stream(const char *path, usize leaf, const unsigned char approved[56], const unsigned char challenge[16])
{
    struct fst_read_chain chain;
    isize parent = fst_read_parent(path, leaf, &chain, 0);
    if (parent < 0) return 66;
    isize pinned = open_at(parent, path + leaf, FST_READ_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    isize reader = -1;
    int status = 67;
    struct fst_read_stamp named, before, after;
    if (pinned < 0 || !fst_read_file_stamp(pinned, &named) || !named.id.device || !fst_read_stamp_matches(approved, named))
        goto done;
    char descriptor[25];
    fst_read_proc_fd(descriptor, (unsigned int)pinned);
    reader = open_at(AT_FDCWD, descriptor, O_RDONLY | O_NONBLOCK | O_CLOEXEC | FST_READ_O_LARGEFILE);
    if (reader < 0 || !fst_read_file_stamp(reader, &before) || !fst_read_same_stamp(named, before)
        || !fst_read_match_name(path, leaf, &chain, before))
        goto done;
    status = 74;
    if (!fst_read_frame("FSTFD1H!", challenge, before)) goto done;
    for (fst_read_u64 left = before.size; left;)
    {
        usize count = left > sizeof(fst_read_buffer) ? sizeof(fst_read_buffer) : (usize)left;
        isize got = fst_read_data(reader, count);
        if (got <= 0 || (usize)got > count || !fst_read_emit(fst_read_buffer, (usize)got)) goto done;
        left -= (fst_read_u64)got;
    }
    if (fst_read_data(reader, 1) != 0) goto done;
    status = 76;
    if (!fst_read_match_name(path, leaf, &chain, before) || !fst_read_file_stamp(reader, &after)
        || !fst_read_same_stamp(before, after)) goto done;
    status = fst_read_frame("FSTFD1T!", challenge, after) ? 0 : 74;
done:
    close_fd(reader);
    close_fd(pinned);
    close_fd(parent);
    return status;
}

static int fst_read_challenge(const char *text, unsigned char challenge[16])
{
    if (!fst_read_hex_bytes(text, challenge, 16)) return 0;
    unsigned int any = 0;
    for (usize i = 0; i < 16; ++i) any |= challenge[i];
    return any != 0;
}

#ifdef FST_FAST_SOURCE_DIRECTORY_LAB
#include "fast_directory_read_lab.h"
#endif
#ifdef FST_FAST_SELECTED_READER_CANDIDATE
#include "fast_selected_reader_candidate.h"
#endif

__attribute__((noreturn)) void fst_main(unsigned long *stack)
{
    usize argc = stack[0];
    char **argv = (char **)(stack + 1);
    int status = 65;
#ifdef FST_FAST_SELECTED_READER_CANDIDATE
    status = fst_selected_read(argc, argv);
#else
#ifdef FST_FAST_SOURCE_DIRECTORY_LAB
    if (argc == 4 && equal(argv[1], "--observe-directory-lab"))
    {
        char path[FST_READ_PATH_BYTES + 1];
        unsigned char challenge[16];
        if (fst_dir_path(argv[2], path) && fst_read_challenge(argv[3], challenge))
            status = fst_dir_observe(path, challenge);
    }
#endif
    if (argc == 5 && (equal(argv[1], "--stream-source-lab") || equal(argv[1], "--observe-source-lab")))
    {
        char path[FST_READ_PATH_BYTES + 1];
        unsigned char challenge[16];
        usize leaf = fst_read_path(argv[2], path);
        if (leaf && fst_read_challenge(argv[4], challenge))
        {
            if (equal(argv[1], "--observe-source-lab"))
            {
                fst_read_u64 size;
                if (fst_read_word(argv[3], &size) && size <= 0x7fffffffffffffffULL)
                    status = fst_read_observe(path, leaf, size, challenge);
            }
            else
            {
                unsigned char approved[56];
                if (fst_read_hex_bytes(argv[3], approved, sizeof(approved)))
                    status = fst_read_stream(path, leaf, approved, challenge);
            }
        }
    }
#endif
    syscall6(NR_EXIT, status, 0, 0, 0, 0, 0);
    __builtin_unreachable();
}
