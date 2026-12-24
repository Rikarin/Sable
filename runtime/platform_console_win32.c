// The Sable runtime's standard streams for Windows where they are a console:
// what platform.h says of input_read. Part of platform_win32.c, which
// includes it.
//
// A console has characters, UTF-16: only its W functions take and give every
// one. ReadFile and WriteFile convert to and from its code pages, which are
// the console's, not the program's, and have few. What is written to one is
// platform_streams_win32.c's.

// ---- Input -----------------------------------------------------------------

// What was typed, as the program reads it: ReadConsoleW gives a line at most,
// and of one longer than its room the rest the next time. Under io.c's lock.
static struct {
    char bytes[3 * 1024 + 4];
    int at, count;
    WCHAR high;     // the first half of a pair whose second is still to be read
    bool line_open; // the last read ended within a line
} console_typed;

// Units of UTF-16 as UTF-8, a half of a pair with no other as U+FFFD, and one
// at the end kept in '*high' for the next: how many bytes.
static int console_utf8(const WCHAR *units, int count, WCHAR *high, char *bytes) {
    WCHAR whole[1025];
    int length = 0;
    if (*high != 0) {
        whole[length++] = *high;
        *high = 0;
    }

    memcpy(whole + length, units, (size_t)count * sizeof *units);
    length += count;
    if (length > 0 && whole[length - 1] >= 0xD800 && whole[length - 1] < 0xDC00) {
        *high = whole[--length];
    }

    return length == 0 ? 0 : WideCharToMultiByte(CP_UTF8, 0, whole, length, bytes, 3 * 1025, NULL, NULL);
}

static int64_t input_read(void *into, int64_t most, FileError *error) {
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode;
    if (console_typed.at == console_typed.count && !GetConsoleMode(input, &mode)) {
        return file_read((PlatformFile)(intptr_t)input, into, most, -1, error);
    }

    while (console_typed.at == console_typed.count) {
        WCHAR units[1024];
        DWORD got = 0;
        SetLastError(ERROR_SUCCESS);
        if (!ReadConsoleW(input, units, 1024, &got, NULL)) {
            file_failed(error);
            return -1;
        }

        if (got == 0) {
            // Ctrl+C, which is a signal, and no end of the input.
            if (GetLastError() == ERROR_OPERATION_ABORTED) {
                continue;
            }

            return 0;
        }

        // Ctrl+Z at a line's start is the end, as ReadFile has it.
        if (units[0] == 0x1A && !console_typed.line_open && (mode & ENABLE_PROCESSED_INPUT) != 0) {
            return 0;
        }

        console_typed.line_open = units[got - 1] != L'\n';
        console_typed.at = 0;
        console_typed.count = console_utf8(units, (int)got, &console_typed.high, console_typed.bytes);
    }

    int64_t left = console_typed.count - console_typed.at;
    int64_t take = most < left ? most : left;
    memcpy(into, console_typed.bytes + console_typed.at, (size_t)take);
    console_typed.at += (int)take;
    return take;
}
