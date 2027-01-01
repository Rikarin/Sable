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
    WCHAR begun[1024]; // what was typed of a line whose read was ended
    int begun_count;
} console_typed;

// What ends the read of a line: a canceled one would go on in the console,
// which then gives the next line typed to nobody. So the read is told to end
// at a control character, Ctrl+^, as it is of a line's Enter, but with no new
// line on the screen; and is given the key, after the End key, which moves
// what it edits to the line's end. Each has this scan code, no key's, by which
// one left over is known.
enum { CONSOLE_WAKE = 0x1E, CONSOLE_WAKE_SCAN = 0x7FFF };

static bool console_wake(void) {
    INPUT_RECORD keys[2] = { 0 };
    keys[0].EventType = keys[1].EventType = KEY_EVENT;
    keys[0].Event.KeyEvent = (KEY_EVENT_RECORD){ .bKeyDown = TRUE, .wRepeatCount = 1, .wVirtualKeyCode = VK_END, .wVirtualScanCode = CONSOLE_WAKE_SCAN };
    keys[1].Event.KeyEvent = (KEY_EVENT_RECORD){ .bKeyDown = TRUE, .wRepeatCount = 1, .wVirtualKeyCode = '6', .wVirtualScanCode = CONSOLE_WAKE_SCAN, .uChar.UnicodeChar = CONSOLE_WAKE, .dwControlKeyState = LEFT_CTRL_PRESSED };
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode, written = 0;
    if (!GetConsoleMode(input, &mode)) {
        return false;
    }

    // The End key is of a line's editing alone.
    bool line = (mode & ENABLE_LINE_INPUT) != 0;
    return WriteConsoleInputW(input, keys + !line, line ? 2 : 1, &written) && written > 0;
}

// The wait whose thread reads, which may have been ended: read and changed by
// that thread, under the same lock.
static InputWait *console_reader;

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
        // What was typed of a line before its read was ended is still on the
        // screen, and begins this one.
        bool line = GetConsoleMode(input, &mode) && (mode & ENABLE_LINE_INPUT) != 0;
        CONSOLE_READCONSOLE_CONTROL control = { .nLength = sizeof control, .nInitialChars = (ULONG)console_typed.begun_count, .dwCtrlWakeupMask = 1u << CONSOLE_WAKE };
        memcpy(units, console_typed.begun, (size_t)console_typed.begun_count * sizeof *units);
        SetLastError(ERROR_SUCCESS);
        if (!line && console_typed.begun_count > 0) {
            got = (DWORD)console_typed.begun_count;
        } else if (!ReadConsoleW(input, units, 1024, &got, line ? &control : NULL)) {
            file_failed(error);
            return -1;
        }

        console_typed.begun_count = 0;
        bool stopped = console_reader != NULL && input_wait_stopped(console_reader);
        if (got > 0 && units[got - 1] == CONSOLE_WAKE && (line || stopped)) {
            // Of a wait that was over by then, it says nothing: the line goes
            // on. One as long as the room is given as it is.
            got--;
            if (got < 1000) {
                memcpy(console_typed.begun, units, got * sizeof *units);
                console_typed.begun_count = (int)got;
                if (stopped) {
                    error->kind = FILE_ERROR_INTERRUPTED;
                    error->code = ERROR_OPERATION_ABORTED;
                    return -1;
                }

                continue;
            }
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
