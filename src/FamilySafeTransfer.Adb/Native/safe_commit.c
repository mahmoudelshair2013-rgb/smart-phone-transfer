/* Original FamilySafe Transfer Linux/Android no-clobber publication helper.
 * Freestanding: no libc, dynamic loader, network APIs or arbitrary commands.
 * Linux syscall ABI constants: include/uapi/asm-generic/unistd.h and
 * arch/x86/entry/syscalls/syscall_64.tbl; RENAME_NOREPLACE=1 from linux/fs.h.
 */

typedef unsigned long usize;
typedef long isize;

#if defined(__wasm__) && (defined(FST_FAST_UPLOAD_STAGE_WASM_MODEL) || defined(FST_FAST_SOURCE_READ_WASM_MODEL))
/* Compile the actual command and path checks against deterministic imports;
 * never part of a Linux/Android binary. The model uses x64 stat offsets for
 * unrelated legacy commands; the upload path uses the stable statx layout. */
#define NR_READ 0
#define NR_WRITE 1
#define NR_OPENAT 257
#define NR_MKDIRAT 258
#define NR_CLOSE 3
#define NR_UNLINKAT 263
#define NR_FSTAT 5
#define NR_FSYNC 74
#define NR_EXIT 60
#define NR_RENAMEAT2 316
#define NR_GETRANDOM 318
#define NR_STATX 332
#define MODE_OFFSET 24
__attribute__((import_module("fixture"), import_name("syscall6")))
extern isize syscall6(isize n, isize a, isize b, isize c, isize d, isize e, isize f);
#elif defined(__aarch64__)
#define NR_READ 63
#define NR_WRITE 64
#define NR_OPENAT 56
#define NR_MKDIRAT 34
#define NR_CLOSE 57
#define NR_UNLINKAT 35
#define NR_FSTAT 80
#define NR_FSYNC 82
#define NR_EXIT 93
#define NR_RENAMEAT2 276
#define NR_GETRANDOM 278
#define NR_STATX 291
#define MODE_OFFSET 16
static isize syscall6(isize n, isize a, isize b, isize c, isize d, isize e, isize f)
{
    register isize x8 __asm__("x8") = n;
    register isize x0 __asm__("x0") = a;
    register isize x1 __asm__("x1") = b;
    register isize x2 __asm__("x2") = c;
    register isize x3 __asm__("x3") = d;
    register isize x4 __asm__("x4") = e;
    register isize x5 __asm__("x5") = f;
    __asm__ volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory", "cc");
    return x0;
}
#elif defined(__x86_64__)
#define NR_READ 0
#define NR_WRITE 1
#define NR_OPENAT 257
#define NR_MKDIRAT 258
#define NR_CLOSE 3
#define NR_UNLINKAT 263
#define NR_FSTAT 5
#define NR_FSYNC 74
#define NR_EXIT 60
#define NR_RENAMEAT2 316
#define NR_GETRANDOM 318
#define NR_STATX 332
#define MODE_OFFSET 24
static isize syscall6(isize n, isize a, isize b, isize c, isize d, isize e, isize f)
{
    register isize r10 __asm__("r10") = d;
    register isize r8 __asm__("r8") = e;
    register isize r9 __asm__("r9") = f;
    isize result;
    __asm__ volatile("syscall" : "=a"(result) : "a"(n), "D"(a), "S"(b), "d"(c), "r"(r10), "r"(r8), "r"(r9) : "rcx", "r11", "memory", "cc");
    return result;
}
#elif defined(__arm__)
#define NR_READ 3
#define NR_WRITE 4
#define NR_OPENAT 322
#define NR_MKDIRAT 323
#define NR_CLOSE 6
#define NR_UNLINKAT 328
#define NR_FSTAT 197
#define NR_FSYNC 118
#define NR_EXIT 1
#define NR_RENAMEAT2 382
#define NR_GETRANDOM 384
#define NR_STATX 397
#define MODE_OFFSET 16
static isize syscall6(isize n, isize a, isize b, isize c, isize d, isize e, isize f)
{
    register isize r7 __asm__("r7") = n;
    register isize r0 __asm__("r0") = a;
    register isize r1 __asm__("r1") = b;
    register isize r2 __asm__("r2") = c;
    register isize r3 __asm__("r3") = d;
    register isize r4 __asm__("r4") = e;
    register isize r5 __asm__("r5") = f;
    __asm__ volatile("svc 0" : "+r"(r0) : "r"(r7), "r"(r1), "r"(r2), "r"(r3), "r"(r4), "r"(r5) : "memory", "cc");
    return r0;
}
#else
#error Unsupported Linux syscall ABI.
#endif

#define AT_FDCWD (-100)
#define O_RDONLY 0
#define O_WRONLY 1
#define O_CREAT 64
#define O_EXCL 128
#define O_NONBLOCK 2048
#if defined(__arm__)
#define O_DIRECTORY 16384
#define O_NOFOLLOW 32768
#else
#define O_DIRECTORY 65536
#define O_NOFOLLOW 131072
#endif
#define O_CLOEXEC 524288
#define RENAME_NOREPLACE 1

static const char root[] = "/storage/emulated/0";

/* Kept local so freestanding builds never depend on a runtime/libc import. */
void *memcpy(void *destination, const void *source, usize n)
{
    unsigned char *to = (unsigned char *)destination;
    const unsigned char *from = (const unsigned char *)source;
    for (usize i = 0; i < n; ++i) to[i] = from[i];
    return destination;
}

void *memset(void *destination, int value, usize n)
{
    unsigned char *to = (unsigned char *)destination;
    for (usize i = 0; i < n; ++i) to[i] = (unsigned char)value;
    return destination;
}

static usize length(const char *value)
{
    usize n = 0;
    while (n <= 4095 && value[n]) ++n;
    return n;
}

static int equal(const char *a, const char *b)
{
    usize n = 0;
    while (a[n] && a[n] == b[n]) ++n;
    return a[n] == b[n];
}

static int prefix(const char *value, const char *start)
{
    usize n = 0;
    while (start[n]) { if (value[n] != start[n]) return 0; ++n; }
    return 1;
}

static int valid_path(const char *path)
{
    usize n = length(path);
    if (n < sizeof(root) - 1 || n > 4095 || !prefix(path, root)) return 0;
    if (path[sizeof(root) - 1] && path[sizeof(root) - 1] != '/') return 0;
    usize segment = 0;
    for (usize i = 1; i <= n; ++i)
    {
        unsigned char c = (unsigned char)path[i];
        if (c && (c < 32 || c == 127 || c == '\\')) return 0;
        if (c == '/' || !c)
        {
            if (!segment || segment > 255) return 0;
            usize at = i - segment;
            if (path[at] == '.' && (segment == 1 || (segment == 2 && path[at + 1] == '.'))) return 0;
            segment = 0;
        }
        else ++segment;
    }
    return 1;
}

static isize open_at(isize fd, const char *name, isize flags)
{
    return syscall6(NR_OPENAT, fd, (isize)name, flags, 0600, 0, 0);
}

static void close_fd(isize fd)
{
    if (fd >= 0) syscall6(NR_CLOSE, fd, 0, 0, 0, 0, 0);
}

/* The root is an OS-controlled shared-storage alias. Every user-controlled
 * descendant is traversed through a directory handle and never follows links. */
#ifndef FST_FAST_SOURCE_READ_LAB
static isize open_directory(const char *path)
{
    if (!valid_path(path)) return -22;
    isize fd = open_at(AT_FDCWD, root, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (fd < 0) return fd;
    usize offset = sizeof(root) - 1;
    if (!path[offset]) return fd;
    ++offset;
    while (path[offset])
    {
        char segment[256];
        usize n = 0;
        while (path[offset] && path[offset] != '/') segment[n++] = path[offset++];
        segment[n] = 0;
        isize next = open_at(fd, segment, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        close_fd(fd);
        if (next < 0) return next;
        fd = next;
        if (path[offset]) ++offset;
    }
    return fd;
}
#endif

static int hex(char value)
{
    return (value >= '0' && value <= '9') || (value >= 'a' && value <= 'f');
}

#if defined(FST_FAST_SELECTED_READER_CANDIDATE) && (!defined(FST_FAST_SOURCE_READ_LAB) || !defined(FST_FAST_SOURCE_DIRECTORY_LAB))
#error The selected reader is a separate read-only candidate.
#endif
#ifdef FST_FAST_SOURCE_READ_LAB
#include "fast_source_read_lab.h"
#else
static int owned_stage(const char *name)
{
    if (length(name) != 81 || !prefix(name, ".fst-stage-") || name[43] != '-' || !equal(name + 76, ".part")) return 0;
    for (usize i = 11; i < 43; ++i) if (!hex(name[i])) return 0;
    for (usize i = 44; i < 76; ++i) if (!hex(name[i])) return 0;
    return 1;
}

#ifdef FST_FAST_UPLOAD_STAGE_LAB
#include "fast_upload_stage_lab.h"
#endif

static int publish(const char *stage, const char *final)
{
    if (!valid_path(stage) || !valid_path(final)) return 65;
    usize a = length(stage), b = length(final);
    while (a && stage[a - 1] != '/') --a;
    while (b && final[b - 1] != '/') --b;
    if (a != b || a < sizeof(root)) return 65;
    for (usize i = 0; i < a; ++i) if (stage[i] != final[i]) return 65;
    if (!owned_stage(stage + a) || prefix(final + b, ".fst-") || equal(stage, final)) return 65;
    char parent[4096];
    for (usize i = 0; i < a - 1; ++i) parent[i] = stage[i];
    parent[a - 1] = 0;
    isize directory = open_directory(parent);
    if (directory < 0) return 66;
    isize file = open_at(directory, stage + a, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    if (file < 0) { close_fd(directory); return 66; }
    unsigned long stat[64] __attribute__((aligned(8)));
    isize result = syscall6(NR_FSTAT, file, (isize)stat, 0, 0, 0, 0);
    unsigned int mode = *(unsigned int *)((char *)stat + MODE_OFFSET);
    if (result < 0 || (mode & 0170000) != 0100000)
    { close_fd(file); close_fd(directory); return 65; }
    if (syscall6(NR_FSYNC, file, 0, 0, 0, 0, 0) < 0)
    { close_fd(file); close_fd(directory); return 74; }
    result = syscall6(NR_RENAMEAT2, directory, (isize)(stage + a), directory, (isize)(final + b), RENAME_NOREPLACE, 0);
    close_fd(file);
    if (result < 0)
    {
        close_fd(directory);
        if (result == -17) return 17;
        if (result == -38 || result == -22 || result == -95 || result == -18) return 95;
        return 74;
    }
    result = syscall6(NR_FSYNC, directory, 0, 0, 0, 0, 0);
    close_fd(directory);
    return result < 0 ? 74 : 0;
}

static unsigned char copy_buffer[1048576];

/* Exclusive creation claims a NEW final name atomically. It never replaces an
 * existing entry. Unlike rename publication, the claimed file is visible while
 * being filled. The host requires explicit per-job approval for this method. */
static isize exclusive_copy(isize directory, const char *source, const char *final)
{
    isize in = open_at(directory, source, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    if (in < 0) return in;
    unsigned long st[64] __attribute__((aligned(8)));
    isize result = syscall6(NR_FSTAT, in, (isize)st, 0, 0, 0, 0);
    if (result < 0 || ((*(unsigned int *)((char *)st + MODE_OFFSET)) & 0170000) != 0100000)
    { close_fd(in); return -22; }
    isize out = open_at(directory, final, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC);
    if (out < 0) { close_fd(in); return out; }
    usize since_heartbeat = 0;
    const char heartbeat[] = "FSTH1\0";
    if (syscall6(NR_WRITE, 1, (isize)heartbeat, sizeof(heartbeat)-1, 0, 0, 0) != sizeof(heartbeat)-1)
    { close_fd(in); close_fd(out); return -32; }
    while (1)
    {
        isize count = syscall6(NR_READ, in, (isize)copy_buffer, sizeof(copy_buffer), 0, 0, 0);
        if (count == -4) continue;
        if (count <= 0) { result = count; break; }
        isize offset = 0;
        while (offset < count)
        {
            isize wrote = syscall6(NR_WRITE, out, (isize)(copy_buffer + offset), count-offset, 0, 0, 0);
            if (wrote == -4) continue;
            if (wrote <= 0) { result = wrote < 0 ? wrote : -5; goto completed; }
            offset += wrote;
        }
        since_heartbeat += (usize)count;
        if (since_heartbeat >= 16UL * 1024 * 1024)
        {
            if (syscall6(NR_WRITE, 1, (isize)heartbeat, sizeof(heartbeat)-1, 0, 0, 0) != sizeof(heartbeat)-1)
            { result = -32; break; }
            since_heartbeat = 0;
        }
    }
completed:
    if (result == 0) result = syscall6(NR_FSYNC, out, 0, 0, 0, 0, 0);
    close_fd(in);
    isize closed = syscall6(NR_CLOSE, out, 0, 0, 0, 0, 0);
    if (result == 0 && closed < 0) result = closed;
    /* Directory durability is not promised by this explicitly approved mode. */
    return result;
}

static int publish_exclusive(const char *stage, const char *final)
{
    if (!valid_path(stage) || !valid_path(final)) return 65;
    usize a = length(stage), b = length(final);
    while (a && stage[a-1] != '/') --a;
    while (b && final[b-1] != '/') --b;
    if (a != b || a < sizeof(root)) return 65;
    for (usize i = 0; i < a; ++i) if (stage[i] != final[i]) return 65;
    if (!owned_stage(stage+a) || prefix(final+b, ".fst-") || equal(stage, final)) return 65;
    char parent[4096];
    for (usize i = 0; i < a-1; ++i) parent[i] = stage[i];
    parent[a-1] = 0;
    isize directory = open_directory(parent);
    if (directory < 0) return 66;
    isize result = exclusive_copy(directory, stage+a, final+b);
    close_fd(directory);
    return result == 0 ? 0 : result == -17 ? 17 : 74;
}

static int release_stage(const char *path)
{
    usize offset = length(path);
    while (offset && path[offset-1] != '/') --offset;
    if (!offset || !owned_stage(path+offset)) return 65;
    char parent[4096];
    for (usize i=0; i<offset-1; ++i) parent[i]=path[i];
    parent[offset-1]=0;
    isize directory=open_directory(parent);
    if (directory<0) return 66;
    isize result=syscall6(NR_UNLINKAT,directory,(isize)(path+offset),0,0,0,0);
    close_fd(directory);
    return result==0 ? 0 : 74;
}

#include "safe_probe.h"
static int decode(const char *encoded, char *output)
{
    unsigned int buffer = 0, bits = 0;
    usize input = 0, written = 0;
    while (encoded[input] && input < 5464)
    {
        unsigned char c = (unsigned char)encoded[input++];
        if (c == '=')
        {
            while (encoded[input] == '=') ++input;
            if (encoded[input]) return 0;
            break;
        }
        unsigned int value;
        if (c >= 'A' && c <= 'Z') value = c - 'A';
        else if (c >= 'a' && c <= 'z') value = c - 'a' + 26;
        else if (c >= '0' && c <= '9') value = c - '0' + 52;
        else if (c == '+') value = 62;
        else if (c == '/') value = 63;
        else return 0;
        buffer = (buffer << 6) | value;
        bits += 6;
        if (bits >= 8)
        {
            bits -= 8;
            unsigned char byte = (unsigned char)(buffer >> bits);
            if (!byte || written >= 4095) return 0;
            output[written++] = (char)byte;
        }
    }
    if (input >= 5464 || !written) return 0;
    output[written] = 0;
    return valid_path(output);
}

static int allocate_stage(const char *path)
{
    usize offset = length(path);
    while (offset && path[offset - 1] != '/') --offset;
    if (!offset || !owned_stage(path + offset)) return 65;
    char parent[4096];
    for (usize i = 0; i < offset - 1; ++i) parent[i] = path[i];
    parent[offset - 1] = 0;
    isize directory = open_directory(parent);
    if (directory < 0) return 66;
    isize file = open_at(directory, path + offset, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC);
    if (file < 0) { close_fd(directory); return file == -17 ? 17 : 74; }
    isize result = syscall6(NR_FSYNC, file, 0, 0, 0, 0, 0);
    close_fd(file);
    close_fd(directory);
    return result < 0 ? 74 : 0;
}

static int make_directory(const char *path)
{
    isize fd = open_at(AT_FDCWD, root, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (fd < 0) return 66;
    usize offset = sizeof(root) - 1;
    if (!path[offset]) { close_fd(fd); return 0; }
    ++offset;
    while (path[offset])
    {
        char segment[256];
        usize n = 0;
        while (path[offset] && path[offset] != '/') segment[n++] = path[offset++];
        segment[n] = 0;
        isize result = syscall6(NR_MKDIRAT, fd, (isize)segment, 0700, 0, 0, 0);
        if (result < 0 && result != -17) { close_fd(fd); return 74; }
        isize next = open_at(fd, segment, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        close_fd(fd);
        if (next < 0) return 66;
        fd = next;
        if (path[offset]) ++offset;
    }
    close_fd(fd);
    return 0;
}

__attribute__((noreturn)) void fst_main(unsigned long *stack)
{
    usize argc = stack[0];
    char **argv = (char **)(stack + 1);
    int status = 65;
    if (argc == 3)
    {
        char first[4096], second[4096];
        if (equal(argv[1], "--probe")) status = decode(argv[2], first) ? probe(first, 0, 0) : 65;
        else if (equal(argv[1], "--probe-exclusive")) status = decode(argv[2], first) ? probe(first, 1, 0) : 65;
        else if (equal(argv[1], "--mkdir")) status = decode(argv[2], first) ? make_directory(first) : 65;
        else if (equal(argv[1], "--stage")) status = decode(argv[2], first) ? allocate_stage(first) : 65;
        else if (equal(argv[1], "--release-stage")) status = decode(argv[2], first) ? release_stage(first) : 65;
        else if (decode(argv[1], first) && decode(argv[2], second)) status = publish(first, second);
    }
    else if (argc == 4 && (equal(argv[1], "--probe-named") || equal(argv[1], "--probe-exclusive-named")))
    {
        char first[4096];
        if (decode(argv[2], first)) status = probe(first, equal(argv[1], "--probe-exclusive-named"), argv[3]);
    }
    else if (argc == 4 && equal(argv[1], "--commit"))
    {
        char first[4096], second[4096];
        if (decode(argv[2], first) && decode(argv[3], second)) status = publish(first, second);
    }
    else if (argc == 4 && equal(argv[1], "--exclusive"))
    {
        char first[4096], second[4096];
        if (decode(argv[2], first) && decode(argv[3], second)) status = publish_exclusive(first, second);
    }
#ifdef FST_FAST_UPLOAD_STAGE_LAB
    else if (argc == 5 && equal(argv[1], "--observe-stage-lab"))
    {
        char stage[4096];
        if (decode(argv[2], stage)) status = observe_stage_lab(stage, argv[3], argv[4]);
    }
    else if (argc == 7 && equal(argv[1], "--stream-stage-lab"))
    {
        char stage[4096];
        if (decode(argv[2], stage)) status = stream_stage_lab(stage, argv + 3);
    }
    else if (argc == 8 && equal(argv[1], "--publish-stage-lab"))
    {
        char stage[4096], final[4096];
        if (decode(argv[2], stage) && decode(argv[3], final)) status = publish_stage_lab(stage, final, argv + 4);
    }
#endif
    syscall6(NR_EXIT, status, 0, 0, 0, 0, 0);
    __builtin_unreachable();
}
#endif

#if defined(__wasm__) && (defined(FST_FAST_UPLOAD_STAGE_WASM_MODEL) || defined(FST_FAST_SOURCE_READ_WASM_MODEL))
/* The harness invokes fst_main with its own synthetic argument vector. */
#elif defined(__aarch64__)
__asm__(".text\n.global _start\n_start:\nmov x0, sp\nbl fst_main\n");
#elif defined(__x86_64__)
__asm__(".text\n.global _start\n_start:\nmov %rsp, %rdi\nandq $-16, %rsp\ncall fst_main\n");
#else
__asm__(".text\n.global _start\n_start:\nmov r0, sp\nb fst_main\n");
#endif
