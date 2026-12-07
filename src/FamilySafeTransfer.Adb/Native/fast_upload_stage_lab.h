/* Lab-only owned-stage observation, streaming and publication. The streaming
 * command cannot name a final. Publication is a separate fixed command. */
#define FST_LAB_O_PATH (1 << 21)
#if defined(__arm__)
#define FST_LAB_O_LARGEFILE (1 << 17)
#else
#define FST_LAB_O_LARGEFILE 0
#endif
#define FST_LAB_AT_EMPTY_PATH 0x1000
#define FST_LAB_STATX_SCOPE 0x101u /* TYPE | INO */
#define FST_LAB_STATX_STAGE 0x305u /* TYPE | NLINK | INO | SIZE */
#define FST_LAB_STAGE_NAME_BYTES 81

typedef unsigned long long fst_u64;
struct fst_lab_statx
{
    unsigned int mask, block_size;
    fst_u64 attributes;
    unsigned int links, uid, gid;
    unsigned short mode, reserved;
    fst_u64 inode, size;
    unsigned char other[88];
    unsigned int device_major, device_minor;
    unsigned char tail[112];
};
_Static_assert(sizeof(struct fst_lab_statx) == 256, "Linux statx result size");
_Static_assert(__builtin_offsetof(struct fst_lab_statx, inode) == 0x20, "Linux statx inode offset");
_Static_assert(__builtin_offsetof(struct fst_lab_statx, device_major) == 0x88, "Linux statx device offset");

struct fst_lab_scope
{
    fst_u64 device, parent_inode, stage_inode, length;
};

static int fst_lab_decode_word(const char *value, fst_u64 *result)
{
    fst_u64 number = 0;
    for (usize i = 0; i < 16; ++i)
    {
        unsigned char c = (unsigned char)value[i];
        if (!hex(c)) return 0;
        number = (number << 4) | (c <= '9' ? c - '0' : c - 'a' + 10);
    }
    if (value[16]) return 0;
    *result = number;
    return 1;
}

static isize fst_lab_close(isize fd)
{
    return fd < 0 ? 0 : syscall6(NR_CLOSE, fd, 0, 0, 0, 0, 0);
}

static fst_u64 fst_lab_device(const struct fst_lab_statx *info)
{
    return ((fst_u64)info->device_major << 32) | info->device_minor;
}

static int fst_lab_stat(isize fd, unsigned int required, unsigned int type, struct fst_lab_statx *info)
{
    return syscall6(NR_STATX, fd, (isize)"", FST_LAB_AT_EMPTY_PATH, required, (isize)info, 0) == 0
        && (info->mask & required) == required && (info->mode & 0170000) == type && info->inode != 0;
}

static int fst_lab_check(isize fd, const struct fst_lab_scope *scope, int directory, fst_u64 expected_size)
{
    struct fst_lab_statx info;
    unsigned int required = directory ? FST_LAB_STATX_SCOPE : FST_LAB_STATX_STAGE;
    return fst_lab_stat(fd, required, directory ? 0040000 : 0100000, &info)
        && fst_lab_device(&info) == scope->device
        && info.inode == (directory ? scope->parent_inode : scope->stage_inode)
        && (directory || (info.links == 1 && info.size == expected_size));
}

static int fst_lab_token32(const char *text)
{
    int nonzero = 0;
    for (usize i = 0; i < 32; ++i)
    {
        if (!hex(text[i])) return 0;
        if (text[i] != '0') nonzero = 1;
    }
    return nonzero;
}

/* These isolated commands never accept a regular shared-storage root. */
static const char *fst_lab_split_stage(const char *stage, char parent[4096])
{
    const char fixture[] = "/SmartPhoneTransfer-FastUpload-";
    if (!valid_path(stage) || !prefix(stage + sizeof(root) - 1, fixture)) return 0;
    const char *run = stage + sizeof(root) - 1 + sizeof(fixture) - 1;
    if (!fst_lab_token32(run) || run[32] != '/') return 0;
    usize start = length(stage);
    while (start && stage[start - 1] != '/') --start;
    if (!owned_stage(stage + start) || !fst_lab_token32(stage + start + 11)
        || !fst_lab_token32(stage + start + 44)) return 0;
    memcpy(parent, stage, start - 1);
    parent[start - 1] = 0;
    return stage + start;
}

static void fst_lab_proc_fd(char path[25], unsigned int fd)
{
    memcpy(path, "/proc/self/fd/", 14);
    char digits[10];
    usize used = 0;
    do { digits[used++] = (char)('0' + fd % 10); fd /= 10; } while (fd);
    usize cursor = 14;
    while (used) path[cursor++] = digits[--used];
    path[cursor] = 0;
}

static int fst_lab_write_all(isize fd, const unsigned char *bytes, usize count)
{
    while (count)
    {
        isize result = syscall6(NR_WRITE, fd, (isize)bytes, count, 0, 0, 0);
        if (result == -4) continue;
        if (result <= 0 || (usize)result > count) return 0;
        bytes += result;
        count -= (usize)result;
    }
    return 1;
}

static unsigned char fst_lab_buffer[262144];

static int fst_lab_pump(isize fd, fst_u64 remaining)
{
    while (remaining)
    {
        usize requested = remaining < sizeof(fst_lab_buffer) ? (usize)remaining : sizeof(fst_lab_buffer);
        isize count = syscall6(NR_READ, 0, (isize)fst_lab_buffer, requested, 0, 0, 0);
        if (count == -4) continue;
        if (count <= 0 || (usize)count > requested || !fst_lab_write_all(fd, fst_lab_buffer, (usize)count)) return 0;
        remaining -= (usize)count;
    }
    /* Exact EOF is required, including for a zero-byte source. An excess
     * byte is never written to the stage. No partial-file cleanup here. */
    isize count;
    do { count = syscall6(NR_READ, 0, (isize)fst_lab_buffer, 1, 0, 0, 0); } while (count == -4);
    return count == 0;
}

static void fst_lab_encode_scope(unsigned char bytes[32], const struct fst_lab_scope *scope)
{
    fst_u64 words[] = { scope->device, scope->parent_inode, scope->stage_inode, scope->length };
    usize offset = 0;
    for (usize word = 0; word < 4; ++word)
    {
        fst_u64 value = words[word];
        for (usize b = 0; b < 8; ++b) { bytes[offset++] = (unsigned char)value; value >>= 8; }
    }
}

static int fst_lab_receipt(const char *name, const struct fst_lab_scope *scope)
{
    unsigned char bytes[7 + FST_LAB_STAGE_NAME_BYTES + 32];
    memcpy(bytes, "FSTAS1", 7); /* includes trailing NUL */
    memcpy(bytes + 7, name, FST_LAB_STAGE_NAME_BYTES);
    fst_lab_encode_scope(bytes + 7 + FST_LAB_STAGE_NAME_BYTES, scope);
    return fst_lab_write_all(1, bytes, sizeof(bytes));
}

/* Read-only observation of an already allocated, empty, single-link stage.
 * Hold the first objects while re-resolving both names. This is an observation
 * interval, not a namespace lock or permission to act on a later session. */
static int observe_stage_lab(const char *stage, const char *job, const char *challenge)
{
    char parent[4096];
    const char *name = fst_lab_split_stage(stage, parent);
    if (!name || !fst_lab_token32(job) || job[32]
        || !fst_lab_token32(challenge) || challenge[32]) return 65;
    for (usize i = 0; i < 32; ++i) if (name[11 + i] != job[i]) return 65;

    isize directory = open_directory(parent);
    isize held = -1, current_directory = -1, current = -1;
    struct fst_lab_statx parent_info, stage_info;
    struct fst_lab_scope scope;
    int status = 66;
    if (directory < 3 || !fst_lab_stat(directory, FST_LAB_STATX_SCOPE, 0040000, &parent_info)) goto done;
    held = open_at(directory, name, FST_LAB_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    if (held < 3 || !fst_lab_stat(held, FST_LAB_STATX_STAGE, 0100000, &stage_info)
        || fst_lab_device(&parent_info) != fst_lab_device(&stage_info) || parent_info.inode == stage_info.inode
        || stage_info.size != 0 || stage_info.links != 1) goto done;
    scope = (struct fst_lab_scope){ fst_lab_device(&parent_info), parent_info.inode, stage_info.inode, stage_info.size };

    current_directory = open_directory(parent);
    if (current_directory < 3 || !fst_lab_check(current_directory, &scope, 1, 0)) goto done;
    current = open_at(current_directory, name, FST_LAB_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    if (current < 3 || !fst_lab_check(current, &scope, 0, 0)) goto done;
    status = 0;

done:
    if (fst_lab_close(current) != 0) status = 74;
    if (fst_lab_close(current_directory) != 0) status = 74;
    if (fst_lab_close(held) != 0) status = 74;
    if (fst_lab_close(directory) != 0) status = 74;
    if (status == 0)
    {
        unsigned char response[7 + 32 + FST_LAB_STAGE_NAME_BYTES + 32];
        memcpy(response, "FSTAI1", 7);
        memcpy(response + 7, challenge, 32);
        memcpy(response + 39, name, FST_LAB_STAGE_NAME_BYTES);
        fst_lab_encode_scope(response + 39 + FST_LAB_STAGE_NAME_BYTES, &scope);
        if (!fst_lab_write_all(1, response, sizeof(response))) status = 74;
    }
    return status;
}

static int stream_stage_lab(const char *stage, char *const values[4])
{
    struct fst_lab_scope scope;
    if (!valid_path(stage)
        || !fst_lab_decode_word(values[0], &scope.device)
        || !fst_lab_decode_word(values[1], &scope.parent_inode)
        || !fst_lab_decode_word(values[2], &scope.stage_inode)
        || !fst_lab_decode_word(values[3], &scope.length)
        || !scope.parent_inode || !scope.stage_inode || scope.parent_inode == scope.stage_inode
        || scope.length > 0x7fffffffffffffffULL) return 65;

    char parent[4096];
    const char *name = fst_lab_split_stage(stage, parent);
    if (!name) return 65;
    isize directory = open_directory(parent);
    isize held = -1, writer = -1, current_directory = -1, current = -1;
    int status = 66;
    if (directory < 3 || !fst_lab_check(directory, &scope, 1, 0)) goto done;
    held = open_at(directory, name, FST_LAB_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    if (held < 3 || !fst_lab_check(held, &scope, 0, 0)) goto done;
    char fd_path[25];
    fst_lab_proc_fd(fd_path, (unsigned int)held);
    writer = open_at(AT_FDCWD, fd_path, O_WRONLY | O_NONBLOCK | O_CLOEXEC | FST_LAB_O_LARGEFILE);
    if (writer < 3 || !fst_lab_check(writer, &scope, 0, 0)) goto done;

    status = 74; /* any error from this point could leave a partial stage */
    if (!fst_lab_pump(writer, scope.length)
        || syscall6(NR_FSYNC, writer, 0, 0, 0, 0, 0) != 0
        || !fst_lab_check(writer, &scope, 0, scope.length)) goto done;
    isize closed = fst_lab_close(writer);
    writer = -1;
    if (closed != 0) goto done;

    current_directory = open_directory(parent);
    if (current_directory < 3 || !fst_lab_check(current_directory, &scope, 1, 0)) goto done;
    current = open_at(current_directory, name, FST_LAB_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    if (current < 3 || !fst_lab_check(current, &scope, 0, scope.length)) goto done;
    status = 0;

done:
    if (fst_lab_close(current) != 0) status = 74;
    if (fst_lab_close(current_directory) != 0) status = 74;
    if (fst_lab_close(writer) != 0) status = 74;
    if (fst_lab_close(held) != 0) status = 74;
    if (fst_lab_close(directory) != 0) status = 74;
    if (status == 0 && !fst_lab_receipt(name, &scope)) status = 74;
    return status;
}

/* A length-only publication receipt is not content verification. This uses
 * sibling names relative to a retained directory; Linux renameat2 does not
 * condition the rename on a source inode. Before/after identity checks bound
 * the observations, not a concurrent Android namespace or power loss.
 * No replacing rename, exclusive-copy, retry or cleanup on failure. */
static int publish_stage_lab(const char *stage, const char *final, char *const values[4])
{
    struct fst_lab_scope scope;
    char parent[4096];
    const char *name = fst_lab_split_stage(stage, parent);
    if (!name || !valid_path(final)
        || !fst_lab_decode_word(values[0], &scope.device)
        || !fst_lab_decode_word(values[1], &scope.parent_inode)
        || !fst_lab_decode_word(values[2], &scope.stage_inode)
        || !fst_lab_decode_word(values[3], &scope.length)
        || !scope.parent_inode || !scope.stage_inode || scope.parent_inode == scope.stage_inode
        || scope.length > 0x7fffffffffffffffULL) return 65;
    usize end = length(parent);
    if (!prefix(final, parent) || final[end] != '/') return 65;
    const char *leaf = final + end + 1;
    if (!*leaf || prefix(leaf, ".fst-") || equal(leaf, name)) return 65;
    for (usize i = 0; leaf[i]; ++i) if (leaf[i] == '/') return 65;

    isize directory = open_directory(parent);
    isize held = -1, resolved = -1, current_stage = -1, after_directory = -1, after_final = -1, leftover = -1;
    int status = 66;
    if (directory < 3 || !fst_lab_check(directory, &scope, 1, 0)) goto done;
    held = open_at(directory, name, O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC | FST_LAB_O_LARGEFILE);
    if (held < 3 || !fst_lab_check(held, &scope, 0, scope.length)) goto done;
    status = 74;
    if (syscall6(NR_FSYNC, held, 0, 0, 0, 0, 0) != 0) goto done;
    resolved = open_directory(parent);
    if (resolved < 3 || !fst_lab_check(resolved, &scope, 1, 0)) goto done;
    current_stage = open_at(resolved, name, FST_LAB_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    if (current_stage < 3 || !fst_lab_check(current_stage, &scope, 0, scope.length)) goto done;
    isize outcome = syscall6(NR_RENAMEAT2, resolved, (isize)name, resolved, (isize)leaf, RENAME_NOREPLACE, 0);
    if (outcome != 0)
    {
        status = outcome == -17 ? 17 : outcome == -38 || outcome == -22 || outcome == -95 || outcome == -18 ? 95 : 74;
        goto done;
    }
    if (syscall6(NR_FSYNC, resolved, 0, 0, 0, 0, 0) != 0) goto done;
    after_directory = open_directory(parent);
    if (after_directory < 3 || !fst_lab_check(after_directory, &scope, 1, 0)) goto done;
    after_final = open_at(after_directory, leaf, FST_LAB_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    if (after_final < 3 || !fst_lab_check(after_final, &scope, 0, scope.length)
        || !fst_lab_check(held, &scope, 0, scope.length)) goto done;
    leftover = open_at(after_directory, name, FST_LAB_O_PATH | O_NOFOLLOW | O_CLOEXEC);
    if (leftover != -2) goto done;
    status = 0;
done:
    if (fst_lab_close(leftover) != 0) status = 74;
    if (fst_lab_close(after_final) != 0) status = 74;
    if (fst_lab_close(after_directory) != 0) status = 74;
    if (fst_lab_close(current_stage) != 0) status = 74;
    if (fst_lab_close(resolved) != 0) status = 74;
    if (fst_lab_close(held) != 0) status = 74;
    if (fst_lab_close(directory) != 0) status = 74;
    if (status == 0)
    {
        unsigned char response[7 + FST_LAB_STAGE_NAME_BYTES + 32 + 256];
        usize leaf_bytes = length(leaf) + 1;
        memcpy(response, "FSTAP1", 7);
        memcpy(response + 7, name, FST_LAB_STAGE_NAME_BYTES);
        fst_lab_encode_scope(response + 7 + FST_LAB_STAGE_NAME_BYTES, &scope);
        memcpy(response + 7 + FST_LAB_STAGE_NAME_BYTES + 32, leaf, leaf_bytes);
        if (!fst_lab_write_all(1, response, 7 + FST_LAB_STAGE_NAME_BYTES + 32 + leaf_bytes)) status = 74;
    }
    return status;
}
