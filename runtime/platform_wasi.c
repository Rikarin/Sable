// The Sable runtime's platform layer for WebAssembly under WASI (preview 1, and 2),
// with wasi-libc: what platform.h says each platform gives the rest.
//
// A WASI module has one thread (PLATFORM_THREADS is 0): the executor runs
// every task on the main thread, as SABLE_WORKERS=0 does elsewhere, and
// work for the blocking pool runs where it is asked for. Built for
// wasm32-wasip1-threads (SABLE_WASI_THREADS) it has wasi-libc's pthreads:
// each thread an instance of the module the engine starts on its shared
// memory, the executor's pool and Thread as elsewhere — but a thread's
// stack is from the heap, with nothing below it to stop an overflow.
// Preview 1 opens no socket of its own, so there is no reactor: Sable.Net's
// TCP fails to listen or connect, and a sleeping task's wait is a sleep
// (with threads, the pool's timekeeper's). Built for wasm32-wasip2
// (SABLE_WASI_SOCKETS), a component, it has wasi:sockets' TCP, through
// wasi-libc's POSIX calls, and a reactor on poll() over its pollables.
// Nor are there processes, signals or a stack to watch: a trap names no
// frames, and the link puts the stack first in memory, so that running
// off its end is an out-of-bounds access, which the engine stops.

#include <dirent.h>
#include <malloc.h>
#include <sched.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <wasi/api.h>
#include <sys/socket.h>

// Preview 2's wasi-libc has POSIX's sockets, over wasi:sockets.
#if defined(__wasip2__) || defined(__wasilibc_use_wasip2)
#define SABLE_WASI_SOCKETS 1
#include <netdb.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
// musl's header declares it only for _GNU_SOURCE; wasi-libc has it either way.
int accept4(int socket, struct sockaddr *restrict address, socklen_t *restrict length, int flags);
#else
#define SABLE_WASI_SOCKETS 0
#endif

// A destructor: run as the program exits, after main returns or exit is called.
#define SABLE_AT_EXIT(name) __attribute__((destructor)) static void name(void)

// ---- Traps -------------------------------------------------------------------

// WebAssembly cannot walk its own stack: the engine names the frames of a
// trap it stops, not the program.
static int capture_frames(void **frames, int capacity) {
    (void)frames;
    (void)capacity;
    return 0;
}

static void name_frame(void *frame, char *text, size_t size) {
    name_frame_placed(frame, text, size, NULL);
}

static void name_frame_placed(void *frame, char *text, size_t size, FramePlace *place) {
    (void)symbol_demangle; // no symbols to read back
    if (place != NULL) {
        memset(place, 0, sizeof *place);
    }

    snprintf(text, size, "%p", frame);
}

// The engine runs the program; nothing debugs it from inside, as a
// debugger traces a process (Debugger.isAttached).
bool sable_debugger_attached(void) {
    return false;
}

// One thread, which gives nothing back meanwhile.
static bool copy_if_mapped(void *to, const void *from, size_t size) {
    memcpy(to, from, size);
    return true;
}

static void each_thread_frames(void (*told)(void **frames, int count, bool waits, uintptr_t thread)) {
    (void)told;
}

// No thread is told of by it.
static uintptr_t own_thread(void) {
    return 1;
}

__attribute__((unused)) static void serves_tool(bool serves) {
    (void)serves;
}

// _Exit is all there is, and enough: no thread, and no library loaded.
_Noreturn static void stop_at_once(int status) {
    _Exit(status);
}

static void trap_note(const char *message, size_t length, const char *site) {
    (void)message, (void)length, (void)site;
}

// A trap ends the module with an 'unreachable', as abort() does: the
// engine stops it, and wasmtime exits as POSIX reports an abort, status
// 134 (3 on Windows), after the trap's own report. An exit with that
// status would not do: WASI's proc_exit takes a status below 126 only,
// and wasmtime takes any other for an error of its own, status 1.
_Noreturn static void stop_trapped(void) {
    fflush(stderr);
    __builtin_trap();
}

// There is no crash reporter to keep quiet: the engine says the trap.
static void expect_trap(void) {
}

static void platform_start(void) {
}

// ---- Memory ----------------------------------------------------------------

// From the C library's heap, aligned to its size: linear memory grows and
// never shrinks, so there is nothing to map or give back but to it.
static void *map_slabs(size_t size, int *count) {
    *count = 1;
    void *slab = aligned_alloc(size, size);
    if (slab != NULL) {
        memset(slab, 0, size);
    }

    return slab;
}

static void unmap_slab(void *slab, size_t size) {
    (void)size;
    free(slab);
}

static inline void *alloc_aligned(size_t alignment, size_t size) {
    void *block = NULL;
    return posix_memalign(&block, alignment, size) == 0 ? block : NULL;
}

static inline void free_aligned(void *block) {
    free(block);
}

static inline size_t block_size(void *block) {
    return malloc_usable_size(block);
}

// Linear memory never shrinks: its size now is the most there has been.
static int64_t peak_memory(void) {
    return (int64_t)__builtin_wasm_memory_size(0) * 65536;
}

// Linear memory is all the process holds.
static int64_t resident_memory(void) {
    return (int64_t)__builtin_wasm_memory_size(0) * 65536;
}

static int64_t processor_time(bool children) {
    (void)children;
    return -1;
}

static int64_t hardware_counter(bool cycles) {
    (void)cycles;
    return -1;
}

// ---- Time (Sable.Time's floor) ------------------------------------------

int64_t sable_time_monotonic(void) {
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
}

// WASI has one monotonic clock, and does not say whether it stops in a sleep.
int64_t sable_time_suspending(void) {
    return sable_time_monotonic();
}

int64_t sable_time_wall_clock(void) {
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
}

void sable_time_sleep(int64_t nanoseconds) {
    if (nanoseconds <= 0) {
        return;
    }

    struct timespec wait = { (time_t)(nanoseconds / 1000000000), (long)(nanoseconds % 1000000000) };
    while (nanosleep(&wait, &wait) != 0 && errno == EINTR) {
    }
}

// ---- Threads ---------------------------------------------------------------

#if SABLE_WASI_THREADS
// wasi-libc's pthreads, as POSIX's: a timed wait counts on the monotonic clock.
static void mutex_init(PlatformMutex *mutex) {
    pthread_mutex_init(mutex, NULL);
}

static void mutex_lock(PlatformMutex *mutex) {
    pthread_mutex_lock(mutex);
}

static void mutex_unlock(PlatformMutex *mutex) {
    pthread_mutex_unlock(mutex);
}

static bool mutex_try_lock(PlatformMutex *mutex) {
    return pthread_mutex_trylock(mutex) == 0;
}

static bool mutex_looks_free(PlatformMutex *mutex) {
    (void)mutex;
    return true;
}

static void condition_init(PlatformCondition *condition) {
    pthread_condattr_t attributes;
    pthread_condattr_init(&attributes);
    pthread_condattr_setclock(&attributes, CLOCK_MONOTONIC);
    pthread_cond_init(condition, &attributes);
    pthread_condattr_destroy(&attributes);
}

static void condition_wait(PlatformCondition *condition, PlatformMutex *mutex, int64_t until) {
    if (until < 0) {
        pthread_cond_wait(condition, mutex);
        return;
    }

    struct timespec deadline = { (time_t)(until / 1000000000), (long)(until % 1000000000) };
    pthread_cond_timedwait(condition, mutex, &deadline);
}

static void condition_signal(PlatformCondition *condition) {
    pthread_cond_signal(condition);
}

static void condition_broadcast(PlatformCondition *condition) {
    pthread_cond_broadcast(condition);
}

static void mutex_destroy(PlatformMutex *mutex) {
    pthread_mutex_destroy(mutex);
}

static void condition_destroy(PlatformCondition *condition) {
    pthread_cond_destroy(condition);
}

typedef struct ThreadStart {
    void (*run)(void *argument);
    void *argument;
} ThreadStart;

static void *thread_main(void *pointer) {
    ThreadStart start = *(ThreadStart *)pointer;
    free(pointer);
    start.run(start.argument);
    return NULL;
}

static _Thread_local int thread_start_failure;

static int thread_start_error(char **text) {
    *text = copy_text(strerror(thread_start_failure));
    return thread_start_failure;
}

// The stack is the heap's, in linear memory shared by every thread: as
// large as asked, which is as large as the main thread's for a task's calls.
static bool thread_start_sized(void (*run)(void *argument), void *argument, size_t stack) {
    ThreadStart *start = malloc(sizeof *start);
    if (start == NULL) {
        thread_start_failure = ENOMEM;
        return false;
    }

    start->run = run;
    start->argument = argument;
    enum { LEAST = 256 * 1024 };
    pthread_attr_t attributes;
    pthread_attr_init(&attributes);
    pthread_attr_setdetachstate(&attributes, PTHREAD_CREATE_DETACHED);
    pthread_t thread;
    thread_start_failure = pthread_attr_setstacksize(&attributes, stack < LEAST ? LEAST : stack);
    if (thread_start_failure == 0) {
        thread_start_failure = pthread_create(&thread, &attributes, thread_main, start);
    }

    pthread_attr_destroy(&attributes);
    if (thread_start_failure != 0) {
        free(start);
    }

    return thread_start_failure == 0;
}

static bool thread_start(void (*run)(void *argument), void *argument) {
    return thread_start_sized(run, argument, THREAD_STACK);
}
#else
// One thread: a mutex is never held by another, and a condition never
// signaled by one. A wait with a time is a sleep until then; one without
// would never end, since no other thread is there to signal it.
static void mutex_init(PlatformMutex *mutex) {
    mutex->held = 0;
}

// So one found held is held by whoever asks for it, further up its own calls,
// and would never be let go of: what other systems wait for for ever.
static void mutex_lock(PlatformMutex *mutex) {
    if (mutex->held) {
        sable_trap("a lock is taken that is held already: with one thread running every task, it would never be released");
    }

    mutex->held = 1;
}

static void mutex_unlock(PlatformMutex *mutex) {
    mutex->held = 0;
}

static bool mutex_try_lock(PlatformMutex *mutex) {
    if (mutex->held) {
        return false;
    }
    mutex->held = 1;
    return true;
}

static bool mutex_looks_free(PlatformMutex *mutex) {
    return !mutex->held;
}

static void condition_init(PlatformCondition *condition) {
    condition->signaled = 0;
}

static void condition_wait(PlatformCondition *condition, PlatformMutex *mutex, int64_t until) {
    (void)mutex;
    if (condition->signaled) {
        condition->signaled = 0;
        return;
    }

    if (until < 0) {
        sable_trap("every task is waiting: the program cannot go on");
    }

    sable_time_sleep(until - sable_time_monotonic());
}

static void condition_signal(PlatformCondition *condition) {
    condition->signaled = 1;
}

static void condition_broadcast(PlatformCondition *condition) {
    condition->signaled = 1;
}

static void mutex_destroy(PlatformMutex *mutex) {
    (void)mutex;
}

static void condition_destroy(PlatformCondition *condition) {
    (void)condition;
}

static int thread_start_error(char **text) {
    *text = copy_text(strerror(ENOTSUP));
    return ENOTSUP;
}

static bool thread_start(void (*run)(void *argument), void *argument) {
    (void)run;
    (void)argument;
    return false;
}

static bool thread_start_sized(void (*run)(void *argument), void *argument, size_t stack) {
    (void)stack;
    return thread_start(run, argument);
}
#endif

static void thread_set_name(const char *name) {
    (void)name;
}

// Unsupported: the engine runs its threads as it will.
static bool thread_set_priority(int priority) {
    (void)priority;
    return false;
}

static int thread_priority(void) {
    return 0;
}

static bool thread_set_affinity(const int32_t *processors, int32_t count) {
    (void)processors;
    (void)count;
    return false;
}

static bool thread_affinity_possible(const int32_t *processors, int32_t count) {
    (void)processors;
    (void)count;
    return false;
}

static int32_t thread_affinity(int32_t **processors) {
    *processors = NULL;
    return 0;
}

static bool topology_read(Topology *topology) {
    (void)topology;
    return false;
}

#if SABLE_WASI_THREADS
// What wasi-libc says, which no WASI call tells it: at least one.
static int processor_count(void) {
    long count = sysconf(_SC_NPROCESSORS_ONLN);
    return count < 1 ? 1 : (int)count;
}

static void thread_yield(void) {
    sched_yield();
}

// WebAssembly's own instructions, as wasi-libc's locks wait. They trap on a
// page's main thread, which never comes here: a browser's module has no
// threads (NativeTarget.clangFlags gives '-pthread' to WASI's alone), and the
// functions of the other branch, which do nothing.
static void word_wait(int32_t *word, int32_t expected, int64_t nanoseconds) {
    __builtin_wasm_memory_atomic_wait32(word, expected, nanoseconds);
}

static void word_wake(int32_t *word) {
    __builtin_wasm_memory_atomic_notify(word, 1);
}

static bool process_barrier(void) {
    return false;
}

static void foreign_thread_end(void *pointer); // foreign.c

static pthread_key_t foreign_key;

static void foreign_key_make(void) {
    if (pthread_key_create(&foreign_key, foreign_thread_end) != 0) {
        sable_trap("no thread key is left");
    }
}

static void platform_at_thread_exit(void *value) {
    static pthread_once_t once = PTHREAD_ONCE_INIT;
    pthread_once(&once, foreign_key_make);
    pthread_setspecific(foreign_key, value);
}
#else
static int processor_count(void) {
    return 1;
}

static void thread_yield(void) {
}

// One thread never meets a lock it does not hold itself.
static void word_wait(int32_t *word, int32_t expected, int64_t nanoseconds) {
    (void)word;
    (void)expected;
    (void)nanoseconds;
}

static void word_wake(int32_t *word) {
    (void)word;
}

static bool process_barrier(void) {
    return false;
}

// One thread, the runtime's own: none to wait for the end of.
static void platform_at_thread_exit(void *value) {
    (void)value;
}
#endif

// ---- Libraries ---------------------------------------------------------------

// A module is whole as it is linked: none is loaded as it runs.
static void *library_open(const char *path, int flags, char **message) {
    (void)path;
    (void)flags;
    *message = copy_text("libraries are not loaded under WASI: unsupported");
    return NULL;
}

static bool library_symbol(void *library, const char *name, void **address, char **message) {
    (void)library;
    (void)name;
    *address = NULL;
    *message = copy_text("libraries are not loaded under WASI: unsupported");
    return false;
}

static void library_close(void *library) {
    (void)library;
}

static bool library_bounds(void *library, const void *inside, uintptr_t *low, uintptr_t *high) {
    (void)library, (void)inside, (void)low, (void)high;
    return false;
}

// ---- The I/O reactor -------------------------------------------------------

// WASI preview 2 (wasm32-wasip2, SABLE_WASI_SOCKETS) has sockets,
// wasi:sockets, which wasi-libc gives as POSIX's: socket, bind, listen,
// accept, connect, send, recv, and poll over wasi:io's pollables. Preview 1
// can open none — it can only accept on a listener the engine opened, which
// nothing here is given — so there sockets are unsupported and a module has
// no reactor: a sleeping task's wait is a sleep.
#if SABLE_WASI_SOCKETS

// poll() is level-triggered, and the reactor is to be edge-triggered. So
// each socket's directions are armed: a direction reported is disarmed
// until a call that way finds the socket would block (socket_rearm), which
// is when an edge-triggered reactor would next say it. Preview 2 has one
// thread, so neither the table nor a wake needs a lock: a wake is asked for
// only by the thread that would be in reactor_wait.
typedef struct WatchedSocket {
    int fd;
    int armed; // REACTOR_*
    void *key;
} WatchedSocket;

static WatchedSocket *watched;
static int watched_count, watched_capacity;

// Where in the table the next look begins: after the last socket reported. A
// look reports only so many, and one that began at the first each time would
// never come to those behind as many that are ready again and again.
static int watched_first;
static bool reactor_woken;

static bool reactor_open(void) {
    return true;
}

static WatchedSocket *watched_find(int fd) {
    for (int i = 0; i < watched_count; i++) {
        if (watched[i].fd == fd) {
            return &watched[i];
        }
    }

    return NULL;
}

static bool reactor_add(PlatformSocket socket, void *key) {
    if (watched_count == watched_capacity) {
        int capacity = watched_capacity == 0 ? 16 : watched_capacity * 2;
        WatchedSocket *more = realloc(watched, (size_t)capacity * sizeof *more);
        if (more == NULL) {
            reactor_refusal = ENOMEM;
            return false;
        }

        watched = more;
        watched_capacity = capacity;
    }

    // Both ways, so that what it is ready for already is said.
    watched[watched_count++] = (WatchedSocket){ .fd = (int)socket, .armed = REACTOR_READABLE | REACTOR_WRITABLE, .key = key };
    return true;
}

static void reactor_remove(PlatformSocket socket) {
    WatchedSocket *found = watched_find((int)socket);
    if (found != NULL) {
        *found = watched[--watched_count];
    }
}

// A call on the socket found it would block that way: the reactor is to
// say when it is ready again.
static void socket_rearm(PlatformSocket socket, int direction) {
    WatchedSocket *found = watched_find((int)socket);
    if (found != NULL) {
        found->armed |= direction;
    }
}

static int reactor_wait(ReactorEvent *events, int capacity, int64_t until) {
    if (reactor_woken) {
        reactor_woken = false;
        return 0;
    }

    int timeout = -1;
    if (until >= 0) {
        int64_t left = until - sable_time_monotonic();
        // Milliseconds, rounded up: never woken before the deadline.
        timeout = left <= 0 ? 0 : left / 1000000 >= INT32_MAX ? INT32_MAX : (int)((left + 999999) / 1000000);
    }

    // Each socket asked about, from 'watched_first' round, and after them where
    // in the table each is.
    struct pollfd *polled = watched_count == 0 ? NULL : malloc((size_t)watched_count * (sizeof *polled + sizeof(int)));
    if (watched_count > 0 && polled == NULL) {
        sable_trap("out of memory");
    }

    int *places = polled == NULL ? NULL : (int *)(void *)(polled + watched_count);
    int count = 0;
    for (int step = 0; step < watched_count; step++) {
        int i = (int)(((int64_t)watched_first + step) % watched_count);
        int armed = watched[i].armed;
        if (armed != 0) {
            places[count] = i;
            polled[count++] = (struct pollfd){
                .fd = watched[i].fd,
                .events = (short)((armed & REACTOR_READABLE ? POLLIN : 0) | (armed & REACTOR_WRITABLE ? POLLOUT : 0)),
            };
        }
    }

    // Nothing armed: a wait is a sleep until then, or none at all.
    int ready;
    if (count == 0) {
        if (timeout > 0) {
            sable_time_sleep(until - sable_time_monotonic());
        }

        ready = 0;
    } else {
        ready = poll(polled, (nfds_t)count, timeout);
    }

    int n = 0;
    for (int i = 0; i < count && ready > 0 && n < capacity; i++) {
        short what = polled[i].revents;
        WatchedSocket *socket = &watched[places[i]];
        // A hang-up or an error is readiness too: the call made next says what it is.
        int now = (what & (POLLIN | POLLHUP | POLLERR) ? REACTOR_READABLE : 0) | (what & (POLLOUT | POLLHUP | POLLERR) ? REACTOR_WRITABLE : 0);
        now &= socket->armed;
        if (now != 0) {
            socket->armed &= ~now;
            events[n].key = socket->key;
            events[n].events = now;
            n++;
            watched_first = places[i] + 1;
        }
    }

    free(polled);
    return n;
}

static void reactor_wake(void) {
    reactor_woken = true;
}

static void reactor_arm(PlatformSocket socket, void *key, int events) {
    (void)socket;
    (void)key;
    (void)events;
}

// ---- Sockets -----------------------------------------------------------------

// TCP and UDP over IPv4 and IPv6; never Unix domain sockets, multicast,
// broadcast, linger or a port shared, which WASI has not: those fail as
// unsupported.

// What the system said of the last call that failed, as the library tells
// failures apart. wasi-libc has WASI's codes, which are fewer than POSIX's.
static int socket_error_kind(int code) {
    switch (code) {
        case ECONNRESET: case EPIPE: case ENOTCONN: case ECONNABORTED: case ENETRESET: return NET_ERROR_DISCONNECTED;
        case ECONNREFUSED: return NET_ERROR_REFUSED;
        case ETIMEDOUT: return NET_ERROR_TIMED_OUT;
        case ENETUNREACH: case EHOSTUNREACH: case ENETDOWN: case EADDRNOTAVAIL: return NET_ERROR_UNREACHABLE;
        case EADDRINUSE: return NET_ERROR_IN_USE;
        case EACCES: case EPERM: return NET_ERROR_PERMISSION;
#ifdef ENOTCAPABLE
        // The engine was not given the network.
        case ENOTCAPABLE: return NET_ERROR_PERMISSION;
#endif
        case EMFILE: case ENFILE: case ENOBUFS: case ENOMEM: return NET_ERROR_TRY_LATER;
        case EINVAL: case EDESTADDRREQ: case EISCONN: return NET_ERROR_INVALID;
        case EMSGSIZE: return NET_ERROR_TOO_LONG;
        case ENOTSUP: case ENOPROTOOPT: case EAFNOSUPPORT: case EPROTONOSUPPORT: case EPROTOTYPE: case ENOSYS: return NET_ERROR_UNSUPPORTED;
        default: return NET_ERROR_OTHER;
    }
}

static int socket_fail(void) {
    net_last_failure.code = errno;
    net_last_failure.kind = socket_error_kind(errno);
    return IO_FAILED;
}

static int socket_fail_as(int kind) {
    net_last_failure.code = 0;
    net_last_failure.kind = kind;
    return IO_FAILED;
}

static int socket_unsupported(void) {
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

// Would block: so said, and the reactor told to say when it no longer does.
static int64_t socket_blocked(PlatformSocket socket, int direction) {
    if (errno == EAGAIN || errno == EWOULDBLOCK) {
        socket_rearm(socket, direction);
        return IO_WOULD_BLOCK;
    }

    return socket_fail();
}

// The address as the system takes it: its length, or 0 for one it cannot.
static socklen_t socket_address(const PlatformAddress *address, struct sockaddr_storage *to) {
    memset(to, 0, sizeof *to);
    if (address->family == NET_IPV4) {
        struct sockaddr_in *at = (struct sockaddr_in *)to;
        at->sin_family = AF_INET;
        at->sin_port = htons((uint16_t)address->port);
        at->sin_addr.s_addr = htonl((uint32_t)address->low);
        return sizeof *at;
    }

    if (address->family == NET_IPV6) {
        struct sockaddr_in6 *at = (struct sockaddr_in6 *)to;
        at->sin6_family = AF_INET6;
        at->sin6_port = htons((uint16_t)address->port);
        at->sin6_scope_id = address->scope;
        for (int i = 0; i < 8; i++) {
            at->sin6_addr.s6_addr[i] = (uint8_t)(address->high >> (56 - 8 * i));
            at->sin6_addr.s6_addr[8 + i] = (uint8_t)(address->low >> (56 - 8 * i));
        }

        return sizeof *at;
    }

    return 0;
}

static void socket_address_from(const struct sockaddr_storage *from, socklen_t length, PlatformAddress *address) {
    memset(address, 0, sizeof *address);
    if (length >= (socklen_t)sizeof(struct sockaddr_in) && from->ss_family == AF_INET) {
        const struct sockaddr_in *at = (const struct sockaddr_in *)from;
        address->family = NET_IPV4;
        address->port = ntohs(at->sin_port);
        address->low = ntohl(at->sin_addr.s_addr);
    } else if (length >= (socklen_t)sizeof(struct sockaddr_in6) && from->ss_family == AF_INET6) {
        const struct sockaddr_in6 *at = (const struct sockaddr_in6 *)from;
        address->family = NET_IPV6;
        address->port = ntohs(at->sin6_port);
        address->scope = at->sin6_scope_id;
        for (int i = 0; i < 8; i++) {
            address->high = address->high << 8 | at->sin6_addr.s6_addr[i];
            address->low = address->low << 8 | at->sin6_addr.s6_addr[8 + i];
        }
    }
}

static bool socket_set(int fd, int level, int name, int value) {
    return setsockopt(fd, level, name, &value, sizeof value) == 0;
}

static int socket_give_up(int fd) {
    int code = errno;
    close(fd);
    errno = code;
    return socket_fail();
}

// A nonblocking socket of the kind (SOCK_STREAM, SOCK_DGRAM) for the
// address's family; or -1.
static int socket_open(const PlatformAddress *address, int kind) {
    return socket(address->family == NET_IPV4 ? AF_INET : AF_INET6, kind | SOCK_NONBLOCK, 0);
}

// A socket of the kind bound to the address; or IO_FAILED. A port is taken
// again while connections of the last on it close, as wasi:sockets has
// every bind do: SO_REUSEADDR is not asked for, and no two sockets share a
// port. An IPv6 socket takes IPv6 alone, which is WASI's default; asked to
// take IPv4 too, it says whether it can.
static int socket_bound(const PlatformAddress *address, int kind, int flags) {
    struct sockaddr_storage at;
    socklen_t length = socket_address(address, &at);
    if (length == 0 || (flags & (NET_REUSE_ADDRESS | NET_REUSE_PORT))) {
        return socket_unsupported();
    }

    int fd = socket_open(address, kind);
    if (fd < 0) {
        return socket_fail();
    }

    if (address->family == NET_IPV6 && !socket_set(fd, IPPROTO_IPV6, IPV6_V6ONLY, !(flags & NET_DUAL_STACK)) && (flags & NET_DUAL_STACK)) {
        return socket_give_up(fd);
    }

    if (bind(fd, (struct sockaddr *)&at, length) != 0) {
        return socket_give_up(fd);
    }

    return fd;
}

static PlatformSocket socket_listen(const PlatformAddress *address, int backlog, int flags) {
    int fd = socket_bound(address, SOCK_STREAM, flags);
    if (fd < 0) {
        return fd;
    }

    if (listen(fd, backlog) != 0) {
        return socket_give_up(fd);
    }

    return fd;
}

static PlatformSocket socket_accept(PlatformSocket listener, PlatformAddress *peer) {
    for (;;) {
        struct sockaddr_storage from;
        socklen_t length = sizeof from;
        memset(&from, 0, sizeof from);
        int fd = accept4((int)listener, (struct sockaddr *)&from, &length, SOCK_NONBLOCK);
        if (fd >= 0) {
            socket_set(fd, IPPROTO_TCP, TCP_NODELAY, 1);
            socket_address_from(&from, length, peer);
            return fd;
        }

        // A connection that went before it was accepted is the next one's turn.
        if (errno == EINTR || errno == ECONNABORTED) {
            continue;
        }

        return socket_blocked(listener, REACTOR_READABLE);
    }
}

static PlatformSocket socket_connect(const PlatformAddress *address, const PlatformAddress *from) {
    struct sockaddr_storage to;
    socklen_t length = socket_address(address, &to);
    if (length == 0) {
        return address->family == NET_UNIX ? socket_unsupported() : socket_fail_as(NET_ERROR_INVALID);
    }

    int fd = socket_open(address, SOCK_STREAM);
    if (fd < 0) {
        return socket_fail();
    }

    if (from != NULL) {
        struct sockaddr_storage at;
        socklen_t own = socket_address(from, &at);
        if (own == 0 || bind(fd, (struct sockaddr *)&at, own) != 0) {
            return socket_give_up(fd);
        }
    }

    if (connect(fd, (struct sockaddr *)&to, length) != 0 && errno != EINPROGRESS && errno != EINTR) {
        return socket_give_up(fd);
    }

    socket_set(fd, IPPROTO_TCP, TCP_NODELAY, 1);
    return fd;
}

static int socket_connected(PlatformSocket socket) {
    // wasi-libc finishes the connection as poll finds it writable, and keeps
    // how it went for SO_ERROR.
    int error = 0;
    socklen_t length = sizeof error;
    if (getsockopt((int)socket, SOL_SOCKET, SO_ERROR, &error, &length) == 0 && error != 0) {
        errno = error;
        return socket_fail();
    }

    struct sockaddr_storage peer;
    socklen_t peer_length = sizeof peer;
    if (getpeername((int)socket, (struct sockaddr *)&peer, &peer_length) == 0) {
        return 0;
    }

    int code = errno;
    struct pollfd now = { .fd = (int)socket, .events = POLLOUT };
    if (poll(&now, 1, 0) == 0) {
        socket_rearm(socket, REACTOR_WRITABLE);
        return IO_WOULD_BLOCK;
    }

    // Finished by that poll, perhaps: how it went.
    error = 0;
    length = sizeof error;
    if (getsockopt((int)socket, SOL_SOCKET, SO_ERROR, &error, &length) == 0 && error != 0) {
        errno = error;
        return socket_fail();
    }

    peer_length = sizeof peer;
    if (getpeername((int)socket, (struct sockaddr *)&peer, &peer_length) == 0) {
        return 0;
    }

    errno = code;
    return socket_fail();
}

// Unix's are not WASI's, nor several sockets on one port (for multicast).
static PlatformSocket socket_datagram(const PlatformAddress *address, int flags) {
    return socket_bound(address, SOCK_DGRAM, flags);
}

static int socket_connect_datagram(PlatformSocket socket, const PlatformAddress *address) {
    struct sockaddr_storage to;
    socklen_t length = socket_address(address, &to);
    if (length == 0) {
        return socket_unsupported();
    }

    return connect((int)socket, (struct sockaddr *)&to, length) == 0 ? 0 : socket_fail();
}

static int64_t socket_read(PlatformSocket socket, void *bytes, int64_t size) {
    for (;;) {
        ssize_t got = recv((int)socket, bytes, (size_t)size, 0);
        if (got >= 0) {
            return got;
        }

        if (errno != EINTR) {
            return socket_blocked(socket, REACTOR_READABLE);
        }
    }
}

static int64_t socket_write(PlatformSocket socket, const void *bytes, int64_t size) {
    for (;;) {
        ssize_t sent = send((int)socket, bytes, (size_t)size, 0);
        if (sent >= 0) {
            return sent;
        }

        if (errno != EINTR) {
            return socket_blocked(socket, REACTOR_WRITABLE);
        }
    }
}

static int64_t socket_peek(PlatformSocket socket, void *bytes, int64_t size) {
    (void)socket;
    (void)bytes;
    (void)size;
    return socket_unsupported();
}

// One at a time: what is left is written by the calls after.
static int64_t socket_write_parts(PlatformSocket socket, const NetPart *parts, int count) {
    (void)count;
    return socket_write(socket, (const void *)(intptr_t)parts[0].address, parts[0].size);
}

static int64_t socket_send_to(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address, uint8_t ecn, int64_t segment) {
    (void)ecn;
    if (segment > 0) {
        return socket_fail_as(NET_ERROR_UNSUPPORTED);
    }

    struct sockaddr_storage to;
    socklen_t length = 0;
    if (address->family != NET_NONE) {
        length = socket_address(address, &to);
        if (length == 0) {
            return socket_unsupported();
        }
    }

    for (;;) {
        ssize_t sent = sendto((int)socket, bytes, (size_t)size, 0, length == 0 ? NULL : (struct sockaddr *)&to, length);
        if (sent >= 0) {
            return sent;
        }

        if (errno != EINTR) {
            return socket_blocked(socket, REACTOR_WRITABLE);
        }
    }
}

// wasi-libc has no recvmsg, and so no MSG_TRUNC: a datagram is taken whole,
// into room for the longest there is, and cut to 'size' here, which says
// whether it was. One thread, so the room is the runtime's own.
static char datagram_room[65536];

static int64_t socket_receive(PlatformSocket socket, void *bytes, int64_t size, PlatformAddress *from, bool *truncated, uint8_t *ecn, int64_t *segment) {
    *ecn = 0;
    *segment = 0;
    for (;;) {
        struct sockaddr_storage address;
        socklen_t length = sizeof address;
        memset(&address, 0, sizeof address);
        ssize_t got = recvfrom((int)socket, datagram_room, sizeof datagram_room, 0, (struct sockaddr *)&address, &length);
        if (got >= 0) {
            socket_address_from(&address, length, from);
            *truncated = got > size;
            int64_t kept = got > size ? size : got;
            memcpy(bytes, datagram_room, (size_t)kept);
            return kept;
        }

        if (errno != EINTR) {
            return socket_blocked(socket, REACTOR_READABLE);
        }
    }
}

static bool socket_name(PlatformSocket socket, bool peer, PlatformAddress *address) {
    struct sockaddr_storage at;
    socklen_t length = sizeof at;
    memset(&at, 0, sizeof at);
    if ((peer ? getpeername : getsockname)((int)socket, (struct sockaddr *)&at, &length) != 0) {
        socket_fail();
        return false;
    }

    socket_address_from(&at, length, address);
    return true;
}

// The level and name of an option wasi:sockets has; false for one it has not.
static bool socket_option_of(int fd, int option, int *level, int *name) {
    struct sockaddr_storage at;
    socklen_t length = sizeof at;
    memset(&at, 0, sizeof at);
    if (getsockname(fd, (struct sockaddr *)&at, &length) != 0) {
        socket_fail();
        return false;
    }

    bool six = at.ss_family == AF_INET6;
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
        case NET_OPTION_IPV6_ONLY: *level = IPPROTO_IPV6; *name = IPV6_V6ONLY; return true;
        default: socket_unsupported(); return false;
    }
}

static bool socket_set_option(PlatformSocket socket, int option, int64_t value) {
    if (value < INT32_MIN || value > INT32_MAX) {
        socket_fail_as(NET_ERROR_INVALID);
        return false;
    }

    int level, name;
    if (!socket_option_of((int)socket, option, &level, &name)) {
        return false;
    }

    if (!socket_set((int)socket, level, name, (int)value)) {
        socket_fail();
        return false;
    }

    return true;
}

static bool socket_get_option(PlatformSocket socket, int option, int64_t *value) {
    int level, name;
    if (!socket_option_of((int)socket, option, &level, &name)) {
        return false;
    }

    int got = 0;
    socklen_t length = sizeof got;
    if (getsockopt((int)socket, level, name, &got, &length) != 0) {
        socket_fail();
        return false;
    }

    *value = got;
    return true;
}

static bool socket_membership(PlatformSocket socket, bool join, const PlatformAddress *group, uint32_t index) {
    (void)socket;
    (void)join;
    (void)group;
    (void)index;
    socket_unsupported();
    return false;
}

static void socket_shutdown(PlatformSocket socket, bool writing) {
    shutdown((int)socket, writing ? SHUT_WR : SHUT_RD);
}

static void socket_close(PlatformSocket socket) {
    close((int)socket);
}

static int unix_datagram_send(const char *name, size_t name_length, const void *bytes, size_t length) {
    (void)name, (void)name_length, (void)bytes, (void)length;
    return 1;
}

// wasi:sockets' ip-name-lookup, which the engine may refuse
// ('wasmtime run -S allow-ip-name-lookup=y' allows it).
static NetFailure resolver_failure(int error, int number) {
    switch (error) {
        case EAI_NONAME:
#ifdef EAI_NODATA
#if EAI_NODATA != EAI_NONAME
        case EAI_NODATA:
#endif
#endif
        case EAI_FAMILY:
            return (NetFailure) { NET_ERROR_NOT_FOUND, error };
        case EAI_AGAIN:
            return (NetFailure) { NET_ERROR_TRY_LATER, error };
        case EAI_SYSTEM: {
            // Out of descriptors is no lookup that ran out of time.
            int kind = socket_error_kind(number);
            return (NetFailure) { kind == NET_ERROR_TRY_LATER ? NET_ERROR_OTHER : kind, number };
        }
        default:
            return (NetFailure) { NET_ERROR_RESOLVER, error };
    }
}

static int host_resolve(const char *host, int family, PlatformAddress **addresses, NetFailure *failure) {
    *addresses = NULL;
    struct addrinfo hints = { 0 };
    hints.ai_family = family == NET_IPV4 ? AF_INET : family == NET_IPV6 ? AF_INET6 : AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    struct addrinfo *found = NULL;
    int error = getaddrinfo(host, NULL, &hints, &found);
    if (error != 0) {
        *failure = resolver_failure(error, errno);
        return -1;
    }

    int count = 0;
    for (struct addrinfo *at = found; at != NULL; at = at->ai_next) {
        count++;
    }

    PlatformAddress *all = calloc((size_t)count + 1, sizeof *all);
    if (all == NULL) {
        sable_trap("out of memory");
    }

    int n = 0;
    for (struct addrinfo *at = found; at != NULL; at = at->ai_next) {
        struct sockaddr_storage address;
        memset(&address, 0, sizeof address);
        if (at->ai_addrlen <= sizeof address) {
            memcpy(&address, at->ai_addr, at->ai_addrlen);
            socket_address_from(&address, at->ai_addrlen, &all[n]);
            n += all[n].family == NET_IPV4 || all[n].family == NET_IPV6 ? 1 : 0;
        }
    }

    freeaddrinfo(found);
    *addresses = all;
    return n;
}

#else

// ---- Preview 1: no reactor, and no sockets ------------------------------------

// None: no socket is ever added (socket_listen and socket_connect fail).
static bool reactor_open(void) {
    return false;
}

// What the reactor's reason is as a socket's failure: it is never there, and
// gives none.
static int socket_error_kind(int code) {
    (void)code;
    return NET_ERROR_UNSUPPORTED;
}

static bool reactor_add(PlatformSocket socket, void *key) {
    (void)socket;
    (void)key;
    return false;
}

static void reactor_remove(PlatformSocket socket) {
    (void)socket;
}

static int reactor_wait(ReactorEvent *events, int capacity, int64_t until) {
    (void)events;
    (void)capacity;
    if (until > 0) {
        sable_time_sleep(until - sable_time_monotonic());
    }

    return 0;
}

static void reactor_wake(void) {
}

static void reactor_arm(PlatformSocket socket, void *key, int events) {
    (void)socket;
    (void)key;
    (void)events;
}

// WASI preview 1 can only accept on a socket the engine opened for the
// program; it cannot open one, nor resolve a name.
static int socket_fail_as(int kind) {
    net_last_failure.kind = kind;
    net_last_failure.code = 0;
    return IO_FAILED;
}

static int socket_unsupported(void) {
    net_last_failure.kind = NET_ERROR_UNSUPPORTED;
    net_last_failure.code = 0;
    return IO_FAILED;
}

static PlatformSocket socket_listen(const PlatformAddress *address, int backlog, int flags) {
    (void)address;
    (void)backlog;
    (void)flags;
    return socket_unsupported();
}

static PlatformSocket socket_accept(PlatformSocket listener, PlatformAddress *peer) {
    (void)listener;
    (void)peer;
    return socket_unsupported();
}

static PlatformSocket socket_connect(const PlatformAddress *address, const PlatformAddress *from) {
    (void)address;
    (void)from;
    return socket_unsupported();
}

static int socket_connected(PlatformSocket socket) {
    (void)socket;
    return socket_unsupported();
}

static PlatformSocket socket_datagram(const PlatformAddress *address, int flags) {
    (void)address;
    (void)flags;
    return socket_unsupported();
}

static int socket_connect_datagram(PlatformSocket socket, const PlatformAddress *address) {
    (void)socket;
    (void)address;
    return socket_unsupported();
}

static int64_t socket_read(PlatformSocket socket, void *bytes, int64_t size) {
    (void)socket;
    (void)bytes;
    (void)size;
    return socket_unsupported();
}

static int64_t socket_write(PlatformSocket socket, const void *bytes, int64_t size) {
    (void)socket;
    (void)bytes;
    (void)size;
    return socket_unsupported();
}

static int64_t socket_peek(PlatformSocket socket, void *bytes, int64_t size) {
    (void)socket;
    (void)bytes;
    (void)size;
    return socket_unsupported();
}

static int64_t socket_write_parts(PlatformSocket socket, const NetPart *parts, int count) {
    (void)socket;
    (void)parts;
    (void)count;
    return socket_unsupported();
}

static int64_t socket_send_to(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address, uint8_t ecn, int64_t segment) {
    (void)segment;
    (void)socket;
    (void)bytes;
    (void)size;
    (void)address;
    (void)ecn;
    return socket_unsupported();
}

static int64_t socket_receive(PlatformSocket socket, void *bytes, int64_t size, PlatformAddress *from, bool *truncated, uint8_t *ecn, int64_t *segment) {
    (void)ecn;
    (void)segment;
    (void)socket;
    (void)bytes;
    (void)size;
    (void)from;
    (void)truncated;
    return socket_unsupported();
}

static bool socket_name(PlatformSocket socket, bool peer, PlatformAddress *address) {
    (void)socket;
    (void)peer;
    (void)address;
    socket_unsupported();
    return false;
}

static bool socket_set_option(PlatformSocket socket, int option, int64_t value) {
    (void)socket;
    (void)option;
    (void)value;
    socket_unsupported();
    return false;
}

static bool socket_get_option(PlatformSocket socket, int option, int64_t *value) {
    (void)socket;
    (void)option;
    (void)value;
    socket_unsupported();
    return false;
}

static bool socket_membership(PlatformSocket socket, bool join, const PlatformAddress *group, uint32_t index) {
    (void)socket;
    (void)join;
    (void)group;
    (void)index;
    socket_unsupported();
    return false;
}

static void socket_shutdown(PlatformSocket socket, bool writing) {
    (void)socket;
    (void)writing;
}

static void socket_close(PlatformSocket socket) {
    close((int)socket);
}

static int unix_datagram_send(const char *name, size_t name_length, const void *bytes, size_t length) {
    (void)name, (void)name_length, (void)bytes, (void)length;
    return 1;
}

static NetFailure resolver_failure(int error, int number) {
    (void)number;
    return (NetFailure) { NET_ERROR_RESOLVER, error };
}

static int host_resolve(const char *host, int family, PlatformAddress **addresses, NetFailure *failure) {
    (void)host;
    (void)family;
    *addresses = NULL;
    *failure = (NetFailure) { NET_ERROR_UNSUPPORTED, 0 };
    return -1;
}
#endif

// wasi:sockets' ip-name-lookup finds addresses, and no names.
static int host_name_of(const PlatformAddress *address, char **name, NetFailure *failure) {
    (void)address;
    *name = NULL;
    *failure = (NetFailure) { NET_ERROR_UNSUPPORTED, 0 };
    return -1;
}

// WASI has no sendfile, and hands no socket down by descriptor.
static int64_t socket_send_file(PlatformSocket socket, PlatformFile file, int64_t offset, int64_t count) {
    (void)socket;
    (void)file;
    (void)offset;
    (void)count;
    return socket_unsupported();
}

static PlatformSocket socket_adopt(int descriptor, int kind) {
    (void)descriptor;
    (void)kind;
    return socket_unsupported();
}

// Nor has it Unix sockets.
static int64_t socket_write_descriptors(PlatformSocket socket, const void *bytes, int64_t size, const int32_t *descriptors, int count) {
    (void)socket;
    (void)bytes;
    (void)size;
    (void)descriptors;
    (void)count;
    return socket_unsupported();
}

static int64_t socket_read_descriptors(PlatformSocket socket, void *bytes, int64_t size, int32_t *descriptors, int room, int *count, bool *lost, PlatformAddress *from, bool *truncated) {
    (void)socket;
    (void)bytes;
    (void)size;
    (void)descriptors;
    (void)room;
    (void)from;
    (void)truncated;
    *count = 0;
    *lost = false;
    return socket_unsupported();
}

static int64_t socket_send_memory(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address) {
    (void)socket;
    (void)bytes;
    (void)size;
    (void)address;
    return socket_unsupported();
}

static int interfaces_list(PlatformInterface **interfaces) {
    *interfaces = NULL;
    return socket_unsupported();
}

static uint32_t interface_index(const char *name) {
    (void)name;
    return 0;
}

// ---- Arguments, files and the environment ----------------------------------

// The engine gives the module only the directories it is told to
// ('wasmtime run --dir'); a path elsewhere is not found.
static char **platform_arguments(int argc, char **argv, int *count) {
    *count = argc;
    return argv;
}

static FILE *open_file(const char *name, const char *mode) {
    return fopen(name, mode);
}

// One process: nothing else appends at once.
static bool append_file(const char *name, const char *bytes, size_t length) {
    FILE *file = fopen(name, "ab");
    if (file == NULL) {
        return false;
    }

    size_t written = fwrite(bytes, 1, length, file);
    return fclose(file) == 0 && written == length;
}

static char *environment_variable(const char *name) {
    const char *value = getenv(name);
    return value == NULL ? NULL : copy_text(value);
}

// ---- Processes (Sable.Process's floor) ----------------------------------

static char *current_directory(void) {
    char path[4096];
    return getcwd(path, sizeof path) == NULL ? NULL : copy_text(path);
}

// A module is no process of the system's, and has no id: 1, as the only one.
static int64_t process_id(void) {
    return 1;
}

static char *executable_path(int argc, char **argv) {
    return argc < 1 || argv[0] == NULL ? NULL : copy_text(argv[0]);
}

// ---- Randomness ----------------------------------------------------------

static bool random_bytes(void *buffer, size_t length) {
    // A host may refuse more than 64 KiB at once (a browser's does).
    uint8_t *next = buffer;
    while (length > 0) {
        size_t part = length < 65536 ? length : 65536;
        __wasi_errno_t error = __wasi_random_get(next, part);
        if (error == __WASI_ERRNO_INTR || error == __WASI_ERRNO_AGAIN) {
            continue;
        }

        if (error != 0) {
            return false;
        }

        next += part;
        length -= part;
    }

    return true;
}

// ---- File handles ---------------------------------------------------------

#include "platform_files_posix.c"
#include "platform_fs_posix.c"

// ---- Starting programs, and signals ----------------------------------------

// A WASI module cannot start a program, has no pipes, and is sent no signal.
static bool process_start(const ProcessSpec *spec, PlatformProcess *process, PlatformPipe pipes[3], ProcessError *error) {
    (void)spec;
    (void)process;
    pipes[0] = pipes[1] = pipes[2] = PIPE_NONE;
    error->kind = PROCESS_ERROR_UNSUPPORTED;
    error->code = 0;
    return false;
}

static bool process_on_end(const PlatformProcess *process, void (*ended)(void *context), void *context) {
    (void)process, (void)ended, (void)context;
    return false;
}

static void process_wait(const PlatformProcess *process) {
    (void)process;
}

static void process_reap(PlatformProcess *process, int64_t *code, int64_t *signal) {
    (void)process;
    *code = -1;
    *signal = 0;
}

static void process_let_go(PlatformProcess *process) {
    (void)process;
}

static int process_signal(const PlatformProcess *process, int signal) {
    (void)process;
    (void)signal;
    return 3;
}

static int process_kill_tree(const PlatformProcess *process) {
    (void)process;
    return 3;
}

static bool parent_watch(int64_t id, bool tree) {
    (void)id, (void)tree;
    return false;
}

static void parent_wait(int64_t id) {
    (void)id;
}

_Noreturn static void process_end_killed(bool tree) {
    (void)tree;
    __builtin_trap();
}

// Nor sees another process.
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

static int process_signal_id(int64_t id, int signal) {
    (void)id, (void)signal;
    return 3;
}

static int process_signal_group(const PlatformProcess *process, int signal) {
    (void)process, (void)signal;
    return 3;
}

// Nor opens a file with another program.
static bool process_open(const char *target, const char *verb, ProcessError *error) {
    (void)target, (void)verb;
    error->kind = PROCESS_ERROR_UNSUPPORTED;
    error->code = 0;
    return false;
}

static int64_t pipe_read(PlatformPipe pipe, void *bytes, int64_t size) {
    (void)pipe;
    (void)bytes;
    (void)size;
    return socket_unsupported();
}

static int64_t pipe_write(PlatformPipe pipe, const void *bytes, int64_t size) {
    (void)pipe;
    (void)bytes;
    (void)size;
    return socket_unsupported();
}

static void pipe_close(PlatformPipe pipe) {
    (void)pipe;
}

static bool pipe_watch(PlatformPipe pipe, void *key) {
    (void)pipe;
    (void)key;
    return false;
}

static void pipe_unwatch(PlatformPipe pipe) {
    (void)pipe;
}

static void pipes_wait(const PlatformPipe pipes[3]) {
    (void)pipes;
}

static bool signal_catch(int signal) {
    (void)signal;
    return false;
}

static void signal_let_go(int signal) {
    (void)signal;
}

static bool signal_raise(int signal) {
    (void)signal;
    return false;
}

static bool signal_ignored(int signal) {
    (void)signal;
    return false;
}

static void signal_end(int signal) {
    (void)signal;
}

// ---- Service managers ------------------------------------------------------

static int service_control(int call) {
    (void)call;
    return 3;
}

// ---- The terminal ----------------------------------------------------------

// A module is told what kind of file each of its streams is, and wasi-libc
// takes a character device that cannot seek or tell for a terminal. Its size
// is not told, nor can anything of it be changed.
static bool terminal_is(int stream) {
    return isatty(stream) == 1;
}

static bool terminal_styles(int stream) {
#if defined(SABLE_BROWSER)
    // A page's console shows no escape sequences.
    (void)stream;
    return false;
#else
    return terminal_is(stream);
#endif
}

static bool terminal_size(int stream, int *columns, int *rows) {
    (void)stream;
    (void)columns;
    (void)rows;
    return false;
}

static int terminal_mode(int mode) {
    (void)mode;
    return -1;
}

static void terminal_show(int shown) {
    (void)shown;
}

static void terminal_restore(void) {
}

__attribute__((unused)) static int64_t terminal_note_open(int64_t input, int64_t output) {
    (void)input;
    (void)output;
    return TERMINAL_NOTE_NONE;
}

__attribute__((unused)) static bool terminal_note_write(int64_t note, const char *ending, size_t ending_length, const char *resuming,
    size_t resuming_length) {
    (void)note, (void)ending, (void)ending_length, (void)resuming, (void)resuming_length;
    return true;
}

__attribute__((unused)) static bool terminal_note_is(int64_t note) {
    (void)note;
    return false;
}

__attribute__((unused)) static void terminal_note_close(int64_t note) {
    (void)note;
}

__attribute__((unused)) static void terminal_watch(void) {
}

static int terminal_read(int64_t milliseconds) {
    (void)milliseconds;
    return TERMINAL_ENDED;
}

// Input is not waited for beside anything else: it is read where it is asked
// for.
struct InputWait {
    int unused;
};

static InputWait *input_wait_open(void) {
    return NULL;
}

static bool input_wait(InputWait *wait, int64_t milliseconds) {
    (void)wait;
    (void)milliseconds;
    return true;
}

static bool input_wait_begin(InputWait *wait) {
    (void)wait;
    return true;
}

static void input_wait_end(InputWait *wait) {
    (void)wait;
}

static void input_wait_stop(InputWait *wait) {
    (void)wait;
}

static bool input_wait_stopped(const InputWait *wait) {
    (void)wait;
    return false;
}

static void input_wait_close(InputWait *wait) {
    (void)wait;
}

static bool input_is_ready(void) {
    return true;
}

// Nor has it pseudoterminals.
struct Pty {
    int unused;
};

static Pty *pty_open(void) {
    return NULL;
}

static const char *pty_name(const Pty *pty) {
    (void)pty;
    return "";
}

static void pty_close(Pty *pty) {
    (void)pty;
}

static int pty_read(Pty *pty, int64_t milliseconds) {
    (void)pty;
    (void)milliseconds;
    return TERMINAL_ENDED;
}

static bool pty_write(Pty *pty, int byte) {
    (void)pty;
    (void)byte;
    return false;
}

static bool pty_resize(Pty *pty, int columns, int rows) {
    (void)pty;
    (void)columns;
    (void)rows;
    return false;
}

static int pty_mode(const Pty *pty) {
    (void)pty;
    return -1;
}

static intptr_t pty_terminal(const Pty *pty) {
    (void)pty;
    return -1;
}

static bool pty_attach(const char *name, bool controlling) {
    (void)name;
    (void)controlling;
    return false;
}

// ---- Pipes, local streams, shared memory and serial ports --------------------

// A WASI module has none of these, nor raw sockets, changes or statistics:
// every call fails as unsupported.
static int ipc_unsupported(void) {
    return socket_unsupported();
}

static bool os_pipe(int children, intptr_t ends[2]) {
    (void)children;
    (void)ends;
    ipc_unsupported();
    return false;
}

static void handle_close(PlatformHandle handle) {
    (void)handle;
}

static bool fifo_make(const char *path, int permissions) {
    (void)path;
    (void)permissions;
    ipc_unsupported();
    return false;
}

static PlatformPipe fifo_open(const char *path, bool writes) {
    (void)path;
    (void)writes;
    return ipc_unsupported();
}

static char *local_directory(bool any) {
    (void)any;
    ipc_unsupported();
    return NULL;
}

static bool local_share(const char *path, const char *group) {
    (void)path;
    (void)group;
    ipc_unsupported();
    return false;
}

static PlatformPipe local_listen(const char *name, int flags, const char *group, bool first) {
    (void)name;
    (void)flags;
    (void)group;
    (void)first;
    return ipc_unsupported();
}

static PlatformHandle local_presence(const char *name, int flags, const char *group) {
    (void)name;
    (void)flags;
    (void)group;
    return ipc_unsupported();
}

static void local_absent(PlatformHandle presence) {
    (void)presence;
}

static int local_accept(PlatformPipe pipe) {
    (void)pipe;
    return ipc_unsupported();
}

static PlatformPipe local_writer(PlatformPipe pipe) {
    (void)pipe;
    return ipc_unsupported();
}

static PlatformPipe local_connect(const char *name, int flags) {
    (void)name;
    (void)flags;
    return ipc_unsupported();
}

static int64_t local_message_part(PlatformPipe pipe, bool *more) {
    (void)pipe;
    *more = false;
    return ipc_unsupported();
}

static int64_t local_peer_process(PlatformPipe pipe, bool server) {
    (void)pipe;
    (void)server;
    return -1;
}

static PlatformHandle shared_open(const char *name, int64_t size, bool create, int64_t *actual) {
    (void)name;
    (void)size;
    (void)create;
    (void)actual;
    return ipc_unsupported();
}

static bool shared_remove(const char *name) {
    (void)name;
    ipc_unsupported();
    return false;
}

static PlatformHandle semaphore_open(const char *name, int64_t count, bool create) {
    (void)name;
    (void)count;
    (void)create;
    return ipc_unsupported();
}

static int semaphore_try(PlatformHandle semaphore) {
    (void)semaphore;
    ipc_unsupported();
    return -1;
}

static bool semaphore_release(PlatformHandle semaphore, int64_t count) {
    (void)semaphore;
    (void)count;
    ipc_unsupported();
    return false;
}

static void semaphore_close(PlatformHandle semaphore) {
    (void)semaphore;
}

static bool semaphore_remove(const char *name) {
    (void)name;
    ipc_unsupported();
    return false;
}

static PlatformHandle lock_try(const char *path) {
    (void)path;
    return ipc_unsupported();
}

static bool serial_open(const char *name, const SerialSettings *settings, PlatformPipe ends[2]) {
    (void)name;
    (void)settings;
    (void)ends;
    ipc_unsupported();
    return false;
}

static bool serial_configure(PlatformPipe port, const SerialSettings *settings) {
    (void)port;
    (void)settings;
    ipc_unsupported();
    return false;
}

static int serial_lines(PlatformPipe port) {
    (void)port;
    ipc_unsupported();
    return -1;
}

static bool serial_set_line(PlatformPipe port, int line, bool on) {
    (void)port;
    (void)line;
    (void)on;
    ipc_unsupported();
    return false;
}

static bool serial_break(PlatformPipe port, bool on) {
    (void)port;
    (void)on;
    ipc_unsupported();
    return false;
}

static bool serial_discard(PlatformPipe port, bool input, bool output) {
    (void)port;
    (void)input;
    (void)output;
    ipc_unsupported();
    return false;
}

static PlatformHandle serial_copy(PlatformPipe port) {
    (void)port;
    return ipc_unsupported();
}

static bool serial_drain(PlatformHandle port) {
    (void)port;
    ipc_unsupported();
    return false;
}

static int64_t serial_queued(PlatformPipe port, bool output, int64_t *cleared) {
    (void)port;
    (void)output;
    *cleared = 0;
    ipc_unsupported();
    return -1;
}

static char *serial_names(void) {
    return NULL;
}

static void *serial_events_open(PlatformPipe port) {
    (void)port;
    ipc_unsupported();
    return NULL;
}

static int64_t serial_events_wait(void *state) {
    (void)state;
    return -1;
}

static void serial_events_stop(void *state) {
    (void)state;
}

static void serial_events_close(void *state) {
    (void)state;
}

// ---- Ping, raw sockets, changes and statistics ------------------------------------

static PlatformSocket socket_raw(int family, int protocol, bool raw) {
    (void)family;
    (void)protocol;
    (void)raw;
    return ipc_unsupported();
}

static int64_t socket_icmp_error(PlatformSocket socket, int *type, int *code, PlatformAddress *from, void *bytes, int64_t size) {
    (void)socket;
    (void)type;
    (void)code;
    (void)from;
    (void)bytes;
    (void)size;
    return IO_WOULD_BLOCK;
}

static bool ping_echo(const PlatformAddress *to, int timeout, int hops, bool dont_fragment, const void *bytes, int64_t size, int64_t out[2], PlatformAddress *from) {
    (void)to;
    (void)timeout;
    (void)hops;
    (void)dont_fragment;
    (void)bytes;
    (void)size;
    (void)out;
    (void)from;
    ipc_unsupported();
    return false;
}

static PlatformSocket changes_open(void) {
    return ipc_unsupported();
}

static void changes_drain(PlatformSocket socket) {
    (void)socket;
}

static int connections_list(int protocol, PlatformConnection **rows) {
    (void)protocol;
    *rows = NULL;
    return ipc_unsupported() == IO_FAILED ? -1 : 0;
}

static bool protocol_counters(int protocol, int64_t counters[8]) {
    (void)protocol;
    (void)counters;
    ipc_unsupported();
    return false;
}

// ---- Watching files ----------------------------------------------------------

static void *watch_open(void *watch, const char *name, bool recursive, FileError *error) {
    (void)watch;
    (void)name;
    (void)recursive;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return NULL;
}

static PlatformSocket watch_descriptor(void *state) {
    (void)state;
    return -1;
}

static bool watch_read(void *state) {
    (void)state;
    return false;
}

static void watch_close(void *state) {
    (void)state;
}

// No diagnostics endpoint: WASI has no local sockets to listen on.
static intptr_t diagnostics_listen(int64_t pid, char *path, size_t size) {
    (void)pid, (void)path, (void)size;
    return -1;
}

static intptr_t diagnostics_accept(intptr_t listener) {
    (void)listener;
    return DIAGNOSTICS_BROKEN;
}

static int64_t diagnostics_read(intptr_t connection, char *bytes, size_t size, int milliseconds) {
    (void)connection, (void)bytes, (void)size, (void)milliseconds;
    return -1;
}

static bool diagnostics_write(intptr_t connection, const char *bytes, size_t size, int milliseconds) {
    (void)connection, (void)bytes, (void)size, (void)milliseconds;
    return false;
}

static void diagnostics_hang_up(intptr_t connection) {
    (void)connection;
}

static void diagnostics_unlisten(const char *path) {
    (void)path;
}
