/* Fixed read-only candidate commands; not embedded or reachable via the ordinary ADB command policy.
 * The host must authorize each exact address under a live USB lease. These checks additionally
 * constrain both supplied paths to Android shared storage and the target to the selected root. */
static int fst_selected_utf8(const unsigned char *text, usize count)
{
    for (usize i = 0; i < count;)
    {
        unsigned char lead = text[i++];
        if (lead < 128) continue; /* valid_path handles ASCII control characters. */
        if (lead < 0xc2 || lead > 0xf4) return 0;
        usize rest = lead < 0xe0 ? 1 : lead < 0xf0 ? 2 : 3;
        if (rest > count - i) return 0;
        unsigned char first = text[i];
        if ((lead == 0xc2 && first < 0xa0) || (lead == 0xe0 && first < 0xa0) ||
            (lead == 0xed && first > 0x9f) || (lead == 0xf0 && first < 0x90) ||
            (lead == 0xf4 && first > 0x8f)) return 0;
        while (rest--)
        {
            unsigned char next = text[i++];
            if ((next & 0xc0) != 0x80) return 0;
        }
    }
    return 1;
}

static int fst_selected_path(const char *encoded, char path[FST_READ_PATH_BYTES + 1], usize limit)
{
    usize chars = 0;
    while (chars <= 2 * FST_READ_PATH_BYTES && encoded[chars]) ++chars;
    if (!chars || (chars & 1) || chars > 2 * FST_READ_PATH_BYTES ||
        !fst_read_hex_bytes(encoded, (unsigned char *)path, chars / 2)) return 0;
    usize count = chars / 2;
    path[count] = 0;
    if (length(path) != count || !valid_path(path) || !fst_selected_utf8((const unsigned char *)path, count)) return 0;
    usize levels = 0;
    for (usize i = sizeof(root) - 1; i < count; ++i)
        if (path[i] == '/' && ++levels > limit) return 0;
    return 1;
}

static int fst_selected_read(usize argc, char **argv)
{
    int directory = argc == 5 && equal(argv[1], "--observe-selected-directory");
    int observe = argc == 6 && equal(argv[1], "--observe-selected-file");
    int stream = argc == 6 && equal(argv[1], "--stream-selected-file");
    if (!directory && !observe && !stream) return 65;

    char selected[FST_READ_PATH_BYTES + 1], target[FST_READ_PATH_BYTES + 1];
    unsigned char challenge[16];
    if (!fst_selected_path(argv[2], selected, FST_READ_DIR_LIMIT - 1) ||
        !fst_selected_path(argv[3], target, FST_READ_DIR_LIMIT - (usize)directory) ||
        !fst_read_challenge(argv[directory ? 4 : 5], challenge) || !prefix(target, selected)) return 65;
    char boundary = target[length(selected)];
    if (boundary != '/' && !(directory && boundary == 0)) return 65;

    if (directory) return fst_dir_observe(target, challenge);
    usize leaf = length(target);
    while (leaf && target[leaf - 1] != '/') --leaf;
    if (observe)
    {
        fst_read_u64 size;
        return fst_read_word(argv[4], &size) && size <= 0x7fffffffffffffffULL
            ? fst_read_observe(target, leaf, size, challenge) : 65;
    }
    unsigned char approved[56];
    return fst_read_hex_bytes(argv[4], approved, sizeof(approved)) ? fst_read_stream(target, leaf, approved, challenge) : 65;
}
