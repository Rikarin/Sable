// The Sable runtime: the terminal a program's streams are, as Sable.IO's
// Console sees it, and the pseudoterminals its tests run under.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- The terminal ----------------------------------------------------------

bool sable_terminal_is(int64_t stream) {
    return terminal_is((int)stream);
}

// Whether the stream is a terminal that reads escape sequences, asked to if
// it must be.
bool sable_terminal_styles(int64_t stream) {
    return terminal_styles((int)stream);
}

// The stream's terminal's columns, shifted left by 32, and its rows; 0 where
// there is no saying.
int64_t sable_terminal_size(int64_t stream) {
    int columns, rows;
    return terminal_size((int)stream, &columns, &rows) ? ((int64_t)columns << 32) | rows : 0;
}

// Standard input's terminal's mode: 0 as it was, TERMINAL_RAW or
// TERMINAL_RAW_ALL. The one it had; -1 where it has none to change. One
// caller at a time (Console's lock).
int64_t sable_terminal_mode(int64_t mode) {
    return terminal_mode((int)mode);
}

// What standard output's terminal shows, to be undone as the program ends:
// TERMINAL_ALTERNATE, TERMINAL_NO_CURSOR, and the lines of status on
// standard error's from TERMINAL_STATUS_SHIFT up. Said before it is shown.
void sable_terminal_show(int64_t shown) {
    terminal_show((int)shown);
}

// What is to be undone at a terminal of the program's own files however the
// program ends (Console.restoreAtEnd): platform.h's terminal_note_open and
// the rest. One caller at a time (Console's lock).
int64_t sable_terminal_note_open(int64_t input, int64_t output) {
    return terminal_note_open(input, output);
}

bool sable_terminal_note_write(int64_t note, int64_t ending, int64_t ending_length, int64_t resuming, int64_t resuming_length) {
    return terminal_note_write(note, (const char *)(intptr_t)ending, (size_t)ending_length, (const char *)(intptr_t)resuming, (size_t)resuming_length);
}

bool sable_terminal_note_is(int64_t note) {
    return terminal_note_is(note);
}

// What was written before is shown first.
void sable_terminal_note_close(int64_t note) {
    fflush(stdout);
    terminal_note_close(note);
}

// A byte typed, within so many milliseconds, or however long for less than
// none; or TERMINAL_ENDED, TERMINAL_NOTHING. What was written is shown
// first.
int64_t sable_terminal_read(int64_t milliseconds) {
    fflush(stdout);
    return terminal_read(milliseconds);
}

// ---- Input a task waits for --------------------------------------------------

// A wait for input by a thread of its own, told to the event a task waits on.
// The thread and the handle each hold it; the last to let go frees it.
typedef struct InputWatch {
    SpinLock lock;
    bool stopping; // the handle is let go
    bool lines;    // a line is waited for, else a key
    int holders;
    int64_t milliseconds;
    int64_t source;
    InputWait *wait;
} InputWatch;

static void input_watch_let_go(InputWatch *watch) {
    spin_lock(&watch->lock);
    bool last = --watch->holders == 0;
    spin_unlock(&watch->lock);
    if (last) {
        input_wait_close(watch->wait);
        free(watch);
    }
}

static void input_watch_run(void *argument) {
    InputWatch *watch = argument;
    if (watch->lines) {
        mutex_lock(&standard_input.lock);
        standard_input_gather(watch->wait);
        mutex_unlock(&standard_input.lock);
    } else {
        input_wait(watch->wait, watch->milliseconds);
    }

    // Told under the lock, so that the event is not closed meanwhile.
    spin_lock(&watch->lock);
    if (!watch->stopping) {
        spin_lock(&watches_lock);
        if (!watches_stopped) {
            io_event(watch->source);
        }
        spin_unlock(&watches_lock);
    }

    spin_unlock(&watch->lock);
    input_watch_let_go(watch);
}

// A line, or something typed within so many milliseconds (however long for
// less than none), waited for from now on: a handle, or 0 where no thread can.
int64_t sable_input_watch(bool lines, int64_t milliseconds) {
    fflush(stdout);
    InputWatch *watch = calloc(1, sizeof *watch);
    if (watch == NULL) {
        sable_trap("out of memory");
    }

    watch->lines = lines;
    watch->milliseconds = milliseconds;
    watch->holders = 2;
    watch->wait = input_wait_open();
    watch->source = watch->wait == NULL ? 0 : io_event_open(true);
    if (watch->source == 0 || !thread_start_sized(input_watch_run, watch, 256 * 1024)) {
        if (watch->source != 0) {
            io_source_close(watch->source);
        }

        if (watch->wait != NULL) {
            input_wait_close(watch->wait);
        }

        free(watch);
        return 0;
    }

    return (int64_t)(intptr_t)watch;
}

// What to wait for.
int64_t sable_input_watch_source(int64_t handle) {
    return ((InputWatch *)(intptr_t)handle)->source;
}

// No longer waited for: a task waiting wakes, and the thread stops. What it
// read of a line is kept for the next that is asked for.
void sable_input_watch_close(int64_t handle) {
    InputWatch *watch = (InputWatch *)(intptr_t)handle;
    spin_lock(&watch->lock);
    watch->stopping = true;
    spin_unlock(&watch->lock);
    input_wait_stop(watch->wait);
    io_source_close(watch->source);
    input_watch_let_go(watch);
}

// Whether the next line, or the input's end, can be read without waiting.
// (Not while another reads, which may be waiting.)
bool sable_input_has_line(void) {
    if (!mutex_try_lock(&standard_input.lock)) {
        return false;
    }

    bool there = standard_input_gather(NULL);
    mutex_unlock(&standard_input.lock);
    return there;
}

// Waits on this thread until something may have been typed, within so many
// milliseconds (however long for less than none): false where it was not.
bool sable_input_wait(int64_t milliseconds) {
    fflush(stdout);
    return input_wait(NULL, milliseconds);
}

// What the program's end does, and the program goes on.
void sable_terminal_restore_for_tests(void) {
    terminal_restore();
}

// A program that ends in raw mode, or on the alternate screen, leaves the
// terminal as it found it.
SABLE_AT_EXIT(terminal_at_exit) {
    fflush(stdout);
    terminal_restore();
}

// ---- Pseudoterminals -------------------------------------------------------

// A handle; 0 where the system has none such.
int64_t sable_pty_open(void) {
    return (int64_t)(intptr_t)pty_open();
}

// The file a program's streams are to be, for it to be the program's
// terminal: none, "", for the handle 0.
SableString *sable_pty_name(int64_t pty) {
    return make_ctext(pty == 0 ? "" : pty_name((Pty *)(intptr_t)pty));
}

enum { PTY_CALL_CLOSE, PTY_CALL_READ, PTY_CALL_WRITE, PTY_CALL_RESIZE, PTY_CALL_MODE, PTY_CALL_TERMINAL };

int64_t sable_pty_call(int64_t pty, int64_t call, int64_t argument) {
    Pty *one = (Pty *)(intptr_t)pty;
    // Where there is none, nothing is written to it, and the rest is 0.
    if (one == NULL) {
        return call == PTY_CALL_READ ? TERMINAL_ENDED : 0;
    }

    switch (call) {
    case PTY_CALL_CLOSE:
        pty_close(one);
        return 0;
    case PTY_CALL_READ:
        return pty_read(one, argument);
    case PTY_CALL_WRITE:
        return pty_write(one, (int)argument);
    case PTY_CALL_RESIZE:
        return pty_resize(one, (int)(argument >> 32), (int)(argument & 0x7fffffff));
    case PTY_CALL_TERMINAL:
        return pty_terminal(one);
    default:
        return pty_mode(one);
    }
}

// This program's streams made the terminal's, and it the program's own (its
// Ctrl+C is this program's) if that is asked.
bool sable_pty_attach(const SableString *name, bool controlling) {
    fflush(stdout);
    char *path = c_string(name);
    bool done = pty_attach(path, controlling);
    free(path);
    return done;
}
