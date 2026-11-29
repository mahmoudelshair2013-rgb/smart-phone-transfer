/* Included by the freestanding helper and its deterministic, no-device test harness. */
/* A probe failure retains its exact sentinels for read-only reconciliation.
 * Never run broad/best-effort cleanup after an ambiguous effect. This protocol
 * observes this operation only; it does not pin the shared-storage namespace. */
static int probe_byte(isize directory, const char *name, char expected)
{
    isize fd = open_at(directory, name, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    if (fd < 0) return 0;
    unsigned long st[64] __attribute__((aligned(8)));
    char bytes[2] = {0, 0};
    isize stat_result = syscall6(NR_FSTAT, fd, (isize)st, 0, 0, 0, 0);
    if (stat_result != 0 || ((*(unsigned int *)((char *)st + MODE_OFFSET)) & 0170000) != 0100000)
    { close_fd(fd); return 0; }
    isize count = syscall6(NR_READ, fd, (isize)bytes, sizeof(bytes), 0, 0, 0);
    isize end = count == 1 ? syscall6(NR_READ, fd, (isize)bytes + 1, 1, 0, 0, 0) : -1;
    isize closed = syscall6(NR_CLOSE, fd, 0, 0, 0, 0, 0);
    return stat_result == 0 && ((*(unsigned int *)((char *)st + MODE_OFFSET)) & 0170000) == 0100000
        && count == 1 && end == 0 && bytes[0] == expected && closed == 0;
}

static int probe_absent(isize directory, const char *name)
{
    isize fd = open_at(directory, name, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
    close_fd(fd);
    return fd == -2; /* Only ENOENT is an observed absence. */
}

static int probe_error(isize result)
{
    if (result == -17) return 17;
    if (result == -38 || result == -22 || result == -95 || result == -18) return 95;
    return 74;
}

static int probe_write(const char *data, usize size)
{
    usize at = 0;
    while (at < size)
    {
        isize wrote = syscall6(NR_WRITE, 1, (isize)(data + at), size-at, 0, 0, 0);
        if (wrote == -4) continue;
        if (wrote <= 0) return 74;
        at += (usize)wrote;
    }
    return 0;
}

static int probe_receipt(const char *token, int exclusive)
{
    static const char prefix_frame[] = "FSTP1\0";
    static const char atomic_frame[] = "\0atomic\0COLLISION_PRESERVED\0PUBLISHED_READBACK\0ARTIFACTS_ABSENT\0";
    static const char exclusive_frame[] = "\0exclusive\0COLLISION_PRESERVED\0PUBLISHED_READBACK\0ARTIFACTS_ABSENT\0";
    if (probe_write(prefix_frame, sizeof(prefix_frame)-1) != 0 || probe_write(token, 32) != 0) return 74;
    return probe_write(exclusive ? exclusive_frame : atomic_frame, exclusive ? sizeof(exclusive_frame)-1 : sizeof(atomic_frame)-1);
}

static int probe(const char *path, int exclusive, const char *provided_token)
{
    char token[33];
    if (provided_token)
    {
        if (length(provided_token) != 32) return 65;
        for (usize i = 0; i < 32; ++i)
        { if (!hex(provided_token[i])) return 65; token[i] = provided_token[i]; }
    }
    else
    {
        unsigned char random[16];
        if (syscall6(NR_GETRANDOM, (isize)random, sizeof(random), 0, 0, 0, 0) != sizeof(random)) return 95;
        const char digits[] = "0123456789abcdef";
        for (usize i = 0; i < sizeof(random); ++i)
        { token[i * 2] = digits[random[i] >> 4]; token[i * 2 + 1] = digits[random[i] & 15]; }
    }
    token[32] = 0;
    isize directory = open_directory(path);
    if (directory < 0) return 66;
    char source[45] = ".fst-probe-", final[45] = ".fst-probe-";
    for (usize i = 0; i < 32; ++i) source[11+i] = final[11+i] = token[i];
    source[43] = 's'; source[44] = 0;
    final[43] = 'f'; final[44] = 0;
    int status = 74;
    isize s = open_at(directory, source, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC);
    isize f = -1;
    if (s < 0) { status = probe_error(s); goto finished; }
    f = open_at(directory, final, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC);
    if (f < 0) { status = probe_error(f); goto finished; }
    char source_byte = 'S', final_byte = 'F';
    if (syscall6(NR_WRITE, s, (isize)&source_byte, 1, 0, 0, 0) != 1
        || syscall6(NR_WRITE, f, (isize)&final_byte, 1, 0, 0, 0) != 1
        || syscall6(NR_FSYNC, s, 0, 0, 0, 0, 0) != 0 || syscall6(NR_FSYNC, f, 0, 0, 0, 0, 0) != 0) goto finished;
    isize closed_source = syscall6(NR_CLOSE, s, 0, 0, 0, 0, 0); s = -1;
    isize closed_final = syscall6(NR_CLOSE, f, 0, 0, 0, 0, 0); f = -1;
    if (closed_source != 0 || closed_final != 0) goto finished;
#ifdef FST_TEST_PROBE_AFTER_SENTINEL_FLUSH
    if (!FST_TEST_PROBE_AFTER_SENTINEL_FLUSH()) goto finished;
#endif
    isize conflict = exclusive ? exclusive_copy(directory, source, final)
        : syscall6(NR_RENAMEAT2, directory, (isize)source, directory, (isize)final, RENAME_NOREPLACE, 0);
    if (conflict != -17) { status = conflict == 0 ? 72 : probe_error(conflict); goto finished; }
    if (!probe_byte(directory, source, 'S') || !probe_byte(directory, final, 'F')) goto finished;
    if (syscall6(NR_UNLINKAT, directory, (isize)final, 0, 0, 0, 0) != 0) goto finished;
    isize published = exclusive ? exclusive_copy(directory, source, final)
        : syscall6(NR_RENAMEAT2, directory, (isize)source, directory, (isize)final, RENAME_NOREPLACE, 0);
    if (published != 0) { status = probe_error(published); goto finished; }
    if (!exclusive && syscall6(NR_FSYNC, directory, 0, 0, 0, 0, 0) != 0) goto finished;
    if (!probe_byte(directory, final, 'S')) goto finished;
    if (exclusive)
    {
        if (!probe_byte(directory, source, 'S')
            || syscall6(NR_UNLINKAT, directory, (isize)source, 0, 0, 0, 0) != 0) goto finished;
    }
    else if (!probe_absent(directory, source)) goto finished;
#ifdef FST_TEST_PROBE_AFTER_SOURCE_RELEASE
    if (!FST_TEST_PROBE_AFTER_SOURCE_RELEASE()) goto finished;
#endif
    if (syscall6(NR_UNLINKAT, directory, (isize)final, 0, 0, 0, 0) != 0
        || !probe_absent(directory, source) || !probe_absent(directory, final)) goto finished;
    if (!exclusive && syscall6(NR_FSYNC, directory, 0, 0, 0, 0, 0) != 0) goto finished;
#ifdef FST_TEST_PROBE_BEFORE_RECEIPT
    if (!FST_TEST_PROBE_BEFORE_RECEIPT()) goto finished;
#endif
    status = 0;
finished:
    close_fd(s); close_fd(f);
    if (syscall6(NR_CLOSE, directory, 0, 0, 0, 0, 0) != 0 && status == 0) status = 74;
    return status == 0 && provided_token ? probe_receipt(token, exclusive) : status;
}

