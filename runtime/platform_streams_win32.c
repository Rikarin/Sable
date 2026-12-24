// What the runtime writes to standard output and standard error on Windows,
// where they are a console. Part of platform_win32.c, which includes it
// before anything that writes.
//
// A console shows bytes in its output code page, which is the console's and
// not the program's: other programs share it, and find it changed (#1907). So
// it is left as it is, and text is written there as UTF-16 (WriteConsoleW).
// Everything else has the bytes as they are, through C's streams.
//
// The runtime writes with C's own functions on every system; here their names
// are these functions', which look first whether the stream is a console. A
// C library's printf is not among them: what it writes is in the console's
// code page, as any C program's is.

static struct ConsoleStream {
    bool console;
    SRWLOCK lock;
    // The start of a letter whose rest is still to be written.
    char begun[4];
    int count;
} console_streams[3] = { { .lock = SRWLOCK_INIT }, { .lock = SRWLOCK_INIT }, { .lock = SRWLOCK_INIT } };

// Looked at as the program starts, and as a stream is made another file's.
static void console_look(int which) {
    DWORD mode;
    HANDLE handle = GetStdHandle(which == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE);
    AcquireSRWLockExclusive(&console_streams[which].lock);
    console_streams[which].count = 0;
    __atomic_store_n(&console_streams[which].console, handle != NULL && GetConsoleMode(handle, &mode), __ATOMIC_RELAXED);
    ReleaseSRWLockExclusive(&console_streams[which].lock);
}

// How many of the bytes at the end are a letter's that they do not finish.
static int utf8_unfinished(const char *bytes, int count) {
    for (int back = 1; back <= 3 && back <= count; back++) {
        unsigned char byte = (unsigned char)bytes[count - back];
        if (byte >= 0xC0) {
            int whole = byte >= 0xF0 ? 4 : byte >= 0xE0 ? 3 : 2;
            return whole > back ? back : 0;
        }

        if (byte < 0x80) {
            break;
        }
    }

    return 0;
}

// The bytes, UTF-8, shown by the console: false where the stream is none (any
// more), and nothing was. What is no UTF-8 shows as U+FFFD.
static bool console_show(int which, const char *bytes, size_t length) {
    struct ConsoleStream *stream = &console_streams[which];
    HANDLE handle = GetStdHandle(which == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE);
    bool shown = true;
    AcquireSRWLockExclusive(&stream->lock);
    while (length > 0 && shown) {
        // No more units than bytes: a letter of four is two.
        char part[1024];
        WCHAR units[sizeof part];
        int count = stream->count;
        memcpy(part, stream->begun, (size_t)count);
        size_t take = length < sizeof part - (size_t)count ? length : sizeof part - (size_t)count;
        memcpy(part + count, bytes, take);
        bytes += take;
        length -= take;
        count += (int)take;
        stream->count = utf8_unfinished(part, count);
        count -= stream->count;
        memcpy(stream->begun, part + count, (size_t)stream->count);
        int wide = count == 0 ? 0 : MultiByteToWideChar(CP_UTF8, 0, part, count, units, (int)sizeof part);
        for (int at = 0; at < wide;) {
            DWORD put = 0;
            if (!WriteConsoleW(handle, units + at, (DWORD)(wide - at), &put, NULL) || put == 0) {
                shown = false;
                break;
            }

            at += (int)put;
        }
    }

    ReleaseSRWLockExclusive(&stream->lock);
    if (!shown) {
        errno = EIO;
    }

    return shown;
}

// 1 or 2 for standard output or error that is a console, else 0.
static int console_of(FILE *stream) {
    for (int which = 1; which < 3; which++) {
        if (__atomic_load_n(&console_streams[which].console, __ATOMIC_RELAXED) && stream == (which == 1 ? stdout : stderr)) {
            return which;
        }
    }

    return 0;
}

static size_t stream_write(const void *bytes, size_t size, size_t count, FILE *stream) {
    int which = console_of(stream);
    if (which == 0) {
        return fwrite(bytes, size, count, stream);
    }

    if (console_show(which, bytes, size * count)) {
        return count;
    }

    // C made the stream another file's since, freopen or _dup2 say.
    console_look(which);
    return console_of(stream) == 0 ? fwrite(bytes, size, count, stream) : 0;
}

static int stream_put(const char *text, FILE *stream) {
    return console_of(stream) == 0 ? fputs(text, stream) : stream_write(text, 1, strlen(text), stream) > 0 ? 0 : EOF;
}

static int stream_put_byte(int byte, FILE *stream) {
    char one = (char)byte;
    return console_of(stream) == 0 ? fputc(byte, stream) : stream_write(&one, 1, 1, stream) == 1 ? byte : EOF;
}

__attribute__((format(printf, 2, 3))) static int stream_print(FILE *stream, const char *format, ...) {
    va_list arguments;
    va_start(arguments, format);
    int length;
    if (console_of(stream) == 0) {
        length = vfprintf(stream, format, arguments);
    } else {
        // Memory is made only for what is longer: a trap says why with this.
        char brief[1024];
        va_list again;
        va_copy(again, arguments);
        length = vsnprintf(brief, sizeof brief, format, arguments);
        char *text = length < (int)sizeof brief ? brief : malloc((size_t)length + 1);
        if (text != NULL && text != brief) {
            vsnprintf(text, (size_t)length + 1, format, again);
        }

        va_end(again);
        if (length > 0) {
            stream_write(text != NULL ? text : brief, 1, text != NULL ? (size_t)length : sizeof brief - 1, stream);
        }

        if (text != brief) {
            free(text);
        }
    }

    va_end(arguments);
    return length;
}

#define fwrite stream_write
#define fputs stream_put
#define fputc stream_put_byte
#define fprintf stream_print
