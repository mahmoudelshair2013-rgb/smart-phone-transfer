/* Synthetic read-only command, compiled separately from both shipped and legacy read helpers. */
#if defined(__aarch64__)
#define FST_DIR_GETDENTS64 61
#else
#define FST_DIR_GETDENTS64 217 /* x86_64 and ARM EABI; the WASM model uses x86_64 numbers. */
#endif
#define FST_DIR_MASK (FST_READ_DIR_MASK | 0x80u) /* add statx ctime */
#define FST_DIR_ROWS 100
#define FST_DIR_BODY (FST_DIR_ROWS * 258)
#define FST_DIR_HEADER 128
#define FST_DIR_NAME_OFFSET 19

typedef __UINT32_TYPE__ fst_dir_u32;

struct fst_dir_object { struct fst_read_anchor id; struct fst_read_time changed; };
struct fst_dir_chain
{
    isize held[FST_READ_DIR_LIMIT];
    struct fst_dir_object object[FST_READ_DIR_LIMIT];
    usize count;
};
struct fst_dir_list
{
    unsigned char bytes[FST_DIR_BODY];
    unsigned short offsets[FST_DIR_ROWS];
    usize size, rows;
};
static struct fst_dir_list fst_dir_first, fst_dir_second;
static unsigned char fst_dir_syscall_buffer[4096] __attribute__((aligned(8)));

static fst_dir_u32 fst_dir_ror(fst_dir_u32 x, unsigned int n) { return (x >> n) | (x << (32 - n)); }

/* FIPS 180-4 SHA-256, used only for the bounded path and identity records. */
static void fst_dir_hash(const unsigned char *input, usize bytes, unsigned char out[32])
{
    static const fst_dir_u32 k[64] = {
        0x428a2f98,0x71374491,0xb5c0fbcf,0xe9b5dba5,0x3956c25b,0x59f111f1,0x923f82a4,0xab1c5ed5,
        0xd807aa98,0x12835b01,0x243185be,0x550c7dc3,0x72be5d74,0x80deb1fe,0x9bdc06a7,0xc19bf174,
        0xe49b69c1,0xefbe4786,0x0fc19dc6,0x240ca1cc,0x2de92c6f,0x4a7484aa,0x5cb0a9dc,0x76f988da,
        0x983e5152,0xa831c66d,0xb00327c8,0xbf597fc7,0xc6e00bf3,0xd5a79147,0x06ca6351,0x14292967,
        0x27b70a85,0x2e1b2138,0x4d2c6dfc,0x53380d13,0x650a7354,0x766a0abb,0x81c2c92e,0x92722c85,
        0xa2bfe8a1,0xa81a664b,0xc24b8b70,0xc76c51a3,0xd192e819,0xd6990624,0xf40e3585,0x106aa070,
        0x19a4c116,0x1e376c08,0x2748774c,0x34b0bcb5,0x391c0cb3,0x4ed8aa4a,0x5b9cca4f,0x682e6ff3,
        0x748f82ee,0x78a5636f,0x84c87814,0x8cc70208,0x90befffa,0xa4506ceb,0xbef9a3f7,0xc67178f2
    };
    fst_dir_u32 s[8] = {0x6a09e667,0xbb67ae85,0x3c6ef372,0xa54ff53a,0x510e527f,0x9b05688c,0x1f83d9ab,0x5be0cd19};
    fst_dir_u32 bits = (fst_dir_u32)bytes * 8;
    usize padded = (bytes + 72) & ~(usize)63;
    for (usize base = 0; base < padded; base += 64)
    {
        fst_dir_u32 w[64];
        for (usize i = 0; i < 16; ++i)
        {
            fst_dir_u32 word = 0;
            for (usize j = 0; j < 4; ++j)
            {
                usize pos = base + 4*i + j;
                unsigned char x = pos < bytes ? input[pos] : pos == bytes ? 0x80 :
                    pos >= padded - 4 ? (unsigned char)(bits >> (8 * (padded - 1 - pos))) : 0;
                word = (word << 8) | x;
            }
            w[i] = word;
        }
        for (usize i = 16; i < 64; ++i)
        {
            fst_dir_u32 a = w[i - 15], b = w[i - 2];
            w[i] = w[i - 16] + (fst_dir_ror(a, 7) ^ fst_dir_ror(a, 18) ^ (a >> 3)) + w[i - 7]
                + (fst_dir_ror(b, 17) ^ fst_dir_ror(b, 19) ^ (b >> 10));
        }
        fst_dir_u32 a=s[0], b=s[1], c=s[2], d=s[3], e=s[4], f=s[5], g=s[6], h=s[7];
        for (usize i = 0; i < 64; ++i)
        {
            fst_dir_u32 t1 = h + (fst_dir_ror(e,6)^fst_dir_ror(e,11)^fst_dir_ror(e,25)) + ((e&f)^(~e&g)) + k[i] + w[i];
            fst_dir_u32 t2 = (fst_dir_ror(a,2)^fst_dir_ror(a,13)^fst_dir_ror(a,22)) + ((a&b)^(a&c)^(b&c));
            h=g; g=f; f=e; e=d+t1; d=c; c=b; b=a; a=t1+t2;
        }
        s[0]+=a; s[1]+=b; s[2]+=c; s[3]+=d; s[4]+=e; s[5]+=f; s[6]+=g; s[7]+=h;
    }
    for (usize i = 0; i < 32; ++i) out[i] = (unsigned char)(s[i / 4] >> (8 * (3 - (i % 4))));
}

static int fst_dir_bytes_equal(const unsigned char *a, const unsigned char *b, usize bytes)
{
    for (usize i = 0; i < bytes; ++i) if (a[i] != b[i]) return 0;
    return 1;
}

#ifndef FST_FAST_SELECTED_READER_CANDIDATE
static int fst_dir_path(const char *encoded, char path[FST_READ_PATH_BYTES + 1])
{
    const char fixture[] = "/SmartPhoneTransfer-FastRead-";
    const usize token = sizeof(root) + sizeof(fixture) - 2;
    usize chars = length(encoded);
    if ((chars & 1) || chars > 2 * FST_READ_PATH_BYTES || chars / 2 < token + 32 ||
        !fst_read_hex_bytes(encoded, (unsigned char *)path, chars / 2)) return 0;
    path[chars / 2] = 0;
    if (length(path) != chars / 2 || !valid_path(path) || !prefix(path + sizeof(root) - 1, fixture) ||
        (path[token + 32] && path[token + 32] != '/')) return 0;
    int nonzero = 0;
    for (usize i = token; i < token + 32; ++i)
    {
        if (!hex(path[i])) return 0;
        nonzero |= path[i] != '0';
    }
    return nonzero;
}
#endif

static int fst_dir_stat(isize fd, struct fst_dir_object *object)
{
    struct fst_read_statx info;
    if (!fst_read_stat(fd, FST_DIR_MASK, 0040000u, &info) || info.changed.nanos >= 1000000000u) return 0;
    object->id = fst_read_anchor(&info);
    object->changed = info.changed;
    return object->id.device != 0;
}

static int fst_dir_same_object(const struct fst_dir_object *a, const struct fst_dir_object *b)
{
    return fst_read_same_id(a->id, b->id) && a->changed.seconds == b->changed.seconds && a->changed.nanos == b->changed.nanos;
}

static void fst_dir_close(struct fst_dir_chain *chain)
{
    while (chain->count) close_fd(chain->held[--chain->count]);
}

static int fst_dir_hold(const char *path, struct fst_dir_chain *chain, const struct fst_dir_chain *baseline)
{
    const isize flags = O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC;
#ifdef FST_FAST_SELECTED_READER_CANDIDATE
    usize cursor = sizeof(root) - 1;
    if (path[cursor] == '/') ++cursor;
#else
    usize cursor = sizeof(root);
#endif
    isize next = open_at(AT_FDCWD, root, flags);
    while (next >= 0)
    {
        usize step = chain->count;
        if (step >= FST_READ_DIR_LIMIT) { close_fd(next); break; }
        chain->held[chain->count++] = next;
        if (!fst_dir_stat(next, &chain->object[step]) || (baseline &&
            (step >= baseline->count || !fst_dir_same_object(&chain->object[step], &baseline->object[step])))) break;
        if (!path[cursor])
        {
            if (!baseline || chain->count == baseline->count) return 1;
            break;
        }
        char name[256];
        usize n = 0;
        while (path[cursor] && path[cursor] != '/') name[n++] = path[cursor++];
        name[n] = 0;
        next = open_at(next, name, flags);
        if (path[cursor] == '/') ++cursor;
    }
    return 0;
}

static int fst_dir_still_held(const struct fst_dir_chain *chain)
{
    for (usize i = 0; i < chain->count; ++i)
    {
        struct fst_dir_object now;
        if (!fst_dir_stat(chain->held[i], &now) || !fst_dir_same_object(&now, &chain->object[i])) return 0;
    }
    return 1;
}

static unsigned int fst_dir_short(const unsigned char *record) { return record[0] | (record[1] << 8); }

static int fst_dir_append(struct fst_dir_list *list, const unsigned char *name, usize length, unsigned char kind)
{
    if ((kind != 4 && kind != 8) || list->rows == FST_DIR_ROWS || list->size + length + 3 > FST_DIR_BODY) return 0;
    for (usize i = 0; i < length; ++i)
        if (name[i] < 32 || name[i] == 127 || name[i] == '/' || name[i] == '\\') return 0;
    for (usize i = 0; i < list->rows; ++i)
    {
        const unsigned char *prior = list->bytes + list->offsets[i];
        if (fst_dir_short(prior + 1) == length && fst_dir_bytes_equal(name, prior + 3, length)) return 0;
    }
    list->offsets[list->rows++] = (unsigned short)list->size;
    unsigned char *row = list->bytes + list->size;
    row[0] = kind == 8 ? 1 : 2;
    row[1] = (unsigned char)length;
    row[2] = (unsigned char)(length >> 8);
    memcpy(row + 3, name, length);
    list->size += length + 3;
    return 1;
}

static int fst_dir_list(isize fd, struct fst_dir_list *list)
{
    list->rows = list->size = 0;
    unsigned int dot = 0;
    for (usize call = 0; call < 128; ++call)
    {
        isize got = syscall6(FST_DIR_GETDENTS64, fd, (isize)fst_dir_syscall_buffer, sizeof(fst_dir_syscall_buffer), 0, 0, 0);
        if (got == -4) continue;
        if (got == 0) return 1;
        if (got < 0 || (usize)got > sizeof(fst_dir_syscall_buffer)) return 0;
        for (usize offset = 0; offset < (usize)got;)
        {
            const unsigned char *record = fst_dir_syscall_buffer + offset;
            if ((usize)got - offset < 24) return 0;
            usize size = fst_dir_short(record + 16);
            if (size < 24 || (size & 7) || size > (usize)got - offset) return 0;
            const unsigned char *name = record + FST_DIR_NAME_OFFSET;
            usize available = size - FST_DIR_NAME_OFFSET, n = 0;
            while (n < available && name[n]) ++n;
            if (!n || n > 255 || n == available) return 0;
            unsigned int special = name[0] == '.' && n == 1 ? 1 : name[0] == '.' && n == 2 && name[1] == '.' ? 2 : 0;
            if (special)
            {
                if (dot & special) return 0;
                dot |= special;
            }
            else if (!fst_dir_append(list, name, n, record[18])) return 0;
            offset += size;
        }
    }
    return 0;
}

static int fst_dir_emit_observation(const char *path, const unsigned char challenge[16], const struct fst_dir_chain *chain)
{
    unsigned char header[FST_DIR_HEADER], chain_bytes[FST_READ_DIR_LIMIT * 32];
    for (usize i = 0; i < chain->count; ++i)
    {
        const struct fst_dir_object *item = &chain->object[i];
        fst_read_little_endian(chain_bytes + 32*i, item->id.device);
        fst_read_little_endian(chain_bytes + 32*i + 8, item->id.inode);
        fst_read_little_endian(chain_bytes + 32*i + 16, (fst_read_u64)item->changed.seconds);
        fst_read_little_endian(chain_bytes + 32*i + 24, item->changed.nanos);
    }
    memcpy(header, "FSTDR1H!", 8);
    memcpy(header + 8, challenge, 16);
    fst_dir_hash((const unsigned char *)path, length(path), header + 24);
    fst_dir_hash(chain_bytes, chain->count * 32, header + 56);
    memcpy(header + 88, chain_bytes + (chain->count - 1) * 32, 32);
    fst_read_little_endian(header + 120, ((fst_read_u64)fst_dir_first.size << 32) | fst_dir_first.rows);
    if (!fst_read_emit(header, sizeof(header)) || !fst_read_emit(fst_dir_first.bytes, fst_dir_first.size)) return 74;
    memcpy(header, "FSTDR1T!", 8);
    return fst_read_emit(header, sizeof(header)) ? 0 : 74;
}

static int fst_dir_observe(const char *path, const unsigned char challenge[16])
{
    struct fst_dir_chain first, second, last;
    first.count = second.count = last.count = 0;
    int result = 67;
    if (fst_dir_hold(path, &first, 0) && fst_dir_list(first.held[first.count - 1], &fst_dir_first) &&
        fst_dir_still_held(&first) && fst_dir_hold(path, &second, &first) &&
        fst_dir_list(second.held[second.count - 1], &fst_dir_second) &&
        fst_dir_first.rows == fst_dir_second.rows && fst_dir_first.size == fst_dir_second.size &&
        fst_dir_bytes_equal(fst_dir_first.bytes, fst_dir_second.bytes, fst_dir_first.size) &&
        fst_dir_hold(path, &last, &first) && fst_dir_still_held(&first) && fst_dir_still_held(&second))
        result = fst_dir_emit_observation(path, challenge, &first);
    fst_dir_close(&last);
    fst_dir_close(&second);
    fst_dir_close(&first);
    return result;
}
