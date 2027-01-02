// The Sable runtime's processes and signals for POSIX systems: what
// platform.h says, under "Processes". Part of platform_posix.c.

#if defined(__APPLE__)
#if !SABLE_IOS
#include <libproc.h>
#ifndef SZOMB
#define SZOMB 5 // sys/proc.h's: ended, and not yet reaped
#endif
#ifndef SSTOP
#define SSTOP 4 // stopped by a signal
#endif
#endif
#else
#include <sys/syscall.h>
#endif

// How a program is started: by posix_spawn on macOS, which takes every
// descriptor the child is not to have from it, whoever opened it
// (POSIX_SPAWN_CLOEXEC_DEFAULT); by fork and exec elsewhere, which says why
// an exec failed on every libc and under emulation. (-DPROCESS_FORK=1 has
// macOS fork too, which is how that path is tried off Linux.) macOS forks
// as well for what posix_spawn cannot do: a session or process group, a
// user, a priority (PROCESS_CAN_FORK).
#ifndef PROCESS_FORK
#if defined(__APPLE__)
#define PROCESS_FORK 0
#else
#define PROCESS_FORK 1
#endif
#endif

#if PROCESS_FORK || (defined(__APPLE__) && !SABLE_IOS)
#define PROCESS_CAN_FORK 1
#else
#define PROCESS_CAN_FORK 0
#endif

// ---- Pipes -----------------------------------------------------------------

// Held from a pipe's making until it is closed on exec, and across a fork:
// where a pipe cannot be made closed on exec, no child the runtime starts
// meanwhile inherits it.
static pthread_mutex_t spawn_lock = PTHREAD_MUTEX_INITIALIZER;

// A pipe, both ends closed on exec, under the spawn lock.
static bool make_pipe(int ends[2]) {
#if defined(__linux__)
    return pipe2(ends, O_CLOEXEC) == 0;
#else
    if (pipe(ends) != 0) {
        return false;
    }

    fcntl(ends[0], F_SETFD, FD_CLOEXEC);
    fcntl(ends[1], F_SETFD, FD_CLOEXEC);
    return true;
#endif
}

static bool make_nonblocking(int fd) {
    int flags = fcntl(fd, F_GETFL, 0);
#ifdef F_SETNOSIGPIPE
    fcntl(fd, F_SETNOSIGPIPE, 1);
#endif
    return flags >= 0 && fcntl(fd, F_SETFL, flags | O_NONBLOCK) == 0;
}

// Why a read or a write failed, kept for the caller to be told. A terminal
// or a serial port whose other end has gone fails with EIO, and one that was
// pulled out with ENXIO or ENODEV.
static int pipe_fail(void) {
    return errno == EIO || errno == ENXIO || errno == ENODEV ? socket_fail_as(NET_ERROR_DISCONNECTED) : socket_fail();
}

static int64_t pipe_read(PlatformPipe pipe, void *bytes, int64_t size) {
    for (;;) {
        ssize_t got = read((int)pipe, bytes, (size_t)size);
        if (got >= 0) {
            return got;
        }

        if (errno != EINTR) {
            return errno == EAGAIN || errno == EWOULDBLOCK ? IO_WOULD_BLOCK : pipe_fail();
        }
    }
}

static int64_t write_retrying(int fd, const void *bytes, int64_t size) {
    for (;;) {
        ssize_t put = write(fd, bytes, (size_t)size);
        if (put >= 0) {
            return put;
        }

        if (errno != EINTR) {
            return errno == EAGAIN || errno == EWOULDBLOCK ? IO_WOULD_BLOCK : pipe_fail();
        }
    }
}

// A write to a pipe no one reads raises SIGPIPE, which would end the
// program. macOS is told not to for the descriptor (F_SETNOSIGPIPE); Linux
// has no such thing for a pipe, so the signal is blocked on this thread for
// the write, and one it raised — sent to the thread — is taken before it
// is let through again. The process's own handling of it is left alone.
static int64_t pipe_write(PlatformPipe pipe, const void *bytes, int64_t size) {
#ifdef F_SETNOSIGPIPE
    return write_retrying((int)pipe, bytes, size);
#else
    sigset_t broken, before, pending;
    sigemptyset(&broken);
    sigaddset(&broken, SIGPIPE);
    sigpending(&pending);
    bool was_pending = sigismember(&pending, SIGPIPE) == 1;
    pthread_sigmask(SIG_BLOCK, &broken, &before);
    int64_t put = write_retrying((int)pipe, bytes, size);
    int error = errno;
    if (put == IO_FAILED && error == EPIPE && !was_pending) {
        struct timespec none = { 0, 0 };
        while (sigtimedwait(&broken, NULL, &none) < 0 && errno == EINTR) {
        }
    }

    pthread_sigmask(SIG_SETMASK, &before, NULL);
    errno = error;
    return put;
#endif
}

static void pipe_close(PlatformPipe pipe) {
    close((int)pipe);
}

static bool pipe_watch(PlatformPipe pipe, void *key) {
    if (reactor_add(pipe, key)) {
        return true;
    }

#if defined(__APPLE__)
    // A kqueue (process_end's) is only ever readable, and refuses to be
    // watched for writing.
    struct kevent reading;
    EV_SET(&reading, (uintptr_t)pipe, EVFILT_READ, EV_ADD | EV_CLEAR, 0, 0, key);
    if (kevent(reactor_fd, &reading, 1, NULL, 0, NULL) == 0) {
        return true;
    }

    reactor_refusal = errno == EINVAL ? 0 : errno;
#endif
    return false;
}

static void pipe_unwatch(PlatformPipe pipe) {
    reactor_remove(pipe);
}

static void pipes_wait(const PlatformPipe pipes[3]) {
    struct pollfd watched[3];
    nfds_t n = 0;
    for (int i = 0; i < 3; i++) {
        if (pipes[i] != PIPE_NONE) {
            watched[n++] = (struct pollfd){ (int)pipes[i], i == 0 ? POLLOUT : POLLIN, 0 };
        }
    }

    // Interrupted, or failed: the pipes say which, as they are tried again.
    poll(watched, n, -1);
}

// ---- Starting a program ------------------------------------------------------

// The program's path: the name itself when it holds a '/', else the first
// executable of that name on PATH; NULL when there is none. Looked up here
// rather than left to posix_spawnp, which does not report a failed exec
// everywhere (under emulation, the child just exits 127).
static char *find_program(const char *name) {
    if (strchr(name, '/') != NULL) {
        return access(name, X_OK) == 0 ? copy_text(name) : NULL;
    }

    const char *path = getenv("PATH");
    if (path == NULL || *name == '\0') {
        return NULL;
    }

    size_t name_length = strlen(name);
    while (*path != '\0') {
        const char *end = strchr(path, ':');
        size_t length = end == NULL ? strlen(path) : (size_t)(end - path);
        char *candidate = malloc(length + name_length + 2);
        if (candidate == NULL) {
            sable_trap("out of memory");
        }

        if (length == 0) {
            memcpy(candidate, ".", 1);
            length = 1;
        } else {
            memcpy(candidate, path, length);
        }

        candidate[length] = '/';
        memcpy(candidate + length + 1, name, name_length + 1);
        struct stat info;
        if (access(candidate, X_OK) == 0 && stat(candidate, &info) == 0 && S_ISREG(info.st_mode)) {
            return candidate;
        }

        free(candidate);
        if (end == NULL) {
            break;
        }

        path = end + 1;
    }

    return NULL;
}

// The path as it is from this program's directory, wherever the child
// starts: what was found is what runs.
static char *absolute_path(char *path) {
    if (path[0] == '/') {
        return path;
    }

    char *directory = current_directory();
    if (directory == NULL) {
        return path;
    }

    size_t length = strlen(directory) + strlen(path) + 2;
    char *absolute = malloc(length);
    if (absolute == NULL) {
        sable_trap("out of memory");
    }

    snprintf(absolute, length, "%s/%s", directory, path);
    free(directory);
    free(path);
    return absolute;
}

static bool process_failed(ProcessError *error, int kind, int64_t code) {
    error->kind = kind;
    error->code = code;
    return false;
}

// Why an exec failed. The program was there a moment ago, so one not found
// now is a script whose interpreter is not.
static int exec_error(int code) {
    switch (code) {
    case EACCES:
    case EPERM:
        return PROCESS_ERROR_PERMISSION;
    case ENOENT:
    case ENOEXEC:
#ifdef EBADARCH
    case EBADARCH:
    case EBADEXEC:
#endif
        return PROCESS_ERROR_NOT_EXECUTABLE;
    default:
        return PROCESS_ERROR_OTHER;
    }
}

// The descriptor, or a copy of it, clear of the child's 0, 1 and 2, which
// the streams are put over one by one; -1 if it was.
static int clear_of_streams(int fd) {
    if (fd < 0 || fd > 2) {
        return fd;
    }

    int moved = fcntl(fd, F_DUPFD_CLOEXEC, 3);
    close(fd);
    return moved;
}

static void close_all(int *fds, int count) {
    for (int i = 0; i < count; i++) {
        if (fds[i] >= 0) {
            close(fds[i]);
            fds[i] = -1;
        }
    }
}

// Whether the program is to run as another user than this one's, whose groups
// are then not its: a Linux program may have the right to with no user 0 about
// it, by CAP_SETUID (#6324). Root's groups are left by whatever it starts as a
// user it names, itself too.
static bool as_another_user(const ProcessSpec *spec) {
    return spec->has_user && (geteuid() == 0 || (spec->user != (int64_t)getuid() && spec->user != (int64_t)geteuid()));
}

// What a program that is about to be another one leaves of its own: called
// between a fork and an exec too, and so with calls alone that are safe there.
static void forget_signals(void) {
    // This program's handlers are not the new one's, and are not to run
    // here: signals are blocked until they are all gone. A signal it
    // ignores stays ignored, as nohup has it, but for SIGPIPE, which a
    // program counts on. A default with flags left on it is made plain:
    // macOS keeps SA_SIGINFO and SA_NODEFER on a handler an exec reset, and
    // hands them on through the next.
    for (int number = 1; number < NSIG; number++) {
        struct sigaction action;
        if (sigaction(number, NULL, &action) == 0 && (action.sa_handler != SIG_DFL || action.sa_flags != 0)
            && (action.sa_handler != SIG_IGN || number == SIGPIPE)) {
            memset(&action, 0, sizeof action);
            action.sa_handler = SIG_DFL;
            sigaction(number, &action, NULL);
        }
    }

    sigset_t none;
    sigemptyset(&none);
    sigprocmask(SIG_SETMASK, &none, NULL);
}

static void close_rest_on_exec(void) {
    // Whatever else is open, the runtime's or not: 5.11's close_range,
    // where the kernel has it, marks it all closed on exec.
#if defined(__linux__)
#ifndef SYS_close_range
#define SYS_close_range 436
#endif
#if defined(__ANDROID__)
    if (!android_has_level(34)) {
        return;
    }
#endif
    syscall(SYS_close_range, 3u, ~0u, 4u /* CLOSE_RANGE_CLOEXEC */);
#elif defined(__APPLE__)
    // macOS has no close_range: each that may be open marked, one by one,
    // as far as a program may open them by default.
    int last = getdtablesize();
    for (int fd = 3; fd < (last < 65536 ? last : 65536); fd++) {
        fcntl(fd, F_SETFD, FD_CLOEXEC);
    }
#endif
}

#if PROCESS_CAN_FORK
// Where the child stopped — its exec, its directory, or becoming what it was
// asked to be — and why, for the parent.
enum { START_AT_EXEC = 0, START_AT_DIRECTORY = 1, START_AT_SETUP = 2, START_AT_TERMINAL = 3 };

typedef struct StartFailure {
    int at;
    int code;
} StartFailure;

// A user's and a group's ids, and a process's groups, set by the system
// call itself on Linux: glibc's functions have every thread of the program
// set them too, and a vfork child is no program of its own until its exec.
#if defined(__ANDROID__)
// An app is ended for these calls, which its system would refuse it anyway:
// none is made by a program that is not user 0 but to stay what it is.
static long child_identity(long call, long first, long second, bool same) {
    if (geteuid() == 0) {
        return syscall(call, first, second);
    }

    errno = EPERM;
    return same ? 0 : -1;
}

#define child_setgid(id) child_identity(SYS_setgid, (long)(id), 0, (id) == getgid() && (id) == getegid())
#define child_setuid(id) child_identity(SYS_setuid, (long)(id), 0, (id) == getuid() && (id) == geteuid())
#define child_only_group(group) ((void)(group), child_identity(SYS_setgroups, 0, 0, false))
#elif defined(__linux__)
#define child_setgid(id) syscall(SYS_setgid, (long)(id))
#define child_setuid(id) syscall(SYS_setuid, (long)(id))
#define child_only_group(group) ((void)(group), syscall(SYS_setgroups, 0L, (long)0))
#else
#define child_setgid(id) setgid(id)
#define child_setuid(id) setuid(id)
// The first of a process's groups is its effective group on macOS, which
// none at all would make root's.
#define child_only_group(group) setgroups(1, &(gid_t){ group })
#endif

// What the child does, every call safe after a fork of a program with many
// threads: no memory made, no lock taken. 'failed' is closed by the exec,
// which is how the parent hears it was done. 'processors' is Linux's
// cpu_set_t of those it may run on, or NULL.
__attribute__((noinline)) _Noreturn static void child_start(const ProcessSpec *spec, const char *program, char **environment, const int streams[3],
    const void *processors, int failed) {
    StartFailure failure = { START_AT_SETUP, 0 };
    forget_signals();

    // Its session or group, and its priority and processors, while it is
    // still this program's user, who may have more of them than it will.
    if (spec->session || spec->has_terminal ? setsid() < 0 : spec->group != 0 && setpgid(0, spec->group == PROCESS_GROUP_OWN ? 0 : (pid_t)spec->group) != 0) {
        goto stopped;
    }

    // The session's terminal, which signals it: before anything of it could
    // open another.
    if (spec->has_terminal && ioctl((int)spec->terminal, TIOCSCTTY, 0) != 0) {
        failure.at = START_AT_TERMINAL;
        goto stopped;
    }

    if (spec->has_priority) {
        // Sable.Concurrency's ThreadPriority's nice values, Lowest to Highest.
        static const int nice_values[] = { 19, 10, 0, -5, -10 };
        if (setpriority(PRIO_PROCESS, 0, nice_values[spec->priority + 2]) != 0) {
            goto stopped;
        }
    }

#if defined(__linux__)
    if (processors != NULL && sched_setaffinity(0, sizeof(cpu_set_t), processors) != 0) {
        goto stopped;
    }
#else
    (void)processors;
#endif

    // Its groups, then its user: once that is another, nothing else may be
    // changed. This program's other groups are not given to another user.
    bool another = as_another_user(spec);
    if (another && child_only_group(spec->has_user_group ? (gid_t)spec->user_group : getegid()) != 0) {
        goto stopped;
    }

    if (spec->has_user_group && child_setgid((gid_t)spec->user_group) != 0) {
        goto stopped;
    }

    if (spec->has_user && child_setuid((uid_t)spec->user) != 0) {
        goto stopped;
    }

#if defined(__linux__)
    // Nor its ambient capabilities, which the system takes away from what
    // was user 0 alone, and an exec keeps. (Before 4.3 there are none.)
    if (another && prctl(PR_CAP_AMBIENT, PR_CAP_AMBIENT_CLEAR_ALL, 0, 0, 0) != 0 && errno != EINVAL) {
        goto stopped;
    }
#endif

    failure.at = START_AT_EXEC;
    for (int i = 0; i < 3; i++) {
        if (streams[i] >= 0) {
            while (dup2(streams[i], i) < 0) {
                if (errno != EINTR) {
                    goto stopped;
                }
            }
        }
    }

    close_rest_on_exec();

    if (spec->directory != NULL && chdir(spec->directory) != 0) {
        failure.at = START_AT_DIRECTORY;
        goto stopped;
    }

    execve(program, spec->argv, environment);

stopped:
    failure.code = errno;
    const char *at = (const char *)&failure;
    for (size_t left = sizeof failure; left > 0;) {
        ssize_t put = write(failed, at, left);
        if (put > 0) {
            at += put;
            left -= (size_t)put;
        } else if (errno != EINTR) {
            break;
        }
    }

    _exit(127);
}

// On Linux the child runs in this program's memory, this thread waiting, until
// its exec: no page table is copied, nor page written to copied after. What
// it does until then is what may be: it writes to its own frames alone, with
// signals blocked until no handler of this program's is left, its signal
// actions and its directory being its own. (A macro, as a function may not
// return from a vfork.)
#if defined(__linux__)
#define fork_to_exec vfork
#else
#define fork_to_exec fork
#endif

// Under the spawn lock: the child forked, and its exec waited for.
static bool fork_child(const ProcessSpec *spec, const char *program, char **environment, const int streams[3], const void *processors, pid_t *pid,
    ProcessError *error) {
    int failed[2];
    if (!make_pipe(failed)) {
        return process_failed(error, PROCESS_ERROR_OTHER, errno);
    }

    failed[1] = clear_of_streams(failed[1]);
    sigset_t all, before;
    sigfillset(&all);
    pthread_sigmask(SIG_SETMASK, &all, &before);
    pid_t child = failed[1] < 0 ? -1 : fork_to_exec();
    if (child == 0) {
        child_start(spec, program, environment, streams, processors, failed[1]);
    }

    int code = errno;
    pthread_sigmask(SIG_SETMASK, &before, NULL);
    if (failed[1] >= 0) {
        close(failed[1]);
    }

    if (child < 0) {
        close(failed[0]);
        return process_failed(error, PROCESS_ERROR_OTHER, code);
    }

    StartFailure failure = { 0, 0 };
    size_t got = 0;
    while (got < sizeof failure) {
        ssize_t n = read(failed[0], (char *)&failure + got, sizeof failure - got);
        if (n > 0) {
            got += (size_t)n;
        } else if (n == 0 || errno != EINTR) {
            break;
        }
    }

    close(failed[0]);
    if (got < sizeof failure) {
        *pid = child;
        return true;
    }

    while (waitpid(child, NULL, 0) < 0 && errno == EINTR) {
    }

    switch (failure.at) {
    case START_AT_DIRECTORY:
        return process_failed(error, PROCESS_ERROR_DIRECTORY, failure.code);
    case START_AT_TERMINAL:
        return process_failed(error, PROCESS_ERROR_TERMINAL, failure.code);
    case START_AT_SETUP:
        // Its user, group or priority refused: this user may not give them.
        return process_failed(error, failure.code == EPERM || failure.code == EACCES ? PROCESS_ERROR_PERMISSION : PROCESS_ERROR_OTHER, failure.code);
    default:
        return process_failed(error, exec_error(failure.code), failure.code);
    }
}
#endif

#if !PROCESS_FORK
// Under the spawn lock: the child started, or why it could not be.
static bool spawn_child(const ProcessSpec *spec, const char *program, char **environment, const int streams[3], pid_t *pid, ProcessError *error) {
    // posix_spawn gives one error for a directory it cannot start in and a
    // program it cannot run: which it was, asked first.
    if (spec->directory != NULL && (!is_directory(spec->directory) || access(spec->directory, X_OK) != 0)) {
        return process_failed(error, PROCESS_ERROR_DIRECTORY, errno);
    }

    posix_spawn_file_actions_t actions;
    posix_spawnattr_t attributes;
    posix_spawn_file_actions_init(&actions);
    posix_spawnattr_init(&attributes);
    for (int i = 0; i < 3; i++) {
        if (streams[i] >= 0) {
            posix_spawn_file_actions_adddup2(&actions, streams[i], i);
        } else if (fcntl(i, F_GETFD) >= 0) {
            posix_spawn_file_actions_addinherit_np(&actions, i);
        }
    }

    if (spec->directory != NULL) {
#if !SABLE_IOS
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
        posix_spawn_file_actions_addchdir_np(&actions, spec->directory);
#pragma clang diagnostic pop
#endif
    }

    // No signal blocked, and every one the default but those this program
    // ignores, which stay ignored, as nohup has it; SIGPIPE's the default,
    // which a program counts on. The exec alone would reset what this
    // program handles, but keep SA_SIGINFO and SA_NODEFER on it, as on a
    // default left so by this program's own exec: a program that finds
    // them takes the signal for caught.
    sigset_t none, defaults;
    sigemptyset(&none);
    sigemptyset(&defaults);
    for (int number = 1; number < NSIG; number++) {
        struct sigaction action;
        if (number != SIGKILL && number != SIGSTOP && sigaction(number, NULL, &action) == 0 && (action.sa_handler != SIG_IGN || number == SIGPIPE)) {
            sigaddset(&defaults, number);
        }
    }

    posix_spawnattr_setsigmask(&attributes, &none);
    posix_spawnattr_setsigdefault(&attributes, &defaults);
    posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETSIGMASK | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_CLOEXEC_DEFAULT);
    int code;
    do {
        code = posix_spawn(pid, program, &actions, &attributes, spec->argv, environment);
    } while (code == EINTR);
    posix_spawnattr_destroy(&attributes);
    posix_spawn_file_actions_destroy(&actions);
    return code == 0 || process_failed(error, exec_error(code), code);
}
#endif

// Under the spawn lock: the child started, or why it could not be.
static bool start_child(const ProcessSpec *spec, const char *program, char **environment, const int streams[3], const void *processors, pid_t *pid,
    ProcessError *error) {
#if PROCESS_FORK
    return fork_child(spec, program, environment, streams, processors, pid, error);
#else
#if PROCESS_CAN_FORK
    // What posix_spawn cannot give it, a fork can.
    if (spec->session || spec->has_terminal || spec->group != 0 || spec->has_user || spec->has_user_group || spec->has_priority) {
        return fork_child(spec, program, environment, streams, processors, pid, error);
    }
#endif
    (void)processors;
    return spawn_child(spec, program, environment, streams, pid, error);
#endif
}

#if defined(__linux__)
// The processors' ids, with ',' between, as a set, without those past any a
// set can have; false for an id that is no number.
static bool processor_set(const char *ids, cpu_set_t *set) {
    CPU_ZERO(set);
    while (*ids != '\0') {
        char *end;
        long id = strtol(ids, &end, 10);
        if (end == ids || id < 0 || (*end != ',' && *end != '\0')) {
            return false;
        }

        if (id < CPU_SETSIZE) {
            CPU_SET((int)id, set);
        }

        ids = *end == ',' ? end + 1 : end;
    }

    return true;
}
#endif

// A child's stream that could not be opened, errno saying why.
static bool stream_refused(ProcessError *error, int which) {
    file_failed(&error->file);
    return process_failed(error, PROCESS_ERROR_FILE, which);
}

// A child's stream opened: nothing, a file, or its end of a pipe, whose
// other is put in 'pipe'. The stream is -1 for one inherited; false when it
// cannot be opened.
static bool open_stream(const ProcessSpec *spec, int which, int *stream, PlatformPipe *pipe, ProcessError *error) {
    switch (spec->stdio[which]) {
    case STDIO_INHERIT:
        return true;
    case STDIO_NULL:
    case STDIO_FILE: {
        bool null = spec->stdio[which] == STDIO_NULL;
        int mode = null ? FILE_READ | FILE_WRITE : which == 0 ? FILE_READ : spec->appends[which] ? FILE_APPEND | FILE_CREATE : FILE_WRITE | FILE_CREATE | FILE_TRUNCATE;
        int file = file_open(null ? "/dev/null" : spec->files[which], mode, 0666, &error->file);
        if (file < 0) {
            return process_failed(error, PROCESS_ERROR_FILE, which);
        }

        *stream = clear_of_streams(file);
        return *stream >= 0 || stream_refused(error, which);
    }
    case STDIO_TERMINAL:
        *stream = fcntl((int)spec->terminal, F_DUPFD_CLOEXEC, 3);
        return *stream >= 0 || process_failed(error, PROCESS_ERROR_TERMINAL, errno);
    case STDIO_HANDLE:
        // A copy, closed after as the others are: the handle stays this program's.
        *stream = fcntl((int)spec->handles[which], F_DUPFD_CLOEXEC, 3);
        return *stream >= 0 || stream_refused(error, which);
    default: {
        int ends[2];
        if (!make_pipe(ends)) {
            return process_failed(error, PROCESS_ERROR_OTHER, errno);
        }

        int own = which == 0 ? ends[1] : ends[0];
        *stream = clear_of_streams(which == 0 ? ends[0] : ends[1]);
        *pipe = own;
        // Each end has its own flags: the child's still blocks.
        return (*stream >= 0 && make_nonblocking(own)) || process_failed(error, PROCESS_ERROR_OTHER, errno);
    }
    }
}

// The group the user database has for the user; false where it has no such
// user.
static bool user_group(uid_t user, gid_t *group) {
    Account account = user_account(user);
    bool known = account.name != NULL;
    if (known) {
        *group = account.group;
    }

    free(account.name);
    free(account.home);
    return known;
}

// This process is the program from now on, with the arguments; returns only
// where it cannot be.
static void process_become(const char *program, char **arguments) {
    pthread_mutex_lock(&spawn_lock);
    forget_signals();
    close_rest_on_exec();
    execv(program, arguments);
    pthread_mutex_unlock(&spawn_lock);
}

static bool process_start(const ProcessSpec *asked, PlatformProcess *process, PlatformPipe pipes[3], ProcessError *error) {
    error->kind = PROCESS_ERROR_NONE;
    error->code = 0;
    pipes[0] = pipes[1] = pipes[2] = PIPE_NONE;
    ProcessSpec full = *asked;
    const ProcessSpec *spec = &full;
    // A user is another's here by privilege (its uid), not by a password.
    if (spec->logon_user != NULL) {
        return process_failed(error, PROCESS_ERROR_UNSUPPORTED, 0);
    }

#if SABLE_IOS
    // An iOS app starts no other program: its sandbox lets no fork or
    // spawn through, as WASI has none.
    return process_failed(error, PROCESS_ERROR_UNSUPPORTED, 0);
#endif
    const void *processors = NULL;
#if defined(__linux__)
    cpu_set_t allowed;
    if (spec->processors != NULL) {
        if (!processor_set(spec->processors, &allowed)) {
            return process_failed(error, PROCESS_ERROR_OTHER, EINVAL);
        }

        processors = &allowed;
    }
#else
    // macOS binds no process to processors.
    if (spec->processors != NULL) {
        return process_failed(error, PROCESS_ERROR_UNSUPPORTED, 0);
    }
#endif

    // Another user, and no word of a group: this program's own would be
    // left to it, so it has the one the user database gives that user.
    if (as_another_user(spec) && !spec->has_user_group && spec->user != (int64_t)geteuid()) {
        gid_t group;
        if (!user_group((uid_t)spec->user, &group)) {
            return process_failed(error, PROCESS_ERROR_NO_USER, spec->user);
        }

        full.has_user_group = true;
        full.user_group = (int64_t)group;
    }

    char *program = find_program(spec->argv[0]);
    if (program == NULL) {
        bool there = strchr(spec->argv[0], '/') != NULL && file_exists(spec->argv[0]);
        return process_failed(error, there ? PROCESS_ERROR_PERMISSION : PROCESS_ERROR_NOT_FOUND, there ? EACCES : ENOENT);
    }

    program = absolute_path(program);

    // With SIGCHLD ignored, the system reaps children itself: how they
    // ended is never known, and their identifiers may be another's by the
    // time they are signaled.
    struct sigaction child_ended;
    if (sigaction(SIGCHLD, NULL, &child_ended) == 0 && (child_ended.sa_handler == SIG_IGN || (child_ended.sa_flags & SA_NOCLDWAIT))) {
        memset(&child_ended, 0, sizeof child_ended);
        child_ended.sa_handler = SIG_DFL;
        sigaction(SIGCHLD, &child_ended, NULL);
    }

    fflush(stdout);
    fflush(stderr);
    int streams[3] = { -1, -1, -1 };
    pid_t pid = -1;
    bool started = true;
    // Files first, with no lock held: a FIFO's open waits for its other end,
    // which may be the next program's to open (#1970). They are closed on
    // exec as they are opened, and need none; pipes and the start itself do.
    for (int i = 0; i < 3 && started; i++) {
        // Output and errors to one file: one opening of it, and one
        // position, so that neither writes over the other.
        if (spec->stdio[i] != STDIO_FILE) {
            continue;
        } else if (i == 2 && spec->stdio[1] == STDIO_FILE && spec->stdio[2] == STDIO_FILE && spec->appends[1] == spec->appends[2]
            && strcmp(spec->files[1], spec->files[2]) == 0) {
            streams[2] = fcntl(streams[1], F_DUPFD_CLOEXEC, 3);
            started = streams[2] >= 0 || process_failed(error, PROCESS_ERROR_OTHER, errno);
        } else {
            started = open_stream(spec, i, &streams[i], &pipes[i], error);
        }
    }

    pthread_mutex_lock(&spawn_lock);
    for (int i = 0; i < 3 && started; i++) {
        started = spec->stdio[i] == STDIO_FILE || open_stream(spec, i, &streams[i], &pipes[i], error);
    }

    started = started && start_child(spec, program, spec->environment != NULL ? spec->environment : environ, streams, processors, &pid, error);
    pthread_mutex_unlock(&spawn_lock);
    close_all(streams, 3);
    free(program);
    if (!started) {
        for (int i = 0; i < 3; i++) {
            if (pipes[i] != PIPE_NONE) {
                pipe_close(pipes[i]);
                pipes[i] = PIPE_NONE;
            }
        }
    }

    process->id = pid;
    process->group = spec->session || spec->has_terminal || spec->group == PROCESS_GROUP_OWN ? pid : spec->group;
    return started;
}

// ---- A started program -------------------------------------------------------

static void process_wait(const PlatformProcess *process) {
#if defined(__APPLE__)
    // macOS's waitid is not to be relied on to leave a child unreaped; its
    // kqueue says when one has ended, and that one already has (ESRCH).
    while (true) {
        int queue = kqueue();
        if (queue >= 0) {
            fcntl(queue, F_SETFD, FD_CLOEXEC);
            struct kevent ended, reported = { 0 };
            EV_SET(&ended, (uintptr_t)process->id, EVFILT_PROC, EV_ADD | EV_ONESHOT, NOTE_EXIT, 0, NULL);
            int told;
            while ((told = kevent(queue, &ended, 1, &reported, 1, NULL)) < 0 && errno == EINTR) {
            }

            close(queue);
            if (told > 0 && ((reported.flags & EV_ERROR) == 0 || reported.data == ESRCH)) {
                return;
            }
        }

#if !SABLE_IOS
        // The program may open no more descriptors, or the system watch no
        // more: asked now and then instead. To return would have the child
        // reaped, under its lock, before it has ended, and no signal could
        // end it (#3066). One that has ended is not found, or is a zombie.
        struct proc_bsdshortinfo info;
        if (proc_pidinfo((int)process->id, PROC_PIDT_SHORTBSDINFO, 0, &info, sizeof info) != (int)sizeof info || info.pbsi_status == SZOMB) {
            return;
        }
#endif

        struct timespec pause = { 0, 10 * 1000 * 1000 };
        nanosleep(&pause, NULL);
    }
#else
    siginfo_t info;
    while (waitid(P_PID, (id_t)process->id, &info, WEXITED | WNOWAIT) < 0 && errno == EINTR) {
    }
#endif
}

// Every process watched for its end, by one thread: on Linux by a descriptor of
// each (5.3's pidfd_open), on macOS by the kqueue's own filter. The queue and
// its thread are this process's: one forked of it has neither, and makes its
// own.
#if !SABLE_IOS && !defined(__ANDROID__)
typedef struct ProcessEnd {
    void (*ended)(void *context);
    void *context;
    int process; // Linux's descriptor
} ProcessEnd;

static pthread_mutex_t ends_lock = PTHREAD_MUTEX_INITIALIZER;
static int ends_queue = -1;
static pid_t ends_owner;

static void ends_thread(void *argument) {
    int queue = (int)(intptr_t)argument;
    thread_rests(true);
    for (;;) {
#if defined(__APPLE__)
        struct kevent told[16];
        int count = kevent(queue, NULL, 0, told, 16, NULL);
#else
        struct epoll_event told[16];
        int count = epoll_wait(queue, told, 16, -1);
#endif
        for (int i = 0; i < count; i++) {
#if defined(__APPLE__)
            ProcessEnd *end = told[i].udata;
#else
            ProcessEnd *end = told[i].data.ptr;
            // A child at its exec may have a copy: closed alone, it would be
            // watched on.
            epoll_ctl(queue, EPOLL_CTL_DEL, end->process, NULL);
            close(end->process);
#endif
            end->ended(end->context);
            free(end);
        }

        if (count < 0 && errno != EINTR) {
            sable_trap("the ends of this program's children cannot be waited for");
        }
    }
}

// The queue, made with its thread as it is first needed; -1 where the system
// gives none now.
static int ends_open(void) {
    pthread_mutex_lock(&ends_lock);
    if (ends_queue >= 0 && ends_owner != getpid()) {
#if !defined(__APPLE__)
        // A kqueue is not a forked process's: its number may be another's.
        close(ends_queue);
#endif
        ends_queue = -1;
    }

    if (ends_queue < 0) {
#if defined(__APPLE__)
        int queue = kqueue();
        if (queue >= 0) {
            fcntl(queue, F_SETFD, FD_CLOEXEC);
        }
#else
        int queue = epoll_create1(EPOLL_CLOEXEC);
#endif
        if (queue >= 0 && !thread_start_sized(ends_thread, (void *)(intptr_t)queue, 256 * 1024)) {
            close(queue);
            queue = -1;
        }

        ends_queue = queue;
        ends_owner = getpid();
    }

    int queue = ends_queue;
    pthread_mutex_unlock(&ends_lock);
    return queue;
}

static bool process_on_end(const PlatformProcess *process, void (*ended)(void *context), void *context) {
    int queue = ends_open();
    if (queue < 0) {
        return false;
    }

    ProcessEnd *end = malloc(sizeof *end);
    if (end == NULL) {
        sable_trap("out of memory");
    }

    *end = (ProcessEnd){ ended, context, -1 };
#if defined(__APPLE__)
    struct kevent asked;
    EV_SET(&asked, (uintptr_t)process->id, EVFILT_PROC, EV_ADD | EV_ONESHOT, NOTE_EXIT, 0, end);
    if (kevent(queue, &asked, 1, NULL, 0, NULL) == 0) {
        return true;
    }

    bool over = errno == ESRCH;
    free(end);
    if (over) {
        ended(context);
    }

    return over;
#else
    PlatformPipe descriptor = process_end(process->id);
    if (descriptor != PIPE_NONE) {
        end->process = (int)descriptor;
        struct epoll_event event = { .events = EPOLLIN, .data.ptr = end };
        if (epoll_ctl(queue, EPOLL_CTL_ADD, end->process, &event) == 0) {
            return true;
        }

        close(end->process);
    }

    free(end);
    return false;
#endif
}
#else
static bool process_on_end(const PlatformProcess *process, void (*ended)(void *context), void *context) {
    (void)process, (void)ended, (void)context;
    return false;
}
#endif

static bool process_reap(PlatformProcess *process, bool waits, int64_t *code, int64_t *signal) {
    int ended = 0;
    pid_t reaped;
    do {
        reaped = waitpid((pid_t)process->id, &ended, waits ? 0 : WNOHANG);
    } while (reaped < 0 && errno == EINTR);

    if (reaped == 0) {
        return false;
    }

    if (reaped < 0) {
        // Reaped by something else in the program: how it ended is lost.
        *code = -1;
        *signal = 0;
    } else if (WIFSIGNALED(ended)) {
        *signal = WTERMSIG(ended);
        *code = 128 + *signal;
    } else {
        *signal = 0;
        *code = WEXITSTATUS(ended);
    }

    return true;
}

static void process_let_go(PlatformProcess *process) {
    (void)process;
}

// kill's answer as process_signal_id gives it, of what it returned.
static int signal_answer(int result) {
    return result == 0 ? 0 : errno == ESRCH ? 1 : errno == EPERM ? 2 : 3;
}

static int process_signal(const PlatformProcess *process, int signal) {
    return signal_answer(kill((pid_t)process->id, signal));
}

static bool parent_watch(int64_t id, bool tree) {
    (void)id, (void)tree;
    return true;
}

// Whether the process of the identifier is still the one of the mark, as far
// as can be told.
static bool process_mark_is(int64_t id, int64_t mark) {
    int64_t now = process_mark(id);
    return now == mark || now == -3;
}

// Looked for four times a second, the same way everywhere. Linux can have a
// signal sent (PR_SET_PDEATHSIG), but as the thread that started this process
// ends, which a pool's may at any time; macOS cannot.
static void parent_wait(int64_t id) {
    // The program's signals are for its other threads.
    sigset_t all;
    sigfillset(&all);
    pthread_sigmask(SIG_SETMASK, &all, NULL);
    // A child is given another parent the moment its own has ended. One that
    // is no child of it, started by a shell in between or having lost it
    // already, asks whether there is such a process: one that has ended is
    // still there for 'kill' until its own parent asks after it, so its mark
    // is looked at too, where the system gives one.
    bool child = getppid() == (pid_t)id;
    int64_t mark = child ? -2 : process_mark(id);
    while (child ? getppid() == (pid_t)id : (kill((pid_t)id, 0) == 0 || errno == EPERM) && (mark <= -2 || process_mark_is(id, mark))) {
        struct timespec pause = { .tv_nsec = 250 * 1000 * 1000 };
        nanosleep(&pause, NULL);
    }
}

static int process_signal_group(const PlatformProcess *process, int signal) {
    return signal_answer(kill(-(pid_t)process->group, signal));
}

// The system has a program for it, which Sable.Process runs: xdg-open, open.
static bool process_open(const char *target, const char *verb, ProcessError *error) {
    (void)target, (void)verb;
    return process_failed(error, PROCESS_ERROR_UNSUPPORTED, 0);
}

// ---- Other processes -------------------------------------------------------

static int process_signal_id(int64_t id, int signal) {
    return signal_answer(kill((pid_t)id, signal));
}

#if !SABLE_IOS

// The users a listing has asked the user database for: it may be a service
// elsewhere, and nearly every process is one of a few users'.
typedef struct ProcessUsers {
    int64_t count, capacity;
    struct {
        uid_t id;
        char *name; // NULL for one that has none
    } *known;
} ProcessUsers;

// The name of the user of the identifier, which 'users' keeps: NULL where the
// user database has none.
static const char *process_user(uid_t user, ProcessUsers *users) {
    for (int64_t i = 0; i < users->count; i++) {
        if (users->known[i].id == user) {
            return users->known[i].name;
        }
    }

    if (users->count == users->capacity) {
        int64_t capacity = users->capacity == 0 ? 16 : users->capacity * 2;
        void *known = realloc(users->known, (size_t)capacity * sizeof *users->known);
        if (known == NULL) {
            sable_trap("out of memory");
        }

        users->known = known;
        users->capacity = capacity;
    }

    Account account = user_account(user);
    free(account.home);
    users->known[users->count].id = user;
    users->known[users->count].name = account.name;
    users->count++;
    return account.name;
}

static void process_users_free(ProcessUsers *users) {
    for (int64_t i = 0; i < users->count; i++) {
        free(users->known[i].name);
    }

    free(users->known);
}

#endif

#if SABLE_IOS

// An iOS app sees no other process.
static int64_t processes_list(int64_t id, ProcessFound *found, void *context) {
    (void)id, (void)found, (void)context;
    return -1;
}

static int64_t process_mark(int64_t id) {
    (void)id;
    return -2;
}

static PlatformPipe process_end(int64_t id) {
    (void)id;
    return PIPE_NONE;
}

#elif defined(__APPLE__)

#include <mach/mach_time.h>

static int64_t apple_mark(const struct proc_bsdinfo *bsd) {
    return (int64_t)bsd->pbi_start_tvsec * 1000000000 + (int64_t)bsd->pbi_start_tvusec * 1000;
}

// What libproc and sysctl say of the process: false for one that is no more,
// or has ended and is not yet reaped.
static bool process_record_apple(pid_t pid, ProcessFound *found, void *context, const mach_timebase_info_data_t *timebase, ProcessUsers *users) {
    ProcessRecord record = { .id = pid, .parent = -1, .started = -1, .started_nanosecond = -1, .mark = -1, .processor = -1,
        .resident = -1, .private_bytes = -1, .threads = -1, .priority = INT64_MIN };
    char name[2 * MAXCOMLEN + 1];
    uid_t user;
    struct proc_bsdinfo bsd;
    struct proc_bsdshortinfo brief;
    if (proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &bsd, PROC_PIDTBSDINFO_SIZE) == PROC_PIDTBSDINFO_SIZE) {
        if (bsd.pbi_status == SZOMB) {
            return false;
        }

        record.parent = bsd.pbi_ppid;
        record.started = (int64_t)bsd.pbi_start_tvsec;
        record.started_nanosecond = (int64_t)bsd.pbi_start_tvusec * 1000;
        record.mark = apple_mark(&bsd);
        record.priority = bsd.pbi_nice;
        user = bsd.pbi_uid;
        snprintf(name, sizeof name, "%s", bsd.pbi_name[0] != '\0' ? bsd.pbi_name : bsd.pbi_comm);
    } else if (proc_pidinfo(pid, PROC_PIDT_SHORTBSDINFO, 0, &brief, PROC_PIDT_SHORTBSDINFO_SIZE) == PROC_PIDT_SHORTBSDINFO_SIZE) {
        if (brief.pbsi_status == SZOMB) {
            return false;
        }

        record.parent = brief.pbsi_ppid;
        user = brief.pbsi_uid;
        snprintf(name, sizeof name, "%s", brief.pbsi_comm);
    } else {
        return false;
    }

    record.name = name;
    // Another user's are told of to root alone.
    struct proc_taskinfo task;
    if (proc_pidinfo(pid, PROC_PIDTASKINFO, 0, &task, PROC_PIDTASKINFO_SIZE) == PROC_PIDTASKINFO_SIZE) {
        record.resident = (int64_t)task.pti_resident_size;
        record.threads = task.pti_threadnum;
        // In the clock's ticks, which are not nanoseconds on arm64.
        uint64_t ticks = task.pti_total_user + task.pti_total_system;
        record.processor = (int64_t)(ticks / timebase->denom * timebase->numer + ticks % timebase->denom * timebase->numer / timebase->denom);
    }

    struct rusage_info_v2 usage;
    if (proc_pid_rusage(pid, RUSAGE_INFO_V2, (rusage_info_t *)&usage) == 0) {
        record.private_bytes = (int64_t)usage.ri_phys_footprint;
    }

    char path[PROC_PIDPATHINFO_MAXSIZE];
    if (proc_pidpath(pid, path, sizeof path) > 0) {
        record.path = path;
    }

    record.user = process_user(user, users);
    // Its arguments as exec gave them: their count, the executable's path,
    // NULs, and the arguments, each with a NUL after it, then its variables.
    int most = 0;
    size_t size = sizeof most;
    int mib_most[] = { CTL_KERN, KERN_ARGMAX };
    char *all = NULL;
    if (sysctl(mib_most, 2, &most, &size, NULL, 0) == 0 && most > 0 && (all = malloc((size_t)most)) != NULL) {
        int mib[] = { CTL_KERN, KERN_PROCARGS2, pid };
        size = (size_t)most;
        int count;
        if (sysctl(mib, 3, all, &size, NULL, 0) == 0 && size >= sizeof count) {
            memcpy(&count, all, sizeof count);
            char *at = all + sizeof count, *end = all + size;
            at = memchr(at, '\0', (size_t)(end - at));
            while (at != NULL && at < end && *at == '\0') {
                at++;
            }

            char *start = at;
            for (int i = 0; at != NULL && i < count && at < end; i++) {
                char *after = memchr(at, '\0', (size_t)(end - at));
                at = after == NULL ? NULL : after + 1;
            }

            if (at != NULL && start != NULL) {
                record.arguments = start;
                record.arguments_length = (size_t)(at - start);
            }
        }
    }

    found(context, &record);
    free(all);
    return true;
}

static int64_t processes_list(int64_t id, ProcessFound *found, void *context) {
    mach_timebase_info_data_t timebase;
    if (mach_timebase_info(&timebase) != KERN_SUCCESS || timebase.denom == 0) {
        timebase.numer = timebase.denom = 1;
    }

    ProcessUsers users = { 0 };
    if (id >= 0) {
        bool told = id <= INT32_MAX && process_record_apple((pid_t)id, found, context, &timebase, &users);
        process_users_free(&users);
        return told ? 1 : 0;
    }

    // Room for more than there are, or as many as there was room for.
    int capacity = 1024, count = 0;
    pid_t *pids = NULL;
    while (true) {
        free(pids);
        pids = malloc((size_t)capacity * sizeof(pid_t));
        if (pids == NULL) {
            return -1;
        }

        count = proc_listallpids(pids, capacity * (int)sizeof(pid_t));
        if (count < capacity) {
            break;
        }

        capacity *= 2;
    }

    int64_t told = 0;
    for (int i = 0; i < count; i++) {
        told += process_record_apple(pids[i], found, context, &timebase, &users) ? 1 : 0;
    }

    process_users_free(&users);
    free(pids);
    return count < 0 ? -1 : told;
}

static int64_t process_mark(int64_t id) {
    struct proc_bsdinfo bsd;
    struct proc_bsdshortinfo brief;
    if (id < 0 || id > INT32_MAX) {
        return -2;
    }

    if (proc_pidinfo((int)id, PROC_PIDTBSDINFO, 0, &bsd, PROC_PIDTBSDINFO_SIZE) == PROC_PIDTBSDINFO_SIZE) {
        return bsd.pbi_status == SZOMB ? -2 : apple_mark(&bsd);
    }

    return proc_pidinfo((int)id, PROC_PIDT_SHORTBSDINFO, 0, &brief, PROC_PIDT_SHORTBSDINFO_SIZE) == PROC_PIDT_SHORTBSDINFO_SIZE
                   && brief.pbsi_status != SZOMB
               ? -1
               : -2;
}

// A kqueue of its own, told of the end: the reactor's would keep one waiter
// for a process, and lose the one before.
static PlatformPipe process_end(int64_t id) {
    int queue = id <= 0 || id > INT32_MAX ? -1 : kqueue();
    if (queue < 0) {
        return PIPE_NONE;
    }

    fcntl(queue, F_SETFD, FD_CLOEXEC);
    struct kevent end;
    EV_SET(&end, (uintptr_t)id, EVFILT_PROC, EV_ADD, NOTE_EXIT, 0, NULL);
    if (kevent(queue, &end, 1, NULL, 0, NULL) != 0) {
        close(queue);
        return PIPE_NONE;
    }

    return queue;
}

#else

// The whole of a file of /proc/<id>/ (of /proc for an id -1), a NUL after
// it, in memory the caller frees: NULL where it cannot be read.
static char *proc_file(int64_t id, const char *what, size_t *length) {
    char name[64];
    if (id < 0) {
        snprintf(name, sizeof name, "/proc/%s", what);
    } else {
        snprintf(name, sizeof name, "/proc/%lld/%s", (long long)id, what);
    }

    int file = open(name, O_RDONLY | O_CLOEXEC);
    if (file < 0) {
        return NULL;
    }

    size_t capacity = 4096, used = 0;
    char *text = malloc(capacity);
    while (text != NULL) {
        ssize_t got = read(file, text + used, capacity - used - 1);
        if (got < 0 && errno == EINTR) {
            continue;
        }

        if (got <= 0) {
            if (got < 0) {
                free(text);
                text = NULL;
            }

            break;
        }

        used += (size_t)got;
        if (used + 1 == capacity) {
            char *grown = realloc(text, capacity * 2);
            if (grown == NULL) {
                free(text);
            }

            text = grown;
            capacity *= 2;
        }
    }

    close(file);
    if (text != NULL) {
        text[used] = '\0';
        *length = used;
    }

    return text;
}

// The line of /proc/<id>/status that starts with the key, its number: -1
// where there is none.
static int64_t proc_status_number(const char *status, const char *key) {
    size_t length = strlen(key);
    for (const char *line = status; line != NULL && *line != '\0';) {
        if (strncmp(line, key, length) == 0) {
            return strtoll(line + length, NULL, 10);
        }

        line = strchr(line, '\n');
        line = line == NULL ? NULL : line + 1;
    }

    return -1;
}

// Whether a file of /proc could not be read for what this program lacks, no
// descriptor left or no memory, which says nothing of the process.
static bool proc_wanting(int code) {
    return code == EMFILE || code == ENFILE || code == ENOMEM;
}

// What /proc says of the process: 1 where it was told, 0 for one that is no
// more, or a zombie, and -1, with errno, where this program could not ask
// (proc_wanting). 'boot' is when the system started, in seconds since 1970: the
// clock now less the time since, so another after the clock is set.
static int process_record_linux(int64_t id, ProcessFound *found, void *context, int64_t boot, ProcessUsers *users) {
    size_t length;
    char *fields = proc_file(id, "stat", &length);
    if (fields == NULL) {
        return proc_wanting(errno) ? -1 : 0;
    }

    // "id (name) state parent ...", and the name may hold anything. Its
    // state, parent, processor time, nice, threads, start and resident
    // pages are fields 3, 4, 14, 15, 19, 20, 22 and 24 of proc(5).
    char *opening = strchr(fields, '('), *closing = strrchr(fields, ')');
    char state = 0;
    long long parent = -1, threads = -1, nice = 0, resident = -1;
    unsigned long long user_ticks = 0, system_ticks = 0, start_ticks = 0;
    int parsed = opening == NULL || closing == NULL || closing < opening ? 0
        : sscanf(closing + 1, " %c %lld %*s %*s %*s %*s %*s %*s %*s %*s %*s %llu %llu %*s %*s %*s %lld %lld %*s %llu %*s %lld",
            &state, &parent, &user_ticks, &system_ticks, &nice, &threads, &start_ticks, &resident);
    if (parsed < 2 || state == 'Z' || state == 'X' || state == 'x') {
        free(fields);
        return 0;
    }

    *closing = '\0';
    ProcessRecord record = { .id = id, .parent = parent, .started = -1, .started_nanosecond = -1, .mark = -1, .processor = -1,
        .resident = -1, .private_bytes = -1, .threads = -1, .priority = INT64_MIN, .name = opening + 1 };
    if (parsed == 8) {
        long hertz = sysconf(_SC_CLK_TCK);
        long page = sysconf(_SC_PAGESIZE);
        record.mark = (int64_t)start_ticks;
        record.threads = threads;
        record.priority = nice;
        record.resident = page > 0 ? resident * page : -1;
        if (hertz > 0) {
            unsigned long long tick = 1000000000ULL / (unsigned long long)hertz;
            record.processor = (int64_t)((user_ticks + system_ticks) * tick);
            if (boot >= 0) {
                record.started = boot + (int64_t)(start_ticks / (unsigned long long)hertz);
                record.started_nanosecond = (int64_t)(start_ticks % (unsigned long long)hertz * tick);
            }
        }
    }

    // Without it a thread's identifier would be taken for a process's.
    char *status = proc_file(id, "status", &length);
    if (status == NULL && proc_wanting(errno)) {
        int code = errno;
        free(fields);
        errno = code;
        return -1;
    }

    int64_t group = status == NULL ? -1 : proc_status_number(status, "Tgid:");
    if (group >= 0 && group != id) {
        // A thread's, which /proc has too, though it lists only processes.
        free(status);
        free(fields);
        return 0;
    }

    if (status != NULL) {
        // What is its own of its resident set: its anonymous pages (Linux 4.5).
        int64_t anonymous = proc_status_number(status, "RssAnon:");
        record.private_bytes = anonymous < 0 ? -1 : anonymous * 1024;
        int64_t user = proc_status_number(status, "Uid:");
        record.user = user < 0 ? NULL : process_user((uid_t)user, users);
    }

    char exe[64], path[PATH_MAX + 1];
    snprintf(exe, sizeof exe, "/proc/%lld/exe", (long long)id);
    ssize_t linked = readlink(exe, path, sizeof path - 1);
    if (linked > 0) {
        path[linked] = '\0';
        // The kernel's mark on a file that has been removed, or replaced, as
        // an update does (#1965): no part of its path, unless a file has it.
        static const char mark[] = " (deleted)";
        size_t before = (size_t)linked - (sizeof mark - 1);
        struct stat named;
        if ((size_t)linked >= sizeof mark && strcmp(path + before, mark) == 0 && lstat(path, &named) != 0) {
            path[before] = '\0';
        }

        record.path = path;
    }

    char *arguments = proc_file(id, "cmdline", &record.arguments_length);
    if (arguments != NULL && record.arguments_length == 0 && linked > 0) {
        // A program's, not the kernel's (which has no exe), mid-exec: its
        // new image is in place, its arguments not yet. Not said: none,
        // rather than the kernel's empty list.
        free(arguments);
        arguments = NULL;
    }

    record.arguments = arguments;
    // The kernel keeps 15 bytes of a name: the program's own, where that
    // is longer and begins with them.
    char *program = NULL;
    if (strlen(record.name) == 15 && arguments != NULL && record.arguments_length > 0) {
        const char *slash = strrchr(arguments, '/');
        const char *base = slash == NULL ? arguments : slash + 1;
        if (strncmp(base, record.name, 15) == 0 && (program = strdup(base)) != NULL) {
            record.name = program;
        }
    }

    found(context, &record);
    free(program);
    free(arguments);
    free(status);
    free(fields);
    return 1;
}

static int64_t processes_list(int64_t id, ProcessFound *found, void *context) {
    // When the system started, from which /proc counts a process's start.
    int64_t boot = -1;
    size_t length;
    char *stat = proc_file(-1, "stat", &length);
    const char *line = stat == NULL ? NULL : strstr(stat, "\nbtime ");
    if (line != NULL) {
        boot = strtoll(line + 7, NULL, 10);
    }

    free(stat);
    ProcessUsers users = { 0 };
    if (id >= 0) {
        int one = process_record_linux(id, found, context, boot, &users);
        int64_t told = one < 0 ? -1 - (int64_t)errno : one;
        process_users_free(&users);
        return told;
    }

    DIR *processes = opendir("/proc");
    if (processes == NULL) {
        return proc_wanting(errno) ? -1 - (int64_t)errno : -1;
    }

    int64_t told = 0;
    struct dirent *entry;
    while (told >= 0 && (entry = readdir(processes)) != NULL) {
        char *end;
        long long each = strtoll(entry->d_name, &end, 10);
        if (each > 0 && *end == '\0') {
            int one = process_record_linux(each, found, context, boot, &users);
            told = one < 0 ? -1 - (int64_t)errno : told + one;
        }
    }

    process_users_free(&users);
    closedir(processes);
    return told;
}

static int64_t process_mark(int64_t id) {
    if (id < 0 || id > INT32_MAX) {
        return -2;
    }

    size_t length;
    errno = 0;
    char *fields = proc_file(id, "stat", &length);
    if (fields == NULL && errno != ENOENT && errno != ESRCH) {
        return kill((pid_t)id, 0) == 0 || errno == EPERM ? -3 : -2;
    }

    // Its state and start, as process_record_linux reads them.
    char *closing = fields == NULL ? NULL : strrchr(fields, ')');
    char state = 0;
    unsigned long long start_ticks = 0;
    int parsed = closing == NULL ? 0
        : sscanf(closing + 1, " %c %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %llu", &state, &start_ticks);
    free(fields);
    return parsed < 1 || state == 'Z' || state == 'X' || state == 'x' ? -2 : parsed < 2 ? -1 : (int64_t)start_ticks;
}

#ifndef SYS_pidfd_open
#define SYS_pidfd_open 434 // on every architecture there is a Sable for
#endif

// A descriptor of the process (Linux 5.3), readable once it has ended.
static PlatformPipe process_end(int64_t id) {
#if defined(__ANDROID__)
    // An app is killed for a call its system's filter does not know.
    (void)id;
    return PIPE_NONE;
#else
    long process = id <= 0 || id > INT32_MAX ? -1 : syscall(SYS_pidfd_open, (pid_t)id, 0);
    return process < 0 ? PIPE_NONE : (PlatformPipe)process;
#endif
}

#endif

// ---- A process and what it started -------------------------------------------

#if SABLE_IOS

// None: an iOS app starts no program.
static int kill_tree(pid_t root, bool itself) {
    return itself ? signal_answer(kill(root, SIGKILL)) : 0;
}

#else

// A process as the system lists it: its parent, and its mark (process_mark's,
// -1 where this user is not told), which tells it from another that is given
// its identifier after it.
typedef struct TreeProcess {
    pid_t id, parent;
    int64_t mark;
    int64_t member; // where it is in the tree, or -1
} TreeProcess;

// One of the tree. 'parent' is its parent's place there.
typedef struct TreeMember {
    pid_t id;
    int64_t mark, parent;
    bool sent;    // the signal to stop
    bool settled; // it starts no more: stopped, ended, or not to be stopped
} TreeMember;

typedef struct ProcessTree {
    TreeMember *members;
    size_t count, capacity;
    long patience; // microseconds left to wait for processes to stop, for all of the tree
} ProcessTree;

enum { TREE_GONE, TREE_SEEN, TREE_UNKNOWN };

#if defined(__APPLE__)

#include <mach/thread_info.h>

static int tree_look(pid_t id, TreeProcess *seen) {
    struct proc_bsdinfo bsd;
    struct proc_bsdshortinfo brief;
    *seen = (TreeProcess){ .id = id, .mark = -1, .member = -1 };
    if (proc_pidinfo(id, PROC_PIDTBSDINFO, 0, &bsd, PROC_PIDTBSDINFO_SIZE) == PROC_PIDTBSDINFO_SIZE) {
        seen->parent = (pid_t)bsd.pbi_ppid;
        seen->mark = apple_mark(&bsd);
        return TREE_SEEN;
    }

    if (proc_pidinfo(id, PROC_PIDT_SHORTBSDINFO, 0, &brief, PROC_PIDT_SHORTBSDINFO_SIZE) == PROC_PIDT_SHORTBSDINFO_SIZE) {
        seen->parent = (pid_t)brief.pbsi_ppid;
        return TREE_SEEN;
    }

    return TREE_GONE;
}

// Every process there is, in memory the caller frees.
static TreeProcess *tree_processes(size_t *count) {
    *count = 0;
    int capacity = 1024, listed;
    pid_t *ids = NULL;
    while (true) {
        free(ids);
        ids = malloc((size_t)capacity * sizeof(pid_t));
        if (ids == NULL) {
            return NULL;
        }

        // As many as there was room for: perhaps more.
        listed = proc_listallpids(ids, capacity * (int)sizeof(pid_t));
        if (listed < capacity) {
            break;
        }

        capacity *= 2;
    }

    TreeProcess *all = listed <= 0 ? NULL : malloc((size_t)listed * sizeof *all);
    for (int i = 0; all != NULL && i < listed; i++) {
        if (ids[i] > 1 && tree_look(ids[i], &all[*count]) == TREE_SEEN) {
            (*count)++;
        }
    }

    free(ids);
    return all;
}

// Whether nothing of the process runs. That its state is "stopped" does not
// say so: it is from the moment the signal is sent, while a thread in the
// kernel goes on to the end of its call, a fork's too, and stops only as it
// would return. So no thread may be running, or in a wait that no signal ends.
static bool tree_is_still(pid_t id) {
    struct proc_bsdshortinfo brief;
    if (proc_pidinfo(id, PROC_PIDT_SHORTBSDINFO, 0, &brief, PROC_PIDT_SHORTBSDINFO_SIZE) != PROC_PIDT_SHORTBSDINFO_SIZE
        || brief.pbsi_status == SZOMB) {
        return true;
    }

    if (brief.pbsi_status != SSTOP) {
        return false;
    }

    // Not told of another user's threads, which this one cannot stop either.
    struct proc_taskinfo task;
    if (proc_pidinfo(id, PROC_PIDTASKINFO, 0, &task, PROC_PIDTASKINFO_SIZE) != PROC_PIDTASKINFO_SIZE || task.pti_threadnum <= 0) {
        return true;
    }

    size_t room = ((size_t)task.pti_threadnum + 16) * sizeof(uint64_t);
    uint64_t *threads = malloc(room);
    int bytes = threads == NULL ? 0 : proc_pidinfo(id, PROC_PIDLISTTHREADS, 0, threads, (int)room);
    bool still = task.pti_numrunning == 0;
    for (size_t i = 0; still && bytes > 0 && i < (size_t)bytes / sizeof(uint64_t); i++) {
        struct proc_threadinfo thread;
        if (proc_pidinfo(id, PROC_PIDTHREADINFO, threads[i], &thread, PROC_PIDTHREADINFO_SIZE) == PROC_PIDTHREADINFO_SIZE) {
            still = thread.pth_run_state != TH_STATE_RUNNING && thread.pth_run_state != TH_STATE_UNINTERRUPTIBLE;
        }
    }

    free(threads);
    return still;
}

// macOS has no handle of a process to signal: only the moment between the
// look and the signal is left in which it could end and another be given its
// identifier, and identifiers are given in turn, so not again at once.
static int tree_send(const TreeMember *member, int signal) {
    TreeProcess now;
    if (tree_look(member->id, &now) != TREE_SEEN || now.mark != member->mark) {
        return 1;
    }

    return signal_answer(kill(member->id, signal));
}

#else

// Its state, parent and start: fields 3, 4 and 22 of its stat.
static int tree_look(pid_t id, TreeProcess *seen) {
    size_t length;
    *seen = (TreeProcess){ .id = id, .mark = -1, .member = -1 };
    char *fields = proc_file(id, "stat", &length);
    if (fields == NULL) {
        return proc_wanting(errno) ? TREE_UNKNOWN : TREE_GONE;
    }

    // "id (name) state parent ...", and a name may hold anything.
    char *closing = strrchr(fields, ')');
    long parent = 0;
    unsigned long long start = 0;
    int parsed = closing == NULL ? 0
        : sscanf(closing + 1, " %*c %ld %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %*s %llu", &parent, &start);
    free(fields);
    if (parsed != 2) {
        return TREE_GONE;
    }

    seen->parent = (pid_t)parent;
    seen->mark = (int64_t)start;
    return TREE_SEEN;
}

// Every process there is, in memory the caller frees. Zombies too: one's
// first thread may have ended and others run.
static TreeProcess *tree_processes(size_t *count) {
    *count = 0;
    DIR *processes = opendir("/proc");
    if (processes == NULL) {
        return NULL;
    }

    size_t capacity = 512;
    TreeProcess *all = malloc(capacity * sizeof *all);
    struct dirent *entry;
    while (all != NULL && (entry = readdir(processes)) != NULL) {
        char *end;
        long id = strtol(entry->d_name, &end, 10);
        if (id <= 1 || *end != '\0') {
            continue;
        }

        if (*count == capacity) {
            TreeProcess *grown = realloc(all, capacity * 2 * sizeof *all);
            if (grown == NULL) {
                break;
            }

            capacity *= 2;
            all = grown;
        }

        if (tree_look((pid_t)id, &all[*count]) == TREE_SEEN) {
            (*count)++;
        }
    }

    closedir(processes);
    return all;
}

// Whether nothing of the process runs: each of its threads is stopped or has
// ended. One in a fork is not until it has done it. Looked at twice, as one
// thread may have started another after the first list was made, which stops
// before it does anything once the rest have.
static bool tree_is_still(pid_t id) {
    char name[64];
    snprintf(name, sizeof name, "/proc/%ld/task", (long)id);
    for (int look = 0; look < 2; look++) {
        DIR *threads = opendir(name);
        if (threads == NULL) {
            return true;
        }

        bool still = true;
        struct dirent *entry;
        while (still && (entry = readdir(threads)) != NULL) {
            char *end;
            long thread = strtol(entry->d_name, &end, 10);
            if (thread <= 0 || *end != '\0') {
                continue;
            }

            char what[48];
            size_t length;
            snprintf(what, sizeof what, "task/%ld/stat", thread);
            char *fields = proc_file(id, what, &length);
            char *closing = fields == NULL ? NULL : strrchr(fields, ')');
            char state = 'X';
            if (closing != NULL) {
                sscanf(closing + 1, " %c", &state);
            }

            free(fields);
            still = strchr("TtZXx", state) != NULL;
        }

        closedir(threads);
        if (!still) {
            return false;
        }
    }

    return true;
}

// Sent by a descriptor of the process (Linux 5.3): opened before it is looked
// at, so that what is signaled is what was looked at, whatever has ended
// since.
static int tree_send(const TreeMember *member, int signal) {
    int process = (int)process_end(member->id);
    TreeProcess now;
    int look = tree_look(member->id, &now);
    int answer;
    if (look == TREE_GONE || (look == TREE_SEEN && now.mark != member->mark)) {
        answer = 1;
    } else if (look == TREE_UNKNOWN && signal != SIGKILL) {
        answer = 3;
    } else {
        // With no more files to open it cannot be looked at. What was stopped
        // is not left so, and nothing has reaped it: its parent is stopped.
#ifndef SYS_pidfd_send_signal
#define SYS_pidfd_send_signal 424 // on every architecture there is a Sable for
#endif
        int sent = process < 0 ? -1 : (int)syscall(SYS_pidfd_send_signal, process, signal, NULL, 0);
        answer = signal_answer(process < 0 || (sent != 0 && errno == ENOSYS) ? kill(member->id, signal) : sent);
    }

    if (process >= 0) {
        close(process);
    }

    return answer;
}

#endif

static int tree_order(const void *left, const void *right) {
    pid_t a = ((const TreeProcess *)left)->id, b = ((const TreeProcess *)right)->id;
    return a < b ? -1 : a > b;
}

static TreeProcess *tree_find(TreeProcess *all, size_t count, pid_t id) {
    TreeProcess key = { .id = id };
    return count == 0 ? NULL : bsearch(&key, all, count, sizeof key, tree_order);
}

static bool tree_add(ProcessTree *tree, TreeMember member) {
    if (tree->count == tree->capacity) {
        size_t capacity = tree->capacity == 0 ? 64 : tree->capacity * 2;
        TreeMember *grown = realloc(tree->members, capacity * sizeof *grown);
        if (grown == NULL) {
            return false;
        }

        tree->members = grown;
        tree->capacity = capacity;
    }

    tree->members[tree->count++] = member;
    return true;
}

// The processes listed once more, and those added that the tree's started,
// and they did, each after its parent. How many.
static size_t tree_grow(ProcessTree *tree) {
    size_t count, before = tree->count;
    TreeProcess *all = tree_processes(&count);
    if (all == NULL) {
        return 0;
    }

    qsort(all, count, sizeof *all, tree_order);
    for (size_t i = 0; i < tree->count; i++) {
        TreeProcess *found = tree_find(all, count, tree->members[i].id);
        if (found != NULL && found->mark == tree->members[i].mark) {
            found->member = (int64_t)i;
        }
    }

    for (bool more = true; more;) {
        more = false;
        for (size_t i = 0; i < count; i++) {
            TreeProcess *each = &all[i];
            TreeProcess *parent = each->member >= 0 ? NULL : tree_find(all, count, each->parent);
            if (parent == NULL || parent->member < 0) {
                continue;
            }

            // The parent still runs, and may have ended while the list was
            // made, its identifier given to another: what began before it is
            // the other's.
            if (!tree->members[parent->member].settled && each->mark >= 0 && each->mark < parent->mark) {
                continue;
            }

            TreeMember member = { .id = each->id, .mark = each->mark, .parent = parent->member };
            if (!tree_add(tree, member)) {
                more = false;
                break;
            }

            each->member = (int64_t)tree->count - 1;
            more = true;
        }
    }

    free(all);
    return tree->count - before;
}

// Waits until nothing of the process runs, which was sent the signal to stop:
// it is sent and not yet taken, and what was in a fork goes on to the end of
// it (#6553). macOS loses the signal to a child of a vfork, so it is sent
// again.
static void tree_settle(ProcessTree *tree, TreeMember *member) {
    for (long pause = 50; !tree_is_still(member->id) && tree->patience > 0; pause = pause < 1000 ? pause * 2 : pause) {
        struct timespec wait = { .tv_nsec = pause * 1000 };
        nanosleep(&wait, NULL);
        tree->patience -= pause;
        tree_send(member, SIGSTOP);
    }

    member->settled = true;
}

// Those not yet stopped, stopped, a generation at a time: a parent in a vfork
// stops only once its child runs its program or has ended, which it does not
// where it is stopped first. Whether there were any.
static bool tree_stop(ProcessTree *tree) {
    bool any = false;
    for (bool more = true; more; any = any || more) {
        more = false;
        for (size_t i = 0; i < tree->count; i++) {
            TreeMember *member = &tree->members[i];
            if (!member->sent && !member->settled && tree->members[member->parent].settled) {
                member->sent = true;
                member->settled = tree_send(member, SIGSTOP) != 0;
                more = true;
            }
        }

        // Once each has the signal: they stop side by side.
        for (size_t i = 0; i < tree->count; i++) {
            if (!tree->members[i].settled && tree->members[i].sent) {
                tree_settle(tree, &tree->members[i]);
                more = true;
            }
        }
    }

    return any;
}

// All of them stopped before any is killed: a stopped process starts no more,
// so none is missed; and it reaps none, so that its children's identifiers
// stay theirs. Listed until nothing new comes, twice, once all are stopped.
// Whether the root was killed, as process_signal_id says it: one this program
// may not stop is left, with what it started. Without 'itself' the root is
// this process, which is not stopped, nor killed.
//
// Bounded: by 'patience', for one that does not stop (a disk that does not
// answer, a child of a vfork that waits), and by the times it is listed, for
// a tree that grows faster than it is stopped; it is killed as far as it is
// known.
static int kill_tree(pid_t root, bool itself) {
    int stopped = !itself ? 0 : root <= 1 ? 1 : signal_answer(kill(root, SIGSTOP));
    if (stopped != 0) {
        return stopped;
    }

    // The caller's own child, not yet reaped, or this process: its identifier
    // is its own, and needs no look.
    TreeProcess first;
    ProcessTree tree = { .patience = 3 * 1000 * 1000 };
    if (tree_look(root, &first) == TREE_SEEN && tree_add(&tree, (TreeMember){ .id = root, .mark = first.mark, .sent = itself, .settled = !itself })) {
        for (int look = 0, quiet = 0; look < 200 && quiet < 2; look++) {
            bool any = tree_stop(&tree);
            quiet = tree_grow(&tree) > 0 || any ? 0 : quiet + 1;
        }
    }

    // Children first: one is not reaped before its parent is let go on, which
    // it never is.
    for (size_t i = tree.count; i-- > 1;) {
        tree_send(&tree.members[i], SIGKILL);
    }

    free(tree.members);
    return itself ? signal_answer(kill(root, SIGKILL)) : 0;
}

#endif

static int process_kill_tree(const PlatformProcess *process) {
    return kill_tree((pid_t)process->id, true);
}

_Noreturn static void process_end_killed(bool tree) {
    // Twice: this process cannot be stopped while it looks, so another of its
    // threads may have started one more. (What is killed stays its child,
    // unreaped, till this one has ended.)
    for (int i = 0; tree && i < 2; i++) {
        kill_tree(getpid(), false);
    }

    kill(getpid(), SIGKILL);
    for (;;) {
        pause();
    }
}

// ---- Signals ---------------------------------------------------------------

// The handler notes which signal came and writes a byte to a pipe, the two
// things it may do; a thread reads the pipe and says which, as .NET's does.
// A full pipe has a wake in it already.
static int signal_pipe[2] = { -1, -1 };
static pid_t signal_owner;
static int signal_came[NSIG];
static struct sigaction signal_before[NSIG];
static bool signal_caught[NSIG];

static void on_signal(int number) {
    int error = errno;
    // Not in a child something else forked, which has the pipe too.
    if (getpid() == signal_owner) {
        __atomic_store_n(&signal_came[number], 1, __ATOMIC_SEQ_CST);
        ssize_t put = write(signal_pipe[1], "", 1);
        (void)put;
    }

    errno = error;
}

static void signal_thread(void *argument) {
    (void)argument;
    thread_rests(true);
    for (;;) {
        char bytes[64];
        ssize_t got = read(signal_pipe[0], bytes, sizeof bytes);
        if (got <= 0) {
            if (got < 0 && errno == EINTR) {
                continue;
            }

            return;
        }

        // Cleared first: one that comes as it is told of is told of again.
        for (int number = 1; number < NSIG; number++) {
            if (__atomic_exchange_n(&signal_came[number], 0, __ATOMIC_SEQ_CST)) {
                signal_arrived(number);
            }
        }
    }
}

// Both under process.c's lock.
static bool signal_catch(int number) {
    if (number <= 0 || number >= NSIG || number == SIGKILL || number == SIGSTOP || number == SIGSEGV || number == SIGBUS
        || number == SIGILL || number == SIGFPE || number == SIGABRT || number == SIGTRAP) {
        return false;
    }

    if (signal_caught[number]) {
        return true;
    }

    if (signal_pipe[0] < 0) {
        pthread_mutex_lock(&spawn_lock);
        bool made = make_pipe(signal_pipe);
        pthread_mutex_unlock(&spawn_lock);
        if (!made) {
            signal_pipe[0] = signal_pipe[1] = -1;
            return false;
        }

        make_nonblocking(signal_pipe[1]);
        signal_owner = getpid();
        if (!thread_start(signal_thread, NULL)) {
            close_all(signal_pipe, 2);
            return false;
        }
    }

    struct sigaction action;
    memset(&action, 0, sizeof action);
    action.sa_handler = on_signal;
    action.sa_flags = SA_RESTART | SA_ONSTACK;
    sigfillset(&action.sa_mask);
    signal_caught[number] = sigaction(number, &action, &signal_before[number]) == 0;
    return signal_caught[number];
}

static void signal_let_go(int number) {
    if (number > 0 && number < NSIG && signal_caught[number]) {
        signal_caught[number] = false;
        sigaction(number, &signal_before[number], NULL);
        terminal_watch();
    }
}

static bool signal_raise(int number) {
    return kill(getpid(), number) == 0;
}

static bool signal_ignored(int number) {
    struct sigaction action;
    return number > 0 && number < NSIG && sigaction(number, NULL, &action) == 0 && action.sa_handler == SIG_IGN;
}

static void signal_end(int number) {
    terminal_restore();
    struct sigaction action;
    memset(&action, 0, sizeof action);
    action.sa_handler = SIG_DFL;
    sigaction(number, &action, NULL);
    sigset_t one;
    sigemptyset(&one);
    sigaddset(&one, number);
    pthread_sigmask(SIG_UNBLOCK, &one, NULL);
    kill(getpid(), number);
}

// ---- Service managers ------------------------------------------------------

// Windows' alone.
static int service_control(int call) {
    (void)call;
    return 3;
}
