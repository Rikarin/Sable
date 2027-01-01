// The Sable runtime's terminal for POSIX systems: what platform.h says of
// terminals. Part of platform_posix.c, which includes it.

// ---- What a stream is ------------------------------------------------------

static bool terminal_is(int stream) {
    return isatty(stream) == 1;
}

// The terminal reads the escape sequences of itself.
static bool terminal_styles(int stream) {
    return terminal_is(stream);
}

static bool terminal_size(int stream, int *columns, int *rows) {
    struct winsize size;
    if (ioctl(stream, TIOCGWINSZ, &size) != 0 || size.ws_col == 0 || size.ws_row == 0) {
        return false;
    }

    *columns = size.ws_col;
    *rows = size.ws_row;
    return true;
}

// ---- Raw mode --------------------------------------------------------------

// What is to be undone however the program ends: the mode standard input's
// terminal had before, and what is shown on standard output's. Written where
// no handler is running on the same thread, and read in them.
static struct termios terminal_before;
static int terminal_mode_now;
static int terminal_shown;
static pid_t terminal_owner;

// The mode put back. That would stop a program in the background (SIGTTOU),
// which is no time for it: what it left behind is undone all the same.
static bool terminal_apply(int terminal, const struct termios *mode) {
    sigset_t output, before;
    sigemptyset(&output);
    sigaddset(&output, SIGTTOU);
    pthread_sigmask(SIG_BLOCK, &output, &before);
    int done;
    // TCSANOW, as waiting for output to drain waits for who reads it.
    while ((done = tcsetattr(terminal, TCSANOW, mode)) != 0 && errno == EINTR) {
    }

    pthread_sigmask(SIG_SETMASK, &before, NULL);
    return done == 0;
}

// The terminal's mode changed, or with none only waited for until the terminal
// is this program's to change: one in the background (started with '&', or
// gone on by 'bg' after Ctrl+Z) is stopped here, as the system stops any that
// changes its terminal, until the shell gives it the foreground, and the
// terminal stays as the shell has it (#2018). False where the system says that
// it never will be: no shell is left to do so.
//
// Only asked, it starts output that nothing stopped, which changes nothing: a
// mode read now and set again would be the shell's by then. The signal must
// stop the program, so it is let through, and does what it does without a
// handler. One the program ignores stops nothing, as the system has it.
static bool terminal_change(int terminal, const struct termios *mode) {
    struct sigaction nothing, own;
    memset(&nothing, 0, sizeof nothing);
    nothing.sa_handler = SIG_DFL;
    bool caught = sigaction(SIGTTOU, NULL, &own) == 0 && own.sa_handler != SIG_DFL && own.sa_handler != SIG_IGN;
    if (caught) {
        sigaction(SIGTTOU, &nothing, NULL);
    }

    sigset_t output, before;
    sigemptyset(&output);
    sigaddset(&output, SIGTTOU);
    pthread_sigmask(SIG_UNBLOCK, &output, &before);
    int done;
    while ((done = mode == NULL ? tcflow(terminal, TCOON) : tcsetattr(terminal, TCSANOW, mode)) != 0 && errno == EINTR) {
    }

    int error = errno;
    pthread_sigmask(SIG_SETMASK, &before, NULL);
    if (caught) {
        sigaction(SIGTTOU, &own, NULL);
    }

    errno = error;
    return done == 0;
}

// Keys as they are typed, shown nowhere; output as it was, a line feed
// still starting the next line.
static struct termios terminal_raw(int mode) {
    struct termios raw = terminal_before;
    raw.c_iflag &= ~(tcflag_t)(BRKINT | PARMRK | ISTRIP | INLCR | IGNCR | ICRNL | IXON);
    raw.c_lflag &= ~(tcflag_t)(ECHO | ECHONL | ICANON | IEXTEN);
    if (mode == TERMINAL_RAW_ALL) {
        raw.c_lflag &= ~(tcflag_t)ISIG;
    }

    raw.c_cc[VMIN] = 1;
    raw.c_cc[VTIME] = 0;
    return raw;
}

static void terminal_put(int terminal, const char *text, size_t left) {
    while (left > 0) {
        ssize_t put = write(terminal, text, left);
        if (put > 0) {
            text += put;
            left -= (size_t)put;
        } else if (errno != EINTR) {
            return;
        }
    }
}

static void terminal_write(const char *text) {
    terminal_put(STDOUT_FILENO, text, strlen(text));
}

// No signal's handler runs between a thing's being taken to be undone and its
// undoing, which it would find done; nor does a background program's write
// stop it.
typedef sigset_t TerminalHeld;

static TerminalHeld terminal_hold(void) {
    sigset_t all, before;
    sigfillset(&all);
    pthread_sigmask(SIG_BLOCK, &all, &before);
    return before;
}

static void terminal_release(TerminalHeld before) {
    int error = errno;
    pthread_sigmask(SIG_SETMASK, &before, NULL);
    errno = error;
}

static void terminal_mode_undo(void) {
    terminal_apply(STDIN_FILENO, &terminal_before);
}

// The terminal of a note: where its bytes are written, a descriptor of its
// own, as the program's may be closed and its number another file's; and the
// mode it had, and had as the program was stopped, where it is to be put back.
typedef struct TerminalPlace {
    int output, input;
    struct termios before, stopped;
} TerminalPlace;

static bool terminal_place_open(TerminalPlace *place, int64_t input, int64_t output) {
    place->input = -1;
    if (isatty((int)output) != 1 || (input >= 0 && tcgetattr((int)input, &place->before) != 0)) {
        return false;
    }

    place->output = fcntl((int)output, F_DUPFD_CLOEXEC, 3);
    if (place->output >= 0 && input >= 0) {
        place->input = fcntl((int)input, F_DUPFD_CLOEXEC, 3);
        place->stopped = place->before;
    }

    if (place->output < 0 || (input >= 0 && place->input < 0)) {
        if (place->output >= 0) {
            close(place->output);
        }

        return false;
    }

    return true;
}

static void terminal_place_undo(TerminalPlace *place, const char *text, size_t length) {
    terminal_put(place->output, text, length);
    if (place->input >= 0) {
        terminal_apply(place->input, &place->before);
    }
}

static void terminal_place_close(TerminalPlace *place) {
    close(place->output);
    if (place->input >= 0) {
        close(place->input);
    }
}

static void terminal_own(void);

#include "terminal_notes.c"

// What a parent of a fork is to undo is not its child's: forgotten there, as
// the child begins to change its terminal itself.
static void terminal_own(void) {
    pid_t own = getpid();
    if (terminal_owner != 0 && terminal_owner != own) {
        __atomic_store_n(&terminal_mode_now, 0, __ATOMIC_SEQ_CST);
        __atomic_store_n(&terminal_shown, 0, __ATOMIC_SEQ_CST);
        __atomic_store_n(&terminal_readers, 0, __ATOMIC_SEQ_CST);
        for (int i = 0; i < TERMINAL_NOTES; i++) {
            if (__atomic_exchange_n(&terminal_notes[i].order, 0, __ATOMIC_SEQ_CST) != 0) {
                terminal_place_close(&terminal_notes[i].place);
            }
        }
    }

    terminal_owner = own;
}

// Undone while the program is stopped, and still noted; and done again after,
// in the order it was. Safe in a signal's handler; nothing in a child forked
// from this program.
static void terminal_stopping(void) {
    __atomic_add_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
    int64_t order = INT64_MAX;
    for (int i; (i = terminal_step(&order, true)) >= 0;) {
        if (i < TERMINAL_NOTES) {
            TerminalNote *note = &terminal_notes[i];
            const TerminalTexts *texts = terminal_texts(note);
            if (note->place.input >= 0) {
                tcgetattr(note->place.input, &note->place.stopped);
            }

            terminal_place_undo(&note->place, texts->bytes[0], texts->length[0]);
        } else if (i == TERMINAL_IS_MODE) {
            terminal_mode_undo();
        } else {
            terminal_write(i == TERMINAL_IS_SCREEN ? "\x1b[?1049l" : "\x1b[?25h");
        }
    }

    __atomic_sub_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
}

// In the background the program is stopped again before each thing, and none
// is done where the terminal is never to be its own.
static void terminal_going_on(void) {
    __atomic_add_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
    int64_t order = 0;
    for (int i; (i = terminal_step(&order, false)) >= 0;) {
        int terminal = i < TERMINAL_NOTES ? terminal_notes[i].place.output : i == TERMINAL_IS_MODE ? STDIN_FILENO : STDOUT_FILENO;
        if (!terminal_change(terminal, NULL)) {
            continue;
        }

        if (i < TERMINAL_NOTES) {
            TerminalNote *note = &terminal_notes[i];
            const TerminalTexts *texts = terminal_texts(note);
            if (note->place.input >= 0) {
                terminal_change(note->place.input, &note->place.stopped);
            }

            terminal_put(note->place.output, texts->bytes[1], texts->length[1]);
        } else if (i == TERMINAL_IS_MODE) {
            struct termios raw = terminal_raw(__atomic_load_n(&terminal_mode_now, __ATOMIC_ACQUIRE));
            terminal_change(STDIN_FILENO, &raw);
        } else {
            terminal_write(i == TERMINAL_IS_SCREEN ? "\x1b[?1049h" : "\x1b[?25l");
        }
    }

    __atomic_sub_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
}

// The lines of status on standard error's terminal erased, as the program
// ends: not as it is stopped, when they stay as they are drawn.
static void terminal_erase_status(int shown) {
    int lines = shown >> TERMINAL_STATUS_SHIFT;
    if (lines <= 0) {
        return;
    }

    char text[32];
    terminal_put(STDERR_FILENO, text, terminal_status_erasing(lines, text));
}

static void terminal_restore(void) {
    if (terminal_owner == getpid()) {
        terminal_undo_all();
    }
}

// The signals that end a program, or stop it, and that a handler can do
// something before: SIGSEGV and SIGBUS are on_fault's.
static const int terminal_signals[] = { SIGHUP, SIGINT, SIGQUIT, SIGILL, SIGTRAP, SIGABRT, SIGFPE, SIGUSR1, SIGUSR2,
                                        SIGALRM, SIGTERM, SIGTSTP, SIGXCPU, SIGXFSZ, SIGVTALRM, SIGPROF, SIGSYS };

// The terminal put back, and then what the signal does without a handler: it
// is sent again, and comes as this returns.
static void on_terminal_signal(int number) {
    int error = errno;
    struct sigaction nothing, own;
    memset(&nothing, 0, sizeof nothing);
    nothing.sa_handler = SIG_DFL;
    if (number != SIGTSTP) {
        terminal_restore();
        sigaction(number, &nothing, NULL);
        raise(number);
        errno = error;
        return;
    }

    // Stopped: it stops here, and goes on from here, with the terminal as
    // the program had it. What was on the alternate screen is the program's
    // to draw again (SIGCONT).
    bool owner = terminal_owner == getpid();
    if (owner) {
        terminal_stopping();
    }

    sigaction(number, &nothing, &own);
    sigset_t stop, before;
    sigemptyset(&stop);
    sigaddset(&stop, number);
    raise(number);
    pthread_sigmask(SIG_UNBLOCK, &stop, &before);
    pthread_sigmask(SIG_SETMASK, &before, NULL);
    sigaction(number, &own, NULL);
    if (owner) {
        terminal_going_on();
    }

    errno = error;
}

// The handler set for each of the signals that has none; one that is ignored
// stays so, and one the program catches (Signals) is the program's. It stays
// set, and does no more than the signal would where there is nothing to
// undo. A default is a default whatever its flags: macOS keeps SA_SIGINFO
// and SA_NODEFER on a handler the exec reset, so a program whose parent
// caught the signal so (LLVM in the compiler) finds them on SIG_DFL.
static void terminal_watch(void) {
    if (__atomic_load_n(&terminal_mode_now, __ATOMIC_ACQUIRE) == 0 && __atomic_load_n(&terminal_shown, __ATOMIC_ACQUIRE) == 0 && !terminal_noted()) {
        return;
    }

    for (size_t i = 0; i < sizeof terminal_signals / sizeof terminal_signals[0]; i++) {
        struct sigaction now;
        if (sigaction(terminal_signals[i], NULL, &now) == 0 && now.sa_handler == SIG_DFL) {
            memset(&now, 0, sizeof now);
            now.sa_handler = on_terminal_signal;
            now.sa_flags = SA_RESTART | SA_ONSTACK;
            sigemptyset(&now.sa_mask);
            sigaction(terminal_signals[i], &now, NULL);
        }
    }
}

static int terminal_mode(int mode) {
    if (!terminal_is(STDIN_FILENO)) {
        return -1;
    }

    int before = __atomic_load_n(&terminal_mode_now, __ATOMIC_ACQUIRE);
    if (before == mode) {
        return before;
    }

    if (mode == 0) {
        bool done = terminal_apply(STDIN_FILENO, &terminal_before);
        __atomic_store_n(&terminal_mode_now, 0, __ATOMIC_RELEASE);
        return done ? before : -1;
    }

    // Before the mode is read, which is the shell's own till then.
    if (!terminal_change(STDIN_FILENO, NULL)) {
        return -1;
    }

    if (before == 0 && tcgetattr(STDIN_FILENO, &terminal_before) != 0) {
        return -1;
    }

    // Noted first: a signal from here on puts back what there was.
    terminal_own();
    if (before == 0) {
        __atomic_store_n(&terminal_mode_order, terminal_next_order(), __ATOMIC_SEQ_CST);
    }

    __atomic_store_n(&terminal_mode_now, mode, __ATOMIC_RELEASE);
    terminal_watch();
    struct termios raw = terminal_raw(mode);
    if (!terminal_change(STDIN_FILENO, &raw)) {
        __atomic_store_n(&terminal_mode_now, before, __ATOMIC_RELEASE);
        return -1;
    }

    return before;
}

static void terminal_show(int shown) {
    terminal_own();
    terminal_order_shown(shown);
    __atomic_store_n(&terminal_shown, shown, __ATOMIC_RELEASE);
    terminal_watch();
}

// ---- Reading keys ----------------------------------------------------------

// A byte of the file within so many milliseconds, or however long for less
// than none.
static int byte_within(int fd, int64_t milliseconds) {
    int64_t until = milliseconds < 0 ? 0 : sable_time_monotonic() + milliseconds * 1000000;
    for (;;) {
        int64_t left = -1;
        if (milliseconds >= 0) {
            left = (until - sable_time_monotonic() + 999999) / 1000000;
            left = left < 0 ? 0 : left > 1000000000 ? 1000000000 : left;
        }

        struct pollfd ready = { .fd = fd, .events = POLLIN };
        int count = poll(&ready, 1, (int)left);
        if (count == 0) {
            if (left == 0) {
                return TERMINAL_NOTHING;
            }

            continue;
        }

        if (count < 0) {
            if (errno == EINTR) {
                continue;
            }

            return TERMINAL_ENDED;
        }

        unsigned char byte;
        ssize_t got = read(fd, &byte, 1);
        if (got == 1) {
            return byte;
        }

        if (got == 0 || (errno != EINTR && errno != EAGAIN)) {
            return TERMINAL_ENDED;
        }
    }
}

static int terminal_read(int64_t milliseconds) {
    return byte_within(STDIN_FILENO, milliseconds);
}

// ---- Waiting for input -------------------------------------------------------

// Stopped by a byte in a pipe of its own.
struct InputWait {
    int stop[2];
    bool stopped;
};

static InputWait *input_wait_open(void) {
    InputWait *wait = calloc(1, sizeof *wait);
    if (wait == NULL) {
        sable_trap("out of memory");
    }

    // (Under the spawn lock, so that no child is started with it.)
    pthread_mutex_lock(&spawn_lock);
    bool made = make_pipe(wait->stop);
    pthread_mutex_unlock(&spawn_lock);
    if (!made) {
        free(wait);
        return NULL;
    }

    return wait;
}

static bool input_wait(InputWait *wait, int64_t milliseconds) {
    int64_t until = milliseconds < 0 ? 0 : sable_time_monotonic() + milliseconds * 1000000;
    for (;;) {
        int64_t left = -1;
        if (milliseconds >= 0) {
            left = (until - sable_time_monotonic() + 999999) / 1000000;
            left = left < 0 ? 0 : left > 1000000000 ? 1000000000 : left;
        }

        struct pollfd ready[2] = { { .fd = STDIN_FILENO, .events = POLLIN }, { .fd = wait == NULL ? -1 : wait->stop[0], .events = POLLIN } };
        int count = poll(ready, 2, (int)left);
        if (count > 0 || (count < 0 && errno != EINTR)) {
            return true;
        }

        if (count == 0 && left == 0) {
            return false;
        }
    }
}

static bool input_wait_begin(InputWait *wait) {
    input_wait(wait, -1);
    return !input_wait_stopped(wait);
}

static void input_wait_end(InputWait *wait) {
    (void)wait;
}

static void input_wait_stop(InputWait *wait) {
    __atomic_store_n(&wait->stopped, true, __ATOMIC_SEQ_CST);
    char byte = 0;
    ssize_t written;
    do {
        written = write(wait->stop[1], &byte, 1);
    } while (written < 0 && errno == EINTR);
}

static bool input_wait_stopped(const InputWait *wait) {
    return __atomic_load_n(&wait->stopped, __ATOMIC_SEQ_CST);
}

static void input_wait_close(InputWait *wait) {
    close(wait->stop[0]);
    close(wait->stop[1]);
    free(wait);
}

static bool input_is_ready(void) {
    return input_wait(NULL, 0);
}

// ---- Pseudoterminals -------------------------------------------------------

// The program's side is kept open too, so that what another program wrote to
// it is there to read once that has ended, and its mode to ask.
struct Pty {
    int own, programs;
    char name[256];
};

static Pty *pty_open(void) {
    Pty *pty = calloc(1, sizeof *pty);
    if (pty == NULL) {
        return NULL;
    }

    pty->programs = -1;
    // Under the spawn lock, so that no child is started with them open, and
    // ptsname's buffer is the one caller's.
    pthread_mutex_lock(&spawn_lock);
    pty->own = posix_openpt(O_RDWR | O_NOCTTY);
    if (pty->own >= 0) {
        fcntl(pty->own, F_SETFD, FD_CLOEXEC);
        const char *name = grantpt(pty->own) == 0 && unlockpt(pty->own) == 0 ? ptsname(pty->own) : NULL;
        if (name != NULL && strlen(name) < sizeof pty->name) {
            strcpy(pty->name, name);
            pty->programs = open(name, O_RDWR | O_NOCTTY | O_CLOEXEC);
        }
    }

    pthread_mutex_unlock(&spawn_lock);
    if (pty->programs >= 0) {
        return pty;
    }

    if (pty->own >= 0) {
        close(pty->own);
    }

    free(pty);
    return NULL;
}

static const char *pty_name(const Pty *pty) {
    return pty->name;
}

static void pty_close(Pty *pty) {
    close(pty->programs);
    close(pty->own);
    free(pty);
}

static int pty_read(Pty *pty, int64_t milliseconds) {
    return byte_within(pty->own, milliseconds);
}

static bool pty_write(Pty *pty, int byte) {
    unsigned char one = (unsigned char)byte;
    ssize_t put;
    while ((put = write(pty->own, &one, 1)) < 0 && errno == EINTR) {
    }

    return put == 1;
}

static bool pty_resize(Pty *pty, int columns, int rows) {
    struct winsize size = { .ws_row = (unsigned short)rows, .ws_col = (unsigned short)columns };
    return ioctl(pty->own, TIOCSWINSZ, &size) == 0;
}

static int pty_mode(const Pty *pty) {
    struct termios mode;
    if (tcgetattr(pty->programs, &mode) != 0 && tcgetattr(pty->own, &mode) != 0) {
        return -1;
    }

    return (mode.c_lflag & ICANON ? PTY_LINES : 0) | (mode.c_lflag & ECHO ? PTY_ECHO : 0) | (mode.c_lflag & ISIG ? PTY_SIGNALS : 0);
}

static intptr_t pty_terminal(const Pty *pty) {
    return pty->programs;
}

// Not the terminal's own, the program is put in a process group of its own,
// as a shell puts a job: a group whose parent is in another of the same
// session is not orphaned, and is stopped by SIGTSTP, as at a terminal.
static bool pty_attach(const char *name, bool controlling) {
    if (controlling ? setsid() < 0 : setpgid(0, 0) != 0) {
        return false;
    }

    int terminal = open(name, O_RDWR | O_NOCTTY | O_CLOEXEC);
    if (terminal < 0) {
        return false;
    }

    bool done = !controlling || ioctl(terminal, TIOCSCTTY, 0) == 0;
    for (int i = 0; i < 3 && done; i++) {
        done = dup2(terminal, i) == i;
    }

    if (terminal > 2) {
        close(terminal);
    }

    return done;
}
