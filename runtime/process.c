// The Sable runtime: processes as Sable.Process sees them.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Starting a program -----------------------------------------------------

// Why this thread's last start failed (platform.h's PROCESS_ERROR_).
static _Thread_local ProcessError process_last_failure;

int64_t sable_process_error(void) {
    return process_last_failure.kind;
}

int64_t sable_process_error_code(void) {
    return process_last_failure.code;
}

// The strings as a NULL-ended list of C strings, the first of them 'first'
// when there is one.
static char **c_strings(const SableString *first, const SableArray *rest) {
    int64_t count = rest == NULL ? 0 : rest->count;
    char **all = malloc((size_t)(count + 2) * sizeof(char *));
    if (all == NULL) {
        sable_trap("out of memory");
    }

    int64_t n = 0;
    if (first != NULL) {
        all[n++] = c_string(first);
    }

    for (int64_t i = 0; i < count; i++) {
        all[n++] = c_string(((SableString **)rest->elements)[i]);
    }

    all[n] = NULL;
    return all;
}

static void free_strings(char **all) {
    for (char **at = all; *at != NULL; at++) {
        free(*at);
    }

    free(all);
}

// ---- A program run to its end -------------------------------------------------

static _Thread_local int64_t process_last_status;

// Plain memory, not a Sable string: the runtime keeps it past the program's
// own objects, and the leak check counts only those.
static _Thread_local char *process_last_errors;
static _Thread_local size_t process_last_errors_length;
static _Thread_local int64_t process_last_signal;

int64_t sable_process_status(void) {
    return process_last_status;
}

// The signal that ended the last program run, or 0.
int64_t sable_process_status_signal(void) {
    return process_last_signal;
}

// Its bytes as they are, text or not, as sable_process_run's are; handed
// over, so that none is kept once it has been asked for.
SableString *sable_process_error_output(void) {
    SableString *result = make_string(process_last_errors == NULL ? "" : process_last_errors, (int64_t)process_last_errors_length);
    free(process_last_errors);
    process_last_errors = NULL;
    process_last_errors_length = 0;
    return result;
}

// Runs the program, found on PATH, to its end: the input written to it and
// its output and errors read as they come, all three at once, so that
// neither side waits on a full pipe. Gives what it wrote to standard
// output, its bytes as they are, which need not be text (Runtime.runRaw);
// how it ended and its errors are kept for the calls above.
SableString *sable_process_run(const SableString *program, const SableArray *arguments, const SableString *input) {
    char **argv = c_strings(program, arguments);
    ProcessSpec spec = { .argv = argv, .stdio = { STDIO_PIPED, STDIO_PIPED, STDIO_PIPED } };
    PlatformProcess child;
    PlatformPipe pipes[3];
    bool started = process_start(&spec, &child, pipes, &process_last_failure);
    free_strings(argv);
    if (!started) {
        io_last_failed = true;
        return make_string("", 0);
    }

    Buffer gathered[3] = { { 0 } };
    int64_t written = 0;
    char *chunk = malloc(65536);
    if (chunk == NULL) {
        sable_trap("out of memory");
    }

    while (pipes[0] != PIPE_NONE || pipes[1] != PIPE_NONE || pipes[2] != PIPE_NONE) {
        bool moved = false;
        if (pipes[0] != PIPE_NONE) {
            int64_t put = written == input->length ? 0 : pipe_write(pipes[0], input->bytes + written, input->length - written);
            if (put > 0) {
                written += put;
                moved = true;
            }

            // Done, or it stopped reading: either way, its input ends.
            if (put == IO_FAILED || written == input->length) {
                pipe_close(pipes[0]);
                pipes[0] = PIPE_NONE;
                moved = true;
            }
        }

        for (int i = 1; i < 3; i++) {
            if (pipes[i] == PIPE_NONE) {
                continue;
            }

            int64_t got = pipe_read(pipes[i], chunk, 65536);
            if (got > 0) {
                buffer_add(&gathered[i], chunk, (size_t)got);
                moved = true;
            } else if (got != IO_WOULD_BLOCK) {
                pipe_close(pipes[i]);
                pipes[i] = PIPE_NONE;
                moved = true;
            }
        }

        if (!moved) {
            pipes_wait(pipes);
        }
    }

    free(chunk);
    process_wait(&child);
    process_reap(&child, true, &process_last_status, &process_last_signal);
    process_let_go(&child);
    free(process_last_errors);
    process_last_errors = gathered[2].bytes;
    process_last_errors_length = gathered[2].length;
    SableString *result = make_string(gathered[1].bytes == NULL ? "" : gathered[1].bytes, (int64_t)gathered[1].length);
    free(gathered[1].bytes);
    io_last_failed = false;
    return result;
}

// ---- Children -----------------------------------------------------------------

// A program started and left running (Sable.Process's Child). The platform
// says when it has ended (process_on_end), or else a thread of its own waits
// for that, and it is reaped there, whether or not the program asks how it
// ended, so that no child stays a zombie. It is signaled and reaped under the
// lock: a signal never goes to an identifier that has been let go, which
// might by then be another process's.
typedef struct ChildProcess {
    PlatformMutex lock;
    PlatformProcess process;
    int64_t references; // the Child's, and that of who hears it end
    bool ended;
    int64_t code, signal;
    int64_t *events; // told once it has ended
    int64_t event_count, event_capacity;
    int64_t pipes[3]; // the sources' handles, or 0
} ChildProcess;

static void child_release(ChildProcess *child) {
    if (__atomic_sub_fetch(&child->references, 1, __ATOMIC_ACQ_REL) == 0) {
        process_let_go(&child->process);
        mutex_destroy(&child->lock);
        free(child->events);
        free(child);
    }
}

// Reaps the child and tells who waits for it; false where it is not over yet.
static bool child_reap(ChildProcess *child) {
    mutex_lock(&child->lock);
    if (!process_reap(&child->process, false, &child->code, &child->signal)) {
        mutex_unlock(&child->lock);
        return false;
    }

    child->ended = true;
    int64_t *events = child->events;
    int64_t count = child->event_count;
    child->events = NULL;
    child->event_count = child->event_capacity = 0;
    mutex_unlock(&child->lock);
    for (int64_t i = 0; i < count; i++) {
        io_event(events[i]);
    }

    free(events);
    child_release(child);
    return true;
}

static void child_reap_soon(void *argument) {
    while (!child_reap(argument)) {
        sable_time_sleep(1000000);
    }
}

// macOS says that a child ends while it still closes its terminal, which
// waits for what it wrote to be read, maybe by who asks after the child: to
// wait for it under its lock, or on the thread that hears of every child,
// might be for ever.
static void child_ended(void *context) {
    if (!child_reap(context) && !thread_start(child_reap_soon, context)) {
        child_reap_soon(context);
    }
}

static void child_main(void *argument) {
    ChildProcess *child = argument;
    process_wait(&child->process);
    child_reap_soon(child);
}

// The program started: its handle, or 0, with sable_process_error saying
// why not, and for a stream's file sable_file_error too. Two bits of 'flags'
// for each stream, what it is (STDIO_); the
// next, whether the environment is the one given rather than this
// program's; and one for each stream (128 for the first) that is a handle
// of this program's (STDIO_HANDLE), its number in 'files'. An empty
// directory is this program's. 1024: in a session of its own (detached);
// 2048: with no window; 4096: 'files' has five more after the streams' —
// its process group, user, user's group, priority and processors (as
// ProcessSpec has them, the group's 0 one of its own), each empty for this
// program's. 8192: three more after those — the account's name it runs as
// (Windows), its password's address, at which are its UTF-8 bytes and a
// NUL, and their count; the bytes are zeroed here once it is started, or
// is not. 16384: the last of 'files' is the terminal it is started in, and a
// stream that is a handle and has no number is that. 32768: the first of
// 'arguments' is no argument but the ProcessSpec's 'raw', of those after it.
// One bit for each stream (65536 for the first) that is a file to append to.
int64_t sable_process_spawn(const SableString *program, const SableArray *arguments, const SableArray *environment, int64_t flags,
    const SableString *directory, const SableArray *files) {
    ProcessSpec spec = { .argv = c_strings(program, arguments) };
    char *raw = NULL;
    if ((flags & 32768) != 0 && spec.argv[1] != NULL) {
        raw = spec.argv[1];
        for (char **at = spec.argv + 1; *at != NULL; at++) {
            at[0] = at[1];
        }
    }

    spec.raw = raw;
    char **variables = (flags & 64) != 0 ? c_strings(NULL, environment) : NULL;
    char *start = directory->length == 0 ? NULL : c_string(directory);
    char **names = c_strings(NULL, files);
    spec.environment = variables;
    spec.directory = start;
    for (int i = 0; i < 3; i++) {
        spec.stdio[i] = (flags & (128 << i)) != 0 ? STDIO_HANDLE : (int)(flags >> (2 * i)) & 3;
        spec.files[i] = names[i];
        spec.appends[i] = (flags & (65536 << i)) != 0;
        spec.handles[i] = spec.stdio[i] == STDIO_HANDLE ? (intptr_t)strtoll(names[i], NULL, 10) : -1;
        if (spec.stdio[i] == STDIO_HANDLE && names[i][0] == '\0') {
            spec.stdio[i] = STDIO_TERMINAL;
        }
    }

    if ((flags & 16384) != 0) {
        spec.has_terminal = true;
        spec.terminal = (intptr_t)strtoll(names[files->count - 1], NULL, 10);
    }

    spec.session = (flags & 1024) != 0;
    spec.no_window = (flags & 2048) != 0;
    if ((flags & 4096) != 0 && files->count >= 8) {
        if (names[3][0] != '\0') {
            int64_t group = strtoll(names[3], NULL, 10);
            spec.group = group == 0 ? PROCESS_GROUP_OWN : group;
        }

        spec.has_user = names[4][0] != '\0';
        spec.user = strtoll(names[4], NULL, 10);
        spec.has_user_group = names[5][0] != '\0';
        spec.user_group = strtoll(names[5], NULL, 10);
        spec.has_priority = names[6][0] != '\0';
        spec.priority = (int)strtol(names[6], NULL, 10);
        spec.processors = names[7][0] != '\0' ? names[7] : NULL;
    }

    char *password = NULL;
    int64_t password_length = 0;
    if ((flags & 8192) != 0 && (flags & 4096) != 0 && files->count >= 11) {
        password = (char *)(intptr_t)strtoll(names[9], NULL, 10);
        password_length = strtoll(names[10], NULL, 10);
        spec.logon_user = names[8];
        spec.logon_password = password;
    }

    ChildProcess *child = calloc(1, sizeof *child);
    if (child == NULL) {
        sable_trap("out of memory");
    }

    PlatformPipe pipes[3];
    bool started = process_start(&spec, &child->process, pipes, &process_last_failure);
    if (password != NULL && password_length > 0) {
        sable_secure_zero(password, password_length);
    }

    free_strings(spec.argv);
    free(raw);
    free_strings(names);
    free(start);
    if (variables != NULL) {
        free_strings(variables);
    }

    if (!started) {
        if (process_last_failure.kind == PROCESS_ERROR_FILE) {
            file_last_error = process_last_failure.file;
        }

        free(child);
        return 0;
    }

    mutex_init(&child->lock);
    child->references = 2;
    for (int i = 0; i < 3; i++) {
        child->pipes[i] = 0;
    }

    bool watched = true;
    for (int i = 0; i < 3; i++) {
        if (pipes[i] == PIPE_NONE) {
            continue;
        }

        if (watched) {
            child->pipes[i] = io_source_open(pipes[i], SOURCE_PIPE, REACTOR_READABLE | REACTOR_WRITABLE);
            watched = child->pipes[i] != 0;
        } else {
            pipe_close(pipes[i]);
        }
    }

    int refused = reactor_refusal;
    if (watched && !process_on_end(&child->process, child_ended, child) && !thread_start(child_main, child)) {
        char *why = NULL;
        refused = thread_start_error(&why);
        free(why);
        watched = false;
    }

    if (!watched) {
        // Nothing to hear of it by: it is ended, as if it never began.
        process_signal(&child->process, 9);
        process_wait(&child->process);
        process_reap(&child->process, true, &child->code, &child->signal);
        process_let_go(&child->process);
        for (int i = 0; i < 3; i++) {
            io_source_close(child->pipes[i]);
        }

        mutex_destroy(&child->lock);
        free(child);
        process_last_failure = (ProcessError){ refused == 0 ? PROCESS_ERROR_UNSUPPORTED : PROCESS_ERROR_OTHER, refused };
        return 0;
    }

    return (int64_t)(intptr_t)child;
}

static ChildProcess *child_of(int64_t handle) {
    return (ChildProcess *)(intptr_t)handle;
}

// This program's end of a stream, as a source's handle: 0 for one not piped.
int64_t sable_process_pipe(int64_t handle, int64_t which) {
    return child_of(handle)->pipes[which];
}

int64_t sable_process_child_id(int64_t handle) {
    return child_of(handle)->process.id;
}

bool sable_process_ended(int64_t handle) {
    ChildProcess *child = child_of(handle);
    mutex_lock(&child->lock);
    bool ended = child->ended;
    mutex_unlock(&child->lock);
    return ended;
}

// How it ended, once it has: its exit code (128 and the signal, for one a
// signal ended), or the signal, or 0.
int64_t sable_process_exit_code(int64_t handle, bool signal) {
    ChildProcess *child = child_of(handle);
    mutex_lock(&child->lock);
    int64_t result = signal ? child->signal : child->code;
    mutex_unlock(&child->lock);
    return result;
}

// An event of its ending, for one task to wait for, and the caller to
// close: 0 when it has ended, -1 where the system has none to give (this
// program may open no more, and the reactor is not open yet).
int64_t sable_process_exit_event(int64_t handle) {
    ChildProcess *child = child_of(handle);
    mutex_lock(&child->lock);
    int64_t event = child->ended ? 0 : io_event_open(false);
    if (event == 0 && !child->ended) {
        event = -1;
    } else if (event != 0) {
        // One closed since names nothing, and its place is free again.
        int64_t n = 0;
        for (int64_t i = 0; i < child->event_count; i++) {
            if (source_of(child->events[i]) != NULL) {
                child->events[n++] = child->events[i];
            }
        }

        child->event_count = n;
        if (child->event_count == child->event_capacity) {
            child->event_capacity = child->event_capacity == 0 ? 4 : child->event_capacity * 2;
            child->events = realloc(child->events, (size_t)child->event_capacity * sizeof(int64_t));
            if (child->events == NULL) {
                sable_trap("out of memory");
            }
        }

        child->events[child->event_count++] = event;
    }

    mutex_unlock(&child->lock);
    return event;
}

// The signal sent, or (-1) it and all it started killed: 0 done, 1 it has
// ended already, 2 this user may not, 3 the signal is not this system's.
int64_t sable_process_signal(int64_t handle, int64_t signal) {
    ChildProcess *child = child_of(handle);
    mutex_lock(&child->lock);
    int64_t result = child->ended ? 1
                     : signal == -1 ? process_kill_tree(&child->process)
                                    : process_signal(&child->process, (int)signal);
    mutex_unlock(&child->lock);
    return result;
}

// The Child let go of: the process runs on, and is reaped all the same.
void sable_process_release(int64_t handle) {
    child_release(child_of(handle));
}

// The process group the child was started in (Command.processGroup, or
// detached) sent the signal: process_signal_group, and what it gives; 3 too
// for a child started in this program's group, which is not signaled. The
// group outlives its first process while any other is in it, so it is sent
// whether or not the child has ended.
int64_t sable_process_signal_group(int64_t handle, int64_t signal) {
    ChildProcess *child = child_of(handle);
    mutex_lock(&child->lock);
    int64_t result = child->process.group == 0 ? 3 : process_signal_group(&child->process, (int)signal);
    mutex_unlock(&child->lock);
    return result;
}

// The file or URL, and the verb, each NUL-ended UTF-8 at the address (the
// verb's 0 for the default), opened by the application the system has for
// them: process_open. PROCESS_ERROR_NONE, or why not, sable_process_error_code
// saying the system's own.
int64_t sable_process_open(int64_t target, int64_t verb) {
    bool opened = process_open((const char *)(intptr_t)target, verb == 0 ? NULL : (const char *)(intptr_t)verb, &process_last_failure);
    return opened ? PROCESS_ERROR_NONE : process_last_failure.kind;
}

// ---- Other processes -----------------------------------------------------------

// Where the records are written, in memory that grows with them.
typedef struct ProcessWriter {
    uint8_t *bytes;
    size_t capacity, length;
} ProcessWriter;

// What this thread listed last, until it takes it.
static _Thread_local ProcessWriter process_listed;

static void process_write(ProcessWriter *writer, const void *bytes, size_t length) {
    if (length > writer->capacity - writer->length) {
        size_t capacity = writer->capacity == 0 ? 4096 : writer->capacity;
        while (length > capacity - writer->length) {
            capacity *= 2;
        }

        uint8_t *grown = realloc(writer->bytes, capacity);
        if (grown == NULL) {
            sable_trap("out of memory");
        }

        writer->bytes = grown;
        writer->capacity = capacity;
    }

    memcpy(writer->bytes + writer->length, bytes, length);
    writer->length += length;
}

// Eight bytes, little-endian whatever the machine.
static void process_write_number(ProcessWriter *writer, int64_t number) {
    uint8_t bytes[8];
    for (int i = 0; i < 8; i++) {
        bytes[i] = (uint8_t)((uint64_t)number >> (8 * i));
    }

    process_write(writer, bytes, 8);
}

// Its length (-1 for none), and its bytes.
static void process_write_text(ProcessWriter *writer, const char *text, size_t length) {
    process_write_number(writer, text == NULL ? -1 : (int64_t)length);
    if (text != NULL) {
        process_write(writer, text, length);
    }
}

static void process_record_write(void *context, const ProcessRecord *record) {
    ProcessWriter *writer = context;
    int64_t numbers[] = { record->id, record->parent, record->started, record->started_nanosecond, record->mark, record->processor,
        record->resident, record->private_bytes, record->threads, record->priority };
    for (size_t i = 0; i < sizeof numbers / sizeof numbers[0]; i++) {
        process_write_number(writer, numbers[i]);
    }

    process_write_text(writer, record->name, record->name == NULL ? 0 : strlen(record->name));
    process_write_text(writer, record->path, record->path == NULL ? 0 : strlen(record->path));
    process_write_text(writer, record->user, record->user == NULL ? 0 : strlen(record->user));
    process_write_text(writer, record->arguments, record->arguments_length);
}

// Each process, or (id >= 0) that one alone, collected as Sable.Process's
// RunningProcess reads them: of each, the numbers of a ProcessRecord, eight
// bytes each, and its name, path, user and arguments, each its length (-1 for
// none) and its bytes. How many bytes all of them take, for this thread to
// take with sable_process_list_take before it lists again; or -1 where the
// system lists none, and below that -1 less the system's error. (A runtime call the compiler knows by name alone takes
// integers, so the library's '@builtin' of it needs no entry in the compiler's
// table.)
int64_t sable_process_list(int64_t id) {
    free(process_listed.bytes);
    process_listed = (ProcessWriter){ 0 };
    int64_t told = processes_list(id, process_record_write, &process_listed);
    if (told < 0) {
        free(process_listed.bytes);
        process_listed = (ProcessWriter){ 0 };
        return told;
    }

    return (int64_t)process_listed.length;
}

// What was listed copied to 'buffer', which has room for it, and let go of.
void sable_process_list_take(int64_t buffer) {
    if (process_listed.length > 0) {
        memcpy((void *)(intptr_t)buffer, process_listed.bytes, process_listed.length);
    }

    free(process_listed.bytes);
    process_listed = (ProcessWriter){ 0 };
}

// The start mark of the process of the identifier: process_mark's answer.
int64_t sable_process_mark(int64_t id) {
    return process_mark(id);
}

// An event of the end of the process of the identifier, for one task to wait
// for, and the caller to close: 0 where the system has none to give.
int64_t sable_process_end(int64_t id) {
    PlatformPipe end = process_end(id);
    return end == PIPE_NONE ? 0 : io_source_open(end, SOURCE_PIPE, 0);
}

// The process of the identifier sent the signal: process_signal_id, and
// what it gives. An identifier of no one process (0 or less: a group, or
// every process) is none, and a number below 1 no signal: 0 would only ask
// whether the process is there, and be said to be sent.
int64_t sable_process_signal_id(int64_t id, int64_t signal) {
    if (signal < 1 || signal > INT32_MAX) {
        return 3;
    }

    return id <= 0 || id > INT32_MAX ? 1 : process_signal_id(id, (int)signal);
}

// ---- Signals -----------------------------------------------------------------

// Who listens for signals (Sable.Process's Signals): each for some, as bits,
// with those that came and were not taken, and an event of one coming. A
// signal is caught while anyone listens for it, and does what it did before
// once no one does.
typedef struct SignalWatch {
    uint64_t wanted, came;
    int64_t event;
    struct SignalWatch *next;
} SignalWatch;

static SpinLock signals_lock;
static SignalWatch *signal_watches;
static bool signals_stopped;

static uint64_t signals_wanted(void) {
    uint64_t wanted = 0;
    for (SignalWatch *watch = signal_watches; watch != NULL; watch = watch->next) {
        wanted |= watch->wanted;
    }

    return wanted;
}

static void signal_arrived(int signal) {
    if (signal < 0 || signal > 63) {
        return;
    }

    spin_lock(&signals_lock);
    for (SignalWatch *watch = signal_watches; watch != NULL && !signals_stopped; watch = watch->next) {
        if (watch->wanted & (1ull << signal)) {
            watch->came |= 1ull << signal;
            io_event(watch->event);
        }
    }

    spin_unlock(&signals_lock);
}

// The program ends: no task is told of a signal from now on.
static void signals_stop(void) {
    spin_lock(&signals_lock);
    signals_stopped = true;
    spin_unlock(&signals_lock);
}

// Listening for the signals, as bits: a handle, or 0 when one cannot be
// caught.
int64_t sable_signal_watch(int64_t wanted) {
    SignalWatch *watch = calloc(1, sizeof *watch);
    if (watch == NULL) {
        sable_trap("out of memory");
    }

    watch->wanted = (uint64_t)wanted;
    watch->event = io_event_open(true);
    spin_lock(&signals_lock);
    uint64_t others = signals_wanted();
    bool caught = watch->event != 0;
    for (int signal = 0; signal < 64 && caught; signal++) {
        if (watch->wanted & (1ull << signal)) {
            caught = signal_catch(signal);
        }
    }

    if (caught) {
        watch->next = signal_watches;
        signal_watches = watch;
    } else {
        for (int signal = 0; signal < 64; signal++) {
            if ((watch->wanted & ~others) & (1ull << signal)) {
                signal_let_go(signal);
            }
        }
    }

    spin_unlock(&signals_lock);
    if (!caught) {
        io_source_close(watch->event);
        free(watch);
        return 0;
    }

    return (int64_t)(intptr_t)watch;
}

// The watch of a handle, looked for among those there are and never read
// before it is found, under the lock: NULL for a handle that is none, or was
// given back.
static SignalWatch *signal_watch_of(int64_t handle) {
    for (SignalWatch *watch = signal_watches; watch != NULL; watch = watch->next) {
        if ((int64_t)(intptr_t)watch == handle) {
            return watch;
        }
    }

    return NULL;
}

// The event of a signal coming, to wait for; 0, which wakes at once, where no
// one listens.
int64_t sable_signal_event(int64_t handle) {
    spin_lock(&signals_lock);
    SignalWatch *watch = signal_watch_of(handle);
    int64_t event = watch == NULL ? 0 : watch->event;
    spin_unlock(&signals_lock);
    return event;
}

// A signal that came, taken, or 0: the next will be told of again.
int64_t sable_signal_take(int64_t handle) {
    int64_t signal = 0;
    spin_lock(&signals_lock);
    SignalWatch *watch = signal_watch_of(handle);
    if (watch == NULL) {
        spin_unlock(&signals_lock);
        sable_trap("a signal is taken of a watch that is none, or has ended");
    }

    if (watch->came != 0) {
        signal = __builtin_ctzll(watch->came);
        watch->came &= watch->came - 1;
    }

    if (watch->came == 0) {
        io_event_reset(watch->event);
    }

    spin_unlock(&signals_lock);
    return signal;
}

// No longer listening: a task waiting wakes. Nothing for one that is none.
void sable_signal_unwatch(int64_t handle) {
    spin_lock(&signals_lock);
    SignalWatch *watch = signal_watch_of(handle);
    if (watch == NULL) {
        spin_unlock(&signals_lock);
        return;
    }

    SignalWatch **at = &signal_watches;
    while (*at != watch) {
        at = &(*at)->next;
    }

    *at = watch->next;
    uint64_t others = signals_wanted();
    for (int signal = 0; signal < 64; signal++) {
        if ((watch->wanted & ~others) & (1ull << signal)) {
            signal_let_go(signal);
        }
    }

    spin_unlock(&signals_lock);
    io_source_close(watch->event);
    free(watch);
}

// False of a number that is no int, and so no signal, rather than the signal
// its low bits are.
bool sable_signal_raise(int64_t signal) {
    return signal == (int)signal && signal_raise((int)signal);
}

// What the compiler asks, which catches the signals to end only to remove
// what it wrote first (compiler/src/Driver/Interrupts.sb).
int64_t sable_signal_ignored(int64_t signal) {
    return signal_ignored((int)signal) ? 1 : 0;
}

void sable_signal_end(int64_t signal) {
    signal_end((int)signal);
}

// ---- This process ---------------------------------------------------------------

#if !defined(_WIN32) && !defined(__wasi__)
// This process is the program at the path from now on, with this one's
// arguments and environment, and so whoever sends it a signal, waits for it or
// ends it does so to that program: what the compiler does where a toolchain is
// pinned (compiler/src/Driver/Toolchains.sb). Returns only where it cannot be.
void sable_process_become(const char *program) {
    char **arguments = calloc((size_t)saved_argc + 2, sizeof *arguments);
    if (arguments == NULL) {
        return;
    }

    arguments[0] = (char *)program;
    for (int i = 1; i < saved_argc; i++) {
        arguments[i] = saved_argv[i];
    }

    parent_hand_on();
    fflush(NULL);
    process_become(program, arguments);
    free(arguments);
}
#endif

// The program ended here, as main returning the status would end it, but
// for what is still alive, which is no leak.
_Noreturn void sable_process_exit(int64_t status) {
    exiting_status = (int)(status & 0xFFFFFFFF);
    __atomic_store_n(&process_exiting, true, __ATOMIC_RELEASE);
    // And so what is given to atexit is run, and on Windows the code of the
    // libraries loaded as each is let go of: as at any program's end.
    exit((int)(status & 0xFFFFFFFF));
}

// And as a trap ends it, with nothing said and nothing done at exit.
_Noreturn void sable_process_abort(void) {
    terminal_restore();
    stop_trapped();
}

SableString *sable_process_current_directory(void) {
    char *path = current_directory();
    if (path == NULL) {
        return make_string("", 0);
    }

    SableString *result = make_cstring(path); // the system's bytes, as FilePath has them
    free(path);
    return result;
}

// The working directory changed; false on failure, which sable_file_error
// tells of.
bool sable_process_change_directory(const SableString *path) {
    char *name = c_string(path);
    bool changed = change_directory(name, file_error_cleared());
    free(name);
    return changed;
}

// What systemd's sd_notify sends: the message as a datagram to the socket
// NOTIFY_SOCKET names (unix_datagram_send, and what it gives).
int64_t sable_process_notify(const SableString *socket, const SableString *message) {
    return unix_datagram_send(socket->bytes, (size_t)socket->length, message->bytes, (size_t)message->length);
}

// A Windows service's part with the Service Control Manager
// (service_control, and what it gives).
int64_t sable_process_service(int64_t call) {
    return service_control((int)call);
}

int64_t sable_process_id(void) {
    return process_id();
}

// The path of this program's executable, so that the program can start
// itself again (the test harness does, a process per test): as the
// platform knows it (executable_path).
SableString *sable_process_executable_path(void) {
    char *path = executable_path(saved_argc, saved_argv);
    if (path == NULL) {
        return make_string("", 0);
    }

    SableString *result = make_cstring(path); // the system's bytes, as FilePath has them
    free(path);
    return result;
}
