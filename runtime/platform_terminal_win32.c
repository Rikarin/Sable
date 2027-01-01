// The Sable runtime's terminal for Windows, its console: what platform.h says
// of terminals. Part of platform_win32.c, which includes it.

#ifndef ENABLE_VIRTUAL_TERMINAL_PROCESSING
#define ENABLE_VIRTUAL_TERMINAL_PROCESSING 0x0004
#endif
#ifndef ENABLE_VIRTUAL_TERMINAL_INPUT
#define ENABLE_VIRTUAL_TERMINAL_INPUT 0x0200
#endif

static HANDLE terminal_handle(int stream) {
    return GetStdHandle(stream == 0 ? STD_INPUT_HANDLE : stream == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE);
}

// ---- What a stream is ------------------------------------------------------

static bool terminal_is(int stream) {
    DWORD mode;
    return GetConsoleMode(terminal_handle(stream), &mode) != FALSE;
}

// A console reads escape sequences once it is asked to, from Windows 10 1511,
// and goes on doing so once the program has ended, as a terminal would.
static bool terminal_styles(int stream) {
    HANDLE handle = terminal_handle(stream);
    DWORD mode;
    if (!GetConsoleMode(handle, &mode)) {
        return false;
    }

    DWORD wanted = mode | ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING;
    return mode == wanted || SetConsoleMode(handle, wanted) != FALSE;
}

static bool terminal_size(int stream, int *columns, int *rows) {
    CONSOLE_SCREEN_BUFFER_INFO info;
    if (!GetConsoleScreenBufferInfo(terminal_handle(stream), &info)) {
        return false;
    }

    *columns = info.srWindow.Right - info.srWindow.Left + 1;
    *rows = info.srWindow.Bottom - info.srWindow.Top + 1;
    return *columns > 0 && *rows > 0;
}

// ---- Raw mode --------------------------------------------------------------

// What is to be undone however the program ends: a console keeps the mode it
// was given once the program that gave it is gone.
static DWORD terminal_before;
static volatile LONG terminal_mode_now;
static volatile LONG terminal_shown;

static void terminal_write(const char *text) {
    DWORD written;
    WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), text, (DWORD)strlen(text), &written, NULL);
}

// No signal comes between a thing's being taken to be undone and its undoing:
// the system tells of a console's event on a thread of its own.
typedef int TerminalHeld;

static TerminalHeld terminal_hold(void) {
    return 0;
}

static void terminal_release(TerminalHeld before) {
    (void)before;
}

static void terminal_mode_undo(void) {
    SetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), terminal_before);
}

// The console of a note: where its bytes are written, a handle of its own, as
// the program's may be closed and its number another's; and the modes its
// input and output had, where they are to be put back.
typedef struct TerminalPlace {
    HANDLE output, input;
    DWORD output_before, input_before;
} TerminalPlace;

static bool terminal_place_open(TerminalPlace *place, int64_t input, int64_t output) {
    HANDLE own = GetCurrentProcess();
    place->input = NULL;
    if (!GetConsoleMode((HANDLE)(intptr_t)output, &place->output_before)
        || (input >= 0 && !GetConsoleMode((HANDLE)(intptr_t)input, &place->input_before))
        || !DuplicateHandle(own, (HANDLE)(intptr_t)output, own, &place->output, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        return false;
    }

    if (input >= 0 && !DuplicateHandle(own, (HANDLE)(intptr_t)input, own, &place->input, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        CloseHandle(place->output);
        return false;
    }

    return true;
}

static void terminal_place_undo(TerminalPlace *place, const char *text, size_t length) {
    // The bytes are read as escape sequences whatever the mode is now.
    DWORD mode, written;
    if (length > 0 && GetConsoleMode(place->output, &mode)) {
        DWORD wanted = mode | ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING;
        bool changed = mode != wanted && SetConsoleMode(place->output, wanted) != FALSE;
        WriteFile(place->output, text, (DWORD)length, &written, NULL);
        if (changed) {
            SetConsoleMode(place->output, mode);
        }
    }

    if (place->input != NULL) {
        SetConsoleMode(place->output, place->output_before);
        SetConsoleMode(place->input, place->input_before);
    }
}

static void terminal_place_close(TerminalPlace *place) {
    CloseHandle(place->output);
    if (place->input != NULL) {
        CloseHandle(place->input);
    }
}

// Windows forks no process.
static void terminal_own(void) {
}

#include "terminal_notes.c"

static void terminal_restore(void) {
    terminal_undo_all();
}

// The lines of status on standard error's console erased.
static void terminal_erase_status(int shown) {
    int lines = shown >> TERMINAL_STATUS_SHIFT;
    if (lines > 0) {
        char text[32];
        DWORD written;
        WriteFile(GetStdHandle(STD_ERROR_HANDLE), text, (DWORD)terminal_status_erasing(lines, text), &written, NULL);
    }
}

// An exception nothing handles, which ends the program as this returns: with
// what else was to hear of it told after.
static LPTOP_LEVEL_EXCEPTION_FILTER terminal_next_filter;
static volatile LONG terminal_filtering;

static LONG WINAPI terminal_unhandled(EXCEPTION_POINTERS *exception) {
    terminal_restore();
    return terminal_next_filter != NULL ? terminal_next_filter(exception) : EXCEPTION_CONTINUE_SEARCH;
}

// The console's events are platform_process_win32.c's handler's, which puts
// the terminal back before one that ends the program.
static void terminal_watch(void) {
    console_events();
    if (InterlockedExchange(&terminal_filtering, 1) == 0) {
        terminal_next_filter = SetUnhandledExceptionFilter(terminal_unhandled);
    }
}

static int terminal_mode(int mode) {
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    LONG before = InterlockedCompareExchange(&terminal_mode_now, 0, 0);
    DWORD now;
    if (!GetConsoleMode(input, &now)) {
        return -1;
    }

    if (before == mode) {
        return (int)before;
    }

    if (mode == 0) {
        bool done = SetConsoleMode(input, terminal_before) != FALSE;
        InterlockedExchange(&terminal_mode_now, 0);
        return done ? (int)before : -1;
    }

    if (before == 0) {
        terminal_before = now;
        __atomic_store_n(&terminal_mode_order, terminal_next_order(), __ATOMIC_SEQ_CST);
    }

    DWORD raw = (terminal_before & ~(DWORD)(ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT)) | ENABLE_VIRTUAL_TERMINAL_INPUT;
    if (mode == TERMINAL_RAW_ALL) {
        raw &= ~(DWORD)ENABLE_PROCESSED_INPUT;
    }

    terminal_watch();
    InterlockedExchange(&terminal_mode_now, mode);
    if (!SetConsoleMode(input, raw)) {
        InterlockedExchange(&terminal_mode_now, before);
        return -1;
    }

    return (int)before;
}

static void terminal_show(int shown) {
    terminal_watch();
    terminal_order_shown(shown);
    InterlockedExchange(&terminal_shown, shown);
}

// ---- Reading keys ----------------------------------------------------------

// What was typed, as UTF-8: with the console's virtual terminal input, a key
// that is no character comes as the sequence a terminal sends, an event for
// each of its characters. Read as events, since ReadFile gives nothing but
// ASCII on older consoles. One reader at a time (Console's lock).
static char terminal_typed[16];
static int terminal_typed_count, terminal_typed_at;
static WCHAR terminal_high;

// Whether the key is one a terminal sends NUL for with Ctrl: Space and '@',
// which '2' is the key of on a US keyboard. The keys a layout types '@' and
// NUL with are asked of user32.dll, which no program links, where it is
// loaded: a pseudoconsole gives a NUL it was sent as the latter.
static bool terminal_types_nul(const KEY_EVENT_RECORD *key) {
    // (Ctrl and the right Alt are AltGr, which is no Ctrl.)
    DWORD held = key->dwControlKeyState;
    if (!key->bKeyDown || !(held & (LEFT_CTRL_PRESSED | RIGHT_CTRL_PRESSED)) || (held & RIGHT_ALT_PRESSED)) {
        return false;
    }

    WORD code = key->wVirtualKeyCode;
    if (code == VK_SPACE || code == '2') {
        return true;
    }

    HMODULE user = GetModuleHandleW(L"user32.dll");
    __typeof__(&VkKeyScanW) key_of = user == NULL ? NULL : (__typeof__(&VkKeyScanW))(void *)GetProcAddress(user, "VkKeyScanW");
    if (key_of == NULL) {
        return false;
    }

    SHORT at = key_of(L'@'), nul = key_of(L'\0');
    return (at != -1 && code == (at & 0xFF)) || (nul != -1 && code == (nul & 0xFF));
}

static void terminal_take(const INPUT_RECORD *record) {
    if (record->EventType != KEY_EVENT) {
        return;
    }

    const KEY_EVENT_RECORD *key = &record->Event.KeyEvent;
    WCHAR unit = key->uChar.UnicodeChar;
    // What ended the read of a line, left over (platform_console_win32.c).
    if (key->wVirtualScanCode == CONSOLE_WAKE_SCAN) {
        return;
    }

    // A key that types nothing, as Shift alone, or is let go, but for Alt
    // after a character entered by its number, which comes then.
    if ((unit == 0 && !terminal_types_nul(key)) || (!key->bKeyDown && key->wVirtualKeyCode != VK_MENU)) {
        return;
    }

    if (unit >= 0xD800 && unit < 0xDC00) {
        terminal_high = unit;
        return;
    }

    WCHAR units[2] = { terminal_high, unit };
    bool pair = terminal_high != 0 && unit >= 0xDC00 && unit < 0xE000;
    terminal_high = 0;
    terminal_typed_at = 0;
    int one = WideCharToMultiByte(CP_UTF8, 0, pair ? units : &unit, pair ? 2 : 1, terminal_typed, (int)sizeof terminal_typed, NULL, NULL);
    terminal_typed_count = one;
    // A key held down, as many times as fit.
    for (WORD again = 1; again < key->wRepeatCount && terminal_typed_count + one <= (int)sizeof terminal_typed; again++) {
        memcpy(terminal_typed + terminal_typed_count, terminal_typed, (size_t)one);
        terminal_typed_count += one;
    }
}

static int terminal_read(int64_t milliseconds) {
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    int64_t until = milliseconds < 0 ? 0 : sable_time_monotonic() + milliseconds * 1000000;
    while (terminal_typed_at >= terminal_typed_count) {
        DWORD left = INFINITE;
        if (milliseconds >= 0) {
            int64_t rest = (until - sable_time_monotonic() + 999999) / 1000000;
            left = rest < 0 ? 0 : rest > 1000000000 ? 1000000000 : (DWORD)rest;
        }

        DWORD waited = WaitForSingleObject(input, left);
        if (waited == WAIT_TIMEOUT) {
            if (left == 0) {
                return TERMINAL_NOTHING;
            }

            continue;
        }

        INPUT_RECORD record;
        DWORD count;
        if (waited != WAIT_OBJECT_0 || !ReadConsoleInputW(input, &record, 1, &count)) {
            return TERMINAL_ENDED;
        }

        if (count == 1) {
            terminal_take(&record);
        }
    }

    return (unsigned char)terminal_typed[terminal_typed_at++];
}

// ---- Waiting for input -------------------------------------------------------

// A key is waited for with an event that stops it. A line of a console is
// read, and edited, by one call that waits, which a key ends (console_wake),
// and a pipe cannot be waited for: that read is canceled, by the thread it is
// on, again until it is over, as the thread may not be in it yet.
struct InputWait {
    HANDLE stop;
    HANDLE thread;
    LONG stopped;
    LONG reading;
};

static InputWait *input_wait_open(void) {
    InputWait *wait = calloc(1, sizeof *wait);
    if (wait == NULL) {
        sable_trap("out of memory");
    }

    wait->stop = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (wait->stop == NULL) {
        free(wait);
        return NULL;
    }

    return wait;
}

static bool input_wait(InputWait *wait, int64_t milliseconds) {
    HANDLE on[2] = { GetStdHandle(STD_INPUT_HANDLE), wait == NULL ? NULL : wait->stop };
    int64_t until = milliseconds < 0 ? 0 : sable_time_monotonic() + milliseconds * 1000000;
    for (;;) {
        DWORD left = INFINITE;
        if (milliseconds >= 0) {
            int64_t rest = (until - sable_time_monotonic() + 999999) / 1000000;
            left = rest < 0 ? 0 : rest > 1000000000 ? 1000000000 : (DWORD)rest;
        }

        if (WaitForMultipleObjects(wait == NULL ? 1 : 2, on, FALSE, left) != WAIT_TIMEOUT) {
            return true;
        }

        if (left == 0) {
            return false;
        }
    }
}

static bool input_wait_begin(InputWait *wait) {
    if (wait->thread == NULL && !DuplicateHandle(GetCurrentProcess(), GetCurrentThread(), GetCurrentProcess(), &wait->thread, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        wait->thread = NULL;
        return false;
    }

    console_reader = wait;
    InterlockedExchange(&wait->reading, 1);
    if (input_wait_stopped(wait)) {
        input_wait_end(wait);
        return false;
    }

    return true;
}

static void input_wait_end(InputWait *wait) {
    InterlockedExchange(&wait->reading, 0);
    console_reader = NULL;
}

static void input_wait_stop(InputWait *wait) {
    InterlockedExchange(&wait->stopped, 1);
    SetEvent(wait->stop);
    if (InterlockedCompareExchange(&wait->reading, 0, 0) == 0) {
        return;
    }

    // A console that waits itself, as while text in it is selected, ends the
    // read only after, and is not waited for.
    bool woken = console_wake();
    for (int i = 0; InterlockedCompareExchange(&wait->reading, 0, 0) != 0 && !(woken && i == 100); i++) {
        if (!woken) {
            CancelSynchronousIo(wait->thread);
        }

        Sleep(1);
    }
}

static bool input_wait_stopped(const InputWait *wait) {
    return __atomic_load_n(&wait->stopped, __ATOMIC_SEQ_CST) != 0;
}

static void input_wait_close(InputWait *wait) {
    if (wait->thread != NULL) {
        CloseHandle(wait->thread);
    }

    CloseHandle(wait->stop);
    free(wait);
}

// Of a console, never: a line typed there is read by the call that waits.
static bool input_is_ready(void) {
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    DWORD ready;
    switch (GetFileType(input)) {
    case FILE_TYPE_CHAR:
        return console_typed.at < console_typed.count || !GetConsoleMode(input, &ready);
    case FILE_TYPE_PIPE:
        return !PeekNamedPipe(input, NULL, 0, NULL, &ready, NULL) || ready > 0;
    default:
        return true;
    }
}

// ---- Pseudoterminals -------------------------------------------------------

// A pseudoconsole (ConPTY), which Windows 10 has since 1809: found as the
// program runs, as an older one has none. It is no file that another program's
// streams can be made, so has no name: a program is started in it.
struct Pty {
    HANDLE typed, written; // this program's ends of its pipes
    void *console;         // an HPCON
};

typedef struct PtyCalls {
    HRESULT(WINAPI *create)(COORD, HANDLE, HANDLE, DWORD, void **);
    HRESULT(WINAPI *resize)(void *, COORD);
    void(WINAPI *close)(void *);
} PtyCalls;

static bool pty_calls(PtyCalls *calls) {
    HMODULE library = GetModuleHandleW(L"kernel32.dll");
    *(FARPROC *)&calls->create = GetProcAddress(library, "CreatePseudoConsole");
    *(FARPROC *)&calls->resize = GetProcAddress(library, "ResizePseudoConsole");
    *(FARPROC *)&calls->close = GetProcAddress(library, "ClosePseudoConsole");
    return calls->create != NULL && calls->resize != NULL && calls->close != NULL;
}

static Pty *pty_open(void) {
    PtyCalls calls;
    if (!pty_calls(&calls)) {
        return NULL;
    }

    Pty *pty = calloc(1, sizeof *pty);
    if (pty == NULL) {
        sable_trap("out of memory");
    }

    HANDLE reads = NULL, writes = NULL;
    COORD size = { 80, 24 };
    bool made = CreatePipe(&reads, &pty->typed, NULL, 0) && CreatePipe(&pty->written, &writes, NULL, 0)
                && SUCCEEDED(calls.create(size, reads, writes, 0, &pty->console));
    // The pseudoconsole has its own of these.
    if (reads != NULL) {
        CloseHandle(reads);
    }

    if (writes != NULL) {
        CloseHandle(writes);
    }

    if (made) {
        return pty;
    }

    if (pty->typed != NULL) {
        CloseHandle(pty->typed);
    }

    if (pty->written != NULL) {
        CloseHandle(pty->written);
    }

    free(pty);
    return NULL;
}

static const char *pty_name(const Pty *pty) {
    (void)pty;
    return "";
}

// The pipes first: closing the pseudoconsole waits for what it has written
// to be read, or not to be any more.
static void pty_close(Pty *pty) {
    PtyCalls calls;
    CloseHandle(pty->typed);
    CloseHandle(pty->written);
    if (pty_calls(&calls)) {
        calls.close(pty->console);
    }

    free(pty);
}

static int pty_read(Pty *pty, int64_t milliseconds) {
    ULONGLONG start = GetTickCount64();
    for (;;) {
        DWORD ready = 0, got = 0;
        unsigned char byte;
        if (!PeekNamedPipe(pty->written, NULL, 0, NULL, &ready, NULL)) {
            return TERMINAL_ENDED;
        }

        if (ready > 0) {
            return ReadFile(pty->written, &byte, 1, &got, NULL) && got == 1 ? byte : TERMINAL_ENDED;
        }

        if (milliseconds >= 0 && GetTickCount64() - start >= (ULONGLONG)milliseconds) {
            return TERMINAL_NOTHING;
        }

        Sleep(1);
    }
}

static bool pty_write(Pty *pty, int byte) {
    unsigned char one = (unsigned char)byte;
    DWORD put = 0;
    return WriteFile(pty->typed, &one, 1, &put, NULL) && put == 1;
}

static bool pty_resize(Pty *pty, int columns, int rows) {
    PtyCalls calls;
    COORD size = { (SHORT)columns, (SHORT)rows };
    return pty_calls(&calls) && SUCCEEDED(calls.resize(pty->console, size));
}

// A console's mode is known to the programs in it alone.
static int pty_mode(const Pty *pty) {
    (void)pty;
    return -1;
}

static intptr_t pty_terminal(const Pty *pty) {
    return (intptr_t)pty->console;
}

static bool pty_attach(const char *name, bool controlling) {
    (void)name;
    (void)controlling;
    return false;
}
