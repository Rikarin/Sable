// The Sable runtime's processes and signals for Windows: what platform.h
// says, under "Processes". Part of platform_win32.c.

// ---- The program and its command line ----------------------------------------

static bool is_file(const wchar_t *name) {
    DWORD attributes = GetFileAttributesW(name);
    return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

// Which names of a program's file are looked for: the one given, or that with
// the extension Windows gives a program after it.
enum { NAME_AS_GIVEN = 1, NAME_WITH_EXTENSION = 2 };

// 'name' as it is, or with '.exe' or '.com' after it, as 'names' says: the
// first that is a file.
static wchar_t *with_extension(const wchar_t *name, int names) {
    static const wchar_t *const extensions[] = { L"", L".exe", L".com" };
    size_t length = wcslen(name);
    for (size_t i = names & NAME_AS_GIVEN ? 0 : 1; i < (names & NAME_WITH_EXTENSION ? 3 : 1); i++) {
        size_t extra = wcslen(extensions[i]);
        wchar_t *candidate = malloc((length + extra + 1) * sizeof(wchar_t));
        if (candidate == NULL) {
            sable_trap("out of memory");
        }

        memcpy(candidate, name, length * sizeof(wchar_t));
        memcpy(candidate + length, extensions[i], (extra + 1) * sizeof(wchar_t));
        if (is_file(candidate)) {
            return candidate;
        }

        free(candidate);
    }

    return NULL;
}

// The first file of the name, as 'names' says, in the directories of 'path'.
static wchar_t *find_on_path(const wchar_t *path, const wchar_t *wide, int names) {
    size_t name_length = wcslen(wide);
    wchar_t *found = NULL;
    for (const wchar_t *entry = path; found == NULL && *entry != L'\0';) {
        const wchar_t *end = wcschr(entry, L';');
        size_t length = end == NULL ? wcslen(entry) : (size_t)(end - entry);
        if (length > 0) {
            wchar_t *candidate = malloc((length + name_length + 2) * sizeof(wchar_t));
            if (candidate == NULL) {
                sable_trap("out of memory");
            }

            memcpy(candidate, entry, length * sizeof(wchar_t));
            candidate[length] = L'\\';
            memcpy(candidate + length + 1, wide, (name_length + 1) * sizeof(wchar_t));
            found = with_extension(candidate, names);
            free(candidate);
        }

        if (end == NULL) {
            break;
        }

        entry = end + 1;
    }

    return found;
}

// The program's path: the name itself when it holds a path, else the first
// program of that name on PATH — as POSIX finds one, but with the extension
// Windows gives a program, which the name may leave out. A name with none is
// looked for with one in every directory first, as CreateProcess does: a file
// of the bare name is seldom a program, but a shell's script that stands
// beside one or before it (#1958). NULL when there is none.
static wchar_t *find_program(const char *name) {
    wchar_t *wide = to_wide(name);
    if (strpbrk(name, "/\\:") != NULL) {
        wchar_t *found = with_extension(wide, NAME_AS_GIVEN | NAME_WITH_EXTENSION);
        free(wide);
        return found;
    }

    wchar_t *path = *name == '\0' ? NULL : text_of(variable_text, L"PATH", 0);
    if (path == NULL) {
        free(wide);
        return NULL;
    }

    wchar_t *found;
    if (strchr(name, '.') != NULL) {
        found = find_on_path(path, wide, NAME_AS_GIVEN | NAME_WITH_EXTENSION);
    } else {
        found = find_on_path(path, wide, NAME_WITH_EXTENSION);
        if (found == NULL) {
            found = find_on_path(path, wide, NAME_AS_GIVEN);
        }
    }

    free(path);
    free(wide);
    return found;
}

// One argument on a command line, quoted as the C runtime (and
// CommandLineToArgvW) reads it back: backslashes are literal except before
// a quote, where they are doubled.
static void add_argument(Buffer *line, const char *argument) {
    if (line->length > 0) {
        buffer_add(line, " ", 1);
    }

    if (*argument != '\0' && strpbrk(argument, " \t\n\v\"") == NULL) {
        buffer_add(line, argument, strlen(argument));
        return;
    }

    buffer_add(line, "\"", 1);
    for (const char *p = argument;; p++) {
        size_t backslashes = 0;
        while (*p == '\\') {
            backslashes++;
            p++;
        }

        if (*p == '\0') {
            for (size_t i = 0; i < backslashes * 2; i++) {
                buffer_add(line, "\\", 1);
            }

            break;
        }

        for (size_t i = 0; i < (*p == '"' ? backslashes * 2 + 1 : backslashes); i++) {
            buffer_add(line, "\\", 1);
        }

        buffer_add(line, p, 1);
    }

    buffer_add(line, "\"", 1);
}

// ---- Pipes -----------------------------------------------------------------

// An anonymous pipe's reads and writes cannot be overlapped, so a child's
// stream is a named pipe with a name of its own, one reader and one writer
// (as .NET's and Rust's are): the child's end blocks, as a program's
// streams do, and this program's is read and written without waiting. A
// read or a write is begun into the pipe's own buffer and is asked about
// again later; the thread pool hears its event, and has the reactor wake
// the task that waits.
//
// A pipe closed is used again for another, never freed: a task that reads
// one another is closing finds it closed, not gone.
enum { WIN_PIPE_BUFFER = 65536 };

typedef struct WinPipe {
    SRWLOCK lock;
    HANDLE handle; // NULL once closed
    HANDLE event;  // reset by the wait it wakes; each operation's
    HANDLE wait;   // the thread pool's, while watched
    bool ends;     // 'handle' is a process's (process_end), and no pipe
    void *key;
    bool reads;
    bool pending; // an operation is begun, and not heard of since
    OVERLAPPED operation;
    DWORD length; // of 'bytes': read and to be given, or being written
    DWORD used;   // given already
    int lines;    // a serial port's DTR and RTS (SERIAL_*), as last set
    bool messages; // each write is a message, read as one
    bool more;     // what 'bytes' has is not the end of its message
    char *large;   // a message longer than 'bytes' that is being written
    struct WinPipe *next_free;
    char bytes[WIN_PIPE_BUFFER];
} WinPipe;

static SRWLOCK free_pipes_lock = SRWLOCK_INIT;
static WinPipe *free_pipes;

static WinPipe *pipe_make(HANDLE handle, bool reads) {
    AcquireSRWLockExclusive(&free_pipes_lock);
    WinPipe *pipe = free_pipes;
    if (pipe != NULL) {
        free_pipes = pipe->next_free;
    }

    ReleaseSRWLockExclusive(&free_pipes_lock);
    if (pipe == NULL) {
        pipe = calloc(1, sizeof *pipe);
        if (pipe == NULL) {
            sable_trap("out of memory");
        }

        InitializeSRWLock(&pipe->lock);
        pipe->event = CreateEventW(NULL, FALSE, FALSE, NULL);
        if (pipe->event == NULL) {
            sable_trap("out of memory");
        }
    }

    AcquireSRWLockExclusive(&pipe->lock);
    ResetEvent(pipe->event);
    pipe->handle = handle;
    pipe->reads = reads;
    pipe->pending = false;
    pipe->length = pipe->used = 0;
    pipe->lines = 0;
    pipe->messages = pipe->more = false;
    pipe->wait = NULL;
    pipe->ends = false;
    ReleaseSRWLockExclusive(&pipe->lock);
    return pipe;
}

static void pipe_operation(WinPipe *pipe) {
    memset(&pipe->operation, 0, sizeof pipe->operation);
    pipe->operation.hEvent = pipe->event;
}

// Whether the pipe's other end has gone.
static bool pipe_broken(DWORD code) {
    return code == ERROR_BROKEN_PIPE || code == ERROR_HANDLE_EOF || code == ERROR_PIPE_NOT_CONNECTED || code == ERROR_NO_DATA;
}

// Why a read or a write of a pipe failed, kept for the caller to be told
// (platform_ipc_win32.c has the kinds).
static int ipc_fail_with(DWORD code);

// Under the pipe's lock: what is read next is in 'bytes', from 'used' on: 1,
// or 0 at the end of what the other end sends, IO_WOULD_BLOCK or IO_FAILED.
// A write of nothing is passed over, or (empty) is 1 with nothing there.
static int pipe_fill(WinPipe *pipe, bool empty) {
    while (pipe->handle != NULL) {
        if (!pipe->pending && pipe->used < pipe->length) {
            return 1;
        }

        if (!pipe->pending) {
            pipe_operation(pipe);
            // A message longer than the buffer is read in parts (a named pipe's in message mode).
            DWORD code = ReadFile(pipe->handle, pipe->bytes, WIN_PIPE_BUFFER, NULL, &pipe->operation) ? ERROR_SUCCESS : GetLastError();
            if (code != ERROR_SUCCESS && code != ERROR_IO_PENDING && code != ERROR_MORE_DATA) {
                return pipe_broken(code) ? 0 : ipc_fail_with(code);
            }

            pipe->pending = true;
        }

        DWORD got = 0;
        DWORD code = GetOverlappedResult(pipe->handle, &pipe->operation, &got, FALSE) ? ERROR_SUCCESS : GetLastError();
        if (code == ERROR_IO_INCOMPLETE) {
            return IO_WOULD_BLOCK;
        }

        pipe->pending = false;
        if (code != ERROR_SUCCESS && code != ERROR_MORE_DATA) {
            return pipe_broken(code) ? 0 : ipc_fail_with(code);
        }

        // None is a write of nothing by the child, not its end: again.
        pipe->more = code == ERROR_MORE_DATA;
        pipe->used = 0;
        pipe->length = got;
        if (got == 0 && empty) {
            return 1;
        }
    }

    return socket_fail_as(NET_ERROR_CLOSED);
}

static int64_t pipe_read(PlatformPipe from, void *bytes, int64_t size) {
    WinPipe *pipe = (WinPipe *)from;
    AcquireSRWLockExclusive(&pipe->lock);
    int64_t result = pipe_fill(pipe, false);
    if (result == 1) {
        DWORD left = pipe->length - pipe->used;
        DWORD take = size < (int64_t)left ? (DWORD)size : left;
        memcpy(bytes, pipe->bytes + pipe->used, take);
        pipe->used += take;
        result = take;
    }

    ReleaseSRWLockExclusive(&pipe->lock);
    return result;
}

static void pipe_large_free(WinPipe *pipe) {
    free(pipe->large);
    pipe->large = NULL;
}

// Bytes are said to be written once the child's end has them, so that
// closing the pipe after loses none: until then it would block, and is
// tried again with the same bytes. Other bytes are those of a write given
// up (its task canceled): the one begun is let finish, and these follow.
// A message is written whole, whatever its size, which the caller bounds.
static int64_t pipe_write(PlatformPipe to, const void *bytes, int64_t size) {
    WinPipe *pipe = (WinPipe *)to;
    AcquireSRWLockExclusive(&pipe->lock);
    int64_t result = pipe->handle == NULL ? socket_fail_as(NET_ERROR_CLOSED) : IO_FAILED;
    while (pipe->handle != NULL) {
        if (!pipe->pending) {
            pipe_operation(pipe);
            pipe->length = size < WIN_PIPE_BUFFER ? (DWORD)size : WIN_PIPE_BUFFER;
            if (pipe->messages && size > WIN_PIPE_BUFFER) {
                pipe->large = malloc((size_t)size);
                if (pipe->large == NULL) {
                    sable_trap("out of memory");
                }

                pipe->length = (DWORD)size;
            }

            char *from = pipe->large != NULL ? pipe->large : pipe->bytes;
            memcpy(from, bytes, pipe->length);
            if (!WriteFile(pipe->handle, from, pipe->length, NULL, &pipe->operation) && GetLastError() != ERROR_IO_PENDING) {
                result = ipc_fail_with(GetLastError());
                pipe_large_free(pipe);
                break;
            }

            pipe->pending = true;
        }

        DWORD put = 0;
        if (!GetOverlappedResult(pipe->handle, &pipe->operation, &put, FALSE)) {
            if (GetLastError() == ERROR_IO_INCOMPLETE) {
                result = IO_WOULD_BLOCK;
            } else {
                result = ipc_fail_with(GetLastError());
                pipe->pending = false;
                pipe_large_free(pipe);
            }

            break;
        }

        // Of a message given up, the start of this one is no part of it.
        pipe->pending = false;
        bool same = (pipe->messages ? (int64_t)pipe->length == size : (int64_t)pipe->length <= size)
                    && memcmp(pipe->large != NULL ? pipe->large : pipe->bytes, bytes, pipe->length) == 0;
        pipe_large_free(pipe);
        if (same) {
            result = put;
            break;
        }
    }

    ReleaseSRWLockExclusive(&pipe->lock);
    return result;
}

static void pipe_close(PlatformPipe which) {
    WinPipe *pipe = (WinPipe *)which;
    AcquireSRWLockExclusive(&pipe->lock);
    HANDLE handle = pipe->handle;
    if (handle != NULL && pipe->pending) {
        // What was begun is stopped, and heard to have: it has the buffer.
        DWORD ignored;
        CancelIoEx(handle, &pipe->operation);
        GetOverlappedResult(handle, &pipe->operation, &ignored, TRUE);
        pipe->pending = false;
    }

    pipe_large_free(pipe);
    pipe->handle = NULL;
    ReleaseSRWLockExclusive(&pipe->lock);
    if (handle != NULL) {
        CloseHandle(handle);
        AcquireSRWLockExclusive(&free_pipes_lock);
        pipe->next_free = free_pipes;
        free_pipes = pipe;
        ReleaseSRWLockExclusive(&free_pipes_lock);
    }
}

static VOID CALLBACK pipe_signaled(PVOID context, BOOLEAN timed_out) {
    (void)timed_out;
    WinPipe *pipe = context;
    reactor_ready(pipe->key, pipe->reads ? REACTOR_READABLE : REACTOR_WRITABLE);
}

static bool pipe_watch(PlatformPipe which, void *key) {
    WinPipe *pipe = (WinPipe *)which;
    pipe->key = key;
    // Told once of an end: a process that has ended stays so.
    if (RegisterWaitForSingleObject(&pipe->wait, pipe->ends ? pipe->handle : pipe->event, pipe_signaled, pipe, INFINITE, pipe->ends ? WT_EXECUTEONLYONCE : WT_EXECUTEDEFAULT)) {
        return true;
    }

    reactor_refusal = (int)GetLastError();
    return false;
}

// Returns once no callback runs or will: the key is not used after.
static void pipe_unwatch(PlatformPipe which) {
    WinPipe *pipe = (WinPipe *)which;
    if (pipe->wait != NULL) {
        UnregisterWaitEx(pipe->wait, INVALID_HANDLE_VALUE);
        pipe->wait = NULL;
    }
}

static void pipes_wait(const PlatformPipe pipes[3]) {
    HANDLE events[3];
    DWORD n = 0;
    for (int i = 0; i < 3; i++) {
        if (pipes[i] != PIPE_NONE) {
            events[n++] = ((WinPipe *)pipes[i])->event;
        }
    }

    if (n > 0) {
        WaitForMultipleObjects(n, events, FALSE, INFINITE);
    }
}

// ---- Starting a program ------------------------------------------------------

static bool process_failed(ProcessError *error, int kind, int64_t code) {
    error->kind = kind;
    error->code = code;
    return false;
}

// The child's end of a pipe in 'stream', to be inherited, and this
// program's in 'pipe'.
static bool open_pipe(int which, HANDLE *stream, PlatformPipe *pipe) {
    static LONG count;
    bool reads = which != 0;
    unsigned char random[8];
    if (!random_bytes(random, sizeof random)) {
        memset(random, 0, sizeof random);
    }

    unsigned long long part;
    memcpy(&part, random, sizeof part);
    wchar_t name[96];
    swprintf(name, sizeof name / sizeof *name, L"\\\\.\\pipe\\sable-%lu-%ld-%016llx", GetCurrentProcessId(), InterlockedIncrement(&count), part);
    HANDLE own = CreateNamedPipeW(name, (reads ? PIPE_ACCESS_INBOUND : PIPE_ACCESS_OUTBOUND) | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, WIN_PIPE_BUFFER, WIN_PIPE_BUFFER, 0, NULL);
    if (own == INVALID_HANDLE_VALUE) {
        return false;
    }

    SECURITY_ATTRIBUTES inherited = { sizeof inherited, NULL, TRUE };
    HANDLE child = CreateFileW(name, reads ? GENERIC_WRITE | FILE_READ_ATTRIBUTES : GENERIC_READ | FILE_WRITE_ATTRIBUTES, 0, &inherited,
        OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (child == INVALID_HANDLE_VALUE) {
        CloseHandle(own);
        return false;
    }

    *stream = child;
    *pipe = (PlatformPipe)pipe_make(own, reads);
    return true;
}

// A child's stream that could not be opened, GetLastError saying why.
static bool stream_refused(ProcessError *error, int which) {
    file_failed(&error->file);
    return process_failed(error, PROCESS_ERROR_FILE, which);
}

// A child's stream opened, to be inherited: nothing, a file, its end of a
// pipe, or a copy of this program's own, which may be none (NULL).
static bool open_stream(const ProcessSpec *spec, int which, HANDLE *stream, PlatformPipe *pipe, ProcessError *error) {
    SECURITY_ATTRIBUTES inherited = { sizeof inherited, NULL, TRUE };
    DWORD share = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    HANDLE opened;
    switch (spec->stdio[which]) {
    case STDIO_INHERIT: {
        HANDLE own = GetStdHandle(which == 0 ? STD_INPUT_HANDLE : which == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE);
        if (own == NULL || own == INVALID_HANDLE_VALUE
            || !DuplicateHandle(GetCurrentProcess(), own, GetCurrentProcess(), stream, 0, TRUE, DUPLICATE_SAME_ACCESS)) {
            *stream = NULL;
        }

        return true;
    }
    case STDIO_NULL:
        opened = CreateFileW(L"NUL", GENERIC_READ | GENERIC_WRITE, share, &inherited, OPEN_EXISTING, 0, NULL);
        if (opened == INVALID_HANDLE_VALUE) {
            return stream_refused(error, which);
        }

        *stream = opened;
        return true;
    case STDIO_FILE: {
        int mode = which == 0 ? FILE_READ : spec->appends[which] ? FILE_APPEND | FILE_CREATE : FILE_WRITE | FILE_CREATE | FILE_TRUNCATE;
        PlatformFile file = file_open(spec->files[which], mode, 0, &error->file);
        if (file < 0) {
            return process_failed(error, PROCESS_ERROR_FILE, which);
        }

        *stream = (HANDLE)(intptr_t)file;
        return SetHandleInformation(*stream, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT) || stream_refused(error, which);
    }
    case STDIO_TERMINAL:
        // The system gives it its console's as it starts.
        *stream = NULL;
        return true;
    case STDIO_HANDLE:
        // A copy to be inherited, closed after as the others are: the handle stays this program's.
        return DuplicateHandle(GetCurrentProcess(), (HANDLE)spec->handles[which], GetCurrentProcess(), stream, 0, TRUE, DUPLICATE_SAME_ACCESS)
               || stream_refused(error, which);
    default:
        return open_pipe(which, stream, pipe) || process_failed(error, PROCESS_ERROR_OTHER, (int64_t)GetLastError());
    }
}

// A batch file: the system would run it with cmd.exe, which reads its
// arguments as it reads a command line, and no quoting keeps every one of
// them from being read as more commands.
static bool is_batch_file(const wchar_t *path) {
    size_t length = wcslen(path);
    while (length > 0 && (path[length - 1] == L'.' || path[length - 1] == L' ')) {
        length--;
    }

    return length >= 4 && (_wcsnicmp(path + length - 4, L".bat", 4) == 0 || _wcsnicmp(path + length - 4, L".cmd", 4) == 0);
}

// As the system keeps an environment, and the functions that search one
// expect: in order, whatever the letters' case.
static int compare_variables(const void *left, const void *right) {
    const wchar_t *a = *(const wchar_t *const *)left, *b = *(const wchar_t *const *)right;
    const wchar_t *a_end = wcschr(a, L'='), *b_end = wcschr(b, L'=');
    int a_length = a_end == NULL ? -1 : (int)(a_end - a), b_length = b_end == NULL ? -1 : (int)(b_end - b);
    return CompareStringOrdinal(a, a_length, b, b_length, TRUE) - CSTR_EQUAL;
}

// "NAME=value", each ended by a NUL, and the whole by another.
static wchar_t *environment_block(char **environment) {
    size_t count = 0, units = 2;
    while (environment[count] != NULL) {
        count++;
    }

    wchar_t **variables = malloc((count + 1) * sizeof *variables);
    if (variables == NULL) {
        sable_trap("out of memory");
    }

    for (size_t i = 0; i < count; i++) {
        variables[i] = to_wide(environment[i]);
        units += wcslen(variables[i]) + 1;
    }

    qsort(variables, count, sizeof *variables, compare_variables);
    wchar_t *block = calloc(units, sizeof *block);
    if (block == NULL) {
        sable_trap("out of memory");
    }

    wchar_t *at = block;
    for (size_t i = 0; i < count; i++) {
        size_t length = wcslen(variables[i]) + 1;
        memcpy(at, variables[i], length * sizeof *at);
        at += length;
        free(variables[i]);
    }

    free(variables);
    return block;
}

// The processors' ids, with ',' between, as the mask of the process's
// processor group, those the machine has of them, as sched_setaffinity takes
// a set: the system refuses a mask with another (#1960). 0 for none, or an id
// that is no number.
static DWORD_PTR processor_mask(const char *ids) {
    DWORD_PTR mask = 0;
    while (*ids != '\0') {
        char *end;
        long id = strtol(ids, &end, 10);
        if (end == ids || id < 0 || (*end != ',' && *end != '\0')) {
            return 0;
        }

        if (id < (long)(8 * sizeof mask)) {
            mask |= (DWORD_PTR)1 << id;
        }

        ids = *end == ',' ? end + 1 : end;
    }

    DWORD_PTR own, machine;
    return GetProcessAffinityMask(GetCurrentProcess(), &own, &machine) && machine != 0 ? mask & machine : mask;
}

// Sable.Concurrency's ThreadPriority's classes, Lowest to Highest.
static DWORD priority_class(const ProcessSpec *spec) {
    static const DWORD classes[] = { IDLE_PRIORITY_CLASS, BELOW_NORMAL_PRIORITY_CLASS, NORMAL_PRIORITY_CLASS, ABOVE_NORMAL_PRIORITY_CLASS,
        HIGH_PRIORITY_CLASS };
    return spec->has_priority ? classes[spec->priority + 2] : 0;
}

// Whether the system would not log the user on: the name or password, or
// what the account may do.
static bool is_logon_error(DWORD code) {
    switch (code) {
    case ERROR_LOGON_FAILURE:
    case ERROR_ACCOUNT_RESTRICTION:
    case ERROR_INVALID_LOGON_HOURS:
    case ERROR_INVALID_WORKSTATION:
    case ERROR_PASSWORD_EXPIRED:
    case ERROR_ACCOUNT_DISABLED:
    case ERROR_ACCOUNT_EXPIRED:
    case ERROR_PASSWORD_MUST_CHANGE:
    case ERROR_ACCOUNT_LOCKED_OUT:
    case ERROR_LOGON_TYPE_NOT_GRANTED:
    case ERROR_NO_SUCH_USER:
        return true;
    default:
        return false;
    }
}

// The program started as the account of spec->logon_user, logged on by
// its password (CreateProcessWithLogonW), which is made UTF-16 here alone
// and zeroed after. The service that starts it gives it copies of the
// streams, and the window station and desktop to the account; it has no
// list of handles to inherit, and no job to leave.
static bool create_process_logon(const ProcessSpec *spec, const wchar_t *program, wchar_t *command, wchar_t *environment, const wchar_t *directory,
    STARTUPINFOW *startup, DWORD how, PROCESS_INFORMATION *child) {
    // "DOMAIN\name"; "name@domain", a principal's, with no domain apart;
    // else the name of an account of this machine's, ".".
    wchar_t *user = to_wide(spec->logon_user);
    wchar_t *name = user;
    const wchar_t *domain = L".";
    wchar_t *slash = wcschr(user, L'\\');
    if (slash != NULL) {
        *slash = L'\0';
        domain = user;
        name = slash + 1;
    } else if (wcschr(user, L'@') != NULL) {
        domain = NULL;
    }

    int units = MultiByteToWideChar(CP_UTF8, 0, spec->logon_password, -1, NULL, 0);
    wchar_t *password = units > 0 ? calloc((size_t)units, sizeof *password) : NULL;
    if (password == NULL || MultiByteToWideChar(CP_UTF8, 0, spec->logon_password, -1, password, units) != units) {
        free(password);
        free(user);
        SetLastError(ERROR_INVALID_PARAMETER);
        return false;
    }

    bool started = CreateProcessWithLogonW(name, domain, password, 0, program, command, how, environment, directory, startup, child) != FALSE;
    DWORD code = GetLastError();
    SecureZeroMemory(password, (size_t)units * sizeof *password);
    free(password);
    free(user);
    SetLastError(code);
    return started;
}

// Whether what is in the job ends as its last handle closes, as this
// process's does when it is killed.
static bool job_kills_on_close(HANDLE job, bool kills) {
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = { 0 };
    limits.BasicLimitInformation.LimitFlags = kills ? JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE : 0;
    return SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof limits) != FALSE;
}

// Suspended until it is in its job, which then has everything it starts.
// Killed meanwhile, this process would leave it suspended for ever (#1691):
// it begins in the job ('begins_in_job'), which ends it then. A system that
// refuses that, as a job this process is in may have it do, has it put there
// after.
static bool create_process(const ProcessSpec *spec, const wchar_t *program, wchar_t *command, wchar_t *environment, const wchar_t *directory,
    const HANDLE streams[3], bool begins_in_job, PlatformProcess *process, ProcessError *error) {
    DWORD_PTR processors = spec->processors == NULL ? 0 : processor_mask(spec->processors);
    if (spec->processors != NULL && processors == 0) {
        return process_failed(error, PROCESS_ERROR_OTHER, ERROR_INVALID_PARAMETER);
    }

    // The handles it inherits, and no others, however many this program
    // has to be inherited; each named once.
    HANDLE inherited[3];
    DWORD count = 0;
    for (int i = 0; i < 3; i++) {
        if (streams[i] != NULL) {
            inherited[count++] = streams[i];
        }
    }

#ifndef PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE
#define PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE 0x00020016
#endif
    SIZE_T size = 0;
    InitializeProcThreadAttributeList(NULL, 3, 0, &size);
    LPPROC_THREAD_ATTRIBUTE_LIST attributes = malloc(size);
    if (attributes == NULL) {
        sable_trap("out of memory");
    }

    STARTUPINFOEXW startup = { 0 };
    startup.StartupInfo.cb = sizeof startup;
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = streams[0];
    startup.StartupInfo.hStdOutput = streams[1];
    startup.StartupInfo.hStdError = streams[2];
    bool listed = InitializeProcThreadAttributeList(attributes, 3, 0, &size) != FALSE;
    bool ready = listed;
    if (listed && count > 0) {
        ready = UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, inherited, count * sizeof(HANDLE), NULL, NULL) != FALSE;
    }

    // Its console, a pseudoconsole: given by value, as the system has it.
    // A stream that is NULL is the console's, and STARTF_USESTDHANDLES keeps
    // the system from giving it this program's there.
    if (ready && spec->has_terminal) {
        ready = UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, (void *)spec->terminal, sizeof(void *), NULL, NULL) != FALSE;
    }

    HANDLE job = CreateJobObjectW(NULL, NULL);
    begins_in_job = begins_in_job && ready && job != NULL && spec->logon_user == NULL && job_kills_on_close(job, true)
                    && UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, &job, sizeof job, NULL, NULL) != FALSE;
    startup.lpAttributeList = attributes;
    // Detached, it has no console, and leaves a job this program is in
    // where the job lets it, so that it outlives this program.
    DWORD how = CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT | priority_class(spec)
                | (spec->session ? DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP : 0) | (spec->group == PROCESS_GROUP_OWN ? CREATE_NEW_PROCESS_GROUP : 0)
                | (spec->no_window && !spec->session ? CREATE_NO_WINDOW : 0);
    PROCESS_INFORMATION child = { 0 };
    bool started = false;
    if (spec->logon_user != NULL) {
        startup.StartupInfo.cb = sizeof startup.StartupInfo;
        started = create_process_logon(spec, program, command, environment, directory, &startup.StartupInfo, how & ~(DWORD)EXTENDED_STARTUPINFO_PRESENT,
            &child);
    } else {
        started = ready
                  && CreateProcessW(program, command, NULL, NULL, count > 0, how | (spec->session ? CREATE_BREAKAWAY_FROM_JOB : 0), environment, directory,
                         &startup.StartupInfo, &child) != FALSE;
    }

    if (ready && !started && spec->logon_user == NULL && spec->session && GetLastError() == ERROR_ACCESS_DENIED) {
        // A job that lets nothing leave it.
        started = CreateProcessW(program, command, NULL, NULL, count > 0, how, environment, directory, &startup.StartupInfo, &child) != FALSE;
    }

    DWORD code = GetLastError();
    if (listed) {
        DeleteProcThreadAttributeList(attributes);
    }

    free(attributes);
    if (!started) {
        if (job != NULL) {
            CloseHandle(job);
        }

        if (begins_in_job && (code == ERROR_ACCESS_DENIED || code == ERROR_NOT_SUPPORTED || code == ERROR_INVALID_PARAMETER)) {
            return create_process(spec, program, command, environment, directory, streams, false, process, error);
        }

        if (spec->logon_user != NULL && is_logon_error(code)) {
            return process_failed(error, PROCESS_ERROR_LOGON, code);
        }

        switch (code) {
        case ERROR_FILE_NOT_FOUND:
        case ERROR_PATH_NOT_FOUND:
            return process_failed(error, PROCESS_ERROR_NOT_FOUND, code);
        case ERROR_ACCESS_DENIED:
        case ERROR_ELEVATION_REQUIRED:
            return process_failed(error, PROCESS_ERROR_PERMISSION, code);
        case ERROR_DIRECTORY:
            return process_failed(error, PROCESS_ERROR_DIRECTORY, code);
        case ERROR_BAD_EXE_FORMAT:
        case ERROR_EXE_MACHINE_TYPE_MISMATCH:
            return process_failed(error, PROCESS_ERROR_NOT_EXECUTABLE, code);
        default:
            return process_failed(error, PROCESS_ERROR_OTHER, code);
        }
    }

    if (processors != 0 && !SetProcessAffinityMask(child.hProcess, processors)) {
        // None of the processors is the machine's: it never runs.
        code = GetLastError();
        TerminateProcess(child.hProcess, 1);
        CloseHandle(child.hThread);
        CloseHandle(child.hProcess);
        if (job != NULL) {
            CloseHandle(job);
        }

        return process_failed(error, PROCESS_ERROR_OTHER, code);
    }

    if (job != NULL && !begins_in_job && !AssignProcessToJobObject(job, child.hProcess)) {
        CloseHandle(job);
        job = NULL;
    }

    ResumeThread(child.hThread);
    // It runs on without this process from now on.
    if (begins_in_job) {
        job_kills_on_close(job, false);
    }

    CloseHandle(child.hThread);
    process->id = (int64_t)child.dwProcessId;
    process->process = child.hProcess;
    process->job = job;
    process->other_console = spec->session || spec->has_terminal || spec->no_window;
    process->group = spec->session || spec->has_terminal || spec->group == PROCESS_GROUP_OWN ? process->id : 0;
    return true;
}

static bool process_start(const ProcessSpec *spec, PlatformProcess *process, PlatformPipe pipes[3], ProcessError *error) {
    error->kind = PROCESS_ERROR_NONE;
    error->code = 0;
    pipes[0] = pipes[1] = pipes[2] = PIPE_NONE;
    if (spec->directory != NULL && !is_directory(spec->directory)) {
        return process_failed(error, PROCESS_ERROR_DIRECTORY, ERROR_DIRECTORY);
    }

    // A user is another's by a password (spec->logon_user), not an id; a
    // group to join is not Windows' (whose groups are each one program's and
    // those it starts).
    if (spec->has_user || spec->has_user_group || spec->group > 0) {
        return process_failed(error, PROCESS_ERROR_UNSUPPORTED, 0);
    }

    wchar_t *program = find_program(spec->argv[0]);
    if (program == NULL) {
        return process_failed(error, PROCESS_ERROR_NOT_FOUND, ERROR_FILE_NOT_FOUND);
    }

    if (is_batch_file(program)) {
        free(program);
        return process_failed(error, PROCESS_ERROR_NOT_EXECUTABLE, ERROR_BAD_EXE_FORMAT);
    }

    Buffer line = { 0 };
    for (size_t i = 0; spec->argv[i] != NULL; i++) {
        if (i > 0 && spec->raw != NULL && spec->raw[i - 1] == '1') {
            buffer_add(&line, " ", 1);
            buffer_add(&line, spec->argv[i], strlen(spec->argv[i]));
        } else {
            add_argument(&line, spec->argv[i]);
        }
    }

    buffer_add(&line, "", 1);
    wchar_t *command = to_wide(line.bytes);
    free(line.bytes);
    wchar_t *environment = spec->environment == NULL ? NULL : environment_block(spec->environment);
    wchar_t *directory = spec->directory == NULL ? NULL : to_wide(spec->directory);

    HANDLE streams[3] = { NULL, NULL, NULL };
    bool started = true;
    for (int i = 0; i < 3 && started; i++) {
        // Output and errors to one file: one opening of it, and one
        // position, so that neither writes over the other.
        if (i == 2 && spec->stdio[1] == STDIO_FILE && spec->stdio[2] == STDIO_FILE && spec->appends[1] == spec->appends[2]
            && strcmp(spec->files[1], spec->files[2]) == 0) {
            started = DuplicateHandle(GetCurrentProcess(), streams[1], GetCurrentProcess(), &streams[2], 0, TRUE, DUPLICATE_SAME_ACCESS)
                      || process_failed(error, PROCESS_ERROR_OTHER, (int64_t)GetLastError());
        } else {
            started = open_stream(spec, i, &streams[i], &pipes[i], error);
        }
    }

    fflush(stdout);
    fflush(stderr);
    started = started && create_process(spec, program, command, environment, directory, streams, true, process, error);
    for (int i = 0; i < 3; i++) {
        if (streams[i] != NULL) {
            CloseHandle(streams[i]);
        }

        if (!started && pipes[i] != PIPE_NONE) {
            pipe_close(pipes[i]);
            pipes[i] = PIPE_NONE;
        }
    }

    free(directory);
    free(environment);
    free(command);
    free(program);
    return started;
}

// ---- A started program -------------------------------------------------------

static void process_wait(const PlatformProcess *process) {
    WaitForSingleObject(process->process, INFINITE);
}

// One process's end, heard by the thread pool, whose one thread waits for up
// to 63 of them. What registers the wait and what it calls may come to its
// end in either order: the later lets go of it.
typedef struct ProcessEnd {
    void (*ended)(void *context);
    void *context;
    HANDLE wait;
    LONG done; // how many of the two are
} ProcessEnd;

static void process_end_done(ProcessEnd *end) {
    if (InterlockedIncrement(&end->done) == 2) {
        // It is called no more, and may be still at its call, this one.
        UnregisterWaitEx(end->wait, NULL);
        free(end);
    }
}

static VOID CALLBACK process_signaled(PVOID context, BOOLEAN timed_out) {
    (void)timed_out;
    ProcessEnd *end = context;
    end->ended(end->context);
    process_end_done(end);
}

static bool process_on_end(const PlatformProcess *process, void (*ended)(void *context), void *context) {
    ProcessEnd *end = malloc(sizeof *end);
    if (end == NULL) {
        sable_trap("out of memory");
    }

    *end = (ProcessEnd){ ended, context, NULL, 0 };
    HANDLE wait;
    if (!RegisterWaitForSingleObject(&wait, process->process, process_signaled, end, INFINITE, WT_EXECUTEONLYONCE)) {
        free(end);
        return false;
    }

    end->wait = wait;
    process_end_done(end);
    return true;
}

static bool process_reap(PlatformProcess *process, bool waits, int64_t *code, int64_t *signal) {
    (void)waits;
    DWORD ended = 0;
    GetExitCodeProcess(process->process, &ended);
    *code = (int64_t)ended;
    *signal = 0;
    CloseHandle(process->process);
    process->process = NULL;
    return true;
}

// The job closed, not ended: it has no limit that ends what is in it.
static void process_let_go(PlatformProcess *process) {
    if (process->job != NULL) {
        CloseHandle(process->job);
        process->job = NULL;
    }
}

// Windows has no signals: what SIGKILL and SIGTERM do, done as it can be.
static int process_signal(const PlatformProcess *process, int signal) {
    if (signal != 9 && signal != 15) {
        return 3;
    }

    // Refused for one that has ended, and is not yet reaped: as on POSIX, done.
    return TerminateProcess(process->process, 1) || WaitForSingleObject(process->process, 0) == WAIT_OBJECT_0 ? 0 : 2;
}

static int process_kill_tree(const PlatformProcess *process) {
    if (process->job != NULL) {
        return TerminateJobObject(process->job, 1) ? 0 : 2;
    }

    return process_signal(process, 9);
}

// The process that started this one; NULL where it had ended already. And the
// job this process, and what it starts, are of.
static HANDLE parent_process, own_job;

static bool parent_watch(int64_t id, bool tree) {
    parent_process = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, (DWORD)id);
    if (parent_process == NULL && GetLastError() != ERROR_INVALID_PARAMETER) {
        return false;
    }

    // An identifier is given again: a process begun after this one is
    // another.
    FILETIME began, own, other;
    if (parent_process != NULL
        && GetProcessTimes(parent_process, &began, &other, &other, &other)
        && GetProcessTimes(GetCurrentProcess(), &own, &other, &other, &other)
        && CompareFileTime(&began, &own) > 0) {
        CloseHandle(parent_process);
        parent_process = NULL;
    }

    // With no limits: where this process ends in its own way, what it
    // started and left runs on, as without the job.
    if (tree) {
        own_job = CreateJobObjectW(NULL, NULL);
        if (own_job != NULL && !AssignProcessToJobObject(own_job, GetCurrentProcess())) {
            CloseHandle(own_job);
            own_job = NULL;
        }
    }

    return true;
}

static void parent_wait(int64_t id) {
    (void)id;
    if (parent_process != NULL) {
        WaitForSingleObject(parent_process, INFINITE);
    }
}

_Noreturn static void process_end_killed(bool tree) {
    if (tree && own_job != NULL) {
        TerminateJobObject(own_job, 1);
    }

    TerminateProcess(GetCurrentProcess(), 1);
    for (;;) {
        Sleep(INFINITE);
    }
}

// Ctrl+Break to the process group the child leads, the one event the system
// sends to a group that is not the whole console's: it reaches those of the
// group on this program's console. A program that has none, as one with
// windows, is on the child's while it sends it; one that has another than the
// child does not leave its own, and cannot (3).
static int process_break_group(const PlatformProcess *process) {
    static SRWLOCK sending = SRWLOCK_INIT;
    if (process->group == 0) {
        return 3;
    }

    AcquireSRWLockExclusive(&sending);
    DWORD some;
    int result = 3;
    if (GetConsoleProcessList(&some, 1) == 0) {
        // Attached, a program that was given no streams would have the
        // console's.
        static const DWORD names[] = { STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE };
        HANDLE streams[3];
        for (int i = 0; i < 3; i++) {
            streams[i] = GetStdHandle(names[i]);
        }

        if (AttachConsole((DWORD)process->id)) {
            result = GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (DWORD)process->group) ? 0 : 1;
            FreeConsole();
        }

        for (int i = 0; i < 3; i++) {
            SetStdHandle(names[i], streams[i]);
        }
    } else if (!process->other_console) {
        result = GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (DWORD)process->group) ? 0 : 1;
    }

    ReleaseSRWLockExclusive(&sending);
    return result;
}

// Its group is its job's: it, what it started, and they did, those that run
// after it has ended too. An interrupt is the console's Ctrl+Break, as a quit
// is: no Ctrl+C is sent to a group, nor heard by one started in its own.
static int process_signal_group(const PlatformProcess *process, int signal) {
    if (signal != 9 && signal != 15 && signal != 2 && signal != 3) {
        return 3;
    }

    if (process->process == NULL) {
        JOBOBJECT_BASIC_ACCOUNTING_INFORMATION told;
        if (process->job == NULL
            || (QueryInformationJobObject(process->job, JobObjectBasicAccountingInformation, &told, sizeof told, NULL) && told.ActiveProcesses == 0)) {
            return 1;
        }
    }

    return signal == 2 || signal == 3 ? process_break_group(process) : process_kill_tree(process);
}

// Whether an application opens the file, URL or directory by the verb (NULL
// for the default): asked first, as the shell offers to find one where none
// does — a window, which no dialog being asked for does not keep away. A
// file's type is its extension's, a URL's its scheme's.
static bool has_application(const wchar_t *file, const wchar_t *verb) {
    DWORD attributes = GetFileAttributesW(file);
    if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        // Explorer's.
        return true;
    }

    if (attributes == INVALID_FILE_ATTRIBUTES) {
        const wchar_t *colon = wcschr(file, L':');
        size_t length = colon == NULL ? 0 : (size_t)(colon - file);
        wchar_t scheme[64];
        if (length == 0 || length >= sizeof scheme / sizeof *scheme) {
            return false;
        }

        memcpy(scheme, file, length * sizeof *scheme);
        scheme[length] = L'\0';
        HKEY key;
        if (RegOpenKeyExW(HKEY_CLASSES_ROOT, scheme, 0, KEY_READ, &key) != ERROR_SUCCESS) {
            return false;
        }

        RegCloseKey(key);
        return true;
    }

    // shlwapi's AssocQueryStringW, loaded as it is needed: the command, or
    // the COM object an app's type has instead (ASSOCSTR_COMMAND,
    // ASSOCSTR_DELEGATEEXECUTE), with no unknown type's (ASSOCF_INIT_IGNOREUNKNOWN).
    typedef HRESULT(WINAPI * QueryCall)(DWORD, int, LPCWSTR, LPCWSTR, LPWSTR, DWORD *);
    HMODULE shell = LoadLibraryExW(L"shlwapi.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    QueryCall query = shell == NULL ? NULL : (QueryCall)(void *)GetProcAddress(shell, "AssocQueryStringW");
    if (query == NULL) {
        // Not to be asked: the shell is.
        return true;
    }

    const wchar_t *name = file;
    for (const wchar_t *at = file; *at != L'\0'; at++) {
        if (*at == L'\\' || *at == L'/') {
            name = at + 1;
        }
    }

    const wchar_t *extension = wcsrchr(name, L'.');
    if (extension == NULL) {
        return false;
    }

    DWORD size = 0;
    return query(0x400, 1, extension, verb, NULL, &size) == S_FALSE || (size = 0, query(0x400, 18, extension, verb, NULL, &size)) == S_FALSE;
}

static bool process_open(const char *target, const char *verb, ProcessError *error) {
    error->kind = PROCESS_ERROR_NONE;
    error->code = 0;
    wchar_t *file = to_wide(target);
    wchar_t *how = verb == NULL ? NULL : to_wide(verb);
    if (!has_application(file, how)) {
        free(how);
        free(file);
        return process_failed(error, PROCESS_ERROR_NO_APPLICATION, ERROR_NO_ASSOCIATION);
    }

    // The shell's extensions may be COM's, in an apartment of the thread's;
    // ole32 loaded as it is needed (COINIT_APARTMENTTHREADED,
    // COINIT_DISABLE_OLE1DDE).
    typedef HRESULT(WINAPI * InitializeCall)(LPVOID, DWORD);
    typedef void(WINAPI * UninitializeCall)(void);
    HMODULE ole = LoadLibraryExW(L"ole32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    InitializeCall initialize = ole == NULL ? NULL : (InitializeCall)(void *)GetProcAddress(ole, "CoInitializeEx");
    UninitializeCall uninitialize = ole == NULL ? NULL : (UninitializeCall)(void *)GetProcAddress(ole, "CoUninitialize");
    bool initialized = initialize != NULL && uninitialize != NULL && SUCCEEDED(initialize(NULL, 0x2 | 0x4));
    // No dialog: not for a file nothing opens, nor for an error. Done
    // before it returns, should this program end soon after.
    SHELLEXECUTEINFOW info = { 0 };
    info.cbSize = sizeof info;
    info.fMask = SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
    info.lpVerb = how;
    info.lpFile = file;
    info.nShow = SW_SHOWNORMAL;
    bool opened = ShellExecuteExW(&info) != FALSE;
    DWORD code = opened ? 0 : GetLastError();
    free(how);
    free(file);
    if (initialized) {
        uninitialize();
    }

    if (opened) {
        return true;
    }

    switch (code) {
    case ERROR_FILE_NOT_FOUND:
    case ERROR_PATH_NOT_FOUND:
        return process_failed(error, PROCESS_ERROR_NOT_FOUND, code);
    case ERROR_ACCESS_DENIED:
        return process_failed(error, PROCESS_ERROR_PERMISSION, code);
    case ERROR_NO_ASSOCIATION:
        return process_failed(error, PROCESS_ERROR_NO_APPLICATION, code);
    default:
        return process_failed(error, PROCESS_ERROR_OTHER, code);
    }
}

// ---- Other processes -------------------------------------------------------

static int process_signal_id(int64_t id, int signal) {
    if (signal != 9 && signal != 15) {
        return 3;
    }

    HANDLE process = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, (DWORD)id);
    if (process == NULL) {
        return GetLastError() == ERROR_INVALID_PARAMETER ? 1 : 2;
    }

    int result = WaitForSingleObject(process, 0) == WAIT_OBJECT_0 ? 1 : TerminateProcess(process, 1) ? 0 : 2;
    CloseHandle(process);
    return result;
}

// A FILETIME's count of 100 ns, from 1601.
static int64_t filetime_ticks(FILETIME time) {
    return (int64_t)(((uint64_t)time.dwHighDateTime << 32) | time.dwLowDateTime);
}

// NtQueryInformationProcess's answer to ProcessCommandLineInformation (60,
// Windows 8.1 on): winternl.h's UNICODE_STRING, and the text after it.
typedef struct ProcessCommandLine {
    USHORT length, room; // in bytes
    wchar_t *text;
} ProcessCommandLine;

typedef LONG(WINAPI *NtQueryInformationProcessCall)(HANDLE, int, void *, ULONG, ULONG *);

// Its command line, as the C runtime reads it back (CommandLineToArgvW),
// each argument with a NUL after it, in memory the caller frees: NULL where
// it may not be read.
static char *process_arguments(HANDLE process, size_t *length) {
    static NtQueryInformationProcessCall query;
    if (query == NULL) {
        query = (NtQueryInformationProcessCall)(void *)GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtQueryInformationProcess");
        if (query == NULL) {
            return NULL;
        }
    }

    ULONG size = 0;
    query(process, 60, NULL, 0, &size);
    ProcessCommandLine *line = size >= sizeof(ProcessCommandLine) ? malloc((size_t)size + sizeof(wchar_t)) : NULL;
    if (line == NULL || query(process, 60, line, size, &size) < 0) {
        free(line);
        return NULL;
    }

    // Copied, so that it ends in a NUL.
    size_t units = line->length / sizeof(wchar_t);
    wchar_t *whole = malloc((units + 1) * sizeof(wchar_t));
    if (whole == NULL) {
        free(line);
        return NULL;
    }

    memcpy(whole, line->text, units * sizeof(wchar_t));
    whole[units] = L'\0';
    free(line);
    // An empty line would be read as this program's own.
    int count = 0;
    wchar_t **arguments = units == 0 ? NULL : CommandLineToArgvW(whole, &count);
    size_t total = 0;
    char **each = count > 0 ? calloc((size_t)count, sizeof(char *)) : NULL;
    for (int i = 0; each != NULL && i < count; i++) {
        each[i] = from_wide(arguments[i]);
        total += strlen(each[i]) + 1;
    }

    char *joined = malloc(total + 1);
    size_t at = 0;
    for (int i = 0; each != NULL && i < count; i++) {
        size_t bytes = strlen(each[i]) + 1;
        if (joined != NULL) {
            memcpy(joined + at, each[i], bytes);
        }

        at += bytes;
        free(each[i]);
    }

    free(each);
    LocalFree(arguments);
    free(whole);
    *length = at;
    return joined;
}

// The names of the users a listing has looked up, by their SIDs: each
// lookup asks the system's security service, which takes its time.
typedef struct ProcessUsers {
    int count;
    struct {
        BYTE sid[SECURITY_MAX_SID_SIZE];
        char *name; // NULL for one that has none
    } known[16];
} ProcessUsers;

// The name of the user it runs as, in memory the caller frees: NULL where
// its token may not be read.
static char *process_user(HANDLE process, ProcessUsers *users) {
    HANDLE token;
    if (!OpenProcessToken(process, TOKEN_QUERY, &token)) {
        return NULL;
    }

    char *name = NULL;
    DWORD size = 0;
    GetTokenInformation(token, TokenUser, NULL, 0, &size);
    TOKEN_USER *user = size > 0 ? malloc(size) : NULL;
    if (user != NULL && GetTokenInformation(token, TokenUser, user, size, &size)) {
        int i = 0;
        while (i < users->count && !EqualSid(users->known[i].sid, user->User.Sid)) {
            i++;
        }

        if (i == users->count) {
            wchar_t account[256], domain[256];
            DWORD account_size = 256, domain_size = 256;
            SID_NAME_USE use;
            char *found = LookupAccountSidW(NULL, user->User.Sid, account, &account_size, domain, &domain_size, &use) ? from_wide(account) : NULL;
            if (users->count == 16 || !CopySid(SECURITY_MAX_SID_SIZE, users->known[i].sid, user->User.Sid)) {
                name = found;
                i = -1;
            } else {
                users->known[i].name = found;
                users->count++;
            }
        }

        if (i >= 0 && users->known[i].name != NULL) {
            name = copy_text(users->known[i].name);
        }
    }

    free(user);
    CloseHandle(token);
    return name;
}

// The process opened to be asked about, or NULL. The System Idle Process is
// not to be opened, and an identifier is a multiple of 4: another would open
// the process of the one below.
static HANDLE process_to_ask(DWORD id) {
    if (id == 0 || id % 4 != 0) {
        return NULL;
    }

    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, id);
    return process != NULL ? process : OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, id);
}

// Whether it has ended, though something holds it still.
static bool process_has_ended(HANDLE process) {
    DWORD code;
    return WaitForSingleObject(process, 0) == WAIT_OBJECT_0 || (GetExitCodeProcess(process, &code) && code != STILL_ACTIVE);
}

// From 1601 to 1970, in 100 ns.
static int64_t ticks_since_1970(FILETIME time) {
    return filetime_ticks(time) - 116444736000000000LL;
}

// What the snapshot's entry and the process say of it: false for one that
// has ended, though something holds it still.
static bool process_record_win32(const PROCESSENTRY32W *entry, ProcessFound *found, void *context, ProcessUsers *users) {
    ProcessRecord record = { .id = entry->th32ProcessID, .parent = entry->th32ParentProcessID, .started = -1,
        .started_nanosecond = -1, .mark = -1, .processor = -1, .resident = -1, .private_bytes = -1,
        .threads = entry->cntThreads, .priority = entry->pcPriClassBase };
    // Its name as .NET's ProcessName: its file's, without '.exe'.
    char *name = from_wide(entry->szExeFile);
    size_t length = strlen(name);
    if (length > 4 && _stricmp(name + length - 4, ".exe") == 0) {
        name[length - 4] = '\0';
    }

    record.name = name;
    HANDLE process = process_to_ask(entry->th32ProcessID);
    char *path = NULL, *user = NULL, *arguments = NULL;
    if (process != NULL) {
        if (process_has_ended(process)) {
            CloseHandle(process);
            free(name);
            return false;
        }

        FILETIME created, exited, kernel, used;
        if (GetProcessTimes(process, &created, &exited, &kernel, &used)) {
            int64_t since = ticks_since_1970(created);
            record.started = since / 10000000;
            record.started_nanosecond = since % 10000000 * 100;
            record.mark = since * 100;
            record.processor = (filetime_ticks(kernel) + filetime_ticks(used)) * 100;
        }

        PROCESS_MEMORY_COUNTERS_EX memory;
        if (K32GetProcessMemoryInfo(process, (PROCESS_MEMORY_COUNTERS *)&memory, sizeof memory)) {
            record.resident = (int64_t)memory.WorkingSetSize;
            record.private_bytes = (int64_t)memory.PrivateUsage;
        }

        wchar_t *image = malloc(32768 * sizeof(wchar_t));
        DWORD size = 32768;
        if (image != NULL && QueryFullProcessImageNameW(process, 0, image, &size)) {
            path = from_wide(image);
        }

        free(image);
        user = process_user(process, users);
        arguments = process_arguments(process, &record.arguments_length);
        CloseHandle(process);
    }

    record.path = path;
    record.user = user;
    record.arguments = arguments;
    found(context, &record);
    free(arguments);
    free(user);
    free(path);
    free(name);
    return true;
}

static int64_t processes_list(int64_t id, ProcessFound *found, void *context) {
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE) {
        return -1 - (int64_t)GetLastError();
    }

    int64_t told = 0;
    ProcessUsers users = { 0 };
    PROCESSENTRY32W entry = { .dwSize = sizeof entry };
    for (BOOL more = Process32FirstW(snapshot, &entry); more; more = Process32NextW(snapshot, &entry)) {
        if (id < 0 || (int64_t)entry.th32ProcessID == id) {
            told += process_record_win32(&entry, found, context, &users) ? 1 : 0;
        }
    }

    for (int i = 0; i < users.count; i++) {
        free(users.known[i].name);
    }

    CloseHandle(snapshot);
    return told;
}

static int64_t process_mark(int64_t id) {
    if (id < 0 || id > UINT32_MAX) {
        return -2;
    }

    HANDLE process = process_to_ask((DWORD)id);
    if (process == NULL) {
        if (id != 0 && (id % 4 != 0 || GetLastError() == ERROR_INVALID_PARAMETER)) {
            return -2;
        }

        // One that may not be opened: among the system's, or no more.
        PROCESSENTRY32W entry = { .dwSize = sizeof entry };
        HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        int64_t mark = snapshot == INVALID_HANDLE_VALUE ? -3 : -2;
        for (BOOL more = snapshot != INVALID_HANDLE_VALUE && Process32FirstW(snapshot, &entry); more; more = Process32NextW(snapshot, &entry)) {
            if (entry.th32ProcessID == (DWORD)id) {
                mark = -1;
                break;
            }
        }

        if (snapshot != INVALID_HANDLE_VALUE) {
            CloseHandle(snapshot);
        }

        return mark;
    }

    FILETIME created, exited, kernel, used;
    int64_t mark = process_has_ended(process)                                      ? -2
                   : GetProcessTimes(process, &created, &exited, &kernel, &used) ? ticks_since_1970(created) * 100
                                                                                   : -1;
    CloseHandle(process);
    return mark;
}

// Its handle, which is signaled as it ends, watched as a pipe is.
static PlatformPipe process_end(int64_t id) {
    HANDLE process = id <= 0 || id > UINT32_MAX || id % 4 != 0 ? NULL : OpenProcess(SYNCHRONIZE, FALSE, (DWORD)id);
    if (process == NULL) {
        return PIPE_NONE;
    }

    WinPipe *pipe = pipe_make(process, true);
    pipe->ends = true;
    return (PlatformPipe)pipe;
}

// ---- Signals ---------------------------------------------------------------

// The console's events, as .NET reads them: Ctrl+C an interrupt, Ctrl+Break
// a quit, the window closed a hangup, the system shut down a terminate. The
// system runs the handler on a thread of its own. It says nothing there of a
// shutdown or a logoff to a process that has user32.dll loaded, which every
// program has (shell32.dll brings it): a window hears of those (end_window).
enum { WIN_SIGHUP = 1, WIN_SIGINT = 2, WIN_SIGQUIT = 3, WIN_SIGTERM = 15 };

static volatile LONG signal_caught[16];
static bool signal_handling;

// Whether a user's logoff is nothing to this program: a service, in the
// session no user has, is told of every user's.
static bool outlives_logoff(void) {
    DWORD session = 1;
    return ProcessIdToSessionId(GetCurrentProcessId(), &session) && session == 0;
}

// The process ends as what heard of its end returns to the system: the
// program is given the seconds the system allows to end by itself.
_Noreturn static void await_end(void) {
    for (;;) {
        Sleep(INFINITE);
    }
}

static BOOL WINAPI on_console_event(DWORD event) {
    if (event == CTRL_LOGOFF_EVENT && outlives_logoff()) {
        return TRUE;
    }

    int number = event == CTRL_C_EVENT ? WIN_SIGINT : event == CTRL_BREAK_EVENT ? WIN_SIGQUIT : event == CTRL_CLOSE_EVENT ? WIN_SIGHUP : WIN_SIGTERM;
    if (!InterlockedCompareExchange(&signal_caught[number], 0, 0)) {
        // It ends the program.
        terminal_restore();
        return FALSE;
    }

    signal_arrived(number);
    if (number == WIN_SIGHUP || number == WIN_SIGTERM) {
        await_end();
    }

    return TRUE;
}

// The handler set, once: it is told of each event, caught or not.
static bool console_events(void) {
    if (!signal_handling) {
        signal_handling = SetConsoleCtrlHandler(on_console_event, TRUE) != FALSE;
    }

    return signal_handling;
}

// What user32.dll has for a window, asked of it by name: no program links it
// for this.
typedef struct WindowCalls {
    __typeof__(&RegisterClassExW) register_class;
    __typeof__(&CreateWindowExW) create;
    __typeof__(&DefWindowProcW) otherwise;
    __typeof__(&GetMessageW) next;
    __typeof__(&DispatchMessageW) dispatch;
} WindowCalls;

static WindowCalls window_calls;

static LRESULT CALLBACK on_window_message(HWND window, UINT message, WPARAM wide, LPARAM wider) {
    switch (message) {
    case WM_QUERYENDSESSION:
        return TRUE;
    case WM_ENDSESSION:
        // Not said of a shutdown called off, whose word is zero.
        if (wide != 0 && !((wider & ENDSESSION_LOGOFF) != 0 && outlives_logoff())
            && InterlockedCompareExchange(&signal_caught[WIN_SIGTERM], 0, 0)) {
            signal_arrived(WIN_SIGTERM);
            await_end();
        }

        return 0;
    case WM_CLOSE:
        // Its end would leave the program deaf.
        return 0;
    default:
        return window_calls.otherwise(window, message, wide, wider);
    }
}

// The window the system tells of its end, never shown, its messages this
// thread's. Not one of messages alone (HWND_MESSAGE), which is told nothing
// that is told to all. Its name is the process's id, for a test to find it.
static DWORD WINAPI end_window(LPVOID unused) {
    (void)unused;
    HMODULE user = LoadLibraryExW(L"user32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (user == NULL) {
        return 0;
    }

    window_calls = (WindowCalls){
        (__typeof__(&RegisterClassExW))(void *)GetProcAddress(user, "RegisterClassExW"),
        (__typeof__(&CreateWindowExW))(void *)GetProcAddress(user, "CreateWindowExW"),
        (__typeof__(&DefWindowProcW))(void *)GetProcAddress(user, "DefWindowProcW"),
        (__typeof__(&GetMessageW))(void *)GetProcAddress(user, "GetMessageW"),
        (__typeof__(&DispatchMessageW))(void *)GetProcAddress(user, "DispatchMessageW"),
    };
    if (window_calls.register_class == NULL || window_calls.create == NULL || window_calls.otherwise == NULL || window_calls.next == NULL
        || window_calls.dispatch == NULL) {
        return 0;
    }

    WNDCLASSEXW class = { .cbSize = sizeof class };
    class.lpfnWndProc = on_window_message;
    // The image's this is in: two of the runtime in a process have a class each.
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)(void *)on_window_message, &class.hInstance);
    class.lpszClassName = L"SableSessionEnd";
    wchar_t name[16];
    _snwprintf_s(name, 16, _TRUNCATE, L"%lu", GetCurrentProcessId());
    if (window_calls.register_class(&class) == 0
        || window_calls.create(0, class.lpszClassName, name, WS_OVERLAPPED, 0, 0, 0, 0, NULL, NULL, class.hInstance, NULL) == NULL) {
        return 0;
    }

    MSG message;
    while (window_calls.next(&message, NULL, 0, 0) > 0) {
        window_calls.dispatch(&message);
    }

    return 0;
}

// The window made, once, as the program first listens for its end. Not waited
// for: a library may listen as it is loaded, when no thread begins.
static void watch_session_end(void) {
    static volatile LONG begun;
    if (InterlockedExchange(&begun, 1) == 0) {
        HANDLE thread = CreateThread(NULL, 0, end_window, NULL, 0, NULL);
        if (thread != NULL) {
            CloseHandle(thread);
        }
    }
}

static bool signal_catch(int number) {
    if (number != WIN_SIGHUP && number != WIN_SIGINT && number != WIN_SIGQUIT && number != WIN_SIGTERM) {
        return false;
    }

    if (!console_events()) {
        return false;
    }

    InterlockedExchange(&signal_caught[number], 1);
    if (number == WIN_SIGTERM) {
        watch_session_end();
    }

    return true;
}

static void signal_let_go(int number) {
    if (number > 0 && number < 16) {
        InterlockedExchange(&signal_caught[number], 0);
    }
}

// Said to this program alone: a console's event would be said to every
// program on the console.
static bool signal_raise(int number) {
    if (number > 0 && number < 16 && InterlockedCompareExchange(&signal_caught[number], 0, 0)) {
        signal_arrived(number);
        return true;
    }

    if (number == WIN_SIGHUP || number == WIN_SIGINT || number == WIN_SIGQUIT || number == WIN_SIGTERM || number == 9) {
        fflush(stdout);
        fflush(stderr);
        terminal_restore();
        // As a signal does on POSIX, at once: ExitProcess would run the code
        // of the libraries loaded, which may wait for ever (#6561).
        stop_at_once(128 + number);
    }

    return false;
}

// A process told to ignore Ctrl+C is never told of one.
static bool signal_ignored(int number) {
    (void)number;
    return false;
}

// With the status the system's own handler ends a process with at any of the
// console's events, but none of the code of the libraries loaded (#6561).
static void signal_end(int number) {
    (void)number;
    terminal_restore();
    stop_at_once((int)STATUS_CONTROL_C_EXIT);
}

// ---- Service managers ------------------------------------------------------

// A service's dispatcher takes a thread of its own for the service's life,
// and runs service_main on another as the Service Control Manager starts
// it; the controls come to on_service_control on the dispatcher's. A program
// the manager did not start is told so at once.
static SERVICE_STATUS_HANDLE service_handle;
static DWORD service_checkpoint;
static HANDLE service_connected;
static volatile LONG service_result = 2;
static wchar_t service_name[] = L"";

// 'failed', for a service stopped: the manager is told that it failed, with
// the status 1 a program that fails ends with, and not that it was done.
static bool service_report(DWORD state, bool failed) {
    if (service_handle == NULL) {
        return false;
    }

    bool pending = state == SERVICE_START_PENDING || state == SERVICE_STOP_PENDING;
    SERVICE_STATUS status;
    memset(&status, 0, sizeof status);
    status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    status.dwCurrentState = state;
    status.dwControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0;
    status.dwWin32ExitCode = failed ? ERROR_SERVICE_SPECIFIC_ERROR : NO_ERROR;
    status.dwServiceSpecificExitCode = failed ? 1 : 0;
    status.dwCheckPoint = pending ? ++service_checkpoint : 0;
    status.dwWaitHint = pending ? 30000 : 0;
    return SetServiceStatus(service_handle, &status) != FALSE;
}

static DWORD WINAPI on_service_control(DWORD control, DWORD type, LPVOID data, LPVOID context) {
    (void)type, (void)data, (void)context;
    switch (control) {
    case SERVICE_CONTROL_STOP:
    case SERVICE_CONTROL_SHUTDOWN:
        service_report(SERVICE_STOP_PENDING, false);
        // The host's SIGTERM; a program that does not catch it ends.
        signal_raise(WIN_SIGTERM);
        return NO_ERROR;
    case SERVICE_CONTROL_INTERROGATE:
        return NO_ERROR;
    default:
        return ERROR_CALL_NOT_IMPLEMENTED;
    }
}

static VOID WINAPI service_main(DWORD count, LPWSTR *names) {
    service_handle = RegisterServiceCtrlHandlerExW(count > 0 && names != NULL ? names[0] : service_name, on_service_control, NULL);
    if (service_handle != NULL) {
        service_report(SERVICE_START_PENDING, false);
    }

    InterlockedExchange(&service_result, service_handle != NULL ? 0 : 2);
    SetEvent(service_connected);
}

static DWORD WINAPI service_dispatch(LPVOID unused) {
    (void)unused;
    // An own process's service is not looked up by its name.
    SERVICE_TABLE_ENTRYW table[] = {{service_name, service_main}, {NULL, NULL}};
    if (!StartServiceCtrlDispatcherW(table)) {
        InterlockedExchange(&service_result, GetLastError() == ERROR_FAILED_SERVICE_CONTROLLER_CONNECT ? 1 : 2);
        SetEvent(service_connected);
    }

    return 0;
}

static int service_control(int call) {
    if (call == 0) {
        if (service_connected == NULL) {
            service_connected = CreateEventW(NULL, TRUE, FALSE, NULL);
            if (service_connected == NULL) {
                return 2;
            }

            HANDLE thread = CreateThread(NULL, 0, service_dispatch, NULL, 0, NULL);
            if (thread == NULL) {
                SetEvent(service_connected);
            } else {
                CloseHandle(thread);
            }
        }

        WaitForSingleObject(service_connected, INFINITE);
        return (int)InterlockedCompareExchange(&service_result, 0, 0);
    }

    if (service_handle == NULL) {
        return 1;
    }

    DWORD state = call == 1 ? SERVICE_RUNNING : call == 2 ? SERVICE_STOP_PENDING : SERVICE_STOPPED;
    return service_report(state, call == 4) ? 0 : 2;
}
