// The Sable runtime's platform layer for Windows, with the Microsoft C
// runtime: what platform.h says each platform gives the rest.
//
// Every name Windows takes or gives is UTF-16, and the runtime's are UTF-8:
// they are converted here, at the boundary, so that a path, an argument or
// a variable holds any character on Windows as it does elsewhere.

#include <winsock2.h>
#include <ws2tcpip.h>
#include <mswsock.h>
#include <afunix.h>
#include <iphlpapi.h>
#include <bcrypt.h>
#include <dbghelp.h>
#include <tlhelp32.h>
#include <fcntl.h>
#include <io.h>
#include <malloc.h>
#include <signal.h>
#include <shellapi.h>
#include <psapi.h>
#include <winsvc.h>

#include "wide.h"

#pragma comment(lib, "advapi32")
#pragma comment(lib, "bcrypt")
#pragma comment(lib, "dbghelp")
#pragma comment(lib, "iphlpapi")
#pragma comment(lib, "shell32")
#pragma comment(lib, "synchronization")
#pragma comment(lib, "ws2_32")

// Run as the program exits: given to atexit as the program starts. (A
// destructor is run by the C runtime only for a DLL.)
#define SABLE_AT_EXIT(name)                                                    \
    static void name(void);                                                    \
    __attribute__((constructor)) static void name##_at_exit(void) {            \
        atexit(name);                                                          \
    }                                                                          \
    static void name(void)

// ---- UTF-8 and UTF-16 ----------------------------------------------------

// Windows' wide text as the runtime has it, WTF-8 (wide.h): well-formed UTF-16
// is UTF-8, and any other comes back as it was. In memory the caller frees.
static wchar_t *to_wide(const char *bytes) {
    wchar_t *wide = malloc(wtf8_to_wide(bytes, NULL) * sizeof(wchar_t));
    if (wide == NULL) {
        sable_trap("out of memory");
    }

    wtf8_to_wide(bytes, (uint16_t *)wide);
    return wide;
}

// A text of the system's, and how a function of its gives it: into a buffer of
// so many units, whose answer is the text's length without its NUL, or, where
// the buffer is too small and nothing is written, a size that is not; 0 is a
// failure.
typedef DWORD (*TextCall)(const void *of, wchar_t *text, DWORD size);

// That text, whole, with 'ahead' units of room before it: in memory the caller
// frees, or NULL with the system's last error. What it was asked for may have
// grown since its size was told (another thread changes the directory, a
// variable, a file's name), so it is asked until it fits (#6316).
static wchar_t *text_of(TextCall call, const void *of, size_t ahead) {
    for (DWORD size = MAX_PATH;;) {
        wchar_t *text = malloc((ahead + size) * sizeof(wchar_t));
        if (text == NULL) {
            sable_trap("out of memory");
        }

        SetLastError(ERROR_SUCCESS);
        DWORD length = call(of, text + ahead, size);
        if (length > 0 && length < size) {
            return text;
        }

        DWORD error = GetLastError();
        free(text);
        if (length == 0) {
            SetLastError(error);
            return NULL;
        }

        size = length + 1;
    }
}

static DWORD current_directory_text(const void *of, wchar_t *text, DWORD size) {
    (void)of;
    return GetCurrentDirectoryW(size, text);
}

static DWORD full_path_text(const void *path, wchar_t *text, DWORD size) {
    return GetFullPathNameW(path, size, text, NULL);
}

// (That of an empty variable is a failure too, without an error.)
static DWORD variable_text(const void *name, wchar_t *text, DWORD size) {
    return GetEnvironmentVariableW(name, text, size);
}

// A whole path with the prefix that has the system take it as it is written,
// however long it is; one that has it, or is a device's, as it is.
static wchar_t *verbatim_path(const wchar_t *whole) {
    bool is = wcsncmp(whole, L"\\\\?\\", 4) == 0 || wcsncmp(whole, L"\\\\.\\", 4) == 0;
    bool share = !is && wcsncmp(whole, L"\\\\", 2) == 0;
    const wchar_t *prefix = is ? L"" : share ? L"\\\\?\\UNC\\" : L"\\\\?\\";
    const wchar_t *rest = share ? whole + 2 : whole;
    size_t before = wcslen(prefix);
    wchar_t *path = malloc((before + wcslen(rest) + 1) * sizeof(wchar_t));
    if (path == NULL) {
        sable_trap("out of memory");
    }

    wcscpy(path, prefix);
    wcscpy(path + before, rest);
    return path;
}

// A path as the system's functions take it. One of more than 260 units, or of
// a directory of more than 248, they take only as written ('\\\\?\\'), where '/',
// '.' and '..' are names like any others: so it is made whole first. It is
// the whole path that counts: a relative one is as long as the current
// directory's and its own.
static wchar_t *to_wide_path(const char *bytes) {
    enum { LONG = 240 };
    wchar_t *wide = to_wide(bytes);
    size_t given = wcslen(wide);
    if (given < LONG) {
        bool drive = given >= 2 && wide[1] == L':';
        bool rooted = given == 0 || wide[0] == L'\\' || wide[0] == L'/' || (drive && given >= 3 && (wide[2] == L'\\' || wide[2] == L'/'));
        // ("C:x" is from a directory of C:'s own, which only the system knows.)
        if (rooted || (!drive && given + GetCurrentDirectoryW(0, NULL) < LONG)) {
            return wide;
        }
    }

    if (wcsncmp(wide, L"\\\\?\\", 4) == 0 || wcsncmp(wide, L"\\\\.\\", 4) == 0) {
        return wide;
    }

    wchar_t *whole = text_of(full_path_text, wide, 0);
    // (A device's name, "NUL", is made '\\.\NUL', and is short.)
    if (whole == NULL || wcslen(whole) < LONG) {
        free(whole);
        return wide;
    }

    free(wide);
    wchar_t *verbatim = verbatim_path(whole);
    free(whole);
    return verbatim;
}

// NULL where there is no memory: for a trap's report, which may be of that.
static char *from_wide_if_room(const wchar_t *wide) {
    char *bytes = malloc(wide_to_wtf8((const uint16_t *)wide, NULL));
    if (bytes != NULL) {
        wide_to_wtf8((const uint16_t *)wide, bytes);
    }

    return bytes;
}

static char *from_wide(const wchar_t *wide) {
    char *bytes = from_wide_if_room(wide);
    if (bytes == NULL) {
        sable_trap("out of memory");
    }

    return bytes;
}

#include "platform_streams_win32.c"

// Standard streams pass bytes through as they are, as on POSIX: no '\n'
// written as "\r\n", none read back. A console shows them as UTF-8, whatever
// its code page.
static void streams_start(void) {
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    _setmode(_fileno(stderr), _O_BINARY);
    console_look(1);
    console_look(2);
}

// ---- Traps -------------------------------------------------------------------

// The return addresses of the calls that led here, this function's caller's
// first. Windows walks the stack by the unwind tables every function has.
__attribute__((noinline)) static int capture_frames(void **frames, int capacity) {
    return (int)CaptureStackBackTrace(1, (DWORD)capacity, frames, NULL);
}

// Whether the symbol SymFromAddr gave is the function the address is in.
// It gives the nearest symbol before the address, which for a function with
// none of its own is another function's (#766): an optimized build's PDB
// has a public symbol only for what is external, and none for the program's
// internal functions. A symbol of the debug information has its size; a
// public one has none, and is the function's only where the unwind table's
// function holding the address starts at it. A function with no unwind
// information (one that calls nothing and keeps nothing on the stack) cannot
// be told from the function before it, so is named by none.
static bool symbol_holds(const SYMBOL_INFOW *symbol, const char *at) {
    DWORD64 address = (DWORD64)(uintptr_t)at;
    if (symbol->Size > 0) {
        return address >= symbol->Address && address - symbol->Address < symbol->Size;
    }

#if defined(_M_X64) || defined(__x86_64__) || defined(_M_ARM64) || defined(__aarch64__)
    DWORD64 base = 0;
    PRUNTIME_FUNCTION entry = RtlLookupFunctionEntry(address, &base, NULL);
    return entry != NULL && base + entry->BeginAddress == symbol->Address;
#else
    return true;
#endif
}

// The path of an image's file, the program's for NULL, however long: in
// memory the caller frees, or NULL.
static wchar_t *module_path(HMODULE module) {
    for (DWORD size = MAX_PATH;; size *= 2) {
        wchar_t *path = malloc((size_t)size * sizeof(wchar_t));
        DWORD length = path == NULL ? 0 : GetModuleFileNameW(module, path, size);
        if (length > 0 && length < size) {
            return path;
        }

        free(path);
        if (length == 0) {
            return NULL;
        }
    }
}

// What is after the last separator of a path.
static const char *path_file(const char *path) {
    const char *file = path;
    for (const char *c = path; *c != '\0'; c++) {
        if (*c == '\\' || *c == '/') {
            file = c + 1;
        }
    }

    return file;
}

// A frame no symbol names: the file of the image it is in and its offset
// there ('program.exe + 0x1a2b'), which a debugger or a symbolizer given the
// image's PDB turns into a function; its address where no image holds it.
static void name_frame_unnamed(void *frame, char *text, size_t size) {
    HMODULE module = NULL;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)frame, &module)
        && module != NULL) {
        wchar_t *wide = module_path(module);
        char *path = wide == NULL ? NULL : from_wide_if_room(wide);
        free(wide);
        if (path != NULL) {
            snprintf(text, size, "%s + 0x%llx", path_file(path), (unsigned long long)((const char *)frame - (const char *)module));
            free(path);
            return;
        }
    }

    snprintf(text, size, "%p", frame);
}

// Where DbgHelp looks for a PDB, in memory the caller frees, or NULL for its
// own path. The program names its PDB by its file name alone (/PDBALTPATH, so
// that a build is the same bytes wherever it is made, #686), and that path is
// the working directory and _NT_SYMBOL_PATH: the program's directory goes
// first, so that a program run from elsewhere still finds the PDB beside it.
static wchar_t *symbol_path(void) {
    wchar_t *program = module_path(NULL);
    size_t length = program == NULL ? 0 : wcslen(program);
    while (length > 0 && program[length - 1] != L'\\' && program[length - 1] != L'/') {
        length--;
    }

    wchar_t *search = NULL;
    if (length > 0) {
        program[length - 1] = L'\0';
        const wchar_t *more = _wgetenv(L"_NT_SYMBOL_PATH");
        size_t room = length + 4 + (more == NULL ? 0 : wcslen(more));
        search = malloc(room * sizeof(wchar_t));
        if (search != NULL) {
            _snwprintf(search, room, more == NULL ? L"%ls;." : L"%ls;.;%ls", program, more);
        }
    }

    free(program);
    return search;
}

// A frame as 'sable.Module.function at file:line' where the PDB has its
// line (a debug build's, described in CodeView), 'sable.Module.function +
// offset' where it has only the symbol, and its image and offset otherwise
// (name_frame_unnamed), named from the program's PDB, which the link always
// writes. A symbol is taken only where it is the function's (symbol_holds).
// The return address is looked up one byte back, as on POSIX. DbgHelp is
// not safe to call from two threads at once, so the lookups take turns.
static void name_frame(void *frame, char *text, size_t size) {
    name_frame_placed(frame, text, size, NULL);
}

static void name_frame_placed(void *frame, char *text, size_t size, FramePlace *parts) {
    if (parts != NULL) {
        memset(parts, 0, sizeof *parts);
    }

    static bool symbols;
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    HANDLE process = GetCurrentProcess();
    if (!symbols) {
        // It lists the process's libraries, and fails now and then where
        // another thread loads or unloads one meanwhile: tried again, now and
        // for the next frame.
        SymSetOptions(SYMOPT_DEFERRED_LOADS | SYMOPT_LOAD_LINES);
        wchar_t *path = symbol_path();
        for (int tries = 0; !symbols && tries < 8; tries++) {
            symbols = SymInitializeW(process, path, TRUE) != FALSE;
            if (!symbols) {
                SymCleanup(process);
            }
        }

        free(path);
    }

    union {
        SYMBOL_INFOW info;
        char space[sizeof(SYMBOL_INFOW) + 512 * sizeof(WCHAR)];
    } symbol;
    memset(&symbol, 0, sizeof symbol);
    symbol.info.SizeOfStruct = sizeof(SYMBOL_INFOW);
    symbol.info.MaxNameLen = 512;
    DWORD64 offset = 0;
    const char *at = (const char *)frame - 1;
    IMAGEHLP_LINEW64 line;
    memset(&line, 0, sizeof line);
    line.SizeOfStruct = sizeof line;
    DWORD displacement = 0;
    if (symbols && SymFromAddrW(process, (DWORD64)(uintptr_t)at, &offset, &symbol.info) && symbol_holds(&symbol.info, at)) {
        char demangled[300];
        char *mangled = from_wide_if_room(symbol.info.Name);
        const char *name = mangled == NULL ? "?" : symbol_demangle(mangled, demangled, sizeof demangled);
        if (parts != NULL) {
            snprintf(parts->function, sizeof parts->function, "%s", name);
            parts->offset = (int64_t)offset + 1;
        }

        if (SymGetLineFromAddrW64(process, (DWORD64)(uintptr_t)at, &displacement, &line) && line.FileName != NULL && line.LineNumber != 0) {
            // A file's absolute path by its name, as the trap's own place
            // gives it; a relative one (the library's) as it is.
            char *path = from_wide_if_room(line.FileName);
            bool absolute = path != NULL && (path[0] == '\\' || path[0] == '/' || (path[0] != '\0' && path[1] == ':'));
            snprintf(text, size, "%s at %s:%lu", name, path == NULL ? "?" : absolute ? path_file(path) : path, (unsigned long)line.LineNumber);
            if (parts != NULL && path != NULL) {
                snprintf(parts->file, sizeof parts->file, "%s", path);
                parts->line = line.LineNumber;
            }

            free(path);
        } else {
            snprintf(text, size, "%s + %lld", name, (long long)offset + 1);
        }

        free(mangled);
    } else {
        // DbgHelp was told of the images there were as it started: one a
        // session loaded since is named by the session (session.c).
        const char *name = NULL;
        const void *start = NULL;
        if (session_symbol(at, &name, &start)) {
            snprintf(text, size, "%s + %lld", name, (long long)(at + 1 - (const char *)start));
            if (parts != NULL) {
                snprintf(parts->function, sizeof parts->function, "%s", name);
                parts->offset = at + 1 - (const char *)start;
            }
        } else {
            name_frame_unnamed(frame, text, size);
        }
    }

    ReleaseSRWLockExclusive(&lock);
}

// ---- The debugger --------------------------------------------------------

// Whether a debugger is attached to the process now (Debugger.isAttached).
bool sable_debugger_attached(void) {
    return IsDebuggerPresent() != FALSE;
}

static bool copy_if_mapped(void *to, const void *from, size_t size) {
    SIZE_T copied = 0;
    return ReadProcessMemory(GetCurrentProcess(), from, to, size, &copied) && copied == size;
}

// ---- Every thread's frames ---------------------------------------------------

// A thread as it was while it was stopped: its registers, and its stack from
// where it was at, as much of it as there is room for.
typedef struct StoppedThread {
    CONTEXT context;
    DWORD64 bottom; // where what was copied was
    size_t size;
    char stack[1 << 20];
} StoppedThread;

#if defined(_M_ARM64) || defined(__aarch64__)
#define CONTEXT_PLACE Pc
#define CONTEXT_STACK Sp
#else
#define CONTEXT_PLACE Rip
#define CONTEXT_STACK Rsp
#endif

// Stops the thread for as long as its registers and its stack are copied. The
// thread may hold any lock of the program's or the system's, the heap's or
// the one of the tables of functions, which a library being loaded takes: so
// nothing is called meanwhile that could wait for one, only the kernel (#6323).
static bool copy_stopped(HANDLE thread, StoppedThread *stopped) {
    memset(&stopped->context, 0, sizeof stopped->context);
    stopped->context.ContextFlags = CONTEXT_FULL;
    if (SuspendThread(thread) == (DWORD)-1) {
        return false;
    }

    // The committed pages from its own on are the rest of its stack.
    MEMORY_BASIC_INFORMATION pages;
    bool copied = GetThreadContext(thread, &stopped->context) != FALSE;
    stopped->bottom = stopped->context.CONTEXT_STACK;
    stopped->size = 0;
    if (copied && VirtualQuery((void *)(uintptr_t)stopped->bottom, &pages, sizeof pages) == sizeof pages && pages.State == MEM_COMMIT
        && (pages.Protect & (PAGE_READWRITE | PAGE_GUARD)) == PAGE_READWRITE) {
        size_t size = (size_t)((DWORD64)(uintptr_t)pages.BaseAddress + pages.RegionSize - stopped->bottom);
        stopped->size = size < sizeof stopped->stack ? size : sizeof stopped->stack;
        memcpy(stopped->stack, (void *)(uintptr_t)stopped->bottom, stopped->size);
    }

    ResumeThread(thread);
    return copied;
}

// A register that leads into the stack that was copied, made to lead into the
// copy; any other as it is.
static void into_copy(const StoppedThread *stopped, DWORD64 *place) {
    if (*place - stopped->bottom < stopped->size) {
        *place = (DWORD64)(uintptr_t)stopped->stack + (*place - stopped->bottom);
    }
}

// The frames of a thread as it was, by the unwind tables every function has,
// read from the copy of its stack. It runs on, and may unload a library its
// frames were in, whose tables are then gone: reading them ends the walk.
static int copied_frames(StoppedThread *stopped, void **frames, int capacity) {
    CONTEXT *context = &stopped->context;
    DWORD64 low = (DWORD64)(uintptr_t)stopped->stack;
    volatile int count = 0;
    __try {
        while (count < capacity && context->CONTEXT_PLACE != 0) {
            DWORD64 at = context->CONTEXT_PLACE;
            frames[count] = (void *)(uintptr_t)at;
            count = count + 1;
            // Whatever a function restores may be where its caller's frame is.
#if defined(_M_ARM64) || defined(__aarch64__)
            into_copy(stopped, &context->Sp);
            for (int i = 19; i <= 29; i++) {
                into_copy(stopped, &context->X[i]);
            }
#else
            into_copy(stopped, &context->Rsp);
            into_copy(stopped, &context->Rbp);
            into_copy(stopped, &context->Rbx);
            into_copy(stopped, &context->Rsi);
            into_copy(stopped, &context->Rdi);
            into_copy(stopped, &context->R12);
            into_copy(stopped, &context->R13);
            into_copy(stopped, &context->R14);
            into_copy(stopped, &context->R15);
#endif
            DWORD64 before = context->CONTEXT_STACK;
            if (before - low >= stopped->size) {
                break;
            }

            DWORD64 image = 0;
            PRUNTIME_FUNCTION function = RtlLookupFunctionEntry(at, &image, NULL);
            if (function == NULL) {
                // A leaf, which keeps nothing: its return address is where a
                // call leaves it.
#if defined(_M_ARM64) || defined(__aarch64__)
                if (context->Pc == context->Lr) {
                    break;
                }

                context->Pc = context->Lr;
#else
                if (stopped->size - (size_t)(before - low) < 8) {
                    break;
                }

                context->Rip = *(DWORD64 *)(uintptr_t)before;
                context->Rsp = before + 8;
#endif
            } else {
                void *handler = NULL;
                DWORD64 establisher = 0;
                RtlVirtualUnwind(UNW_FLAG_NHANDLER, image, at, function, context, &handler, &establisher, NULL);
            }

            // Out of the copy: what it returns to was read from beyond it.
            DWORD64 after = context->CONTEXT_STACK;
            if (after < before || after - low > stopped->size) {
                break;
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }

    return count;
}

static uintptr_t own_thread(void) {
    return GetCurrentThreadId();
}

// The threads that serve a tool: the endpoint's, and what a trace starts.
static LONG tool_threads[4];

static void serves_tool(bool serves) {
    LONG own = (LONG)GetCurrentThreadId();
    for (size_t i = 0; i < sizeof tool_threads / sizeof tool_threads[0]; i++) {
        LONG before = serves ? 0 : own;
        if (InterlockedCompareExchange((volatile LONG *)&tool_threads[i], serves ? own : 0, before) == before) {
            return;
        }
    }
}

static bool is_tool_thread(DWORD thread) {
    for (size_t i = 0; i < sizeof tool_threads / sizeof tool_threads[0]; i++) {
        if (InterlockedCompareExchange((volatile LONG *)&tool_threads[i], 0, 0) == (LONG)thread) {
            return true;
        }
    }

    return false;
}

// One caller at a time: a trace's thread and the one that answers "threads"
// may both be here, and each stop the other in the same moment, with nobody
// left to let either go on.
static void each_thread_frames(void (*told)(void **frames, int count, bool waits, uintptr_t thread)) {
    static SRWLOCK stopping = SRWLOCK_INIT;
    HANDLE threads = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (threads == INVALID_HANDLE_VALUE) {
        return;
    }

    StoppedThread *stopped = malloc(sizeof *stopped);
    if (stopped == NULL) {
        CloseHandle(threads);
        return;
    }

    THREADENTRY32 entry;
    entry.dwSize = sizeof entry;
    AcquireSRWLockExclusive(&stopping);
    for (BOOL more = Thread32First(threads, &entry); more; more = Thread32Next(threads, &entry)) {
        if (entry.th32OwnerProcessID != GetCurrentProcessId() || entry.th32ThreadID == GetCurrentThreadId()) {
            continue;
        }

        HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT, FALSE, entry.th32ThreadID);
        if (thread != NULL) {
            void *frames[BACKTRACE_DEPTH];
            int count = copy_stopped(thread, stopped) ? copied_frames(stopped, frames, BACKTRACE_DEPTH) : 0;
            CloseHandle(thread);
            if (count > 0) {
                told(frames, count, is_tool_thread(entry.th32ThreadID), entry.th32ThreadID);
            }
        }
    }

    ReleaseSRWLockExclusive(&stopping);
    free(stopped);
    CloseHandle(threads);
}

// Not _exit, which is ExitProcess: it ends every other thread and then runs
// the destructors of the libraries loaded, and one that waits for a thread of
// its own, as a GPU driver's does, never returns (#1763).
_Noreturn static void stop_at_once(int status) {
    TerminateProcess(GetCurrentProcess(), (UINT)status);
    // Not reached: a process that ends itself so does not go on.
    _exit(status);
}

// abort() would end the program with status 3, after offering it to
// Windows Error Reporting; a trap ends it as POSIX reports an abort. But a
// handler of SIGABRT, as libFuzzer's is ('sable fuzz', #909), hears of it
// first, as of the abort a trap is on POSIX: it keeps the input that
// trapped, and ends the program itself.
// A debugger stops at it, as at that abort: 'exit' is nothing it stops at.
_Noreturn static void stop_trapped(void) {
    fflush(stderr);
    if (IsDebuggerPresent()) {
        __debugbreak();
    }

    void (*handler)(int) = signal(SIGABRT, SIG_DFL);
    if (handler != SIG_DFL && handler != SIG_IGN && handler != SIG_ERR) {
        handler(SIGABRT);
    }

    stop_at_once(134);
}

// An exception nothing handles, in a program that expects to trap: ended
// with the exception's code, as Windows would end it, but before Windows
// Error Reporting is asked to report it or show its dialog.
static LONG WINAPI end_unreported(EXCEPTION_POINTERS *exception) {
    terminal_restore();
    TerminateProcess(GetCurrentProcess(), (UINT)exception->ExceptionRecord->ExceptionCode);
    return EXCEPTION_EXECUTE_HANDLER;
}

// What the process ends in from now on is not told to Windows Error
// Reporting: a trap is not anyway (stop_trapped); an exception nothing
// handles, an abort() and an error the system would ask about are not
// either, nor shown in a dialog.
static void expect_trap(void) {
    SetErrorMode(GetErrorMode() | SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    _set_abort_behavior(0, _WRITE_ABORT_MSG | _CALL_REPORTFAULT);
    SetUnhandledExceptionFilter(end_unreported);
}

// ---- Stack overflow ------------------------------------------------------

// Recursion that runs off the end of a thread's stack raises
// EXCEPTION_STACK_OVERFLOW on that thread, with only the stack Windows
// keeps back for handling it: each thread asks for enough of that to write
// the message, and a vectored handler, which runs before any other, writes
// it and ends the program as a trap does. Not instrumented by
// AddressSanitizer ('sable fuzz'), whose own faults, as it maps its shadow
// memory on first touch, come here first: an instrumented check of the
// exception's record could touch shadow not mapped yet, and fault again
// inside the handler, before ASan's handler had mapped it.
#if defined(__clang__)
__attribute__((no_sanitize("address")))
#endif
static LONG CALLBACK on_exception(EXCEPTION_POINTERS *exception) {
    if (exception->ExceptionRecord->ExceptionCode != EXCEPTION_STACK_OVERFLOW) {
        return EXCEPTION_CONTINUE_SEARCH;
    }

    // What the program printed before is its output, as before any trap.
    fflush(stdout);
    terminal_restore();
    static const char message[] = "fatal error: stack overflow: calls nested too deeply\n";
    DWORD written;
    WriteFile(GetStdHandle(STD_ERROR_HANDLE), message, sizeof message - 1, &written, NULL);
    TerminateProcess(GetCurrentProcess(), 134);
    return EXCEPTION_CONTINUE_SEARCH;
}

static void *watch_stack(void) {
    ULONG guarantee = 64 * 1024;
    SetThreadStackGuarantee(&guarantee);
    return NULL;
}

// A library that has the runtime in it stays loaded once opened, though its
// program frees it (#4269): the handler here and the pool's threads run its
// code until the process ends. The program itself is not affected.
static void stay_loaded(void) {
    HMODULE pinned = NULL;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)(void *)on_exception, &pinned);
}

static void platform_start(void) {
    stay_loaded();
    streams_start();
    watch_stack();
    AddVectoredExceptionHandler(1, on_exception);
}

// ---- Memory ----------------------------------------------------------------

// What VirtualAlloc gives starts on its allocation granularity, 64 KiB: a
// slab no larger is aligned to its size as it comes, and is taken so. A
// larger one is found by reserving twice the size, giving it back, and
// taking the aligned part of it — which another thread may take first, so
// it is tried again. (Every slab once went that way: threads that all
// wanted slabs at once took each other's holes until one gave up.)
static void *map_slabs(size_t size, int *count) {
    *count = 1; // VirtualFree gives back all that one call gave, or nothing
    if (size <= 64 * 1024) {
        return VirtualAlloc(NULL, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    }

    for (int attempt = 0; attempt < 16; attempt++) {
        char *reserved = VirtualAlloc(NULL, size * 2, MEM_RESERVE, PAGE_NOACCESS);
        if (reserved == NULL) {
            return NULL;
        }

        uintptr_t start = ((uintptr_t)reserved + size - 1) & ~(uintptr_t)(size - 1);
        VirtualFree(reserved, 0, MEM_RELEASE);
        void *slab = VirtualAlloc((void *)start, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (slab != NULL) {
            return slab;
        }
    }

    return NULL;
}

static void unmap_slab(void *slab, size_t size) {
    (void)size;
    VirtualFree(slab, 0, MEM_RELEASE);
}

static inline void *alloc_aligned(size_t alignment, size_t size) {
    return _aligned_malloc(size == 0 ? 1 : size, alignment);
}

static inline void free_aligned(void *block) {
    _aligned_free(block);
}

static inline size_t block_size(void *block) {
    return _msize(block);
}

// Kernel32's own name for it, which needs no psapi library to link.
static int64_t peak_memory(void) {
    PROCESS_MEMORY_COUNTERS counters;
    if (!K32GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof counters)) {
        return 0;
    }

    return (int64_t)counters.PeakWorkingSetSize;
}

// The memory the process holds now: its working set.
static int64_t resident_memory(void) {
    PROCESS_MEMORY_COUNTERS counters;
    if (!K32GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof counters)) {
        return 0;
    }

    return (int64_t)counters.WorkingSetSize;
}

#if defined(__x86_64__) || defined(_M_X64)
#include <cpuid.h>

// The clock's time and the processor's count of cycles at one moment: read
// again where something came between the two.
static uint64_t cycles_at(int64_t *time) {
    uint64_t cycles = 0;
    int64_t least = INT64_MAX;
    for (int i = 0; i < 8 && least > 500; i++) {
        int64_t before = sable_time_monotonic();
        uint64_t read = __builtin_ia32_rdtsc();
        int64_t after = sable_time_monotonic();
        if (after - before < least) {
            least = after - before;
            cycles = read;
            *time = before + least / 2;
        }
    }

    return cycles;
}

// The processor's cycles in a millisecond by the counter the system counts a
// thread's time with, held against its clock for one once, the same for the
// whole of the process; 0 where that counter does not keep its rate.
static int64_t cycles_per_millisecond(void) {
    static int64_t known;
    int64_t rate = __atomic_load_n(&known, __ATOMIC_RELAXED);
    if (rate != 0) {
        return rate < 0 ? 0 : rate;
    }

    // The time stamp counter is of a constant rate where bit 8 says so.
    unsigned a = 0, b = 0, c = 0, d = 0;
    rate = -1;
    if (__get_cpuid(0x80000007u, &a, &b, &c, &d) && (d & (1u << 8)) != 0) {
        int64_t begun = 0, ended = 0;
        uint64_t first = cycles_at(&begun);
        while (sable_time_monotonic() - begun < 1000000) {
        }

        uint64_t last = cycles_at(&ended);
        rate = (int64_t)((double)(last - first) * 1e6 / (double)(ended - begun));
    }

    // Of two threads that came at once, the first one's.
    int64_t other = 0;
    if (!__atomic_compare_exchange_n(&known, &other, rate, false, __ATOMIC_RELAXED, __ATOMIC_RELAXED)) {
        rate = other;
    }

    return rate < 0 ? 0 : rate;
}
#endif

// Windows keeps no sum of the processes waited for. The time it gives for
// this one moves at the ticks of its clock, 15.6 ms, so it is worked out from
// the cycles where they are of a steady rate.
static int64_t processor_time(bool children) {
    FILETIME created, exited, kernel, user;
    if (children) {
        return 0;
    }

#if defined(__x86_64__) || defined(_M_X64)
    ULONG64 cycles = 0;
    int64_t rate = cycles_per_millisecond();
    if (rate > 0 && QueryProcessCycleTime(GetCurrentProcess(), &cycles)) {
        return (int64_t)((double)cycles / (double)rate * 1e6);
    }
#endif

    if (!GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user)) {
        return -1;
    }

    return (int64_t)((((uint64_t)kernel.dwHighDateTime << 32) | kernel.dwLowDateTime)
        + (((uint64_t)user.dwHighDateTime << 32) | user.dwLowDateTime)) * 100;
}

// Cycles are counted for every process; instructions only with privileges.
static int64_t hardware_counter(bool cycles) {
    ULONG64 count = 0;
    return cycles && QueryProcessCycleTime(GetCurrentProcess(), &count) ? (int64_t)count : -1;
}

// ---- Time (Sable.Time's floor) ------------------------------------------

int64_t sable_time_monotonic(void) {
    LARGE_INTEGER counter, frequency;
    QueryPerformanceCounter(&counter);
    QueryPerformanceFrequency(&frequency);
    // In two parts, so that the product cannot overflow.
    int64_t seconds = counter.QuadPart / frequency.QuadPart;
    int64_t rest = counter.QuadPart % frequency.QuadPart;
    return seconds * 1000000000 + rest * 1000000000 / frequency.QuadPart;
}

// Interrupt time without what the machine slept, in 100 ns units: as fine
// as the system's clock tick (0.5 to 15.6 ms).
int64_t sable_time_suspending(void) {
    ULONGLONG ticks = 0;
    QueryUnbiasedInterruptTime(&ticks);
    return (int64_t)ticks * 100;
}

// Windows counts 100 ns intervals from 1601; Unix time is from 1970.
int64_t sable_time_wall_clock(void) {
    FILETIME now;
    GetSystemTimePreciseAsFileTime(&now);
    int64_t ticks = (int64_t)(((uint64_t)now.dwHighDateTime << 32) | now.dwLowDateTime);
    return (ticks - 116444736000000000LL) * 100;
}

// So many nanoseconds in the milliseconds the system waits in, rounded up,
// for a caller that looks at the clock after: a day at most, as a wait is of
// 32 bits and the greatest number is for ever.
static DWORD wait_milliseconds(int64_t nanoseconds) {
    if (nanoseconds <= 0) {
        return 0;
    }

    const int64_t day = 86400000;
    int64_t milliseconds = nanoseconds / 1000000 + (nanoseconds % 1000000 != 0);
    return (DWORD)(milliseconds < day ? milliseconds : day);
}

// The same, for the tests.
int64_t sable_time_wait_for_tests(int64_t nanoseconds) {
    return wait_milliseconds(nanoseconds);
}

// At least as long as asked: Sleep counts in milliseconds and may wake a
// little early, so it sleeps again until the clock says the time is up.
void sable_time_sleep(int64_t nanoseconds) {
    if (nanoseconds <= 0) {
        return;
    }

    int64_t now = sable_time_monotonic();
    int64_t until = nanoseconds > INT64_MAX - now ? INT64_MAX : now + nanoseconds;
    for (int64_t left = nanoseconds; left > 0; left = until - sable_time_monotonic()) {
        Sleep(wait_milliseconds(left));
    }
}

// ---- Threads ---------------------------------------------------------------

static void mutex_init(PlatformMutex *mutex) {
    InitializeSRWLock(mutex);
}

static void mutex_lock(PlatformMutex *mutex) {
    AcquireSRWLockExclusive(mutex);
}

static void mutex_unlock(PlatformMutex *mutex) {
    ReleaseSRWLockExclusive(mutex);
}

static bool mutex_try_lock(PlatformMutex *mutex) {
    return TryAcquireSRWLockExclusive(mutex) != 0;
}

// The lowest bit of a slim lock's word says it is held. Windows documents no
// such thing: were it to mean something else, a thread would only sleep
// sooner, or try in vain, as it may where nothing is known.
static bool mutex_looks_free(PlatformMutex *mutex) {
    return ((uintptr_t)__atomic_load_n(&mutex->Ptr, __ATOMIC_RELAXED) & 1) == 0;
}

static void condition_init(PlatformCondition *condition) {
    InitializeConditionVariable(condition);
}

static void condition_wait(PlatformCondition *condition, PlatformMutex *mutex, int64_t until) {
    DWORD milliseconds = INFINITE;
    if (until >= 0) {
        milliseconds = wait_milliseconds(until - sable_time_monotonic());
    }

    SleepConditionVariableSRW(condition, mutex, milliseconds, 0);
}

static void condition_signal(PlatformCondition *condition) {
    WakeConditionVariable(condition);
}

static void condition_broadcast(PlatformCondition *condition) {
    WakeAllConditionVariable(condition);
}

// A slim lock and a condition variable hold nothing but their word: there
// is nothing to destroy.
static void mutex_destroy(PlatformMutex *mutex) {
    (void)mutex;
}

static void condition_destroy(PlatformCondition *condition) {
    (void)condition;
}

typedef struct ThreadStart {
    void (*run)(void *argument);
    void *argument;
} ThreadStart;

static DWORD WINAPI thread_main(void *pointer) {
    ThreadStart start = *(ThreadStart *)pointer;
    free(pointer);
    watch_stack();
    start.run(start.argument);
    return 0;
}

// Whether another thread is ending this process (ExitProcess, which ends
// every thread but its own before it goes on): Windows starts no thread in it
// from then on, and says ERROR_ACCESS_DENIED, while a thread it has yet to end
// may run a little further (#1710). IsProcessDeleting, bit 2 of the flags of
// PROCESS_EXTENDED_BASIC_INFORMATION, says so. The thread that is ending it
// is told by RtlDllShutdownInProgress: it alone still runs by then.
static bool process_ending_elsewhere(void) {
    typedef struct ExtendedBasicInformation {
        SIZE_T size;
        void *basic[6]; // PROCESS_BASIC_INFORMATION
        ULONG flags;
    } ExtendedBasicInformation;
    typedef LONG(WINAPI *Query)(HANDLE, int, void *, ULONG, ULONG *);
    typedef BOOLEAN(WINAPI *InShutdown)(void);
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    Query query = (Query)(void *)GetProcAddress(ntdll, "NtQueryInformationProcess");
    InShutdown in_shutdown = (InShutdown)(void *)GetProcAddress(ntdll, "RtlDllShutdownInProgress");
    ExtendedBasicInformation information = { .size = sizeof information };
    return query != NULL && query(GetCurrentProcess(), 0, &information, sizeof information, NULL) >= 0
           && (information.flags & 4) != 0 && (in_shutdown == NULL || !in_shutdown());
}

static _Thread_local DWORD thread_start_failure;

static bool thread_start_sized(void (*run)(void *argument), void *argument, size_t stack) {
    ThreadStart *start = malloc(sizeof *start);
    if (start == NULL) {
        thread_start_failure = ERROR_NOT_ENOUGH_MEMORY;
        return false;
    }

    start->run = run;
    start->argument = argument;
    // Room for a handler's frames, and the guarantee (watch_stack), at least.
    enum { LEAST = 256 * 1024 };
    HANDLE thread = CreateThread(NULL, stack < LEAST ? LEAST : stack, thread_main, start, STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
    if (thread == NULL) {
        thread_start_failure = GetLastError();
        // Nothing this thread could still do is waited for: it is ended here.
        while (thread_start_failure == ERROR_ACCESS_DENIED && process_ending_elsewhere()) {
            Sleep(INFINITE);
        }

        free(start);
        return false;
    }

    CloseHandle(thread);
    return true;
}

static char *windows_error(DWORD code);

static int thread_start_error(char **text) {
    *text = windows_error(thread_start_failure);
    return (int)thread_start_failure;
}

// 8 MiB, as the main thread is linked with (PlatformLinkFlags).
static bool thread_start(void (*run)(void *argument), void *argument) {
    return thread_start_sized(run, argument, THREAD_STACK);
}

// SetThreadDescription is Windows 10's, from 1607 on: asked for, not linked.
static void thread_set_name(const char *name) {
    typedef HRESULT(WINAPI * Describe)(HANDLE, PCWSTR);
    HMODULE kernel = GetModuleHandleW(L"kernelbase.dll");
    Describe describe = kernel != NULL ? (Describe)(void *)GetProcAddress(kernel, "SetThreadDescription") : NULL;
    // A byte of UTF-8 is at most a unit of UTF-16.
    wchar_t wide[256];
    int length = (int)text_fitting(name, 255);
    int units = length == 0 ? 0 : MultiByteToWideChar(CP_UTF8, 0, name, length, wide, 255);
    if (describe != NULL && units > 0) {
        wide[units] = L'\0';
        describe(GetCurrentThread(), wide);
    }
}

// THREAD_PRIORITY_LOWEST to THREAD_PRIORITY_HIGHEST are -2 to 2. With the
// lowest a thread asks to be power throttled (EcoQoS: run slowly, on
// efficiency cores where there are any), with the two highest not to be;
// the others let the system decide. SetThreadInformation's
// ThreadPowerThrottling is Windows 10 1709's on: asked for, not linked.
typedef struct ThrottlingState {
    ULONG version, control, state;
} ThrottlingState;

enum { THROTTLE_EXECUTION_SPEED = 1, THREAD_POWER_THROTTLING_CLASS = 3 };

static void thread_set_throttling(int priority) {
    typedef BOOL(WINAPI * Inform)(HANDLE, int, LPVOID, DWORD);
    HMODULE kernel = GetModuleHandleW(L"kernel32.dll");
    Inform inform = kernel != NULL ? (Inform)(void *)GetProcAddress(kernel, "SetThreadInformation") : NULL;
    if (inform != NULL) {
        ThrottlingState state = { 1, priority == -2 || priority >= 1 ? THROTTLE_EXECUTION_SPEED : 0, priority == -2 ? THROTTLE_EXECUTION_SPEED : 0 };
        inform(GetCurrentThread(), THREAD_POWER_THROTTLING_CLASS, &state, sizeof state);
    }
}

static bool thread_set_priority(int priority) {
    thread_set_throttling(priority);
    return SetThreadPriority(GetCurrentThread(), priority) != 0;
}

static int thread_priority(void) {
    int priority = GetThreadPriority(GetCurrentThread());
    return priority == THREAD_PRIORITY_ERROR_RETURN ? 0 : priority < -2 ? -2 : priority > 2 ? 2 : priority;
}

// A processor's number is its group's times 64 and its own in the group. A
// thread is bound within one group: a set across several is refused.
static bool bind_thread(HANDLE thread, const int32_t *processors, int32_t count) {
    if (count <= 0) {
        return false;
    }

    GROUP_AFFINITY affinity;
    memset(&affinity, 0, sizeof affinity);
    affinity.Group = (WORD)(processors[0] / 64);
    for (int32_t i = 0; i < count; i++) {
        if (processors[i] / 64 != affinity.Group) {
            return false;
        }

        affinity.Mask |= (KAFFINITY)1 << (processors[i] % 64);
    }

    return SetThreadGroupAffinity(thread, &affinity, NULL) != 0;
}

static bool thread_set_affinity(const int32_t *processors, int32_t count) {
    return bind_thread(GetCurrentThread(), processors, count);
}

static DWORD WINAPI thread_of_nothing(void *argument) {
    (void)argument;
    return 0;
}

// Asked of a thread made for it: the calling one, bound and then put back,
// would be left in one group where the system lets it run in all.
static bool thread_affinity_possible(const int32_t *processors, int32_t count) {
    HANDLE thread = CreateThread(NULL, 65536, thread_of_nothing, NULL, CREATE_SUSPENDED | STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
    if (thread == NULL) {
        return false;
    }

    bool bound = bind_thread(thread, processors, count);
    ResumeThread(thread);
    CloseHandle(thread);
    return bound;
}

static int32_t thread_affinity(int32_t **processors) {
    *processors = NULL;
    GROUP_AFFINITY affinity;
    if (!GetThreadGroupAffinity(GetCurrentThread(), &affinity) || affinity.Mask == 0) {
        return 0;
    }

    *processors = malloc(64 * sizeof(int32_t));
    int32_t count = 0;
    for (int bit = 0; *processors != NULL && bit < 64; bit++) {
        if (affinity.Mask >> bit & 1) {
            (*processors)[count++] = affinity.Group * 64 + bit;
        }
    }

    return count;
}

// The processors of a group's mask, by number, into 'ids' (64 at most): how many.
static int32_t group_processors(const GROUP_AFFINITY *mask, int32_t *ids) {
    int32_t count = 0;
    for (int bit = 0; bit < 64; bit++) {
        if (mask->Mask >> bit & 1) {
            ids[count++] = mask->Group * 64 + bit;
        }
    }

    return count;
}

// GetLogicalProcessorInformationEx: its packages, NUMA nodes, cores (each
// with its efficiency class, higher the faster) and caches. A node's and a
// cache's processors are taken from their first group's mask.
static bool topology_read(Topology *topology) {
    DWORD size = 0;
    GetLogicalProcessorInformationEx(RelationAll, NULL, &size);
    if (size == 0 || GetLastError() != ERROR_INSUFFICIENT_BUFFER) {
        return false;
    }

    char *buffer = malloc(size);
    int32_t most = (int32_t)GetActiveProcessorGroupCount() * 64;
    int32_t *packages = calloc((size_t)(most > 0 ? most : 64), sizeof(int32_t));
    int32_t *nodes = calloc((size_t)(most > 0 ? most : 64), sizeof(int32_t));
    if (buffer == NULL || packages == NULL || nodes == NULL || !GetLogicalProcessorInformationEx(RelationAll, (PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX)buffer, &size)) {
        free(buffer);
        free(packages);
        free(nodes);
        return false;
    }

    int32_t ids[64];
    int32_t package = 0, core = 0;
    for (int pass = 0; pass < 2; pass++) {
        for (char *at = buffer; at < buffer + size; at += ((PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX)at)->Size) {
            PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX info = (PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX)at;
            if (pass == 0 && info->Relationship == RelationProcessorPackage) {
                for (WORD g = 0; g < info->Processor.GroupCount; g++) {
                    int32_t count = group_processors(&info->Processor.GroupMask[g], ids);
                    for (int32_t i = 0; i < count; i++) {
                        if (ids[i] < most) {
                            packages[ids[i]] = package;
                        }
                    }
                }

                package++;
            } else if (pass == 0 && info->Relationship == RelationNumaNode) {
                int32_t count = group_processors(&info->NumaNode.GroupMask, ids);
                for (int32_t i = 0; i < count; i++) {
                    if (ids[i] < most) {
                        nodes[ids[i]] = (int32_t)info->NumaNode.NodeNumber;
                    }
                }
            } else if (pass == 1 && info->Relationship == RelationProcessorCore) {
                for (WORD g = 0; g < info->Processor.GroupCount; g++) {
                    int32_t count = group_processors(&info->Processor.GroupMask[g], ids);
                    for (int32_t i = 0; i < count; i++) {
                        bool known = ids[i] < most;
                        topology_add(topology, ids[i], core, known ? packages[ids[i]] : 0, known ? nodes[ids[i]] : 0, info->Processor.EfficiencyClass);
                    }
                }

                core++;
            } else if (pass == 1 && info->Relationship == RelationCache) {
                CACHE_RELATIONSHIP *cache = &info->Cache;
                int32_t kind = cache->Type == CacheData ? CACHE_DATA : cache->Type == CacheInstruction ? CACHE_INSTRUCTION : CACHE_UNIFIED;
                int32_t count = group_processors(&cache->GroupMask, ids);
                topology_add_cache(topology, cache->Level, kind, cache->CacheSize, cache->LineSize, ids, count);
            }
        }
    }

    free(buffer);
    free(packages);
    free(nodes);
    return topology->count > 0;
}

// How many processors' time the job object the process is in may have, rounded
// up: its CPU rate's hard cap or its most, in hundredths of a percent of all
// there are; 0 where it has neither, as where its share is a weight. Of jobs in
// one another it is the innermost's, the only one a process is told of.
static DWORD job_limit(DWORD all) {
    // JOBOBJECT_CPU_RATE_CONTROL_INFORMATION and its flags, which headers for
    // an older Windows lack: a union of a rate and two halves, the most above.
    enum { RATE_ENABLE = 0x1, RATE_HARD_CAP = 0x4, RATE_MIN_MAX = 0x10, WHOLE = 10000 };
    struct {
        DWORD flags;
        DWORD rate;
    } control = { 0, 0 };
    if (!QueryInformationJobObject(NULL, (JOBOBJECTINFOCLASS)15, &control, sizeof control, NULL) || !(control.flags & RATE_ENABLE)) {
        return 0;
    }

    DWORD rate = control.flags & RATE_HARD_CAP ? control.rate : control.flags & RATE_MIN_MAX ? control.rate >> 16 : 0;
    return rate == 0 || rate >= WHOLE ? 0 : (DWORD)(((uint64_t)rate * all + WHOLE - 1) / WHOLE);
}

// Those the process is bound to, where it is of one group of processors, and no
// more than its job object has the time of.
static int processor_count(void) {
    DWORD count = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
    DWORD limit = job_limit(count);
    DWORD_PTR mine = 0, all = 0;
    if (count <= 64 && GetProcessAffinityMask(GetCurrentProcess(), &mine, &all) && mine != 0) {
        count = 0;
        for (; mine != 0; mine &= mine - 1) {
            count++;
        }
    }

    if (limit > 0 && limit < count) {
        count = limit;
    }

    return count > 0 ? (int)count : 1;
}

static void thread_yield(void) {
    SwitchToThread();
}

static void word_wait(int32_t *word, int32_t expected, int64_t nanoseconds) {
    WaitOnAddress(word, &expected, sizeof expected, nanoseconds < 0 ? INFINITE : wait_milliseconds(nanoseconds));
}

static void word_wake(int32_t *word) {
    WakeByAddressSingle(word);
}

static bool process_barrier(void) {
    FlushProcessWriteBuffers();
    return true;
}

// The calling thread's value, given to foreign_thread_end (foreign.c) as a
// fiber-local one's clean-up, which a thread that ends runs.
static void foreign_thread_end(void *pointer);

static void WINAPI foreign_fiber_end(void *value) {
    if (value != NULL) {
        foreign_thread_end(value);
    }
}

static void platform_at_thread_exit(void *value) {
    static DWORD slot = FLS_OUT_OF_INDEXES;
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    if (slot == FLS_OUT_OF_INDEXES) {
        slot = FlsAlloc(foreign_fiber_end);
    }

    ReleaseSRWLockExclusive(&lock);
    if (slot == FLS_OUT_OF_INDEXES || !FlsSetValue(slot, value)) {
        sable_trap("no thread slot is left");
    }
}

// ---- Libraries ---------------------------------------------------------------

// What the system says of an error. Some of its messages have a place for a
// file's name, '%1', which the caller says itself: 'the file' is put there.
static char *error_text(int64_t code) {
    wchar_t *text = NULL;
    DWORD length = code == 0 ? 0 : FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
        NULL, (DWORD)code, 0, (wchar_t *)&text, 0, NULL);
    while (length > 0 && (text[length - 1] == L'\n' || text[length - 1] == L'\r' || text[length - 1] == L' ' || text[length - 1] == L'.')) {
        text[--length] = L'\0';
    }

    if (length == 0) {
        LocalFree(text);
        return NULL;
    }

    // 'the file' for each place, four times as long as it.
    static const wchar_t file[] = L"the file";
    wchar_t *named = malloc(((size_t)length * 4 + 1) * sizeof *named);
    if (named == NULL) {
        sable_trap("out of memory");
    }

    size_t written = 0;
    for (DWORD i = 0; i < length; i++) {
        if (text[i] == L'%' && text[i + 1] >= L'1' && text[i + 1] <= L'9') {
            memcpy(named + written, file, sizeof file - sizeof *file);
            written += sizeof file / sizeof *file - 1;
            i++;
        } else {
            // A message of more than one line is said in one.
            named[written++] = text[i] == L'\r' || text[i] == L'\n' ? L' ' : text[i];
        }
    }

    named[written] = L'\0';
    char *message = from_wide(named);
    free(named);
    LocalFree(text);
    return message;
}

// The error's text, or its number. The one a file that is no library gives,
// '%1 is not a valid Win32 application', is said better here.
static char *windows_error(DWORD code) {
    if (code == ERROR_BAD_EXE_FORMAT) {
        return copy_text("it is not a library for this processor");
    }

    char *text = error_text((int64_t)code);
    if (text != NULL) {
        return text;
    }

    char number[48];
    snprintf(number, sizeof number, "the system's error %lu", (unsigned long)code);
    return copy_text(number);
}

// The program, as a library: its symbols are looked for in every module loaded.
static char program_library;

static void *library_open(const char *path, int flags, char **message) {
    // LIBRARY_GLOBAL is nothing here: every module's symbols are its own.
    if (path == NULL) {
        return &program_library;
    }

    wchar_t *wide = to_wide(path);
    // A path's own directory is where what it needs is looked for first;
    // a name is looked for where a program's libraries are, and not in the
    // working directory.
    bool is_path = wcspbrk(wide, L"\\/") != NULL;
    DWORD mode = 0;
    SetThreadErrorMode(SEM_FAILCRITICALERRORS, &mode);
    HMODULE library;
    DWORD code = 0;
    if (is_path) {
        // LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR is for an absolute path alone.
        wchar_t *full = _wfullpath(NULL, wide, 0);
        library = LoadLibraryExW(full != NULL ? full : wide, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        code = GetLastError();
        free(full);
    } else {
        library = LoadLibraryExW(wide, NULL, LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        code = GetLastError();
    }

    // Pinned, a module stays until the process ends. Its handle is its base.
    HMODULE pinned = NULL;
    if (library != NULL && (flags & LIBRARY_STAYS) != 0
        && !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)library, &pinned)) {
        code = GetLastError();
        FreeLibrary(library);
        library = NULL;
    }

    SetThreadErrorMode(mode, NULL);
    free(wide);
    if (library == NULL) {
        *message = windows_error(code);
    }

    return library;
}

static bool library_symbol(void *library, const char *name, void **address, char **message) {
    *address = NULL;
    DWORD code = ERROR_PROC_NOT_FOUND;
    if (library != &program_library) {
        *address = (void *)GetProcAddress(library, name);
        code = GetLastError();
    } else {
        HMODULE modules[1024];
        DWORD size = 0;
        if (EnumProcessModules(GetCurrentProcess(), modules, sizeof modules, &size)) {
            DWORD count = size / sizeof modules[0];
            for (DWORD i = 0; i < count && i < 1024 && *address == NULL; i++) {
                *address = (void *)GetProcAddress(modules[i], name);
            }
        }
    }

    if (*address == NULL) {
        *message = windows_error(code);
    }

    return *address != NULL;
}

static void library_close(void *library) {
    if (library != &program_library) {
        FreeLibrary(library);
    }
}

// A module's handle is its base, and its PE header says how big its image is.
static bool library_bounds(void *library, const void *inside, uintptr_t *low, uintptr_t *high) {
    (void)inside;
    if (library == NULL || library == &program_library) {
        return false;
    }

    const IMAGE_DOS_HEADER *dos = library;
    const IMAGE_NT_HEADERS *nt = (const IMAGE_NT_HEADERS *)((const char *)library + dos->e_lfanew);
    *low = (uintptr_t)library;
    *high = *low + nt->OptionalHeader.SizeOfImage;
    return true;
}

// ---- The I/O reactor -------------------------------------------------------

// An I/O completion port. A socket's readiness comes to it as a completion
// through ProcessSocketNotifications (Windows 10 21H1 and later): level-
// triggered and once, armed again for the ways tasks wait each time one
// begins to (reactor_arm), as wepoll and mio arm AFD's polls. Its edge-
// triggered, persistent notifications, kept as epoll's are, were seen to
// lose readiness: a task that found a socket would block waited for good
// with bytes to read (an HTTP/2 client never read the WINDOW_UPDATEs its
// server sent, about one run in six), where a level asked for as it waits
// cannot have come and gone unseen. A wake is a completion posted with no
// key.
static HANDLE reactor_port;

// Winsock, started once, before the first socket call of any kind: a
// socket is made and its address resolved before the reactor is opened to
// watch it, and without WSAStartup every call fails (WSANOTINITIALISED).
static INIT_ONCE sockets_once = INIT_ONCE_STATIC_INIT;

static BOOL CALLBACK sockets_start_once(PINIT_ONCE once, PVOID parameter, PVOID *context) {
    (void)once;
    (void)parameter;
    (void)context;
    WSADATA data;
    return WSAStartup(MAKEWORD(2, 2), &data) == 0;
}

static bool sockets_start(void) {
    return InitOnceExecuteOnce(&sockets_once, sockets_start_once, NULL, NULL) != FALSE;
}

static bool reactor_open(void) {
    if (sockets_start()) {
        reactor_port = CreateIoCompletionPort(INVALID_HANDLE_VALUE, NULL, 0, 0);
        if (reactor_port != NULL) {
            return true;
        }
    }

    reactor_refusal = (int)GetLastError();
    return false;
}

static bool reactor_notify(PlatformSocket socket, void *key, UINT8 operation, int events) {
    SOCK_NOTIFY_REGISTRATION registration = { 0 };
    registration.socket = (SOCKET)socket;
    registration.completionKey = key;
    // A hang-up stays: a writer told of it, with its buffer full, would be
    // told again and again. A reader reads the end, and waits no more.
    registration.eventFilter = (UINT16)(events & REACTOR_READABLE ? SOCK_NOTIFY_REGISTER_EVENT_IN | SOCK_NOTIFY_REGISTER_EVENT_HANGUP : 0)
                               | (UINT16)(events & REACTOR_WRITABLE ? SOCK_NOTIFY_REGISTER_EVENT_OUT : 0);
    registration.operation = operation;
    registration.triggerFlags = SOCK_NOTIFY_TRIGGER_LEVEL | SOCK_NOTIFY_TRIGGER_ONESHOT;
    DWORD refused = ProcessSocketNotifications(reactor_port, 1, &registration, 0, 0, NULL, NULL);
    refused = refused == ERROR_SUCCESS ? registration.registrationResult : refused;
    if (refused == ERROR_SUCCESS) {
        return true;
    }

    reactor_refusal = (int)refused;
    return false;
}

// Armed for both ways at first: what the socket is ready for already is
// reported, as epoll and kqueue report it as a socket is added — a
// connection to loopback is made before its task waits to be told it is
// writable, with no call of its own to try first.
static bool reactor_add(PlatformSocket socket, void *key) {
    return reactor_notify(socket, key, SOCK_NOTIFY_OP_ENABLE, REACTOR_READABLE | REACTOR_WRITABLE);
}

static void reactor_arm(PlatformSocket socket, void *key, int events) {
    reactor_notify(socket, key, SOCK_NOTIFY_OP_ENABLE, events);
}

static void reactor_remove(PlatformSocket socket) {
    reactor_notify(socket, NULL, SOCK_NOTIFY_OP_REMOVE, 0);
}

static int reactor_wait(ReactorEvent *events, int capacity, int64_t until) {
    OVERLAPPED_ENTRY ready[64];
    if (capacity > 64) {
        capacity = 64;
    }

    DWORD milliseconds = INFINITE;
    if (until >= 0) {
        milliseconds = wait_milliseconds(until - sable_time_monotonic());
    }

    ULONG count = 0;
    if (!GetQueuedCompletionStatusEx(reactor_port, ready, (ULONG)capacity, &count, milliseconds, FALSE)) {
        return 0;
    }

    int n = 0;
    for (ULONG i = 0; i < count; i++) {
        if (ready[i].lpCompletionKey == 0) {
            continue;
        }

        UINT32 what = SocketNotificationRetrieveEvents(&ready[i]);
        if (what & SOCK_NOTIFY_EVENT_REMOVE) {
            continue;
        }

        events[n].key = (void *)ready[i].lpCompletionKey;
        events[n].events = (what & (SOCK_NOTIFY_EVENT_IN | SOCK_NOTIFY_EVENT_HANGUP | SOCK_NOTIFY_EVENT_ERR) ? REACTOR_READABLE : 0)
                           | (what & (SOCK_NOTIFY_EVENT_OUT | SOCK_NOTIFY_EVENT_HANGUP | SOCK_NOTIFY_EVENT_ERR) ? REACTOR_WRITABLE : 0);
        n++;
    }

    return n;
}

static void reactor_wake(void) {
    PostQueuedCompletionStatus(reactor_port, 0, 0, NULL);
}

// ---- Sockets -----------------------------------------------------------------

static int socket_error_kind(int code) {
    switch (code) {
        case WSAECONNRESET: case WSAENOTCONN: case WSAECONNABORTED: case WSAESHUTDOWN: case WSAENETRESET: return NET_ERROR_DISCONNECTED;
        case WSAECONNREFUSED: return NET_ERROR_REFUSED;
        case WSAETIMEDOUT: return NET_ERROR_TIMED_OUT;
        case WSAENETUNREACH: case WSAEHOSTUNREACH: case WSAENETDOWN: case WSAEHOSTDOWN: case WSAEADDRNOTAVAIL: return NET_ERROR_UNREACHABLE;
        case WSAEADDRINUSE: return NET_ERROR_IN_USE;
        // Another's socket has the address to itself (SO_EXCLUSIVEADDRUSE),
        // or the program may not have it: Windows says the same of both.
        case WSAEACCES: return NET_ERROR_PERMISSION;
        case WSAEMFILE: case WSAENOBUFS: case WSA_NOT_ENOUGH_MEMORY: return NET_ERROR_TRY_LATER;
        case WSAEINVAL: case WSAEFAULT: case WSAENAMETOOLONG: case WSAEDESTADDRREQ: case WSAEISCONN: return NET_ERROR_INVALID;
        case WSAEMSGSIZE: return NET_ERROR_TOO_LONG;
        case WSAEOPNOTSUPP: case WSAENOPROTOOPT: case WSAEAFNOSUPPORT: case WSAEPROTONOSUPPORT: case WSAEPROTOTYPE: case WSAESOCKTNOSUPPORT:
            return NET_ERROR_UNSUPPORTED;
        default: return NET_ERROR_OTHER;
    }
}

static int socket_fail(void) {
    net_last_failure.code = WSAGetLastError();
    net_last_failure.kind = socket_error_kind((int)net_last_failure.code);
    return IO_FAILED;
}

static int socket_fail_as(int kind) {
    net_last_failure.code = 0;
    net_last_failure.kind = kind;
    return IO_FAILED;
}

// A call that failed: it would block, or why it did.
static int64_t socket_status(void) {
    return WSAGetLastError() == WSAEWOULDBLOCK ? IO_WOULD_BLOCK : socket_fail();
}

static bool socket_prepare(SOCKET socket) {
    u_long one = 1;
    // No program started inherits it.
    SetHandleInformation((HANDLE)socket, HANDLE_FLAG_INHERIT, 0);
    return ioctlsocket(socket, FIONBIO, &one) == 0;
}

// The address as the system takes it: its length, or 0 for one it cannot.
static int socket_address(const PlatformAddress *address, struct sockaddr_storage *to) {
    memset(to, 0, sizeof *to);
    if (address->family == NET_IPV4) {
        struct sockaddr_in *at = (struct sockaddr_in *)to;
        at->sin_family = AF_INET;
        at->sin_port = htons((u_short)address->port);
        at->sin_addr.s_addr = htonl((u_long)address->low);
        return sizeof *at;
    }

    if (address->family == NET_IPV6) {
        struct sockaddr_in6 *at = (struct sockaddr_in6 *)to;
        at->sin6_family = AF_INET6;
        at->sin6_port = htons((u_short)address->port);
        at->sin6_scope_id = address->scope;
        for (int i = 0; i < 8; i++) {
            at->sin6_addr.s6_addr[i] = (uint8_t)(address->high >> (56 - 8 * i));
            at->sin6_addr.s6_addr[8 + i] = (uint8_t)(address->low >> (56 - 8 * i));
        }

        return sizeof *at;
    }

    struct sockaddr_un *at = (struct sockaddr_un *)to;
    at->sun_family = AF_UNIX;
    if (address->path_length == 0 || address->path_length >= sizeof at->sun_path
        || memchr(address->path, '\0', address->path_length) != NULL) {
        return 0;
    }

    memcpy(at->sun_path, address->path, address->path_length);
    return (int)(offsetof(struct sockaddr_un, sun_path) + address->path_length + 1);
}

static void socket_address_from(const struct sockaddr_storage *from, int length, PlatformAddress *address) {
    memset(address, 0, sizeof *address);
    if (length >= (int)sizeof(struct sockaddr_in) && from->ss_family == AF_INET) {
        const struct sockaddr_in *at = (const struct sockaddr_in *)from;
        address->family = NET_IPV4;
        address->port = ntohs(at->sin_port);
        address->low = ntohl(at->sin_addr.s_addr);
    } else if (length >= (int)sizeof(struct sockaddr_in6) && from->ss_family == AF_INET6) {
        const struct sockaddr_in6 *at = (const struct sockaddr_in6 *)from;
        address->family = NET_IPV6;
        address->port = ntohs(at->sin6_port);
        address->scope = at->sin6_scope_id;
        for (int i = 0; i < 8; i++) {
            address->high = address->high << 8 | at->sin6_addr.s6_addr[i];
            address->low = address->low << 8 | at->sin6_addr.s6_addr[8 + i];
        }
    } else if (length >= (int)offsetof(struct sockaddr_un, sun_path) && from->ss_family == AF_UNIX) {
        const struct sockaddr_un *at = (const struct sockaddr_un *)from;
        size_t most = (size_t)length - offsetof(struct sockaddr_un, sun_path);
        address->family = NET_UNIX;
        address->path_length = strnlen(at->sun_path, most > sizeof at->sun_path ? sizeof at->sun_path : most);
        memcpy(address->path, at->sun_path, address->path_length);
    }
}

// Whether a reparse point with the tag (IO_REPARSE_TAG_AF_UNIX, which older
// headers have not) is a Unix domain socket's file: no link.
static bool is_socket_tag(DWORD tag) {
    return tag == 0x80000023u;
}

static SOCKET socket_open(const PlatformAddress *address, int kind) {
    if (!sockets_start()) {
        return INVALID_SOCKET;
    }

    if (address->family == NET_UNIX && kind != SOCK_STREAM) {
        WSASetLastError(WSAESOCKTNOSUPPORT);
        return INVALID_SOCKET;
    }

    SOCKET handle = socket(address->family == NET_IPV4 ? AF_INET : address->family == NET_IPV6 ? AF_INET6 : AF_UNIX, kind, 0);
    if (handle != INVALID_SOCKET && !socket_prepare(handle)) {
        int code = WSAGetLastError();
        closesocket(handle);
        WSASetLastError(code);
        return INVALID_SOCKET;
    }

    return handle;
}

static int socket_give_up(SOCKET handle) {
    int code = WSAGetLastError();
    closesocket(handle);
    WSASetLastError(code);
    return socket_fail();
}

static bool socket_set(SOCKET handle, int level, int name, int value) {
    return setsockopt(handle, level, name, (const char *)&value, sizeof value) == 0;
}

// SO_REUSEADDR here lets a second socket take a port another listens on,
// whoever's it is, so it is only for datagram sockets that share one, and
// every other socket has its port to itself.
static bool socket_before_bind(SOCKET handle, const PlatformAddress *address, int flags) {
    if (flags & NET_REUSE_PORT) {
        WSASetLastError(WSAENOPROTOOPT);
        return false;
    }

    if (address->family == NET_UNIX) {
        return true;
    }

    return socket_set(handle, SOL_SOCKET, flags & NET_REUSE_ADDRESS ? SO_REUSEADDR : SO_EXCLUSIVEADDRUSE, 1)
           && (address->family != NET_IPV6 || socket_set(handle, IPPROTO_IPV6, IPV6_V6ONLY, !(flags & NET_DUAL_STACK)));
}

static bool socket_bind(SOCKET handle, const PlatformAddress *address, int flags) {
    struct sockaddr_storage at;
    int length = socket_address(address, &at);
    if (length == 0) {
        WSASetLastError(WSAEINVAL);
        return false;
    }

    if (address->family == NET_UNIX && (flags & NET_REPLACE)) {
        char *name = ((struct sockaddr_un *)&at)->sun_path;
        wchar_t *wide = to_wide(name);
        WIN32_FIND_DATAW found;
        HANDLE search = FindFirstFileW(wide, &found);
        if (search != INVALID_HANDLE_VALUE) {
            FindClose(search);
            if ((found.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) && is_socket_tag(found.dwReserved0)) {
                DeleteFileW(wide);
            }
        }

        free(wide);
    }

    return bind(handle, (struct sockaddr *)&at, length) == 0;
}

// TransmitFile works through an overlapped socket, which the reactor's
// sockets are not: the caller copies the file's bytes itself.
static int64_t socket_send_file(PlatformSocket socket, PlatformFile file, int64_t offset, int64_t count) {
    (void)socket;
    (void)file;
    (void)offset;
    (void)count;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

// Windows hands no socket down by descriptor.
static PlatformSocket socket_adopt(int descriptor, int kind) {
    (void)descriptor;
    (void)kind;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

// Windows' Unix sockets have no SCM_RIGHTS.
static int64_t socket_write_descriptors(PlatformSocket socket, const void *bytes, int64_t size, const int32_t *descriptors, int count) {
    (void)socket;
    (void)bytes;
    (void)size;
    (void)descriptors;
    (void)count;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static int64_t socket_read_descriptors(PlatformSocket socket, void *bytes, int64_t size, int32_t *descriptors, int room, int *count, bool *lost) {
    (void)socket;
    (void)bytes;
    (void)size;
    (void)descriptors;
    (void)room;
    *count = 0;
    *lost = false;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static int64_t socket_send_memory(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address) {
    (void)socket;
    (void)bytes;
    (void)size;
    (void)address;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static PlatformSocket socket_listen(const PlatformAddress *address, int backlog, int flags) {
    SOCKET handle = socket_open(address, SOCK_STREAM);
    if (handle == INVALID_SOCKET) {
        return socket_fail();
    }

    if (!socket_before_bind(handle, address, flags & ~NET_REUSE_ADDRESS) || !socket_bind(handle, address, flags) || listen(handle, backlog) != 0) {
        return socket_give_up(handle);
    }

    return (PlatformSocket)handle;
}

static PlatformSocket socket_accept(PlatformSocket listener, PlatformAddress *peer) {
    for (;;) {
        struct sockaddr_storage from;
        int length = sizeof from;
        SOCKET handle = accept((SOCKET)listener, (struct sockaddr *)&from, &length);
        if (handle != INVALID_SOCKET) {
            if (!socket_prepare(handle)) {
                closesocket(handle);
                continue;
            }

            if (from.ss_family != AF_UNIX) {
                socket_set(handle, IPPROTO_TCP, TCP_NODELAY, 1);
            }

            socket_address_from(&from, length, peer);
            return (PlatformSocket)handle;
        }

        // A connection that went before it was accepted: the next one's turn.
        if (WSAGetLastError() != WSAECONNRESET && WSAGetLastError() != WSAECONNABORTED) {
            return (PlatformSocket)socket_status();
        }
    }
}

static PlatformSocket socket_connect(const PlatformAddress *address) {
    struct sockaddr_storage to;
    int length = socket_address(address, &to);
    if (length == 0) {
        return socket_fail_as(NET_ERROR_INVALID);
    }

    if (address->family == NET_UNIX) {
        // Windows says of a path where nothing is that it refused.
        wchar_t *wide = to_wide(((struct sockaddr_un *)&to)->sun_path);
        bool missing = GetFileAttributesW(wide) == INVALID_FILE_ATTRIBUTES
                       && (GetLastError() == ERROR_FILE_NOT_FOUND || GetLastError() == ERROR_PATH_NOT_FOUND);
        free(wide);
        if (missing) {
            return socket_fail_as(NET_ERROR_NOT_FOUND);
        }
    }

    SOCKET handle = socket_open(address, SOCK_STREAM);
    if (handle == INVALID_SOCKET) {
        return socket_fail();
    }

    if (connect(handle, (struct sockaddr *)&to, length) != 0 && WSAGetLastError() != WSAEWOULDBLOCK) {
        return socket_give_up(handle);
    }

    if (address->family != NET_UNIX) {
        socket_set(handle, IPPROTO_TCP, TCP_NODELAY, 1);
    }

    return (PlatformSocket)handle;
}

static int socket_connected(PlatformSocket socket) {
    // Asked first, not last: Windows names the peer of a connection still
    // being made, and sets SO_ERROR only once select has seen it fail. A
    // caller that does not wait for the reactor (the compiler's
    // interpreter) would otherwise find a refused connection made.
    fd_set writable, failed;
    FD_ZERO(&writable);
    FD_ZERO(&failed);
    FD_SET((SOCKET)socket, &writable);
    FD_SET((SOCKET)socket, &failed);
    struct timeval now = { 0, 0 };
    int ready = select(0, NULL, &writable, &failed, &now);
    if (ready == SOCKET_ERROR) {
        return socket_fail();
    }

    if (ready == 0) {
        return IO_WOULD_BLOCK;
    }

    int error = 0;
    int length = sizeof error;
    if (getsockopt((SOCKET)socket, SOL_SOCKET, SO_ERROR, (char *)&error, &length) != 0) {
        return socket_fail();
    }

    if (error == 0 && FD_ISSET((SOCKET)socket, &failed)) {
        error = WSAECONNREFUSED;
    }

    if (error != 0) {
        WSASetLastError(error);
        return socket_fail();
    }

    struct sockaddr_storage peer;
    int peer_length = sizeof peer;
    if (getpeername((SOCKET)socket, (struct sockaddr *)&peer, &peer_length) != 0) {
        return socket_fail();
    }

    return 0;
}

static PlatformSocket socket_datagram(const PlatformAddress *address, int flags) {
    SOCKET handle = socket_open(address, SOCK_DGRAM);
    if (handle == INVALID_SOCKET) {
        return socket_fail();
    }

    if (!socket_before_bind(handle, address, flags) || !socket_bind(handle, address, flags)) {
        return socket_give_up(handle);
    }

    // A datagram no one took would have a receive fail some time later, as
    // it does on no other system (SIO_UDP_CONNRESET), and so would one that
    // ran out of hops on its way (SIO_UDP_NETRESET). No test sees the
    // second: on loopback nothing passes a router that would say so.
    BOOL off = FALSE;
    DWORD ignored = 0;
    WSAIoctl(handle, _WSAIOW(IOC_VENDOR, 12), &off, sizeof off, NULL, 0, &ignored, NULL, NULL);
    WSAIoctl(handle, _WSAIOW(IOC_VENDOR, 15), &off, sizeof off, NULL, 0, &ignored, NULL, NULL);
    return (PlatformSocket)handle;
}

static int socket_connect_datagram(PlatformSocket socket, const PlatformAddress *address) {
    struct sockaddr_storage to;
    int length = socket_address(address, &to);
    if (length == 0) {
        return socket_fail_as(NET_ERROR_INVALID);
    }

    return connect((SOCKET)socket, (struct sockaddr *)&to, length) == 0 ? 0 : socket_fail();
}

static int64_t socket_read(PlatformSocket socket, void *bytes, int64_t size) {
    int got = recv((SOCKET)socket, bytes, size > INT32_MAX ? INT32_MAX : (int)size, 0);
    if (got < 0 && WSAGetLastError() == WSAESHUTDOWN) {
        // No more is to be read of it: its end, as POSIX says it.
        return 0;
    }

    return got >= 0 ? got : socket_status();
}

static int64_t socket_write(PlatformSocket socket, const void *bytes, int64_t size) {
    int sent = send((SOCKET)socket, bytes, size > INT32_MAX ? INT32_MAX : (int)size, 0);
    return sent >= 0 ? sent : socket_status();
}

static bool socket_is_six(SOCKET handle);

// UDP segmentation offload (Windows 10 2004 and later): datagrams of a size
// sent as one buffer, and received as one; named here for older headers.
#ifndef UDP_SEND_MSG_SIZE
#define UDP_SEND_MSG_SIZE 2
#endif
#ifndef UDP_RECV_MAX_COALESCED_SIZE
#define UDP_RECV_MAX_COALESCED_SIZE 3
#endif
#ifndef UDP_COALESCED_INFO
#define UDP_COALESCED_INFO 3
#endif

// Windows marks a datagram with an ECN codepoint only as WSASendMsg's
// control data, and tells one only as WSARecvMsg's; it sends a buffer as
// datagrams of a size the same way. A codepoint of -1 marks nothing, a
// segment of 0 is one datagram.
static int64_t socket_send_marked(SOCKET handle, const void *bytes, int64_t size, struct sockaddr_storage *to, int length, int codepoint, int64_t segment) {
    // Where it goes decides, for a connected socket its peer: IPv4's option is
    // a dual-stack socket's too for a mapped address.
    if (length == 0) {
        int peer = sizeof *to;
        memset(to, 0, sizeof *to);
        if (getpeername(handle, (struct sockaddr *)to, &peer) != 0) {
            return socket_status();
        }
    }

    bool four = to->ss_family == AF_INET || IN6_IS_ADDR_V4MAPPED(&((struct sockaddr_in6 *)to)->sin6_addr);
    union {
        WSACMSGHDR align;
        char bytes[WSA_CMSG_SPACE(sizeof(INT)) + WSA_CMSG_SPACE(sizeof(DWORD))];
    } control;
    memset(&control, 0, sizeof control);
    WSABUF part = { .len = (ULONG)size, .buf = (char *)bytes };
    WSAMSG message = { 0 };
    message.name = length == 0 ? NULL : (LPSOCKADDR)to;
    message.namelen = length;
    message.lpBuffers = &part;
    message.dwBufferCount = 1;
    message.Control.buf = control.bytes;
    message.Control.len = 0;
    WSACMSGHDR *data = (WSACMSGHDR *)control.bytes;
    if (codepoint >= 0) {
        data->cmsg_level = four ? IPPROTO_IP : IPPROTO_IPV6;
        data->cmsg_type = four ? IP_ECN : IPV6_ECN;
        data->cmsg_len = WSA_CMSG_LEN(sizeof(INT));
        *(INT *)WSA_CMSG_DATA(data) = codepoint;
        message.Control.len += WSA_CMSG_SPACE(sizeof(INT));
        data = (WSACMSGHDR *)(control.bytes + WSA_CMSG_SPACE(sizeof(INT)));
    }

    if (segment > 0) {
        data->cmsg_level = IPPROTO_UDP;
        data->cmsg_type = UDP_SEND_MSG_SIZE;
        data->cmsg_len = WSA_CMSG_LEN(sizeof(DWORD));
        *(DWORD *)WSA_CMSG_DATA(data) = (DWORD)segment;
        message.Control.len += WSA_CMSG_SPACE(sizeof(DWORD));
    }

    if (message.Control.len == 0) {
        message.Control.buf = NULL;
    }

    DWORD sent = 0;
    if (WSASendMsg(handle, &message, 0, &sent, NULL, NULL) == 0) {
        return (int64_t)sent;
    }

    // A Windows without the offload: the caller sends them one by one. One
    // that has it says WSAEINVAL of a run it will not send.
    if (segment > 0 && WSAGetLastError() == WSAEINVAL) {
        DWORD held = 0;
        int room = sizeof held;
        return socket_fail_as(getsockopt(handle, IPPROTO_UDP, UDP_SEND_MSG_SIZE, (char *)&held, &room) == 0 ? NET_ERROR_INVALID : NET_ERROR_UNSUPPORTED);
    }

    if (segment > 0 && (WSAGetLastError() == WSAEOPNOTSUPP || WSAGetLastError() == WSAENOPROTOOPT)) {
        return socket_fail_as(NET_ERROR_UNSUPPORTED);
    }

    return socket_status();
}

static int64_t socket_send_to(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address, uint8_t ecn, int64_t segment) {
    if (size > INT32_MAX) {
        return socket_fail_as(NET_ERROR_TOO_LONG);
    }

    struct sockaddr_storage to;
    int length = 0;
    if (address->family != NET_NONE) {
        length = socket_address(address, &to);
        if (length == 0) {
            return socket_fail_as(NET_ERROR_INVALID);
        }
    }

    if ((ecn & 3) != 0 || segment > 0) {
        return socket_send_marked((SOCKET)socket, bytes, size, &to, length, (ecn & 3) != 0 ? ecn & 3 : -1, segment);
    }

    if (length == 0) {
        return socket_write(socket, bytes, size);
    }

    int sent = sendto((SOCKET)socket, bytes, (int)size, 0, (struct sockaddr *)&to, length);
    return sent >= 0 ? sent : socket_status();
}

// WSARecvMsg, which is had only through WSAIoctl; the same for every socket.
static LPFN_WSARECVMSG volatile socket_recvmsg_call;

static int64_t socket_receive_marked(SOCKET handle, void *bytes, int64_t size, PlatformAddress *from, bool *truncated, uint8_t *ecn, int64_t *segment) {
    LPFN_WSARECVMSG call = socket_recvmsg_call;
    if (call == NULL) {
        GUID id = WSAID_WSARECVMSG;
        DWORD length = 0;
        if (WSAIoctl(handle, SIO_GET_EXTENSION_FUNCTION_POINTER, &id, sizeof id, &call, sizeof call, &length, NULL, NULL) != 0) {
            return socket_status();
        }

        socket_recvmsg_call = call;
    }

    struct sockaddr_storage address;
    memset(&address, 0, sizeof address);
    union {
        WSACMSGHDR align;
        char bytes[WSA_CMSG_SPACE(sizeof(INT)) * 2 + WSA_CMSG_SPACE(sizeof(DWORD))];
    } control;
    WSABUF part = { .len = size > INT32_MAX ? INT32_MAX : (ULONG)size, .buf = bytes };
    WSAMSG message = { 0 };
    message.name = (LPSOCKADDR)&address;
    message.namelen = sizeof address;
    message.lpBuffers = &part;
    message.dwBufferCount = 1;
    message.Control.buf = control.bytes;
    message.Control.len = sizeof control.bytes;
    DWORD got = 0;
    bool marked = *ecn != 0;
    bool coalesced = *segment != 0;
    *ecn = 0;
    *segment = 0;
    if (call(handle, &message, &got, NULL, NULL) != 0) {
        if (WSAGetLastError() != WSAEMSGSIZE) {
            return socket_status();
        }

        got = (DWORD)part.len;
    }

    *truncated = (message.dwFlags & MSG_TRUNC) != 0 || got > (DWORD)part.len;
    for (WSACMSGHDR *data = WSA_CMSG_FIRSTHDR(&message); data != NULL; data = WSA_CMSG_NXTHDR(&message, data)) {
        if (marked && ((data->cmsg_level == IPPROTO_IP && data->cmsg_type == IP_ECN) || (data->cmsg_level == IPPROTO_IPV6 && data->cmsg_type == IPV6_ECN))) {
            *ecn = (uint8_t)(*(INT *)WSA_CMSG_DATA(data) & 3);
        }

        if (coalesced && data->cmsg_level == IPPROTO_UDP && data->cmsg_type == UDP_COALESCED_INFO) {
            *segment = *(DWORD *)WSA_CMSG_DATA(data);
        }
    }

    socket_address_from(&address, message.namelen, from);
    return got;
}

static int64_t socket_receive(PlatformSocket socket, void *bytes, int64_t size, PlatformAddress *from, bool *truncated, uint8_t *ecn, int64_t *segment) {
    if (*ecn != 0 || *segment != 0) {
        return socket_receive_marked((SOCKET)socket, bytes, size, from, truncated, ecn, segment);
    }

    struct sockaddr_storage address;
    int length = sizeof address;
    memset(&address, 0, sizeof address);
    int got = recvfrom((SOCKET)socket, bytes, size > INT32_MAX ? INT32_MAX : (int)size, 0, (struct sockaddr *)&address, &length);
    *truncated = got < 0 && WSAGetLastError() == WSAEMSGSIZE;
    if (*truncated) {
        got = (int)size;
    }

    if (got < 0) {
        return socket_status();
    }

    socket_address_from(&address, length, from);
    return got;
}

static bool socket_name(PlatformSocket socket, bool peer, PlatformAddress *address) {
    struct sockaddr_storage at;
    int length = sizeof at;
    memset(&at, 0, sizeof at);
    if ((peer ? getpeername((SOCKET)socket, (struct sockaddr *)&at, &length) : getsockname((SOCKET)socket, (struct sockaddr *)&at, &length)) != 0) {
        socket_fail();
        return false;
    }

    socket_address_from(&at, length, address);
    return true;
}

static bool socket_is_six(SOCKET handle) {
    struct sockaddr_storage at;
    int length = sizeof at;
    memset(&at, 0, sizeof at);
    return getsockname(handle, (struct sockaddr *)&at, &length) == 0 && at.ss_family == AF_INET6;
}

// The level and name of an option that is a number; false for one that is not.
static bool socket_option_name(SOCKET handle, int option, int *level, int *name) {
    bool six = socket_is_six(handle);
    *level = SOL_SOCKET;
    switch (option) {
        case NET_OPTION_NO_DELAY: *level = IPPROTO_TCP; *name = TCP_NODELAY; return true;
        case NET_OPTION_KEEP_ALIVE: *name = SO_KEEPALIVE; return true;
        case NET_OPTION_KEEP_IDLE: *level = IPPROTO_TCP; *name = TCP_KEEPIDLE; return true;
        case NET_OPTION_KEEP_INTERVAL: *level = IPPROTO_TCP; *name = TCP_KEEPINTVL; return true;
        case NET_OPTION_KEEP_COUNT: *level = IPPROTO_TCP; *name = TCP_KEEPCNT; return true;
        case NET_OPTION_RECEIVE_BUFFER: *name = SO_RCVBUF; return true;
        case NET_OPTION_SEND_BUFFER: *name = SO_SNDBUF; return true;
        case NET_OPTION_HOPS: *level = six ? IPPROTO_IPV6 : IPPROTO_IP; *name = six ? IPV6_UNICAST_HOPS : IP_TTL; return true;
        case NET_OPTION_BROADCAST: *name = SO_BROADCAST; return true;
        case NET_OPTION_MULTICAST_LOOP: *level = six ? IPPROTO_IPV6 : IPPROTO_IP; *name = six ? IPV6_MULTICAST_LOOP : IP_MULTICAST_LOOP; return true;
        case NET_OPTION_MULTICAST_HOPS: *level = six ? IPPROTO_IPV6 : IPPROTO_IP; *name = six ? IPV6_MULTICAST_HOPS : IP_MULTICAST_TTL; return true;
        case NET_OPTION_MULTICAST_INTERFACE: *level = six ? IPPROTO_IPV6 : IPPROTO_IP; *name = six ? IPV6_MULTICAST_IF : IP_MULTICAST_IF; return true;
        case NET_OPTION_IPV6_ONLY: *level = IPPROTO_IPV6; *name = IPV6_V6ONLY; return true;
        case NET_OPTION_DONT_FRAGMENT: *level = six ? IPPROTO_IPV6 : IPPROTO_IP; *name = six ? IPV6_DONTFRAG : IP_DONTFRAGMENT; return true;
        case NET_OPTION_HEADER_INCLUDED: *level = six ? IPPROTO_IPV6 : IPPROTO_IP; *name = six ? IPV6_HDRINCL : IP_HDRINCL; return true;
        default: return false;
    }
}

static bool socket_set_option(PlatformSocket socket, int option, int64_t value) {
    if (value < INT32_MIN || value > INT32_MAX) {
        socket_fail_as(NET_ERROR_INVALID);
        return false;
    }

    SOCKET handle = (SOCKET)socket;
    int level = 0, name = 0;
    bool done = false;
    if (option == NET_OPTION_LINGER) {
        if (value > UINT16_MAX) {
            socket_fail_as(NET_ERROR_INVALID);
            return false;
        }

        struct linger linger = { .l_onoff = value >= 0, .l_linger = (u_short)(value < 0 ? 0 : value) };
        done = setsockopt(handle, SOL_SOCKET, SO_LINGER, (const char *)&linger, sizeof linger) == 0;
    } else if (option == NET_OPTION_ECN) {
        // What is sent is marked as it is sent (socket_send_marked); what
        // is received is told if asked, by IPv4's option too on a
        // dual-stack socket.
        if (value < 0 || value > 3) {
            WSASetLastError(WSAEINVAL);
        } else if (socket_is_six(handle)) {
            done = socket_set(handle, IPPROTO_IPV6, IPV6_RECVECN, 1);
            (void)socket_set(handle, IPPROTO_IP, IP_RECVECN, 1);
        } else {
            done = socket_set(handle, IPPROTO_IP, IP_RECVECN, 1);
        }
    } else if (option == NET_OPTION_DONT_FRAGMENT && socket_is_six(handle)) {
        // Of a dual-stack socket's IPv4 datagrams too.
        done = socket_set(handle, IPPROTO_IPV6, IPV6_DONTFRAG, value != 0);
        (void)socket_set(handle, IPPROTO_IP, IP_DONTFRAGMENT, value != 0);
    } else if (option == NET_OPTION_COALESCE) {
        // As large as a datagram can be: the system coalesces up to it.
        DWORD most = value != 0 ? 65535 - 8 - 20 : 0;
        done = setsockopt(handle, IPPROTO_UDP, UDP_RECV_MAX_COALESCED_SIZE, (const char *)&most, sizeof most) == 0;
    } else if (option != NET_OPTION_IPV6_ONLY && socket_option_name(handle, option, &level, &name)) {
        // An IPv4 interface's index is given in network order.
        done = socket_set(handle, level, name, option == NET_OPTION_MULTICAST_INTERFACE && level == IPPROTO_IP ? (int)htonl((u_long)value) : (int)value);
        // Of a dual-stack socket's IPv4 datagrams too; an IPv6-only one may
        // refuse it.
        int four = option == NET_OPTION_HOPS ? IP_TTL : option == NET_OPTION_MULTICAST_HOPS ? IP_MULTICAST_TTL : option == NET_OPTION_MULTICAST_LOOP ? IP_MULTICAST_LOOP : 0;
        if (done && four != 0 && level == IPPROTO_IPV6) {
            (void)socket_set(handle, IPPROTO_IP, four, (int)value);
        }
    } else {
        WSASetLastError(WSAENOPROTOOPT);
    }

    if (!done) {
        socket_fail();
    }

    return done;
}

static bool socket_get_option(PlatformSocket socket, int option, int64_t *value) {
    SOCKET handle = (SOCKET)socket;
    if (option == NET_OPTION_PEER_PROCESS) {
        ULONG process = 0;
        DWORD got = 0;
        if (WSAIoctl(handle, SIO_AF_UNIX_GETPEERPID, NULL, 0, &process, sizeof process, &got, NULL, NULL) != 0) {
            socket_fail();
            return false;
        }

        *value = process > 0 ? (int64_t)process : -1;
        return true;
    }

    // Windows' users have no number.
    if (option == NET_OPTION_PEER_USER) {
        *value = -1;
        return true;
    }

    if (option == NET_OPTION_LINGER) {
        struct linger linger = { 0 };
        int size = sizeof linger;
        if (getsockopt(handle, SOL_SOCKET, SO_LINGER, (char *)&linger, &size) != 0) {
            socket_fail();
            return false;
        }

        *value = linger.l_onoff ? linger.l_linger : -1;
        return true;
    }

    int level = 0, name = 0, number = 0;
    int size = sizeof number;
    if (option == NET_OPTION_MULTICAST_INTERFACE || !socket_option_name(handle, option, &level, &name)) {
        WSASetLastError(WSAENOPROTOOPT);
        socket_fail();
        return false;
    }

    if (getsockopt(handle, level, name, (char *)&number, &size) != 0) {
        socket_fail();
        return false;
    }

    *value = size == 1 ? number & 0xFF : number;
    return true;
}

static bool socket_membership(PlatformSocket socket, bool join, const PlatformAddress *group, uint32_t index) {
    GROUP_REQ request;
    memset(&request, 0, sizeof request);
    if (group->family == NET_UNIX || socket_address(group, &request.gr_group) == 0) {
        socket_fail_as(NET_ERROR_INVALID);
        return false;
    }

    request.gr_interface = index;
    int level = group->family == NET_IPV6 ? IPPROTO_IPV6 : IPPROTO_IP;
    if (setsockopt((SOCKET)socket, level, join ? MCAST_JOIN_GROUP : MCAST_LEAVE_GROUP, (const char *)&request, sizeof request) != 0) {
        socket_fail();
        return false;
    }

    return true;
}

static void socket_shutdown(PlatformSocket socket, bool writing) {
    shutdown((SOCKET)socket, writing ? SD_SEND : SD_RECEIVE);
}

static void socket_close(PlatformSocket socket) {
    closesocket((SOCKET)socket);
}

// Windows' Unix sockets are streams alone.
static int unix_datagram_send(const char *name, size_t name_length, const void *bytes, size_t length) {
    (void)name, (void)name_length, (void)bytes, (void)length;
    return 1;
}

// ---- Names and interfaces ------------------------------------------------------

// The resolver's errors are Winsock's.
static NetFailure resolver_failure(int error, int number) {
    (void)number;
    int kind = error == WSAHOST_NOT_FOUND || error == WSANO_DATA || error == WSAEAFNOSUPPORT ? NET_ERROR_NOT_FOUND
               : error == WSATRY_AGAIN ? NET_ERROR_TRY_LATER
               : error == WSANO_RECOVERY ? NET_ERROR_RESOLVER
                                         : socket_error_kind(error);
    return (NetFailure) { kind == NET_ERROR_TRY_LATER && error != WSATRY_AGAIN ? NET_ERROR_OTHER : kind, error };
}

static int host_resolve(const char *host, int family, PlatformAddress **addresses, NetFailure *failure) {
    *addresses = NULL;
    if (!sockets_start()) {
        *failure = (NetFailure) { NET_ERROR_OTHER, WSANOTINITIALISED };
        return -1;
    }

    ADDRINFOW hints = { 0 };
    hints.ai_family = family == NET_IPV4 ? AF_INET : family == NET_IPV6 ? AF_INET6 : AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    ADDRINFOW *found = NULL;
    wchar_t *wide = to_wide(host);
    int error = GetAddrInfoW(wide, NULL, &hints, &found);
    free(wide);
    if (error != 0) {
        *failure = resolver_failure(error, 0);
        return -1;
    }

    int count = 0;
    for (ADDRINFOW *at = found; at != NULL; at = at->ai_next) {
        count++;
    }

    PlatformAddress *all = calloc((size_t)count + 1, sizeof *all);
    if (all == NULL) {
        sable_trap("out of memory");
    }

    int n = 0;
    for (ADDRINFOW *at = found; at != NULL; at = at->ai_next) {
        struct sockaddr_storage address;
        memset(&address, 0, sizeof address);
        if (at->ai_addrlen <= sizeof address) {
            memcpy(&address, at->ai_addr, at->ai_addrlen);
            socket_address_from(&address, (int)at->ai_addrlen, &all[n]);
            n += all[n].family == NET_IPV4 || all[n].family == NET_IPV6 ? 1 : 0;
        }
    }

    FreeAddrInfoW(found);
    *addresses = all;
    return n;
}

static int host_name_of(const PlatformAddress *address, char **name, NetFailure *failure) {
    *name = NULL;
    *failure = (NetFailure) { NET_ERROR_INVALID, 0 };
    if (!sockets_start()) {
        return -1;
    }

    struct sockaddr_storage to;
    int length = address->family == NET_IPV4 || address->family == NET_IPV6 ? socket_address(address, &to) : 0;
    if (length == 0) {
        return -1;
    }

    wchar_t host[1025];
    int error = GetNameInfoW((const struct sockaddr *)&to, length, host, 1025, NULL, 0, NI_NAMEREQD);
    if (error != 0) {
        *failure = resolver_failure(WSAGetLastError(), 0);
        return -1;
    }

    *name = from_wide(host);
    return (int)strlen(*name);
}

static uint32_t interface_index(const char *name) {
    return if_nametoindex(name);
}

static int interfaces_list(PlatformInterface **interfaces) {
    *interfaces = NULL;
    ULONG size = 32768;
    IP_ADAPTER_ADDRESSES *found = NULL;
    ULONG error = ERROR_BUFFER_OVERFLOW;
    for (int tries = 0; tries < 4 && error == ERROR_BUFFER_OVERFLOW; tries++) {
        free(found);
        found = malloc(size);
        if (found == NULL) {
            sable_trap("out of memory");
        }

        error = GetAdaptersAddresses(AF_UNSPEC, GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER, NULL, found, &size);
    }

    if (error != ERROR_SUCCESS) {
        free(found);
        net_last_failure.kind = NET_ERROR_OTHER;
        net_last_failure.code = error;
        return error == ERROR_NO_DATA ? 0 : -1;
    }

    int count = 0;
    for (IP_ADAPTER_ADDRESSES *at = found; at != NULL; at = at->Next) {
        count++;
        for (IP_ADAPTER_UNICAST_ADDRESS *one = at->FirstUnicastAddress; one != NULL; one = one->Next) {
            count++;
        }
    }

    PlatformInterface *all = calloc((size_t)count + 1, sizeof *all);
    if (all == NULL) {
        sable_trap("out of memory");
    }

    int n = 0;
    for (IP_ADAPTER_ADDRESSES *at = found; at != NULL; at = at->Next) {
        PlatformInterface row = { 0 };
        // The name if_nametoindex takes, which is not the one people gave it.
        row.index = at->IfIndex != 0 ? at->IfIndex : at->Ipv6IfIndex;
        if (if_indextoname(row.index, row.name) == NULL) {
            snprintf(row.name, sizeof row.name, "%s", at->AdapterName);
        }

        row.flags = (at->OperStatus == IfOperStatusUp ? NET_INTERFACE_UP | NET_INTERFACE_RUNNING : 0)
                    | (at->IfType == IF_TYPE_SOFTWARE_LOOPBACK ? NET_INTERFACE_LOOPBACK : 0)
                    | (at->IfType == IF_TYPE_PPP || at->IfType == IF_TYPE_TUNNEL ? NET_INTERFACE_POINT_TO_POINT : 0)
                    | (at->Flags & IP_ADAPTER_NO_MULTICAST ? 0 : NET_INTERFACE_MULTICAST);
        row.mtu = at->Mtu == 0xFFFFFFFF ? 0 : (int64_t)at->Mtu;
        row.hardware = -1;
        if (at->PhysicalAddressLength == 6) {
            row.hardware = 0;
            for (int i = 0; i < 6; i++) {
                row.hardware = row.hardware << 8 | at->PhysicalAddress[i];
            }
        }

        all[n++] = row;
        for (IP_ADAPTER_UNICAST_ADDRESS *one = at->FirstUnicastAddress; one != NULL; one = one->Next) {
            struct sockaddr_storage address;
            memset(&address, 0, sizeof address);
            if (one->Address.iSockaddrLength > (int)sizeof address) {
                continue;
            }

            memcpy(&address, one->Address.lpSockaddr, (size_t)one->Address.iSockaddrLength);
            PlatformInterface with = row;
            socket_address_from(&address, one->Address.iSockaddrLength, &with.address);
            with.prefix = one->OnLinkPrefixLength;
            all[n++] = with;
        }
    }

    free(found);
    *interfaces = all;
    return n;
}

// ---- Arguments, files and the environment ----------------------------------

// main() is given its arguments in the ANSI code page, which cannot hold
// every name: they are the command line's own, as UTF-16, made UTF-8 once.
static char **platform_arguments(int argc, char **argv, int *count) {
    (void)argc;
    (void)argv;
    int found = 0;
    wchar_t **wide = CommandLineToArgvW(GetCommandLineW(), &found);
    *count = wide == NULL ? 0 : found;
    char **arguments = calloc((size_t)*count + 1, sizeof(char *));
    if (arguments == NULL) {
        sable_trap("out of memory");
    }

    for (int i = 0; i < *count; i++) {
        arguments[i] = from_wide(wide[i]);
    }

    LocalFree(wide);
    return arguments;
}

static FILE *open_file(const char *name, const char *mode) {
    wchar_t *wide_name = to_wide_path(name);
    wchar_t *wide_mode = to_wide(mode);
    FILE *file = _wfopen(wide_name, wide_mode);
    free(wide_name);
    free(wide_mode);
    return file;
}

static bool append_file(const char *name, const char *bytes, size_t length) {
    wchar_t *wide = to_wide_path(name);
    // With FILE_APPEND_DATA and no FILE_WRITE_DATA, every write goes at the
    // end of the file as it is then, however many processes write at once.
    HANDLE file = CreateFileW(wide, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    free(wide);
    if (file == INVALID_HANDLE_VALUE) {
        return false;
    }

    DWORD written = 0;
    BOOL ok = length <= MAXDWORD && WriteFile(file, bytes, (DWORD)length, &written, NULL);
    CloseHandle(file);
    return ok && written == length;
}

static DWORD attributes_of(const char *name) {
    wchar_t *wide = to_wide_path(name);
    DWORD attributes = GetFileAttributesW(wide);
    free(wide);
    return attributes;
}

static bool file_exists(const char *name) {
    return attributes_of(name) != INVALID_FILE_ATTRIBUTES;
}

static bool is_directory(const char *name) {
    DWORD attributes = attributes_of(name);
    return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

static bool remove_file(const char *name) {
    wchar_t *wide = to_wide_path(name);
    bool removed = DeleteFileW(wide) || RemoveDirectoryW(wide);
    free(wide);
    return removed;
}

static bool make_directory(const char *name) {
    wchar_t *wide = to_wide_path(name);
    bool made = CreateDirectoryW(wide, NULL) != FALSE;
    free(wide);
    return made;
}

static bool list_directory(const char *name, NameList *list) {
    size_t length = strlen(name);
    char *pattern = malloc(length + 3);
    if (pattern == NULL) {
        sable_trap("out of memory");
    }

    memcpy(pattern, name, length);
    if (length > 0 && pattern[length - 1] != '/' && pattern[length - 1] != '\\') {
        pattern[length++] = '\\';
    }

    pattern[length++] = '*';
    pattern[length] = '\0';
    wchar_t *wide = to_wide_path(pattern);
    free(pattern);
    WIN32_FIND_DATAW found;
    HANDLE search = FindFirstFileW(wide, &found);
    free(wide);
    // A directory has '.' at least: nothing at all is no directory.
    if (search == INVALID_HANDLE_VALUE) {
        return false;
    }

    do {
        if (wcscmp(found.cFileName, L".") == 0 || wcscmp(found.cFileName, L"..") == 0) {
            continue;
        }

        name_list_add(list, from_wide(found.cFileName));
    } while (FindNextFileW(search, &found));

    FindClose(search);
    return true;
}

static char *environment_variable(const char *name) {
    wchar_t *wide = to_wide(name);
    wchar_t *value = text_of(variable_text, wide, 0);
    bool empty = value == NULL && GetLastError() == ERROR_SUCCESS;
    free(wide);
    if (value == NULL) {
        return empty ? from_wide(L"") : NULL;
    }

    char *result = from_wide(value);
    free(value);
    return result;
}

// ---- Processes (Sable.Process's floor) ----------------------------------

static char *current_directory(void) {
    wchar_t *path = text_of(current_directory_text, NULL, 0);
    if (path == NULL) {
        return NULL;
    }

    char *result = from_wide(path);
    free(path);
    return result;
}

static int64_t process_id(void) {
    return (int64_t)GetCurrentProcessId();
}

// The executable's own path, as Windows knows it.
static char *executable_path(int argc, char **argv) {
    (void)argc;
    (void)argv;
    wchar_t *path = module_path(NULL);
    char *result = path == NULL ? NULL : from_wide(path);
    free(path);
    return result;
}

// ---- Randomness ----------------------------------------------------------

static bool random_bytes(void *buffer, size_t length) {
    // A call's length is 32 bits.
    PUCHAR next = buffer;
    while (length > 0) {
        ULONG part = length < 0x40000000 ? (ULONG)length : 0x40000000;
        if (BCryptGenRandom(NULL, next, part, BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) {
            return false;
        }

        next += part;
        length -= part;
    }

    return true;
}

// ---- File handles ----------------------------------------------------------
//
// A file is a HANDLE, as an integer. Positional reads and writes give the
// offset in an OVERLAPPED, which a handle opened for synchronous use reads
// or writes at, moving its own position as it does (POSIX's pread leaves
// it): Sable.IO's positional calls say nothing of the position after.

// What GetLastError says went wrong, as IoError's kinds.
static int file_error_of(DWORD code) {
    switch (code) {
        case ERROR_FILE_NOT_FOUND:
        case ERROR_PATH_NOT_FOUND:
        case ERROR_BAD_NETPATH:
        case ERROR_BAD_NET_NAME:
            return FILE_ERROR_NOT_FOUND;
        case ERROR_ACCESS_DENIED:
        case ERROR_SHARING_VIOLATION:
        case ERROR_LOCK_VIOLATION:
        case ERROR_PRIVILEGE_NOT_HELD:
            return FILE_ERROR_PERMISSION;
        case ERROR_FILE_EXISTS:
        case ERROR_ALREADY_EXISTS:
            return FILE_ERROR_EXISTS;
        case ERROR_DIRECTORY:
            return FILE_ERROR_NOT_DIRECTORY;
        case ERROR_OPERATION_ABORTED:
            return FILE_ERROR_INTERRUPTED;
        case ERROR_INVALID_PARAMETER:
        case ERROR_INVALID_HANDLE:
        case ERROR_FILENAME_EXCED_RANGE:
        case ERROR_INVALID_NAME: // one that can never be: "a<b", or too long
        case ERROR_NEGATIVE_SEEK:
            return FILE_ERROR_INVALID;
        case ERROR_DIR_NOT_EMPTY:
            return FILE_ERROR_NOT_EMPTY;
        case ERROR_NOT_SAME_DEVICE:
            return FILE_ERROR_CROSSES;
        case ERROR_NOT_SUPPORTED:
        case ERROR_INVALID_FUNCTION:
            return FILE_ERROR_UNSUPPORTED;
        default:
            return FILE_ERROR_OTHER;
    }
}

static void file_failed(FileError *error) {
    DWORD code = GetLastError();
    error->kind = file_error_of(code);
    error->code = (int64_t)code;
}

static bool handle_set_length(HANDLE file, int64_t length, bool opening) {
    FILE_END_OF_FILE_INFO end;
    end.EndOfFile.QuadPart = length;
    if (SetFileInformationByHandle(file, FileEndOfFileInfo, &end, sizeof end)) {
        return true;
    }

    // One opened to append may add to the file and not set its end: so it is
    // set through another handle of it. One opened only to read, which may
    // not write even nothing, is refused as it is, but where it is 'opening',
    // asked to be emptied.
    DWORD code = GetLastError();
    DWORD put;
    if (code == ERROR_ACCESS_DENIED && (opening || WriteFile(file, "", 0, &put, NULL))) {
        HANDLE writable = ReOpenFile(file, FILE_WRITE_DATA | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0);
        if (writable != INVALID_HANDLE_VALUE) {
            bool set = SetFileInformationByHandle(writable, FileEndOfFileInfo, &end, sizeof end) != FALSE;
            code = GetLastError();
            CloseHandle(writable);
            if (set) {
                return true;
            }
        }
    }

    SetLastError(code);
    return false;
}

// Whether there is a link at the path (platform_fs_win32.c).
static bool link_at(const wchar_t *name);

// The file that was opened to go as it closes stays after all, where it
// was opened so.
static void file_spare(HANDLE file, DWORD how) {
    // FileDispositionInfoEx's FILE_DISPOSITION_FLAG_ON_CLOSE with no
    // FILE_DISPOSITION_FLAG_DELETE, which older headers have not.
    DWORD spared = 0x8;
    if (how & FILE_FLAG_DELETE_ON_CLOSE) {
        SetFileInformationByHandle(file, (FILE_INFO_BY_HANDLE_CLASS)21, &spared, sizeof spared);
    }
}

// The file opened with FILE_FLAG_OPEN_REPARSE_POINT, or INVALID_HANDLE_VALUE
// where it is a link. One that the system keeps another way (a cloud's, a
// compressed one) is opened again to be read through that, and must be the
// file it was.
static HANDLE file_past_link(HANDLE file, const wchar_t *name, DWORD access, DWORD share, DWORD how, FileError *error) {
    FILE_ATTRIBUTE_TAG_INFO tag;
    if (!GetFileInformationByHandleEx(file, FileAttributeTagInfo, &tag, sizeof tag) || !(tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
        return file;
    }

    BY_HANDLE_FILE_INFORMATION first, second;
    bool known = !IsReparseTagNameSurrogate(tag.ReparseTag) && GetFileInformationByHandle(file, &first) != FALSE;
    file_spare(file, how);
    CloseHandle(file);
    if (known) {
        file = CreateFileW(name, access, share, NULL, OPEN_EXISTING, how, NULL);
        if (file == INVALID_HANDLE_VALUE) {
            file_failed(error);
            return file;
        }

        if (GetFileInformationByHandle(file, &second) && first.dwVolumeSerialNumber == second.dwVolumeSerialNumber
            && first.nFileIndexHigh == second.nFileIndexHigh && first.nFileIndexLow == second.nFileIndexLow) {
            return file;
        }

        file_spare(file, how);
        CloseHandle(file);
    }

    error->kind = FILE_ERROR_INVALID;
    error->code = ERROR_STOPPED_ON_SYMLINK;
    return INVALID_HANDLE_VALUE;
}

static PlatformFile file_open(const char *name, int flags, int permissions, FileError *error) {
    (void)permissions;
    if (flags & FILE_DIRECTORY) {
        // FlushFileBuffers wants a handle that may write.
        wchar_t *directory = to_wide_path(name);
        HANDLE opened = CreateFileW(directory, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING,
                                    FILE_FLAG_BACKUP_SEMANTICS, NULL);
        free(directory);
        if (opened == INVALID_HANDLE_VALUE) {
            file_failed(error);
            return -1;
        }

        return (PlatformFile)(intptr_t)opened;
    }

    DWORD access = 0;
    if (flags & FILE_READ) {
        access |= GENERIC_READ;
    }
    // Appending is FILE_APPEND_DATA without FILE_WRITE_DATA: every write
    // goes at the end of the file as it is then.
    if (flags & FILE_APPEND) {
        access |= FILE_APPEND_DATA | SYNCHRONIZE;
    } else if (flags & FILE_WRITE) {
        access |= GENERIC_WRITE;
    }

    // One to be emptied is opened and then cut: CREATE_ALWAYS refuses a
    // hidden or a system file, and TRUNCATE_EXISTING one opened to append.
    DWORD disposition = flags & FILE_CREATE_NEW ? CREATE_NEW : flags & FILE_CREATE ? OPEN_ALWAYS : OPEN_EXISTING;

    DWORD share = (flags & FILE_DENY_READ ? 0 : FILE_SHARE_READ) | (flags & FILE_DENY_WRITE ? 0 : FILE_SHARE_WRITE)
                  | (flags & FILE_DENY_REMOVE ? 0 : FILE_SHARE_DELETE);
    DWORD how = FILE_ATTRIBUTE_NORMAL | (flags & FILE_THROUGH ? FILE_FLAG_WRITE_THROUGH : 0) | (flags & FILE_DOOMED ? FILE_FLAG_DELETE_ON_CLOSE : 0);
    wchar_t *wide = to_wide_path(name);
    HANDLE file = CreateFileW(wide, access, share, NULL, disposition, how | (flags & FILE_NO_LINK ? FILE_FLAG_OPEN_REPARSE_POINT : 0), NULL);
    bool there = disposition == OPEN_EXISTING || (disposition == OPEN_ALWAYS && GetLastError() == ERROR_ALREADY_EXISTS);
    if (file != INVALID_HANDLE_VALUE && (flags & FILE_NO_LINK)) {
        file = file_past_link(file, wide, access, share, how, error);
        if (file == INVALID_HANDLE_VALUE) {
            free(wide);
            return -1;
        }
    }

    if (file == INVALID_HANDLE_VALUE) {
        file_failed(error);
        // A directory refuses access as a file: say what it is.
        DWORD attributes = GetFileAttributesW(wide);
        if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY)) {
            error->kind = (flags & FILE_NO_LINK) && link_at(wide) ? FILE_ERROR_INVALID : FILE_ERROR_IS_DIRECTORY;
        }
        free(wide);
        return -1;
    }

    free(wide);
    // (A device or a pipe, NUL, has no length to cut.)
    if ((flags & FILE_TRUNCATE) && there && GetFileType(file) == FILE_TYPE_DISK && !handle_set_length(file, 0, true)) {
        file_failed(error);
        file_spare(file, flags & FILE_DOOMED ? FILE_FLAG_DELETE_ON_CLOSE : 0);
        CloseHandle(file);
        return -1;
    }

    return (PlatformFile)(intptr_t)file;
}

static HANDLE handle_of(PlatformFile file) {
    return (HANDLE)(intptr_t)file;
}

static int64_t file_read(PlatformFile file, void *into, int64_t most, int64_t offset, FileError *error) {
    DWORD wanted = most > 0x40000000 ? 0x40000000 : (DWORD)most;
    DWORD got = 0;
    OVERLAPPED at = { 0 };
    if (offset >= 0) {
        at.Offset = (DWORD)((uint64_t)offset & 0xFFFFFFFF);
        at.OffsetHigh = (DWORD)((uint64_t)offset >> 32);
    }

    if (!ReadFile(handle_of(file), into, wanted, &got, offset >= 0 ? &at : NULL)) {
        DWORD code = GetLastError();
        // The end of a file read at an offset, or of a pipe whose writer
        // has gone: nothing more, not a failure.
        if (code == ERROR_HANDLE_EOF || code == ERROR_BROKEN_PIPE) {
            return 0;
        }
        file_failed(error);
        return -1;
    }

    return (int64_t)got;
}

static int64_t file_write(PlatformFile file, const void *from, int64_t count, int64_t offset, FileError *error) {
    DWORD wanted = count > 0x40000000 ? 0x40000000 : (DWORD)count;
    DWORD put = 0;
    OVERLAPPED at = { 0 };
    for (int which = 1; which < 3 && offset < 0; which++) {
        if (__atomic_load_n(&console_streams[which].console, __ATOMIC_RELAXED) && file == file_standard(which)) {
            if (!console_show(which, from, wanted)) {
                file_failed(error);
                return -1;
            }

            return (int64_t)wanted;
        }
    }

    if (offset >= 0) {
        at.Offset = (DWORD)((uint64_t)offset & 0xFFFFFFFF);
        at.OffsetHigh = (DWORD)((uint64_t)offset >> 32);
    }

    if (!WriteFile(handle_of(file), from, wanted, &put, offset >= 0 ? &at : NULL)) {
        file_failed(error);
        return -1;
    }

    return (int64_t)put;
}

static int64_t file_seek(PlatformFile file, int64_t offset, int whence, FileError *error) {
    LARGE_INTEGER distance, at;
    distance.QuadPart = offset;
    DWORD method = whence == 0 ? FILE_BEGIN : whence == 1 ? FILE_CURRENT : FILE_END;
    if (!SetFilePointerEx(handle_of(file), distance, &at, method)) {
        file_failed(error);
        return -1;
    }

    return at.QuadPart;
}

static bool file_sync(PlatformFile file, FileError *error) {
    if (!FlushFileBuffers(handle_of(file))) {
        file_failed(error);
        return false;
    }

    return true;
}

static bool file_set_length(PlatformFile file, int64_t length, FileError *error) {
    if (!handle_set_length(handle_of(file), length, false)) {
        file_failed(error);
        return false;
    }

    return true;
}

// LockFileEx's, the handle's. A length of 0 is every byte from the start
// on, as fcntl's is. A range not locked is let go of without complaint, as
// POSIX's is.
static int file_lock(PlatformFile file, int64_t start, int64_t length, int how, FileError *error) {
    bool wait = (how & FILE_LOCK_WAIT) != 0;
    int kind = how & ~FILE_LOCK_WAIT;
    uint64_t count = length == 0 ? UINT64_MAX - (uint64_t)start : (uint64_t)length;
    OVERLAPPED at = { 0 };
    at.Offset = (DWORD)((uint64_t)start & 0xFFFFFFFF);
    at.OffsetHigh = (DWORD)((uint64_t)start >> 32);
    DWORD low = (DWORD)(count & 0xFFFFFFFF);
    DWORD high = (DWORD)(count >> 32);
    if (kind == FILE_LOCK_NONE) {
        if (UnlockFileEx(handle_of(file), 0, low, high, &at) || GetLastError() == ERROR_NOT_LOCKED) {
            return 1;
        }

        file_failed(error);
        return -1;
    }

    DWORD flags = (kind == FILE_LOCK_EXCLUSIVE ? LOCKFILE_EXCLUSIVE_LOCK : 0) | (wait ? 0 : LOCKFILE_FAIL_IMMEDIATELY);
    if (LockFileEx(handle_of(file), flags, 0, low, high, &at)) {
        return 1;
    }

    if (!wait && GetLastError() == ERROR_LOCK_VIOLATION) {
        return 0;
    }

    file_failed(error);
    return -1;
}

static bool file_close(PlatformFile file, FileError *error) {
    if (!CloseHandle(handle_of(file))) {
        file_failed(error);
        return false;
    }

    return true;
}

// The C runtime's descriptors, whose errors are its own.
static void descriptor_failed(FileError *error) {
    error->kind = errno == EBADF ? FILE_ERROR_INVALID : FILE_ERROR_OTHER;
    error->code = errno;
}

// A descriptor that is not open is, to the C runtime's _close and _dup, an
// invalid parameter: its handler ends the process at once, with nothing said.
// On this thread, for the call, the handler does nothing, and the call fails
// with EBADF as POSIX's would.
static void descriptor_invalid(const wchar_t *expression, const wchar_t *function, const wchar_t *file, unsigned int line, uintptr_t reserved) {
    (void)expression;
    (void)function;
    (void)file;
    (void)line;
    (void)reserved;
}

static bool descriptor_close(int descriptor, FileError *error) {
    _invalid_parameter_handler before = _set_thread_local_invalid_parameter_handler(descriptor_invalid);
    int closed = _close(descriptor);
    _set_thread_local_invalid_parameter_handler(before);
    if (closed != 0) {
        descriptor_failed(error);
        return false;
    }

    return true;
}

static int descriptor_duplicate(int descriptor, FileError *error) {
    _invalid_parameter_handler before = _set_thread_local_invalid_parameter_handler(descriptor_invalid);
    int made = _dup(descriptor);
    _set_thread_local_invalid_parameter_handler(before);
    if (made < 0) {
        descriptor_failed(error);
    } else {
        SetHandleInformation((HANDLE)_get_osfhandle(made), HANDLE_FLAG_INHERIT, 0);
    }

    return made;
}

static PlatformFile file_standard(int which) {
    DWORD id = which == 0 ? STD_INPUT_HANDLE : which == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE;
    return (PlatformFile)(intptr_t)GetStdHandle(id);
}

static void stream_failed(int code, FileError *error) {
    errno = code;
    descriptor_failed(error);
}

// A pipe's reader gone is said in more than one way.
static bool stream_unheard(int code) {
    return code == EPIPE || _fileno(stdout) < 0 || GetFileType(GetStdHandle(STD_OUTPUT_HANDLE)) == FILE_TYPE_PIPE;
}

// The system's standard handle made the C descriptor's own: what a program
// started from then on inherits, and Console.standardOutput writes to.
static void stream_handle_set(int which) {
    SetStdHandle(which == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE, (HANDLE)_get_osfhandle(which));
    console_look(which);
}

// The stream's C descriptor made one of the file's own handle. What it was:
// a copy of the descriptor, kept, and one more, so as not to be 0. (Its
// handle is not kept: _dup2 closes it, and its number may be another
// file's by the time the stream is put back, #1905.)
static int64_t stream_redirect(int which, PlatformFile file, FileError *error) {
    int saved = descriptor_duplicate(which, error);
    if (saved < 0) {
        return 0;
    }

    HANDLE copy;
    if (!DuplicateHandle(GetCurrentProcess(), (HANDLE)(intptr_t)file, GetCurrentProcess(), &copy, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        file_failed(error);
        _close(saved);
        return 0;
    }

    int descriptor = _open_osfhandle((intptr_t)copy, _O_BINARY);
    if (descriptor < 0) {
        // No descriptor left: the handle is none's yet, which would close it.
        descriptor_failed(error);
        CloseHandle(copy);
        _close(saved);
        return 0;
    }

    bool made = _dup2(descriptor, which) == 0;
    _close(descriptor);
    if (!made) {
        descriptor_failed(error);
        _close(saved);
        return 0;
    }

    _setmode(which, _O_BINARY);
    stream_handle_set(which);
    return (int64_t)saved + 1;
}

static bool stream_restore(int which, int64_t saved, FileError *error) {
    int was = (int)(saved - 1);
    bool made = _dup2(was, which) == 0;
    if (made) {
        _setmode(which, _O_BINARY);
        stream_handle_set(which);
    } else {
        descriptor_failed(error);
    }

    _close(was);
    return made;
}

static void stream_forget(int64_t saved) {
    _close((int)(saved - 1));
}

#include "platform_console_win32.c"

static DWORD normalized_name_text(const void *handle, wchar_t *text, DWORD size) {
    return GetFinalPathNameByHandleW((HANDLE)handle, text, size, FILE_NAME_NORMALIZED);
}

static char *file_canonical(const char *name, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    // Opened for nothing but its name, a directory too (backup semantics).
    HANDLE handle = CreateFileW(wide, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
                                OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
    free(wide);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
        return NULL;
    }

    wchar_t *path = text_of(normalized_name_text, handle, 0);
    if (path == NULL) {
        file_failed(error);
        CloseHandle(handle);
        return NULL;
    }

    CloseHandle(handle);
    char *result = from_wide(path);
    free(path);
    return result;
}

// ---- The file system, and watching it ------------------------------------------

#include "platform_fs_win32.c"

// ---- Mapped files ----------------------------------------------------------

static void *file_map(PlatformFile file, int64_t offset, int64_t length, int mode, FileError *error) {
    DWORD high = (DWORD)((uint64_t)offset >> 32);
    DWORD low = (DWORD)((uint64_t)offset & 0xFFFFFFFF);
    // Shared memory's handle is a mapping already (shared_open), and stays open.
    if (mode == FILE_MAP_SHARED) {
        void *shared = MapViewOfFile((HANDLE)(intptr_t)file, FILE_MAP_WRITE, high, low, (SIZE_T)length);
        if (shared == NULL) {
            file_failed(error);
        }

        return shared;
    }

    DWORD protection = mode == FILE_MAP_READ_WRITE ? PAGE_READWRITE : mode == FILE_MAP_COPY_ON_WRITE ? PAGE_WRITECOPY : PAGE_READONLY;
    DWORD access = mode == FILE_MAP_READ_WRITE ? FILE_MAP_WRITE : mode == FILE_MAP_COPY_ON_WRITE ? FILE_MAP_COPY : FILE_MAP_READ;
    // The mapping reaches the view's end, the view only what was asked.
    uint64_t end = (uint64_t)offset + (uint64_t)length;
    HANDLE mapping = CreateFileMappingW(handle_of(file), NULL, protection, (DWORD)(end >> 32), (DWORD)(end & 0xFFFFFFFF), NULL);
    if (mapping == NULL) {
        file_failed(error);
        return NULL;
    }

    void *view = MapViewOfFile(mapping, access, high, low, (SIZE_T)length);
    if (view == NULL) {
        file_failed(error);
    }

    // The view keeps the mapping open.
    CloseHandle(mapping);
    return view;
}

static void file_unmap(void *base, int64_t length) {
    (void)length;
    UnmapViewOfFile(base);
}

static int64_t file_map_granularity(void) {
    SYSTEM_INFO info;
    GetSystemInfo(&info);
    return info.dwAllocationGranularity;
}

static bool file_map_flush(void *base, int64_t at, int64_t length, FileError *error) {
    if (!FlushViewOfFile((char *)base + at, (SIZE_T)length)) {
        file_failed(error);
        return false;
    }

    return true;
}

static void file_map_advise(void *base, int64_t length, int advice) {
#if _WIN32_WINNT >= 0x0602
    if (advice == FILE_ADVISE_WILL_NEED) {
        WIN32_MEMORY_RANGE_ENTRY range = { base, (SIZE_T)length };
        (void)PrefetchVirtualMemory(GetCurrentProcess(), 1, &range, 0);
    }
#else
    (void)base;
    (void)length;
    (void)advice;
#endif
}

// ---- The environment, written ------------------------------------------------

static bool set_environment_variable(const char *name, const char *value) {
    wchar_t *wide_name = to_wide(name);
    wchar_t *wide_value = value == NULL ? NULL : to_wide(value);
    BOOL set = SetEnvironmentVariableW(wide_name, wide_value);
    free(wide_name);
    free(wide_value);
    // Removing one that is not there is no failure.
    return set || (value == NULL && GetLastError() == ERROR_ENVVAR_NOT_FOUND);
}

static char **environment_entries(size_t *count) {
    wchar_t *block = GetEnvironmentStringsW();
    size_t n = 0;
    for (wchar_t *at = block; at != NULL && *at != 0; at += wcslen(at) + 1) {
        n++;
    }

    char **entries = malloc((n > 0 ? n : 1) * sizeof(char *));
    if (entries == NULL) {
        sable_trap("out of memory");
    }

    size_t kept = 0;
    for (wchar_t *at = block; at != NULL && *at != 0; at += wcslen(at) + 1) {
        // "=C:=C:\\work" and the like: the shell's per-drive directories,
        // which are not variables.
        if (*at != L'=') {
            entries[kept++] = from_wide(at);
        }
    }

    if (block != NULL) {
        FreeEnvironmentStringsW(block);
    }

    *count = kept;
    return entries;
}

// ---- The system ----------------------------------------------------------

static char *host_name(void) {
    wchar_t name[256];
    DWORD size = 256;
    return GetComputerNameExW(ComputerNameDnsHostname, name, &size) ? from_wide(name) : NULL;
}

static char *user_name(void) {
    wchar_t name[257];
    DWORD size = 257;
    return GetUserNameW(name, &size) ? from_wide(name) : NULL;
}

// Windows knows users and groups by their security identifiers, which are no
// numbers a file's metadata gives: no number is anyone's.
static bool account_name(bool of_group, int64_t id, char **name, FileError *error) {
    (void)of_group, (void)id, (void)error;
    *name = NULL;
    return true;
}

static bool account_id(bool of_group, const char *name, int64_t *id, FileError *error) {
    (void)of_group, (void)name, (void)error;
    *id = -1;
    return true;
}

static char *user_locale(void) {
    wchar_t name[LOCALE_NAME_MAX_LENGTH];
    return GetUserDefaultLocaleName(name, LOCALE_NAME_MAX_LENGTH) > 0 ? from_wide(name) : NULL;
}

// A zone's name in a POSIX rule, of its offset east of UTC in minutes, as
// the IANA database names a zone without an abbreviation: "<+01>", "<-0330>".
static int time_zone_name(char *out, size_t size, long east) {
    long magnitude = east < 0 ? -east : east;
    return magnitude % 60 == 0 ? snprintf(out, size, "<%c%02ld>", east < 0 ? '-' : '+', magnitude / 60)
                               : snprintf(out, size, "<%c%02ld%02ld>", east < 0 ? '-' : '+', magnitude / 60, magnitude % 60);
}

// An offset in a POSIX rule, of its minutes west of UTC: "-1", "-5:30", "8".
static int time_zone_offset(char *out, size_t size, long west) {
    long magnitude = west < 0 ? -west : west;
    return magnitude % 60 == 0 ? snprintf(out, size, "%s%ld", west < 0 ? "-" : "", magnitude / 60)
                               : snprintf(out, size, "%s%ld:%02ld", west < 0 ? "-" : "", magnitude / 60, magnitude % 60);
}

// When a change happens, as a POSIX rule writes it: Windows's "the wDay-th
// (5: the last) wDayOfWeek of wMonth" is "Mm.w.d"; a date of one year, its
// day of that year counted from 0. The time after it is the local time of
// the change, a part of a second taking it to the next ("23:59:59.999", as
// some zones end a day, is 24:00).
static int time_zone_change(char *out, size_t size, const SYSTEMTIME *at) {
    int written;
    if (at->wYear == 0) {
        written = snprintf(out, size, ",M%u.%u.%u", at->wMonth, at->wDay, at->wDayOfWeek);
    } else {
        static const int before[] = { 0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334 };
        int leap = (at->wYear % 4 == 0 && at->wYear % 100 != 0) || at->wYear % 400 == 0;
        int day = before[(at->wMonth - 1) % 12] + (leap && at->wMonth > 2) + at->wDay - 1;
        written = snprintf(out, size, ",%d", day);
    }

    if (written < 0 || (size_t)written >= size) {
        return written;
    }

    long seconds = at->wHour * 3600L + at->wMinute * 60L + at->wSecond + (at->wMilliseconds > 0);
    int more = seconds % 3600 == 0 ? snprintf(out + written, size - written, "/%ld", seconds / 3600)
        : seconds % 60 == 0        ? snprintf(out + written, size - written, "/%ld:%02ld", seconds / 3600, seconds / 60 % 60)
                                   : snprintf(out + written, size - written, "/%ld:%02ld:%02ld", seconds / 3600, seconds / 60 % 60, seconds % 60);
    return more < 0 ? more : written + more;
}

// Windows keeps its zones in the registry, by its own names: the one it is
// set to, as the rule its clocks keep this year.
static char *system_time_zone(void) {
    DYNAMIC_TIME_ZONE_INFORMATION zone;
    if (GetDynamicTimeZoneInformation(&zone) == TIME_ZONE_ID_INVALID) {
        return NULL;
    }

    char rule[160];
    size_t length = 0;
    long standard = zone.Bias + zone.StandardBias;
    length += time_zone_name(rule, sizeof rule, -standard);
    length += time_zone_offset(rule + length, sizeof rule - length, standard);
    if (zone.DaylightDate.wMonth != 0 && zone.StandardDate.wMonth != 0 && !zone.DynamicDaylightTimeDisabled) {
        long daylight = zone.Bias + zone.DaylightBias;
        length += time_zone_name(rule + length, sizeof rule - length, -daylight);
        length += time_zone_offset(rule + length, sizeof rule - length, daylight);
        // Into daylight saving time at the standard time's clock, out of it
        // at its own, as POSIX's rule has them.
        length += time_zone_change(rule + length, sizeof rule - length, &zone.DaylightDate);
        length += time_zone_change(rule + length, sizeof rule - length, &zone.StandardDate);
    }

    return copy_text(rule);
}

static char *system_time_zone_id(void) {
    DYNAMIC_TIME_ZONE_INFORMATION zone;
    if (GetDynamicTimeZoneInformation(&zone) == TIME_ZONE_ID_INVALID || zone.TimeZoneKeyName[0] == 0) {
        return NULL;
    }

    // Kept to standard time all year: the zone's rules are not the clocks'.
    if (zone.DynamicDaylightTimeDisabled && zone.DaylightDate.wMonth != 0) {
        return NULL;
    }

    return from_wide(zone.TimeZoneKeyName);
}

typedef int(WINAPI *GetUserDefaultGeoNameCall)(LPWSTR, int);

static char *user_region(void) {
    // Windows 10 1709 on.
    GetUserDefaultGeoNameCall call = (GetUserDefaultGeoNameCall)(void *)GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "GetUserDefaultGeoName");
    wchar_t name[16];
    if (call == NULL || call(name, 16) <= 1) {
        return NULL;
    }

    return from_wide(name);
}

typedef HRESULT(WINAPI *KnownFolderPathCall)(const GUID *, DWORD, HANDLE, PWSTR *);
typedef void(WINAPI *TaskMemFreeCall)(LPVOID);

static char *known_folder(int64_t which) {
    // FOLDERID_Documents, _Downloads, _Desktop, _Pictures, _Music, _Videos,
    // _RoamingAppData and _LocalAppData (KnownFolders.h).
    static const GUID folders[] = {
        { 0xFDD39AD0, 0x238F, 0x46AF, { 0xAD, 0xB4, 0x6C, 0x85, 0x48, 0x03, 0x69, 0xC7 } },
        { 0x374DE290, 0x123F, 0x4565, { 0x91, 0x64, 0x39, 0xC4, 0x92, 0x5E, 0x46, 0x7B } },
        { 0xB4BFCC3A, 0xDB2C, 0x424C, { 0xB0, 0x29, 0x7F, 0xE9, 0x9A, 0x87, 0xC6, 0x41 } },
        { 0x33E28130, 0x4E1E, 0x4676, { 0x83, 0x5A, 0x98, 0x39, 0x5C, 0x3B, 0xC3, 0xBB } },
        { 0x4BD8D571, 0x6D19, 0x48D3, { 0xBE, 0x97, 0x42, 0x22, 0x20, 0x08, 0x0E, 0x43 } },
        { 0x18989B1D, 0x99B5, 0x455B, { 0x84, 0x1C, 0xAB, 0x7C, 0x74, 0xE4, 0xDD, 0xFC } },
        { 0x3EB685DB, 0x65F9, 0x4CF6, { 0xA0, 0x3A, 0xE3, 0xEF, 0x65, 0x72, 0x9F, 0x3D } },
        { 0xF1B32785, 0x6FBA, 0x4FCF, { 0x9D, 0x55, 0x7B, 0x8E, 0x7F, 0x15, 0x70, 0x91 } },
    };
    if (which < 0 || which >= (int64_t)(sizeof folders / sizeof folders[0])) {
        return NULL;
    }

    // Loaded as they are needed, so that a program that asks something else
    // of the system does not start with them, and kept.
    HMODULE shell = LoadLibraryExW(L"shell32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    HMODULE ole = LoadLibraryExW(L"ole32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    KnownFolderPathCall ask = shell == NULL ? NULL : (KnownFolderPathCall)(void *)GetProcAddress(shell, "SHGetKnownFolderPath");
    TaskMemFreeCall release = ole == NULL ? NULL : (TaskMemFreeCall)(void *)GetProcAddress(ole, "CoTaskMemFree");
    if (ask == NULL || release == NULL) {
        return NULL;
    }

    // KF_FLAG_DONT_VERIFY: said, and not made, where it is not there.
    PWSTR wide = NULL;
    char *path = SUCCEEDED(ask(&folders[which], 0x4000, NULL, &wide)) && wide != NULL ? from_wide(wide) : NULL;
    release(wide);
    return path;
}

static char *home_directory(void) {
    return environment_variable("USERPROFILE");
}

// The variable's value made a whole path ('/' as '\\', '.' and '..' gone,
// relative to the current directory); NULL where it is not set or empty.
static wchar_t *whole_path_of(const wchar_t *name) {
    wchar_t *value = text_of(variable_text, name, 0);
    wchar_t *whole = value == NULL ? NULL : text_of(full_path_text, value, 0);
    free(value);
    return whole;
}

static DWORD system_directory_text(const void *of, wchar_t *text, DWORD size) {
    (void)of;
    return GetWindowsDirectoryW(text, size);
}

// GetTempPathW's directory (TMP, else TEMP, else USERPROFILE, else Windows'),
// but of any length: GetTempPathW passes over a variable longer than
// MAX_PATH as if it were not set, and gives the user's home (#840).
static char *temporary_directory(void) {
    const wchar_t *names[] = { L"TMP", L"TEMP", L"USERPROFILE" };
    wchar_t *path = NULL;
    for (size_t i = 0; i < sizeof names / sizeof names[0] && path == NULL; i++) {
        path = whole_path_of(names[i]);
    }

    if (path == NULL) {
        path = text_of(system_directory_text, NULL, 0);
        if (path == NULL) {
            return NULL;
        }
    }

    // The directory, without a separator it ends with, unless it is a root.
    size_t length = wcslen(path);
    if (length > 3 && path[length - 1] == L'\\') {
        path[length - 1] = 0;
    }

    char *result = from_wide(path);
    free(path);
    return result;
}

typedef LONG(WINAPI *RtlGetVersionCall)(PRTL_OSVERSIONINFOW);

static char *os_version(void) {
    // RtlGetVersion, which is not capped at the version the program's
    // manifest declares, as GetVersionEx is.
    RTL_OSVERSIONINFOW info = { sizeof info };
    RtlGetVersionCall call = (RtlGetVersionCall)(void *)GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlGetVersion");
    if (call == NULL || call(&info) != 0) {
        return NULL;
    }

    char text[64];
    snprintf(text, sizeof text, "%lu.%lu.%lu", info.dwMajorVersion, info.dwMinorVersion, info.dwBuildNumber);
    // The update build revision, which only the registry has (Windows 10
    // and later): 10.0.22631.4602. Without it, the three parts.
    DWORD revision = 0;
    DWORD size = sizeof revision;
    if (RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", L"UBR", RRF_RT_REG_DWORD, NULL, &revision, &size) == ERROR_SUCCESS) {
        size_t length = strlen(text);
        snprintf(text + length, sizeof text - length, ".%lu", revision);
    }

    return copy_text(text);
}

static int64_t page_size(void) {
    SYSTEM_INFO info;
    GetSystemInfo(&info);
    return info.dwPageSize;
}

static int64_t physical_memory(void) {
    MEMORYSTATUSEX status = { sizeof status };
    return GlobalMemoryStatusEx(&status) ? (int64_t)status.ullTotalPhys : 0;
}

// ---- Starting programs, and signals ----------------------------------------

#include "platform_process_win32.c"

// ---- The terminal ----------------------------------------------------------

#include "platform_terminal_win32.c"
#include "platform_ipc_win32.c"

// ---- A session's process -----------------------------------------------------

static BOOL WINAPI session_interrupted(DWORD event) {
    return event == CTRL_C_EVENT || event == CTRL_BREAK_EVENT;
}

static int session_input(bool terminal) {
    int kept = _dup(0);
    if (kept < 0) {
        return -1;
    }

    SetHandleInformation((HANDLE)_get_osfhandle(kept), HANDLE_FLAG_INHERIT, 0);
    int instead = terminal ? _open("CONIN$", _O_RDONLY | _O_BINARY) : -1;
    if (instead < 0) {
        instead = _open("NUL", _O_RDONLY | _O_BINARY);
    }

    if (instead < 0 || _dup2(instead, 0) != 0) {
        return -1;
    }

    _close(instead);
    _setmode(kept, _O_BINARY);
    SetStdHandle(STD_INPUT_HANDLE, (HANDLE)_get_osfhandle(0));
    SetConsoleCtrlHandler(session_interrupted, TRUE);
    return kept;
}

static int64_t session_read(int input, char *bytes, size_t size) {
    int got = _read(input, bytes, (unsigned)size);
    return got < 0 ? 0 : got;
}

static const void *image_of(const void *at) {
    HMODULE module = NULL;
    GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)at, &module);
    return module;
}

static uintptr_t stack_floor(void) {
    ULONG_PTR low = 0, high = 0;
    GetCurrentThreadStackLimits(&low, &high);
    return (uintptr_t)low;
}
