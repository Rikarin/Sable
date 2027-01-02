// The Sable runtime's platform layer: what the rest of the runtime asks of
// the operating system. platform_posix.c gives it for macOS and Linux,
// platform_win32.c for Windows, platform_wasi.c for WebAssembly under WASI;
// sable_runtime.c includes the one for the system it is compiled for,
// before the parts that use it. Each includes in turn the files its larger
// parts are in, named for them: platform_<part>_posix.c for files, the file
// system, watching it, processes, the terminal and IPC (WASI's layer has the
// first two of these too), and platform_<part>_win32.c for the file system,
// processes, the terminal and IPC.
//
// Every name and string crosses as UTF-8, NUL-terminated; a string the
// layer gives back is in memory the caller frees, and NULL where there is
// none. Each layer also defines:
//
//   SABLE_AT_EXIT(f)    the start of the definition of 'static void f(void)',
//                       which runs as the program exits

#ifndef SABLE_RUNTIME_PLATFORM_H
#define SABLE_RUNTIME_PLATFORM_H

// WASI with threads (wasm32-wasip1-threads): wasi-libc's pthreads, each
// thread an instance the engine starts on the module's shared memory
// (wasi_thread_spawn). Compiled with atomics, which the target implies.
#if defined(__wasi__) && defined(__wasm_atomics__)
#define SABLE_WASI_THREADS 1
#else
#define SABLE_WASI_THREADS 0
#endif

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#elif !defined(__wasi__) || SABLE_WASI_THREADS
#include <pthread.h>
#endif

// iOS, and its simulator: POSIX as macOS is, in an app's sandbox, where a
// program starts no other and its files are the app's own. What it cannot
// do reports unsupported, as under WASI. Android is Linux with Bionic for
// its C library (__ANDROID__), and its own gaps.
#if defined(__APPLE__)
#include <TargetConditionals.h>
#endif
#if defined(__APPLE__) && TARGET_OS_IPHONE
#define SABLE_IOS 1
#else
#define SABLE_IOS 0
#endif

// Whether the system runs more than one thread. WASI's does not, but with
// its threads: the executor has no pool (as with SABLE_WORKERS=0), and the
// blocking pool's work runs where it is asked for. (-DPLATFORM_THREADS=0
// makes any system's runtime so, which is how that path is tried off WASI.)
#ifndef PLATFORM_THREADS
#if defined(__wasi__) && !SABLE_WASI_THREADS
#define PLATFORM_THREADS 0
#else
#define PLATFORM_THREADS 1
#endif
#endif

// ---- Start-up --------------------------------------------------------------

// What the system needs set up before any Sable code runs: the main
// thread's stack watched, the standard streams' modes. Called once, by
// sable_runtime_start.
static void platform_start(void);

// ---- Traps ---------------------------------------------------------------

// The most frames a backtrace holds.
enum { BACKTRACE_DEPTH = 64 };

// The return addresses of the calls that led to the caller, its caller's
// first, at most 'capacity' of them; how many there are.
static int capture_frames(void **frames, int capacity);

// A frame as text: 'symbol at file:line:column' where a debug build's line
// table places it (lines.c, or the PDB on Windows), 'symbol + offset' where
// only the symbol is known, the address otherwise.
static void name_frame(void *frame, char *text, size_t size);

// The same in its parts, for a tool (diagnostics.c): the function, empty
// where only the image or the address is known, and how far into it the
// frame is; its file, whole where the debug information says the directory,
// empty where there is none, its line, and its column, 0 where none is known.
typedef struct FramePlace {
    char function[512];
    int64_t offset;
    char file[1024];
    uint64_t line, column;
} FramePlace;

// name_frame, with the parts too where 'place' is given.
static void name_frame_placed(void *frame, char *text, size_t size, FramePlace *place);

// The program's own DWARF line table (lines.c reads it): .debug_line, and
// the sections its names are in, in memory for as long as the program
// runs; how far the program was moved from the addresses it gives as it
// was loaded; and where the program itself starts in memory, as dladdr
// gives an image's start. False where there is none: a build without -g,
// a .dSYM that is not this build's, Windows and WASI.
typedef struct LineSections {
    const uint8_t *line, *line_str, *str;
    size_t line_size, line_str_size, str_size;
    // And what names the functions (#300), for a frame whose symbol is stripped.
    const uint8_t *info, *abbrev, *str_offsets, *addr;
    size_t info_size, abbrev_size, str_offsets_size, addr_size;
    intptr_t slide;
    const void *image;
} LineSections;

#if !defined(_WIN32) && !defined(__wasi__)
static bool line_sections(LineSections *sections);
#endif

// Ends the program as a trap does: as an abort is reported, status 134 in
// a shell, on every platform.
_Noreturn static void stop_trapped(void);

// The message of the trap that is ending the program, and its place or NULL,
// for the system's report of the crash: macOS's has it as 'asi' (Application
// Specific Information). Nothing where the system has no place for it.
static void trap_note(const char *message, size_t length, const char *site);

// Ends the program with the status at once: nothing is done at exit, and no
// loaded library's destructors are run.
_Noreturn static void stop_at_once(int status);

// Has a trap from now on, and whatever else ends the process, not be told
// to the system as a crash — no crash report, core or error-reporting
// dialog — as a test that expects one asks (Runtime.expectTrap).
static void expect_trap(void);

// A place in a frame still on the stack that a trap goes back to
// (Task.catchingPanic, traps.c's catch_trap): set where PLATFORM_JUMP_SET is
// the whole of an if's condition — 0 as it is set, 1 as it is gone back
// to — and gone back to by platform_jump_back. Nothing is unwound and no
// signal mask is saved or restored: the frames between are dropped as
// they are. platform_jump_ready, called once the place is set, keeps
// Windows' longjmp from unwinding them through their unwind tables, which
// the compiled code need not have. WASI has none: SABLE_CAN_JUMP is 0.
#if defined(__wasi__)
#define SABLE_CAN_JUMP 0
#else
#define SABLE_CAN_JUMP 1
#include <setjmp.h>
typedef jmp_buf PlatformJump;
#if defined(_WIN32)
#define PLATFORM_JUMP_SET(place) setjmp(place)
#define platform_jump_back(place) longjmp(place, 1)
static inline void platform_jump_ready(PlatformJump place) {
    ((_JUMP_BUFFER *)place)->Frame = 0;
}
#else
#define PLATFORM_JUMP_SET(place) _setjmp(place)
#define platform_jump_back(place) _longjmp(place, 1)
static inline void platform_jump_ready(PlatformJump place) {
    (void)place;
}
#endif
#endif

// Whether a debugger is attached to the process now (Debugger.isAttached):
// what Debugger.break() asks before it stops for one.
bool sable_debugger_attached(void);

// 'size' bytes at 'from' copied, where that may be memory another thread has
// given back meanwhile: false, and nothing of use copied, where no memory of
// the program's is there now.
static bool copy_if_mapped(void *to, const void *from, size_t size);

// Has 'told' given the return addresses of the calls each thread of the
// program but the calling one is in, the innermost first, a thread at a time,
// while the others run on; nothing where a system does not let a thread look
// at another (WASI). 'told' is not called with a thread stopped. 'waits' says
// that the thread was blocked in the system rather than running, or serves a
// tool (serves_tool): false on Windows, which says it by no cheap way, where
// the name of the call it is in does. 'thread' is its own_thread.
static void each_thread_frames(void (*told)(void **frames, int count, bool waits, uintptr_t thread));

// The system's name for the calling thread, never 0: its id on Linux and
// Windows, the pthread_t on macOS.
static uintptr_t own_thread(void);

// The calling thread waits for work, or no longer does (threads.c).
static void thread_rests(bool rests);

// The calling thread is one that serves a tool that looks at the program, and
// is none of the program's: from now on, or, not 'serves', until now.
static void serves_tool(bool serves);

// Of the frames of a thread a signal interrupted, the innermost first, the
// second may be what the processor's link register held (arm64), 'link',
// where a walk of the frame pointers begins with it. It is the caller of a
// function that keeps no frame of its own. Any other has its caller in its
// frame, the third, so it would be there twice (#6473); or, once it has
// called something, the register leads back into the function itself:
// 'within'. Then it is taken out. How many frames are left.
static inline int without_link(void **frames, int count, const void *link, bool within) {
    if (count < 2 || link == NULL || frames[1] != link || !(within || (count > 2 && frames[2] == link))) {
        return count;
    }

    memmove(frames + 1, frames + 2, (size_t)(count - 2) * sizeof *frames);
    return count - 1;
}

// ---- Memory --------------------------------------------------------------

// As many slabs as '*count' says, one after another, each of 'size' bytes (a
// power of two) and aligned to it, zeroed; '*count' is then how many there are,
// one where the system cannot take back a part of what it gave. NULL when there
// is no memory. unmap_slab gives one back to the system.
static void *map_slabs(size_t size, int *count);
static void unmap_slab(void *slab, size_t size);

// 'size' bytes from the C library's heap, starting at a multiple of
// 'alignment' (a power of two, a multiple of a pointer's size); NULL when
// there is none. free_aligned gives it back: Windows' C library has no
// posix_memalign, and a block of its _aligned_malloc is not free's. Inline,
// as only a build with AddressSanitizer calls them (sable_raw_alloc).
static inline void *alloc_aligned(size_t alignment, size_t size);
static inline void free_aligned(void *block);

// How many bytes a block of malloc's holds: what was asked for, or more.
static inline size_t block_size(void *block);

// The most memory the process has held at once, in bytes, as the system
// counts it (its peak resident set); 0 where the system does not say.
static int64_t peak_memory(void);

// The memory the process holds now, in bytes (its resident set, its working
// set); 0 where the system does not say.
static int64_t resident_memory(void);

// The diagnostics endpoint (diagnostics.c): a local socket or named pipe,
// named for the process, its name written to 'path'; -1 where there is none
// (WASI). Accepted one connection at a time, read and written, and hung up;
// unlistened as the program ends.
static intptr_t diagnostics_listen(int64_t pid, char *path, size_t size);
// The next client's connection; -1 where none can be had now, as while there are
// no descriptors left, and DIAGNOSTICS_BROKEN where none ever will be.
enum { DIAGNOSTICS_BROKEN = -2 };
static intptr_t diagnostics_accept(intptr_t listener);
// What the client has sent, as much as there is; 0 at its end, and -1 where it
// fails or nothing has come within so many milliseconds.
static int64_t diagnostics_read(intptr_t connection, char *bytes, size_t size, int milliseconds);
// All of the bytes; false where it fails or the client has taken nothing for so
// many milliseconds. On Windows it has read them all once this returns.
static bool diagnostics_write(intptr_t connection, const char *bytes, size_t size, int milliseconds);
static void diagnostics_hang_up(intptr_t connection);
static void diagnostics_unlisten(const char *path);

// The processor time this process has used, or those it has waited for, in
// nanoseconds; and the instructions it has run or the cycles it took, by the
// processor's own counters. -1 where the system does not say.
static int64_t processor_time(bool children);
static int64_t hardware_counter(bool cycles);

// ---- Time ----------------------------------------------------------------

// Nanoseconds from some fixed point, never going back; the same, but not
// counting while the machine sleeps; since 1970; and a wait of at least so
// many.
int64_t sable_time_monotonic(void);

// So many nanoseconds from now, on that clock: the end of time where there is
// no such moment.
static inline int64_t time_after(int64_t nanoseconds) {
    int64_t now = sable_time_monotonic();
    return nanoseconds > INT64_MAX - now ? INT64_MAX : now + nanoseconds;
}
int64_t sable_time_suspending(void);
int64_t sable_time_wall_clock(void);
void sable_time_sleep(int64_t nanoseconds);

// ---- Threads -------------------------------------------------------------

// The executor's pool (tasks.c) is a few threads, one per core, that wait
// for work on a condition. A mutex and a condition are the system's own:
// pthread's here (and on WASI with threads), a slim reader/writer lock and
// a condition variable on Windows, and on WASI, with its one thread, a flag
// each. Each is set up once, before any thread uses it: by its init, or, a
// static one, by its initializer. One waited on until a time of the clock
// needs the init, which chooses the clock.
#ifdef _WIN32
typedef SRWLOCK PlatformMutex;
typedef CONDITION_VARIABLE PlatformCondition;
#define MUTEX_INITIALIZER SRWLOCK_INIT
#define CONDITION_INITIALIZER CONDITION_VARIABLE_INIT
#elif defined(__wasi__) && !SABLE_WASI_THREADS
typedef struct { int held; } PlatformMutex;
typedef struct { int signaled; } PlatformCondition;
#define MUTEX_INITIALIZER { 0 }
#define CONDITION_INITIALIZER { 0 }
#else
typedef pthread_mutex_t PlatformMutex;
typedef pthread_cond_t PlatformCondition;
#define MUTEX_INITIALIZER PTHREAD_MUTEX_INITIALIZER
#define CONDITION_INITIALIZER PTHREAD_COND_INITIALIZER
#endif

static void mutex_init(PlatformMutex *mutex);
static void mutex_lock(PlatformMutex *mutex);
static void mutex_unlock(PlatformMutex *mutex);
// Takes the mutex if no one holds it: whether it did.
static bool mutex_try_lock(PlatformMutex *mutex);
// Whether it seems held by no thread, as a hint: true where that is not known.
static bool mutex_looks_free(PlatformMutex *mutex);
static void condition_init(PlatformCondition *condition);
// Waits, the mutex held, until signaled — or, given a time in
// nanoseconds of sable_time_monotonic, until then at the latest (a
// negative 'until' waits for a signal alone). May wake for no reason.
static void condition_wait(PlatformCondition *condition, PlatformMutex *mutex, int64_t until);
static void condition_signal(PlatformCondition *condition);
static void condition_broadcast(PlatformCondition *condition);
// Each before the memory of the mutex or the condition is freed, no thread
// holding or waiting on it. macOS keeps what it knows of a condition in the
// kernel, by its address: one freed with a wake there that no waiter has
// taken yet (a 'prepost') leaves it to the next made at that address, whose
// waiters it then counts wrong, and one sleeps through every broadcast
// (#1249). The destroy clears it.
static void mutex_destroy(PlatformMutex *mutex);
static void condition_destroy(PlatformCondition *condition);

// A thread of its own running 'run(argument)', never joined, with a stack
// as large as the main thread's and watched for overflow as it is; false
// when the system will not make one, and thread_start_error says why. In a
// process that another thread is ending, which the system gives no more
// threads (Windows), it never returns: the calling thread ends with it.
static bool thread_start(void (*run)(void *argument), void *argument);
// The same, with a stack of about so many bytes: no fewer than the system's
// least.
static bool thread_start_sized(void (*run)(void *argument), void *argument, size_t stack);
enum { THREAD_STACK = 8 * 1024 * 1024 };
// The system's error for the calling thread's last start that was false: its
// number, and what the system says of it, in memory the caller frees.
static int thread_start_error(char **text);
// The calling thread's, for a debugger to show, as much of it as there is room
// for; and how soon it runs, from -2 to 2, where the system allows it: whether
// it did (Linux lets only a privileged thread be less nice than it was).
static void thread_set_name(const char *name);
// The bytes of the UTF-8 text that fit in 'most', no character split.
static inline size_t text_fitting(const char *text, size_t most) {
    size_t length = strlen(text);
    if (length <= most) {
        return length;
    }

    while (most > 0 && ((unsigned char)text[most] & 0xc0) == 0x80) {
        most--;
    }

    return most;
}
static bool thread_set_priority(int priority);
// The calling thread's priority, -2 to 2, as the system has it: the nearest
// to its nice value, its quality-of-service class or its Windows priority.
static int thread_priority(void);
// Binds the calling thread to the processors, by their numbers in the
// topology (below): whether the system did. Not on macOS, which has no such
// binding, nor on WASI.
static bool thread_set_affinity(const int32_t *processors, int32_t count);
// Whether the system would bind a thread to the processors, no thread being
// bound: on macOS, which binds none, whether it has each of them.
static bool thread_affinity_possible(const int32_t *processors, int32_t count);
// The processors the calling thread may run on, in memory the caller frees,
// and how many: 0, and NULL, where the system does not say.
static int32_t thread_affinity(int32_t **processors);
// Has the calling thread, one the runtime did not start, give 'value' to
// foreign_thread_end (foreign.c) as it ends.
static void platform_at_thread_exit(void *value);
// The processors the program may run on, at least one: no more than it is
// bound to, or, on Linux, than its control group may have the time of.
static int processor_count(void);
// Lets another thread run: a spin that has waited long enough.
static void thread_yield(void);
// Puts the calling thread to sleep while the word holds 'expected', until
// word_wake is called for its address, or for so many nanoseconds at most
// where they are not negative; returns at once where the word holds
// something else. The system compares and puts to sleep as one step, against
// word_wake's: a word changed before a wake is seen by the one or the other.
// May return for no reason: the caller looks at the word again. Neither
// allocates, nor changes errno. word_wake wakes one thread that sleeps on the
// address, if one does, and does not read the word, which may be freed by then.
// Not on Apple's systems, whose call for it is public only from macOS 14.4:
// they have a lock of a word instead (os_unfair_lock), which threads.c takes.
#if !defined(__APPLE__)
static void word_wait(int32_t *word, int32_t expected, int64_t nanoseconds);
static void word_wake(int32_t *word);
// A full barrier on every processor that runs a thread of this process, as if
// each had one between two of its instructions: what lets a thread that
// seldom comes pay for the order of those that often do. False where the
// system has none.
static bool process_barrier(void);
#endif

// ---- Topology (topology.c) ---------------------------------------------------

// The machine's processors as the system describes them: each logical one
// with its number (what thread_set_affinity takes: on Windows its group times
// 64 and its number in the group), its core, package and NUMA node (each
// numbered from 0 as found, by topology_add), and its efficiency class, the
// higher the faster (0 where all are alike); and the caches, each with the
// processors that share it. Filled by topology_read through topology_add and
// topology_add_cache, which topology.c defines.
typedef struct TopologyProcessor {
    int32_t id, core, package, node, efficiency;
} TopologyProcessor;

enum { CACHE_DATA = 1, CACHE_INSTRUCTION = 2, CACHE_UNIFIED = 3 };

typedef struct TopologyCache {
    int32_t level, kind;   // 1 for L1; CACHE_*
    int64_t size, line;    // bytes; 0 where not known
    int32_t *processors;   // those that share it, ascending
    int32_t count;
} TopologyCache;

typedef struct Topology {
    TopologyProcessor *processors;
    int32_t count, capacity;
    TopologyCache *caches;
    int32_t cache_count, cache_capacity;
} Topology;

// A processor, its core, package and node by the system's own numbers, which
// are made the topology's, from 0 in the order each is first seen.
static void topology_add(Topology *topology, int32_t id, int64_t core, int64_t package, int64_t node, int32_t efficiency);
// A cache, unless one of its level and kind is shared by the same processors.
static void topology_add_cache(Topology *topology, int32_t level, int32_t kind, int64_t size, int64_t line, const int32_t *processors, int32_t count);
// What the system says, through those two: false where it says nothing, and
// the topology is then one core per processor_count().
static bool topology_read(Topology *topology);

// ---- Libraries (foreign.c) ---------------------------------------------------

// The program's own symbols for a path of NULL. 'flags': LIBRARY_GLOBAL, its
// symbols are given to libraries loaded after it; LIBRARY_STAYS, it is never
// unloaded, however often it is closed. NULL, or false, with why in
// 'message', where one fails. A symbol there may still be at NULL.
enum { LIBRARY_GLOBAL = 1, LIBRARY_STAYS = 2 };

static void *library_open(const char *path, int flags, char **message);
static bool library_symbol(void *library, const char *name, void **address, char **message);
static void library_close(void *library);

// Where a library opened by library_open lies in memory: the first address
// of its image and the one past its last, found from an address inside it
// (a symbol of its own). False where that cannot be said (#243).
static bool library_bounds(void *library, const void *inside, uintptr_t *low, uintptr_t *high);

// ---- A session's process (session.c); not on WASI -------------------------------

// Standard input kept as a descriptor of its own, which is what is asked of
// the session, and standard input itself made the terminal, or empty; an
// interrupt from the terminal, which is for the session's compiler to answer,
// does nothing from now on. Below 0 where it cannot be.
static int session_input(bool terminal);
// What there is to read of it, at least a byte; 0 at its end or a failure.
static int64_t session_read(int input, char *bytes, size_t size);
// An entry's function that an address is in: its name and where it starts.
// False where it is in none.
#if !defined(__wasi__)
static bool session_symbol(const void *at, const char **symbol, const void **start);
// Where the program or library an address is in begins, or NULL.
static const void *image_of(const void *at);
#endif
// The lowest address of the stack this thread may use, or 0.
static uintptr_t stack_floor(void);

// ---- The I/O reactor -------------------------------------------------------

// Where the executor's parked thread waits (tasks.c): for a socket to be
// ready, for a timer, or to be woken. kqueue on macOS and the BSDs, epoll
// on Linux, an I/O completion port on Windows, told of sockets' readiness
// by ProcessSocketNotifications, poll on WASI's preview 2, and none on its
// preview 1, which has no sockets and where reactor_open
// fails — the same shape on every system: a socket is added once, with a
// key, and is reported, edge-triggered, as it becomes readable or
// writable, until it is removed — and as it is added, for what it is ready
// for already.
//
// A socket is a file descriptor, or Windows' SOCKET.
typedef intptr_t PlatformSocket;

enum { REACTOR_READABLE = 1, REACTOR_WRITABLE = 2 };

typedef struct ReactorEvent {
    void *key;  // as the socket was added with
    int events; // REACTOR_*
} ReactorEvent;

// Why the last of the calls below, or pipe_watch, failed on this thread: the
// system's own code, or 0 where it has nothing to watch what was given with.
static _Thread_local int reactor_refusal;

// The reactor made; false when the system will not make one.
static bool reactor_open(void);
// The socket watched for both directions from now on, reported with 'key'.
static bool reactor_add(PlatformSocket socket, void *key);
// No longer watched: called before the socket is closed.
static void reactor_remove(PlatformSocket socket);
// Waits until a socket added is ready, reactor_wake is called, or — given a
// time in nanoseconds of sable_time_monotonic, not negative — until then at
// the latest. The sockets ready, at most 'capacity'; 0 for a wake or a time.
static int reactor_wait(ReactorEvent *events, int capacity, int64_t until);
// The thread in reactor_wait, or the next to call it, returns at once.
static void reactor_wake(void);
// Tasks wait for the socket, added with 'key', to be ready these ways
// (REACTOR_*), not 0: called, under the lock of what the socket is to the
// scheduler, as one begins to wait, and after a report while some still
// do. A reactor whose reports go on (epoll, kqueue) has nothing to do; one
// that reports once (Windows') is to report them, at once if it is ready.
static void reactor_arm(PlatformSocket socket, void *key, int events);

// ---- Sockets -----------------------------------------------------------------

// Streams and datagrams over IP and Unix domain sockets, nonblocking, for
// Sable.Net (net.c). A call that would wait gives IO_WOULD_BLOCK, and the
// caller waits for the reactor to say the socket is ready; one that fails,
// IO_FAILED, net_last_failure saying why.
enum { IO_WOULD_BLOCK = -1, IO_FAILED = -2 };

// How a call failed, as IoError tells failures apart (Sable.Net's
// SocketCalls.sb and Sable.IO's OsCalls.sb have the same numbers), and the
// system's own code.
enum {
    NET_ERROR_OTHER = 0,
    NET_ERROR_DISCONNECTED = 1,
    NET_ERROR_REFUSED = 2,
    NET_ERROR_TIMED_OUT = 3,
    NET_ERROR_UNREACHABLE = 4,
    NET_ERROR_IN_USE = 5,
    NET_ERROR_PERMISSION = 6,
    NET_ERROR_TRY_LATER = 7, // out of descriptors, memory or room: no readiness says when there is some
    NET_ERROR_INVALID = 8,
    NET_ERROR_TOO_LONG = 9,
    NET_ERROR_UNSUPPORTED = 10,
    NET_ERROR_NOT_FOUND = 11,
    NET_ERROR_CLOSED = 12,
    NET_ERROR_EXISTS = 13, // a name made new is another's already
    NET_ERROR_RESOLVER = 14, // the code is getaddrinfo's (EAI_FAIL), and no errno
};

typedef struct NetFailure {
    int kind;
    int64_t code;
} NetFailure;

static _Thread_local NetFailure net_last_failure;

enum { NET_NONE = 0, NET_UNIX = 1, NET_IPV4 = 4, NET_IPV6 = 6 };

// An IP address and port, an IPv4 address the low 32 bits of 'low'; or a
// Unix domain socket's name, with no byte after it.
typedef struct PlatformAddress {
    int family;
    int port;
    uint32_t scope;
    uint64_t high, low;
    size_t path_length;
    char path[256];
} PlatformAddress;

// How a socket is bound. REUSE_ADDRESS is several datagram sockets' on one
// port, for multicast; a listener can always take a port a connection of an
// earlier one is still closing on, and never one another listens on.
// REUSE_PORT has several sockets share a port, which the system divides
// connections and datagrams among.
// NET_MODE has a Unix domain socket's file be of the mode in the bits from
// NET_MODE_SHIFT on before the socket listens.
enum { NET_REUSE_ADDRESS = 1, NET_REUSE_PORT = 2, NET_DUAL_STACK = 4, NET_REPLACE = 8, NET_MODE = 16, NET_MODE_SHIFT = 8 };

static PlatformSocket socket_listen(const PlatformAddress *address, int backlog, int flags);
// A connection taken from the listener, nonblocking; or IO_WOULD_BLOCK, IO_FAILED.
static PlatformSocket socket_accept(PlatformSocket listener, PlatformAddress *peer);
// A connection begun: writable once made, when socket_connected says how it
// went. IO_FAILED when it cannot begin. From the local address, of the same
// family, or where that is NULL from one the system picks; a local port of 0
// is the system's choice.
static PlatformSocket socket_connect(const PlatformAddress *address, const PlatformAddress *from);
// 0 once the connection is made, IO_WOULD_BLOCK before, IO_FAILED if it
// could not be.
static int socket_connected(PlatformSocket socket);
// A datagram socket bound to the address; unbound, for a Unix one with no name.
static PlatformSocket socket_datagram(const PlatformAddress *address, int flags);
// It sends to the address, and takes only what is from it.
static int socket_connect_datagram(PlatformSocket socket, const PlatformAddress *address);
// Bytes read (0 at the end), or written; or IO_WOULD_BLOCK, IO_FAILED.
static int64_t socket_read(PlatformSocket socket, void *bytes, int64_t size);
static int64_t socket_write(PlatformSocket socket, const void *bytes, int64_t size);
// As socket_read, but the bytes are left to be read.
static int64_t socket_peek(PlatformSocket socket, void *bytes, int64_t size);
// As socket_write, of the bytes at 'count' places, 1 to NET_PARTS_MOST, one
// after the other: no more than INT32_MAX in all.
enum { NET_PARTS_MOST = 64 };
typedef struct NetPart {
    int64_t address;
    int64_t size;
} NetPart;
static int64_t socket_write_parts(PlatformSocket socket, const NetPart *parts, int count);
// A datagram sent, to the one it is connected to for a family of NET_NONE;
// or received, no more of it than 'size'.
// 'ecn' is what NET_OPTION_ECN set: 4 and the codepoint sent, 0 if it was
// never set. Where the system marks datagrams itself, from the option, it is
// no matter in sending; in receiving it says whether to ask for the
// datagram's codepoint, and is it then, or 0.
// A 'segment' over 0 and under 'size' sends the bytes as datagrams of so many
// each, the last the rest, in one call where the system can (Linux's
// UDP_SEGMENT, Windows' UDP_SEND_MSG_SIZE); NET_ERROR_UNSUPPORTED where not,
// and NET_ERROR_INVALID or NET_ERROR_TOO_LONG where it can, but not these.
// In receiving, 'segment' says whether NET_OPTION_COALESCE was set, and is
// then the size of each of the datagrams the bytes are, if several came as
// one, or 0.
static int64_t socket_send_to(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address, uint8_t ecn, int64_t segment);
static int64_t socket_receive(PlatformSocket socket, void *bytes, int64_t size, PlatformAddress *from, bool *truncated, uint8_t *ecn, int64_t *segment);
// Its own address, or its peer's.
static bool socket_name(PlatformSocket socket, bool peer, PlatformAddress *address);
// Several datagrams in one call where the system can (Linux's sendmmsg and
// recvmmsg), one by one elsewhere (socket_send_each, socket_receive_each),
// NET_MANY_MOST at most. Sent: datagrams of 'sizes' bytes each, back to back
// in 'bytes', how many went; received: into slots of 'slot' bytes each, how
// many came, each one's count, source, truncation, codepoint and segment
// size as socket_receive gives them ('ecn' and 'segment' of the first say,
// as there, whether to ask). IO_WOULD_BLOCK or IO_FAILED if none; 'failed'
// is set, and net_last_failure says how, where a failure the socket will not
// report again ended it after some had come.
enum { NET_MANY_MOST = 64 };
typedef struct {
    int64_t count;
    PlatformAddress from;
    bool truncated;
    uint8_t ecn;
    int64_t segment;
} NetReceived;
static int64_t socket_send_many(PlatformSocket socket, const char *bytes, const int64_t *sizes, int64_t count, const PlatformAddress *address, uint8_t ecn);
static int64_t socket_receive_many(PlatformSocket socket, char *bytes, int64_t slot, int64_t most, NetReceived *received, bool *failed);
static int64_t socket_send_each(PlatformSocket socket, const char *bytes, const int64_t *sizes, int64_t count, const PlatformAddress *address, uint8_t ecn);
static int64_t socket_receive_each(PlatformSocket socket, char *bytes, int64_t slot, int64_t most, NetReceived *received, bool *failed);

enum {
    NET_OPTION_NO_DELAY = 1,
    NET_OPTION_KEEP_ALIVE = 2,
    NET_OPTION_KEEP_IDLE = 3,     // seconds
    NET_OPTION_KEEP_INTERVAL = 4, // seconds
    NET_OPTION_KEEP_COUNT = 5,
    NET_OPTION_RECEIVE_BUFFER = 6,
    NET_OPTION_SEND_BUFFER = 7,
    NET_OPTION_LINGER = 8, // seconds; -1, none
    NET_OPTION_HOPS = 9,
    NET_OPTION_BROADCAST = 10,
    NET_OPTION_MULTICAST_LOOP = 11,
    NET_OPTION_MULTICAST_HOPS = 12,
    NET_OPTION_MULTICAST_INTERFACE = 13,
    NET_OPTION_IPV6_ONLY = 14,
    NET_OPTION_DONT_FRAGMENT = 15, // not broken up on the way: too long for a link, dropped
    NET_OPTION_HEADER_INCLUDED = 16, // a raw IPv4 socket's sends have their own header
    NET_OPTION_PEER_PROCESS = 17,  // a Unix domain socket's peer's process, read only; -1 unknown
    NET_OPTION_PEER_USER = 18,     // and its user
    NET_OPTION_ECN = 19,           // the ECN codepoint sent (0-3), and those received told (RFC 3168)
    NET_OPTION_COALESCE = 20,      // datagrams of a peer received several as one, of a segment size told (GRO, URO)
};

static bool socket_set_option(PlatformSocket socket, int option, int64_t value);
static bool socket_get_option(PlatformSocket socket, int option, int64_t *value);
// In the multicast group, on the interface of that index (0: the system's
// choice), or out of it.
static bool socket_membership(PlatformSocket socket, bool join, const PlatformAddress *group, uint32_t index);
// No more is written: the other end reads to its end. Or no more is read.
static void socket_shutdown(PlatformSocket socket, bool writing);
static void socket_close(PlatformSocket socket);

// One datagram sent to a Unix socket, by its path, or (Linux) by its abstract
// name, '@' first: 0 sent, 1 the system has none such, 2 it could not be sent.
static int unix_datagram_send(const char *name, size_t name_length, const void *bytes, size_t length);

// The host's addresses, in the order the system would try them, of one
// family or (NET_NONE) any, in memory the caller frees: how many, or -1 and
// why in 'failure'. It may wait, for as long as the system does.
static int host_resolve(const char *host, int family, PlatformAddress **addresses, NetFailure *failure);
// Why the resolver failed with 'error', errno (where it has one) being
// 'number'.
static NetFailure resolver_failure(int error, int number);

// The name the system has for an IP address (reverse DNS, its hosts file
// first), in memory the caller frees, with no zero byte after it: its
// length, or -1 and why in 'failure', NET_ERROR_NOT_FOUND where the address
// has no name. It may wait, for as long as the system does.
static int host_name_of(const PlatformAddress *address, char **name, NetFailure *failure);

enum {
    NET_INTERFACE_UP = 1,
    NET_INTERFACE_RUNNING = 2,
    NET_INTERFACE_LOOPBACK = 4,
    NET_INTERFACE_POINT_TO_POINT = 8,
    NET_INTERFACE_MULTICAST = 16,
    NET_INTERFACE_BROADCAST = 32,
};

// An interface, and one of its addresses, or none.
typedef struct PlatformInterface {
    char name[256];
    uint32_t index;
    int flags;
    int64_t mtu;
    int64_t hardware; // its 48 bits, or -1
    int prefix;       // the network's, of the address
    PlatformAddress address;
} PlatformInterface;

// A row for each interface's address and each interface, in memory the
// caller frees: how many, or -1.
static int interfaces_list(PlatformInterface **interfaces);
// The index of the interface of that name; 0 for none.
static uint32_t interface_index(const char *name);

// ---- Arguments, files and the environment -------------------------------

// The program's arguments, from what main() was given; how many in 'count'.
static char **platform_arguments(int argc, char **argv, int *count);

static FILE *open_file(const char *name, const char *mode);
// Adds the bytes at the end of the file, making it if there is none, in one
// write other processes appending to it at once cannot split or overwrite:
// O_APPEND on POSIX, FILE_APPEND_DATA on Windows (whose C runtime's "a"
// seeks to the end and then writes, so two processes can write over each
// other). False if the file could not be opened or the write fell short.
static bool append_file(const char *name, const char *bytes, size_t length);
static bool is_directory(const char *name);
// A copy of the text, in memory the caller frees.
static inline char *copy_text(const char *text) {
    char *copy = strdup(text);
    if (copy == NULL) {
        sable_trap("out of memory");
    }

    return copy;
}

static char *environment_variable(const char *name);
// The variable set to the value, or removed when the value is NULL: false
// when the system refused (a name it does not take).
static bool set_environment_variable(const char *name, const char *value);
// Every variable as "NAME=value", in no order; their number in 'count'.
// The caller frees each and the list.
static char **environment_entries(size_t *count);

// ---- The system ----------------------------------------------------------
//
// What Platform and Environment report about the machine and its user. A
// text the system does not give is NULL; the caller frees one it does.

static char *host_name(void);
// The name of the user the process runs as.
static char *user_name(void);
// HOME (USERPROFILE on Windows), else the user database's.
static char *home_directory(void);
// TMPDIR (Windows: GetTempPathW), else the system's usual.
static char *temporary_directory(void);
// The operating system's version as it writes it: macOS's product version
// ("15.2"), Linux's kernel release ("6.8.0-45-generic"), Windows's
// "major.minor.build" ("10.0.22631").
static char *os_version(void);
// The locale the system is set to, as it writes it ("en_US", "cs-CZ"): macOS's
// and Windows's region setting. NULL on other systems, where the environment
// alone (LC_ALL, LANG) says.
static char *user_locale(void);
// The zone the system is set to as a POSIX TZ rule, where it keeps it other
// than as a TZif file: Windows's, "<+01>-1<+02>,M3.5.0/2,M10.5.0/3". NULL
// elsewhere, where /etc/localtime says.
static char *system_time_zone(void);
// The Windows id of the zone the system is set to ("Central Europe Standard
// Time"), where its clocks follow the zone's daylight saving time; NULL
// elsewhere, and where they are kept to standard time all year.
static char *system_time_zone_id(void);
// The region the user is in, apart from the locale, as ISO 3166 writes it
// ("CZ"): Windows's "Country or region". NULL elsewhere, or where it is
// not set.
static char *user_region(void);
// Where the user's folder is, as Windows' settings have it (moved by OneDrive,
// say), there or not: 0 the documents, 1 downloads, 2 desktop, 3 pictures, 4
// music, 5 videos, 6 the roaming application data, 7 the local. NULL
// elsewhere, for any other number, or where Windows does not say.
static char *known_folder(int64_t which);
// What the system says of one of its error codes, errno's or GetLastError's,
// with no full stop after it; NULL where it has no text. The caller frees it.
static char *error_text(int64_t code);
static int64_t page_size(void);
// The machine's physical memory in bytes; 0 when it is not known.
static int64_t physical_memory(void);

// ---- File handles -----------------------------------------------------------
//
// A file opened by handle (Sable.IO's FileHandle): a descriptor on POSIX
// and WASI, a HANDLE on Windows, as an integer; -1 for none. Each call that
// fails says why in the FileError it is given: one of IoError's kinds, and
// the system's own code (errno, or GetLastError).

typedef int64_t PlatformFile;

// What a file is opened to do, OR-ed together (Sable.IO's OpenOptions).
enum {
    FILE_READ = 1,
    FILE_WRITE = 2,
    FILE_APPEND = 4,
    FILE_CREATE = 8,
    FILE_CREATE_NEW = 16,
    FILE_TRUNCATE = 32,
    // A directory, opened for its names to be synced and nothing else.
    FILE_DIRECTORY = 64,
    // Not where a link leads: one at the path is FILE_ERROR_INVALID.
    FILE_NO_LINK = 128,
    // What is written on the disk as each write returns (O_SYNC).
    FILE_THROUGH = 256,
    // Gone as its last handle closes: Windows only, as other systems have no
    // such thing and the library removes it.
    FILE_DOOMED = 512,
    // What no other handle of it may do meanwhile: Windows only.
    FILE_DENY_READ = 1024,
    FILE_DENY_WRITE = 2048,
    FILE_DENY_REMOVE = 4096,
};

// Why a file call failed: IoError's cases, by number.
enum {
    FILE_ERROR_NONE = 0,
    FILE_ERROR_NOT_FOUND = 1,
    FILE_ERROR_PERMISSION = 2,
    FILE_ERROR_EXISTS = 3,
    FILE_ERROR_IS_DIRECTORY = 4,
    FILE_ERROR_INTERRUPTED = 5,
    FILE_ERROR_INVALID = 6,
    FILE_ERROR_OTHER = 7,
    FILE_ERROR_NOT_EMPTY = 8,
    FILE_ERROR_NOT_DIRECTORY = 9,
    FILE_ERROR_CROSSES = 10,
    FILE_ERROR_UNSUPPORTED = 11,
    FILE_ERROR_WATCHES = 12, // the system watches no more directories (inotify)
};

typedef struct FileError {
    int kind;
    int64_t code;
} FileError;

// The name of the user, or of the group ('of_group'), of the number that
// FileMetadata's 'uid' and 'gid' are, which the caller frees: NULL where the
// system has no such one, and always on Windows and WASI, whose files have no
// such numbers. False where the system could not say.
static bool account_name(bool of_group, int64_t id, char **name, FileError *error);
// And the number of the one of the name; -1 where there is none.
static bool account_id(bool of_group, const char *name, int64_t *id, FileError *error);

// What something is: Sable.IO's FileKind, by number.
enum {
    FILE_KIND_FILE = 0,
    FILE_KIND_DIRECTORY = 1,
    FILE_KIND_LINK = 2,
    FILE_KIND_FIFO = 3,
    FILE_KIND_SOCKET = 4,
    FILE_KIND_CHARACTER = 5,
    FILE_KIND_BLOCK = 6,
    FILE_KIND_OTHER = 7,
};

// Windows' attributes, by its FILE_ATTRIBUTE_ numbers, as Sable.IO's
// FileAttributes has them: what other systems have of them is said in these.
enum {
    FILE_ATTRIBUTES_READ_ONLY = 0x1,
    FILE_ATTRIBUTES_HIDDEN = 0x2,
    FILE_ATTRIBUTES_SYSTEM = 0x4,
    FILE_ATTRIBUTES_ARCHIVE = 0x20,
    // What a file's attributes may be set to (SetFileAttributes).
    FILE_ATTRIBUTES_SETTABLE = 0x1 | 0x2 | 0x4 | 0x20 | 0x100 | 0x1000 | 0x2000,
};

// Given to the library as it is, an array of its twenty integers
// (Sable.IO's FileMetadata reads it). A time is seconds since 1970, UTC, and
// the nanoseconds into that second.
typedef struct FileMetadata {
    int64_t size;
    int64_t kind;
    // POSIX's mode bits; on Windows, what a read-only attribute leaves.
    int64_t permissions;
    int64_t modified[2];
    int64_t accessed[2];
    int64_t created[2];
    int64_t has_created;
    // Windows' attributes; macOS's hidden flag (UF_HIDDEN); none elsewhere.
    int64_t attributes;
    // Which file it is on which device, and how many names it has: the
    // inode, or on Windows the file's index and the volume's serial number.
    int64_t inode;
    int64_t device;
    int64_t links;
    int64_t has_identity;
    // Who owns it, on POSIX.
    int64_t uid;
    int64_t gid;
    int64_t has_owner;
    // What it takes on the disk, in bytes, where the system says.
    int64_t allocated;
    int64_t has_allocated;
    // What of the file's number 'inode' has no room for: the upper half of
    // the 128 bits ReFS numbers by, and 0 elsewhere.
    int64_t inode_rest;
} FileMetadata;

// Opened as the flags say, a file made with the permissions (POSIX's mode
// bits; Windows takes none); -1 if it cannot be. A directory is not opened.
static PlatformFile file_open(const char *name, int flags, int permissions, FileError *error);
// Up to 'most' bytes read into 'into', from the position (offset < 0) or
// from the offset: how many; 0 at the end; -1 on failure.
static int64_t file_read(PlatformFile file, void *into, int64_t most, int64_t offset, FileError *error);
// Some of the bytes written, at the position or at the offset: how many;
// -1 on failure.
static int64_t file_write(PlatformFile file, const void *from, int64_t count, int64_t offset, FileError *error);
// The position moved from the start (0), itself (1) or the end (2): where
// it is now; -1 on failure.
static int64_t file_seek(PlatformFile file, int64_t offset, int whence, FileError *error);
// What is written made to reach the disk.
static bool file_sync(PlatformFile file, FileError *error);
static bool file_set_length(PlatformFile file, int64_t length, FileError *error);
static bool file_metadata(PlatformFile file, FileMetadata *metadata, FileError *error);
// A lock on the file's bytes from 'start', 'length' of them or (0) every one
// from there on, however long the file grows: let go (FILE_LOCK_NONE),
// shared or exclusive, and with FILE_LOCK_WAIT waiting while another holds
// one in the way. 1 done; 0 another's lock in the way, without waiting;
// -1 failing. A lock is the handle's (an open file description's) where
// the system has OFD locks (Linux, macOS, iOS) and on Windows (LockFileEx);
// elsewhere on POSIX a lock on the whole file is flock's, the handle's, and
// one on a range fcntl's, the process's. Unsupported on WASI.
enum { FILE_LOCK_NONE = 0, FILE_LOCK_SHARED = 1, FILE_LOCK_EXCLUSIVE = 2, FILE_LOCK_WAIT = 4 };
static int file_lock(PlatformFile file, int64_t start, int64_t length, int how, FileError *error);
static bool file_close(PlatformFile file, FileError *error);
// The file's bytes from the offset, up to 'count', sent on the connection
// without passing through the program (sendfile): how many; or
// IO_WOULD_BLOCK, IO_FAILED — NET_ERROR_UNSUPPORTED where the system has
// no such call, or takes no such file or socket, and the caller copies.
static int64_t socket_send_file(PlatformSocket socket, PlatformFile file, int64_t offset, int64_t count);
// A socket the process was given open (systemd's socket activation, from
// descriptor 3) or by another program, nonblocking and closed on exec from now
// on: a listener of IP or of a Unix domain socket, a datagram socket of
// either, or a connection of either, which is made already. IO_FAILED
// with NET_ERROR_INVALID if it is not one of the kind, and it is left as it
// was; NET_ERROR_UNSUPPORTED where sockets are not handed down so.
enum { NET_ADOPT_TCP = 0, NET_ADOPT_UDP = 1, NET_ADOPT_UNIX = 2, NET_ADOPT_UNIX_DATAGRAM = 3, NET_ADOPT_TCP_STREAM = 4, NET_ADOPT_UNIX_STREAM = 5 };
static PlatformSocket socket_adopt(int descriptor, int kind);
// Bytes written to a Unix domain socket with descriptors beside them, which
// go with the first of the bytes, or not at all where none went; or read with
// the descriptors that came with them, 'room' at most, which are the caller's
// to close, and closed on exec: how many they are, and in 'lost' whether more
// were sent. As socket_write and socket_read else; NET_ERROR_UNSUPPORTED where
// the system has no SCM_RIGHTS.
// MOST is Linux's SCM_MAX_FD, and what macOS takes in one call is more: as
// many as fit in 2,048 bytes (MCLBYTES), which ROOM is enough for.
enum { NET_DESCRIPTORS_MOST = 253, NET_DESCRIPTORS_ROOM = 512 };
static int64_t socket_write_descriptors(PlatformSocket socket, const void *bytes, int64_t size, const int32_t *descriptors, int count);
static int64_t socket_read_descriptors(PlatformSocket socket, void *bytes, int64_t size, int32_t *descriptors, int room, int *count, bool *lost, PlatformAddress *from, bool *truncated);
// The bytes put in a file of memory that no one can change any more, and that
// file's descriptor sent to the address in a datagram with no bytes, which is
// how systemd's journal is sent what no datagram holds: how many bytes the file
// has. Linux alone; NET_ERROR_UNSUPPORTED elsewhere.
static int64_t socket_send_memory(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address);
// A descriptor of the C library's closed, or made another of; -1 for failure.
static bool descriptor_close(int descriptor, FileError *error);
static int descriptor_duplicate(int descriptor, FileError *error);
// Standard input (0), output (1) or error (2), as a file.
static PlatformFile file_standard(int which);
// Up to 'most' bytes of standard input, as file_read gives a file's: what is
// typed at a Windows console as UTF-8, whatever its code page. One caller at
// a time (io.c's lock).
static int64_t input_read(void *into, int64_t most, FileError *error);
// Why C's stdio did not write, 'code' errno's as it said it.
static void stream_failed(int code, FileError *error);
// Whether what standard output did not take is lost with nothing to say: its
// reader has gone, as a pipe's to 'head' has, or there is none (a program of
// Windows started without). 'code' is errno's, or 0 where it is not known.
static bool stream_unheard(int code);
// Standard output (1) or error (2) made the file, for every write to it,
// by any part of the program and a program it starts (dup2; on Windows the
// C library's descriptor and SetStdHandle): what it was, to be given back to
// stream_restore; 0, with why, where it cannot be (WASI).
static int64_t stream_redirect(int which, PlatformFile file, FileError *error);
// The stream made what it was again; 'saved' let go.
static bool stream_restore(int which, int64_t saved, FileError *error);
// What a stream was let go, and not put back.
static void stream_forget(int64_t saved);
// The whole file copied, its permissions with it, at the system's fastest;
// a file at 'to' written over, or an error. One copied to itself is an error.
static bool file_copy(const char *from, const char *to, bool replace, FileError *error);
// The path made absolute, every link and '.' and '..' resolved: realpath,
// or the final path of a handle on Windows. NULL, with why, when it is not
// there; the caller frees it.
static char *file_canonical(const char *name, FileError *error);

// ---- The file system ---------------------------------------------------------
//
// By path (Sable.IO's File, Directory, Temp): each call that fails says why
// as a file handle's does.

// Which time is set: when it was made, macOS and Windows alone can set.
enum { FILE_TIME_MODIFIED = 0, FILE_TIME_ACCESSED = 1, FILE_TIME_CREATED = 2 };
// A hard link; or a symbolic one, to a file or to a directory, which
// Windows tells apart.
enum { FILE_LINK_HARD = 0, FILE_LINK_FILE = 1, FILE_LINK_DIRECTORY = 2, FILE_LINK_COPY = 3 };

// What is at the path, or what a link there leads to.
static bool fs_metadata(const char *name, bool follow, FileMetadata *metadata, FileError *error);
// The mode bits; on Windows a file no one may write is made read-only.
static bool fs_set_permissions(const char *name, int permissions, FileError *error);
static bool fs_set_time(const char *name, int which, int64_t seconds, int64_t nanoseconds, FileError *error);
// The same of an open file, whatever its path leads to by now.
static bool file_set_permissions(PlatformFile file, int permissions, FileError *error);
static bool file_set_time(PlatformFile file, int which, int64_t seconds, int64_t nanoseconds, FileError *error);
// The file's group, which its owner may make another he is in; unsupported
// where a file has none.
static bool file_set_group(PlatformFile file, int64_t group, FileError *error);
// The attributes set, those of FILE_ATTRIBUTES_SETTABLE: on Windows any;
// elsewhere read-only, which is the write bits, and on macOS hidden; the
// others are not kept there (as .NET has it). Of what a link leads to.
static bool fs_set_attributes(const char *name, int64_t attributes, FileError *error);
// Made, with the mode bits less the umask; an error if anything is there.
static bool fs_make_directory(const char *name, int permissions, FileError *error);
// A file or a link itself, or an empty directory.
static bool fs_remove(const char *name, bool directory, FileError *error);
// The directory and all in it. Nothing outside it is ever removed: no link
// in it is followed, whatever another program puts there meanwhile. A path
// whose last part is no name ('', '/', '.', '..') and a root are refused.
static bool fs_remove_tree(const char *name, FileError *error);
// Renamed in one step, what is at 'to' replaced, or an error.
static bool fs_rename(const char *from, const char *to, bool replace, FileError *error);
// A link of the kind to the target; or (FILE_LINK_COPY), the target being a
// link, one that says what it says and is of its kind, a junction of a
// junction.
static bool fs_link(const char *target, const char *name, int kind, FileError *error);
// Where the symbolic link leads, as it says it; the caller frees it.
static char *fs_read_link(const char *name, FileError *error);

// What kind of drive a file system is on: Sable.IO's DriveKind, by number.
enum { DRIVE_KIND_UNKNOWN = 0, DRIVE_KIND_FIXED = 1, DRIVE_KIND_REMOVABLE = 2, DRIVE_KIND_NETWORK = 3, DRIVE_KIND_OPTICAL = 4, DRIVE_KIND_RAM = 5 };

// The file system a path is on: its bytes in all, free, and free to this
// user (a quota, or what is kept for the administrator, left out); its
// drive's kind; where it is mounted (a volume's root on Windows) and its
// format's name ("apfs", "ext4", "NTFS"), which the caller frees, "" where
// the system does not say. WASI has none of it (unsupported).
typedef struct DriveSpace {
    int64_t total;
    int64_t free;
    int64_t available;
    int64_t kind;
    char *root;
    char *format;
} DriveSpace;

static bool fs_space(const char *name, DriveSpace *space, FileError *error);
// Every drive's root, or every file system's mount point, each ended by a
// NUL, in a buffer the caller frees, '*length' bytes of it; NULL, with why,
// where they cannot be listed (WASI).
static char *fs_drives(size_t *length, FileError *error);

// A directory's entries, one at a time and in no order, '.' and '..' left
// out: the next one's name, good until the next call, and its kind, -1 where
// the directory does not say; NULL at the end, or with why.
static void *directory_open(const char *name, FileError *error);
static const char *directory_next(void *directory, int *kind, FileError *error);
static void directory_close(void *directory);

// ---- Watching ----------------------------------------------------------------

// What happened to a path being watched: Sable.IO's FileEvent, by number.
// A rename's path is the old one, a NUL, and the new one.
enum { WATCH_CREATED = 1, WATCH_MODIFIED = 2, WATCH_REMOVED = 3, WATCH_RESCAN = 4, WATCH_RENAMED = 5 };

// Told by the platform of what happened, the path inside the one watched
// ("" for it itself): watch.c gives it, any thread calls it.
static void watch_report(void *watch, int kind, const char *path, size_t length);
// Told that what was at one path inside the one watched was renamed to
// another inside it, where the system says the two are one rename.
static void watch_report_renamed(void *watch, const char *from, const char *to);

// The path watched, what happens there reported to 'watch' (FSEvents on
// macOS, inotify on Linux, ReadDirectoryChangesW on Windows) until it is
// closed, after which nothing more is. NULL with why.
static void *watch_open(void *watch, const char *name, bool recursive, FileError *error);
// What the reactor is to watch, for watch_read to have more (inotify), or
// -1 where it is reported as it happens.
static PlatformSocket watch_descriptor(void *state);
// What has happened, reported; false when there is no more now.
static bool watch_read(void *state);
static void watch_close(void *state);

// ---- Mapped files ----------------------------------------------------------

// How a file is mapped: to read; to read and write it, writes reaching the
// file; or to read and write a private copy, writes reaching nothing else.
enum { FILE_MAP_READ_ONLY = 0, FILE_MAP_READ_WRITE = 1, FILE_MAP_COPY_ON_WRITE = 2 };
// What the program will do with a mapping, for the system to read ahead or
// let go (madvise): as usual, in order, anywhere, soon, not again soon.
enum { FILE_ADVISE_NORMAL = 0, FILE_ADVISE_SEQUENTIAL = 1, FILE_ADVISE_RANDOM = 2, FILE_ADVISE_WILL_NEED = 3, FILE_ADVISE_DONT_NEED = 4 };

// The file's 'length' bytes (more than zero) from 'offset' on, a multiple
// of file_map_granularity, mapped as the mode says; NULL, with why, when
// they cannot be. The mapping outlives the file's handle.
static void *file_map(PlatformFile file, int64_t offset, int64_t length, int mode, FileError *error);
// What a mapping's offset in its file is a multiple of: the page size
// (mmap), Windows' allocation granularity (MapViewOfFile).
static int64_t file_map_granularity(void);
static void file_unmap(void *base, int64_t length);
// What was written to the bytes from 'at' on, written to the file now.
static bool file_map_flush(void *base, int64_t at, int64_t length, FileError *error);
static void file_map_advise(void *base, int64_t length, int advice);

// ---- Processes -----------------------------------------------------------

// Starting another program (process.c): platform_process_posix.c gives
// this for macOS and Linux, platform_process_win32.c for Windows; WASI has
// no processes.

// What each of a child's standard streams is: this program's own, nothing,
// a pipe to this program, a file, a handle of this program's (ipc.c's child
// end of a pipe), given as it is, or the terminal it is started in
// (ProcessSpec's).
enum { STDIO_INHERIT = 0, STDIO_NULL = 1, STDIO_PIPED = 2, STDIO_FILE = 3, STDIO_HANDLE = 4, STDIO_TERMINAL = 5 };

// Why a program could not be started, by number: Sable.Process's
// ProcessError.
enum {
    PROCESS_ERROR_NONE = 0,
    PROCESS_ERROR_NOT_FOUND = 1,
    PROCESS_ERROR_PERMISSION = 2,
    PROCESS_ERROR_DIRECTORY = 3,
    PROCESS_ERROR_NOT_EXECUTABLE = 4,
    PROCESS_ERROR_FILE = 5, // a stream's file; 'code' is which stream, 0 to 2, and 'file' why
    PROCESS_ERROR_UNSUPPORTED = 6,
    PROCESS_ERROR_OTHER = 7,
    PROCESS_ERROR_NO_APPLICATION = 8, // nothing opens the file, or not by the verb (process_open)
    PROCESS_ERROR_LOGON = 9,          // the user could not be logged on by the password given (Windows)
    PROCESS_ERROR_TERMINAL = 10,      // the terminal it was to be started in is none, or not one it can have
    PROCESS_ERROR_NO_USER = 11,       // the user database does not know the user, whose group it would have
};

typedef struct ProcessError {
    int kind;
    int64_t code;   // the system's own: errno, or GetLastError
    FileError file; // for PROCESS_ERROR_FILE alone
} ProcessError;

// What to start, and how.
typedef struct ProcessSpec {
    char **argv;           // the program, found on this program's PATH, and its arguments
    const char *raw;       // Windows: for each argument after the program '1' where it goes on the command line as it is, '0' where it is quoted; NULL: all quoted
    char **environment;    // "NAME=value" each, all the child has; NULL: this program's
    const char *directory; // where it starts; NULL: where this program is
    int stdio[3];
    const char *files[3];  // for STDIO_FILE: read (0), or made and emptied (1, 2)
    bool appends[3];       // for STDIO_FILE, 1 and 2: made or not, and written at its end as that is then
    intptr_t handles[3];   // for STDIO_HANDLE: a descriptor, or a HANDLE, this program keeps
    bool session;          // in a session of its own (setsid), or on Windows with no console (DETACHED_PROCESS)
    bool no_window;        // Windows: a console program given no window (CREATE_NO_WINDOW)
    int64_t group;         // its process group: 0 this program's, PROCESS_GROUP_OWN one it leads, else that one
    bool has_user, has_user_group;
    // POSIX: the user and group it runs as. Given a user alone, by root, it
    // runs in the group the user database has for that user.
    int64_t user, user_group;
    bool has_priority;
    int priority;             // Sable.Concurrency's ThreadPriority's level, -2 to 2
    const char *processors;   // the processors it may run on, their ids with ',' between; NULL: this program's
    // Windows: the account it runs as ("name", "DOMAIN\\name" or
    // "name@domain"), logged on by the password, its UTF-8 bytes with a NUL
    // after them, which the caller zeroes after; NULL: this program's.
    const char *logon_user;
    const char *logon_password;
    // The pseudoterminal it is started in, its controlling terminal on POSIX
    // (the program's end's descriptor), its console on Windows (an HPCON).
    bool has_terminal;
    intptr_t terminal;
} ProcessSpec;

#define PROCESS_GROUP_OWN (-1)

typedef struct PlatformProcess {
    int64_t id;
    int64_t group; // the process group it was started in, its own or one given; 0: this program's
#ifdef _WIN32
    HANDLE process;
    HANDLE job; // the child and what it starts, till process_let_go; NULL if it could not be put in one
    bool other_console; // it was started on a console of its own, or on none
#endif
} PlatformProcess;

// An end of a pipe, this program's: nonblocking, and no child's to inherit.
// PIPE_NONE for none.
typedef intptr_t PlatformPipe;
#define PIPE_NONE ((PlatformPipe)-1)

// The program started, this program's ends of its piped streams in 'pipes'
// (PIPE_NONE for one not piped). Of this program's descriptors it has its
// three streams and no others; its signals are as a program's start out.
static bool process_start(const ProcessSpec *spec, PlatformProcess *process, PlatformPipe pipes[3], ProcessError *error);
// Waits for the process to end, and leaves it unreaped: its identifier
// stays its own until process_reap.
static void process_wait(const PlatformProcess *process);
// Has 'ended' called once, with the context, when the process has ended, and
// leaves it unreaped too: on a thread the platform has for every process
// watched so, or on this one, before it returns, where it has ended already.
// False, and nothing called, where the system can say it only to a thread
// that waits for that process alone (Linux before 5.3, Android), or has no
// descriptor left.
static bool process_on_end(const PlatformProcess *process, void (*ended)(void *context), void *context);
// How the ended process ended — its exit code, and the signal that ended
// it, or 0 — and the system's record of it let go. Once. False, and nothing
// done, where it is not over yet and 'waits' is not set: macOS says that a
// process ends before that can be asked.
static bool process_reap(PlatformProcess *process, bool waits, int64_t *code, int64_t *signal);
// What is kept of a reaped process for process_signal_group, let go of: what
// it started and left runs on.
static void process_let_go(PlatformProcess *process);
// A process not yet reaped sent a signal: process_signal_id's answer.
static int process_signal(const PlatformProcess *process, int signal);
// A process not yet reaped killed, with every process it started and they
// did: process_signal_id's answer for the process itself.
static int process_kill_tree(const PlatformProcess *process);

// The process that started this one, or did so by another, watched from now
// on, and with 'tree' what this one starts gathered to be ended with it
// (parent.c): false where it cannot be.
static bool parent_watch(int64_t id, bool tree);
// Waits, on a thread that does nothing else, until that process has ended,
// however it did.
static void parent_wait(int64_t id);
// This process ended as one that is killed: nothing of it runs any more. With
// 'tree', every process it started and they did is first.
_Noreturn static void process_end_killed(bool tree);
// The process group it was started in sent a signal (on Windows 9 and 15
// alone, which end its job): 0 sent, 1 none of it is left, 2 it may not be,
// 3 the signal is not this system's.
static int process_signal_group(const PlatformProcess *process, int signal);
// The file or URL opened by the application the system has for it, by the
// verb ("open", "edit", "print"; NULL for its default) where the system has
// verbs: Windows' ShellExecuteEx. False, with why, where it cannot be, or
// the system opens nothing so (POSIX, whose opener Sable.Process runs).
static bool process_open(const char *target, const char *verb, ProcessError *error);

// A process of the machine's, any program's, as the system tells of it
// (Sable.Process's RunningProcess). A number it does not say is -1, the
// priority INT64_MIN; a text it does not say NULL.
typedef struct ProcessRecord {
    int64_t id, parent;
    int64_t started, started_nanosecond; // seconds since 1970, and into the second
    // Its start as the system keeps it, which no setting of the clock moves:
    // what tells it from another of its identifier. In ticks since the system
    // booted on Linux, which works 'started' out from the clock; else in
    // nanoseconds since 1970, as the clock was then.
    int64_t mark;
    int64_t processor;                   // nanoseconds of processor time, the user's and the system's
    int64_t resident, private_bytes;     // its resident set (working set), and what is its own of it
    int64_t threads;
    int64_t priority;                    // its nice on POSIX, its base priority on Windows
    const char *name, *path, *user;
    const char *arguments;               // each with a NUL after it
    size_t arguments_length;
} ProcessRecord;

// What processes_list tells of each process, the record's texts the
// platform's until it returns.
typedef void ProcessFound(void *context, const ProcessRecord *record);

// Each process the system lists, or (id >= 0) that one alone, told to
// 'found': how many, or -1 where the system lists none (WASI, iOS), or below
// that -1 less the system's error where it could not be asked now, as with
// no descriptor left; what was told by then is not all. One that has ended, though it is not yet reaped, is not among them.
static int64_t processes_list(int64_t id, ProcessFound *found, void *context);
// Whether a process is there, read of it alone: the mark of the one of the
// identifier, -1 where the system does not say it, -2 where there is none or
// it has ended, and -3 where it could not be read now (no descriptor left):
// there is a process then, which may be another, or have ended unreaped.
static int64_t process_mark(int64_t id);
// What is readable once the process of the identifier has ended, for the
// reactor to watch as a pipe and closed as one: PIPE_NONE where the system
// has none to give, or there is no such process.
static PlatformPipe process_end(int64_t id);
// The process of the identifier, this program's child or not, sent a signal
// (on Windows 9 and 15 alone, which end it): 0 sent, 1 there is none, 2 it
// may not be, 3 the signal is not this system's.
static int process_signal_id(int64_t id, int signal);

// Bytes read (0 at the end) or written; or IO_WOULD_BLOCK; or IO_FAILED,
// net_last_failure saying why. A write to a pipe no one reads fails, and raises no signal. A write that
// would block is tried again with the same bytes.
static int64_t pipe_read(PlatformPipe pipe, void *bytes, int64_t size);
static int64_t pipe_write(PlatformPipe pipe, const void *bytes, int64_t size);
static void pipe_close(PlatformPipe pipe);
// Readiness reported by the reactor with 'key' until unwatched, before it
// is closed.
static bool pipe_watch(PlatformPipe pipe, void *key);
static void pipe_unwatch(PlatformPipe pipe);
// Waits until one of the pipes, none of them watched, may be ready: the
// first to write, the other two to read; each PIPE_NONE for none.
static void pipes_wait(const PlatformPipe pipes[3]);

// What is ready, said by another thread than the one in reactor_wait: a
// pipe of Windows's. tasks.c gives it.
static void reactor_ready(void *key, int events);
// That an event (tasks.c's io_event_open) has happened, said from any
// thread: Windows' change notifications call it. tasks.c gives it.
static void io_event(int64_t handle);

// ---- Pipes, local streams, shared memory and serial ports ------------------

// What Sable.IO's OsPipe, Sable.IO.Ipc and Sable.IO.Ports are over (ipc.c):
// platform_ipc_posix.c gives it for macOS and Linux, platform_ipc_win32.c
// for Windows; on WASI every call fails as unsupported. A call that fails
// gives false, -1 or IO_FAILED, and says why in net_last_failure.

// A handle given as it is: a descriptor, or a HANDLE; -1 for none.
typedef intptr_t PlatformHandle;

// A pipe: each end this program's (a PlatformPipe, nonblocking, watched as
// a child's stream is) or, by its bit in 'children' (1 the reader, 2 the
// writer), a blocking handle for a child to be given, inherited by none.
static bool os_pipe(int children, intptr_t ends[2]);
static void handle_close(PlatformHandle handle);

// A FIFO made at the path, of the permissions (POSIX), and an end of one
// opened, nonblocking: IO_WOULD_BLOCK for a writer while no reader has it.
static bool fifo_make(const char *path, int permissions);
static PlatformPipe fifo_open(const char *path, bool writes);

// The directory a user's local sockets and locks are in: made, of this
// user's alone and checked to be, or (any) one every user may reach. In
// memory the caller frees; NULL when there is none.
static char *local_directory(bool any);

// A local socket's file (POSIX) opened to this user and the group's
// members alone: the group's, of mode 0660. NET_ERROR_NOT_FOUND for a group
// there is none of.
static bool local_share(const char *path, const char *group);

// A named pipe (Windows): 1 for this user alone, 2 messages kept whole, 4
// for this user and the group's members; without 1 and 4 for any user who
// signed in. Others than this user read and write it, and make no instance.
enum { LOCAL_CURRENT_USER = 1, LOCAL_MESSAGES = 2, LOCAL_GROUP = 4 };
// An instance of the pipe of that name to accept a client by; 'first'
// fails if there is one already, another program's perhaps. 'group' is
// the group's name, of LOCAL_GROUP.
static PlatformPipe local_listen(const char *name, int flags, const char *group, bool first);
// Whether a server of the name still listens, said apart from the pipe
// (Windows): a pipe with no instance free is a busy server's, or one that
// has stopped while clients of its are connected still, which keep the name.
// The server and its connections hold it; closed as a handle is. -1 where
// there is none to be had, and local_connect then takes it for busy.
static PlatformHandle local_presence(const char *name, int flags, const char *group);
// The server listens no more: a client that finds no instance free is told
// that there is none.
static void local_absent(PlatformHandle presence);
// 0 once a client is connected to the instance, IO_WOULD_BLOCK before.
static int local_accept(PlatformPipe pipe);
// The pipe's other direction, to write by: a source of its own.
static PlatformPipe local_writer(PlatformPipe pipe);
// A client's end; IO_WOULD_BLOCK while every instance is taken, not found
// once the server has said that it listens no more.
static PlatformPipe local_connect(const char *name, int flags);
// The next part of a message, waited for by the pipe's reader, for a read
// to take: how many bytes it has, 0 for a message of none, and in 'more'
// whether the message goes on after it. LOCAL_MESSAGE_END once the other end
// has gone; IO_WOULD_BLOCK, IO_FAILED.
enum { LOCAL_MESSAGE_END = -16 };
static int64_t local_message_part(PlatformPipe pipe, bool *more);
// The process at the other end, or -1.
static int64_t local_peer_process(PlatformPipe pipe, bool server);

// Shared memory of a name: made (failing NET_ERROR_EXISTS if it is there),
// or opened, at least 'size' bytes; its handle, mapped by file_map as
// FILE_MAP_SHARED, and how big it is in 'actual'. Removed, its name is
// free; what is mapped stays until it is let go.
enum { FILE_MAP_SHARED = 3 };
static PlatformHandle shared_open(const char *name, int64_t size, bool create, int64_t *actual);
static bool shared_remove(const char *name);

// A semaphore of a name, made with the count or opened; one taken without
// waiting (1, or 0 when there is none to take, -1 failing), and given back.
static PlatformHandle semaphore_open(const char *name, int64_t count, bool create);
static int semaphore_try(PlatformHandle semaphore);
// So many given back, or, failing, none.
static bool semaphore_release(PlatformHandle semaphore, int64_t count);
static void semaphore_close(PlatformHandle semaphore);
static bool semaphore_remove(const char *name);

// The file at the path, made if need be, held by this process alone until
// it is closed or the process ends: its handle; IO_WOULD_BLOCK while
// another holds it.
static PlatformHandle lock_try(const char *path);

// A serial port opened (POSIX ends[1] is PIPE_NONE: one end both ways) and
// set as the settings say.
typedef struct SerialSettings {
    int64_t baud;
    int data_bits;
    int parity;    // none, odd, even, mark, space
    int stop_bits; // 1, 2; 3 for one and a half
    int flow;      // none, RTS/CTS, XON/XOFF
    int lines;     // DTR and RTS (SERIAL_) as the port begins; -1 leaves them
} SerialSettings;

enum { SERIAL_DTR = 1, SERIAL_RTS = 2, SERIAL_CTS = 4, SERIAL_DSR = 8, SERIAL_RING = 16, SERIAL_CARRIER = 32 };

static bool serial_open(const char *name, const SerialSettings *settings, PlatformPipe ends[2]);
static bool serial_configure(PlatformPipe port, const SerialSettings *settings);
// The control lines (SERIAL_*), or -1.
static int serial_lines(PlatformPipe port);
static bool serial_set_line(PlatformPipe port, int line, bool on);
static bool serial_break(PlatformPipe port, bool on);
static bool serial_discard(PlatformPipe port, bool input, bool output);
// A handle of its own to the port, to wait by without holding the port; -1
// failing. By it, and on the thread that asks: until the system says that
// the last bit has gone, out of the hardware's own buffer too where the
// driver knows of it.
static PlatformHandle serial_copy(PlatformPipe port);
static bool serial_drain(PlatformHandle port);
// Bytes waiting to be read, or (output) to go; -1 failing. 'cleared' is
// set to the port's errors (SERIAL_ERROR_) the asking cleared, which the
// port's events are then told of (Windows' ClearCommError says both at once;
// elsewhere nothing is cleared).
static int64_t serial_queued(PlatformPipe port, bool output, int64_t *cleared);
// The ports the system tells of, in memory the caller frees: a line of each,
// '\n' after it, of its name and, a '\t' before each, the vendor's and the
// product's number of the USB device it is, in hexadecimal, and that one's
// serial number, manufacturer and product; those empty that are not known. All
// there are on Windows; on macOS, those of USB, beside /dev, which the library
// lists; NULL elsewhere, where the library reads them itself.
static char *serial_names(void);

// What happens on a serial port, as Sable.IO.Ports' SerialPinChange and
// SerialError number it (Windows' EV_ and CE_ bits, .NET's numbers): the
// lines the other end sets changing, a ring, a break; and errors in what
// came, those shifted by SERIAL_ERRORS_SHIFT in one word with the others.
enum {
    SERIAL_PIN_CTS = 0x8,
    SERIAL_PIN_DSR = 0x10,
    SERIAL_PIN_CARRIER = 0x20,
    SERIAL_PIN_BREAK = 0x40,
    SERIAL_PIN_RING = 0x100,
    SERIAL_ERROR_RX_OVER = 0x1,
    SERIAL_ERROR_OVERRUN = 0x2,
    SERIAL_ERROR_PARITY = 0x4,
    SERIAL_ERROR_FRAME = 0x8,
    SERIAL_ERROR_TX_FULL = 0x100,
    SERIAL_ERRORS_SHIFT = 16
};
// The port's events waited for by a thread of their own (ipc.c): the
// platform's state, over a handle of its own to the port, or NULL failing.
static void *serial_events_open(PlatformPipe port);
// Waits for events: what happened (SERIAL_PIN_ | SERIAL_ERROR_ << shift),
// 0 for nothing (a while passed, or serial_events_stop was called), -1 once
// the port can be waited on no more.
static int64_t serial_events_wait(void *state);
// The wait under way, on another thread, ended at once, and any after it.
static void serial_events_stop(void *state);
// Freed, once no thread waits.
static void serial_events_close(void *state);

// ---- Ping, raw sockets, changes and statistics (net.c) -----------------------

// A socket of datagrams (an unprivileged ICMP one) or raw, of the protocol.
static PlatformSocket socket_raw(int family, int protocol, bool raw);
// An ICMP error the system has for the socket, taken (Linux's error queue):
// its type and code, who sent it, and the bytes of the echo it answers.
static int64_t socket_icmp_error(PlatformSocket socket, int *type, int *code, PlatformAddress *from, void *bytes, int64_t size);

// An echo sent and its reply waited for (Windows: IcmpSendEcho2); the
// status, IcmpSendEcho's, in out[0], the round trip in milliseconds in
// out[1], and who answered in 'from'; false when it could not be sent.
static bool ping_echo(const PlatformAddress *to, int timeout, int hops, bool dont_fragment, const void *bytes, int64_t size, int64_t out[2], PlatformAddress *from);

// Changes to the interfaces and their addresses, as they come: a socket the
// reactor watches (POSIX), whose messages are drained and only said to have
// come; or (Windows) the system's callbacks, which tell the event.
#ifdef _WIN32
static void *changes_watch(int64_t event);
static void changes_unwatch(void *watch);
#else
static PlatformSocket changes_open(void);
static void changes_drain(PlatformSocket socket);
#endif

// A TCP connection or listener, or a UDP socket, of the system's.
typedef struct PlatformConnection {
    PlatformAddress local, remote;
    int state; // TCP's, as Sable.Net's TcpState numbers them
    int64_t process; // -1 unknown; TCP's alone are looked for
} PlatformConnection;

// Every one of the protocol's (6 TCP, 17 UDP), in memory the caller frees:
// how many, or -1. macOS lists only this process's without an entitlement;
// the processes are those this one may look into (/proc/<pid>/fd on Linux,
// libproc on macOS).
static int connections_list(int protocol, PlatformConnection **rows);
// The protocol's counters (NetworkStatistics): false where there are none.
static bool protocol_counters(int protocol, int64_t counters[8]);

// ---- Signals ---------------------------------------------------------------

// The signal caught from now on, process.c's signal_arrived called with it
// on a thread of the runtime's own — never in a handler; or left to do what
// it did before. False where the system will not (SIGKILL) or the runtime
// may not (SIGSEGV, which it watches).
static bool signal_catch(int signal);
static void signal_let_go(int signal);
static void signal_arrived(int signal);
// The signal sent to this process.
static bool signal_raise(int signal);
// Whether this process ignores it now; and this process ended as it ends one
// that does nothing about it.
static bool signal_ignored(int signal);
static void signal_end(int signal);

// ---- Service managers ------------------------------------------------------

// A Windows service's part with the Service Control Manager: 0 connects to
// it, waiting until it has (a stop it asks for is SIGTERM's, signal_raise's);
// 1, 2 and 3 tell it the service is running, stopping and stopped, and 4 that
// it is stopped having failed. 0 done, 1 the program is not a service, 2 it
// failed, 3 there are no Windows services here.
static int service_control(int call);

// ---- The terminal ----------------------------------------------------------

// Whether a standard stream (0, 1, 2) is a terminal; whether it is one that
// reads escape sequences, asked to if it must be; and its size, where it says.
static bool terminal_is(int stream);
static bool terminal_styles(int stream);
static bool terminal_size(int stream, int *columns, int *rows);

// The mode of standard input's terminal: 0 as it was found, or raw — keys as
// they are typed, shown nowhere, the interrupt's doing what they do or, in
// TERMINAL_RAW_ALL, coming as keys too. The mode it had; -1 where there is
// no terminal to change.
enum { TERMINAL_RAW = 1, TERMINAL_RAW_ALL = 2 };
static int terminal_mode(int mode);

// What standard output's terminal shows that is to be undone, and, from
// TERMINAL_STATUS_SHIFT up, how many lines at the foot of standard error's
// are the program's status (progress bars redrawn in place), the cursor on
// the last: erased.
enum { TERMINAL_ALTERNATE = 1, TERMINAL_NO_CURSOR = 2, TERMINAL_STATUS_SHIFT = 8 };
static void terminal_show(int shown);

// What erases so many lines of status, the cursor on the last: back to the
// first, and everything from there on. Its length; safe in a signal's
// handler. 'text' has 32 bytes.
static size_t terminal_status_erasing(int lines, char *text);

// The terminal as it was found, whatever was done to it: what a trap, the
// program's end and a signal that ends it do first. Safe in a signal's
// handler.
static void terminal_restore(void);

// What else is to be undone at a terminal as the program ends, noted: bytes
// to write to the output's, and the modes of both put back as they are now,
// where an input is given (else -1). Of a note, an order: the later is undone
// before the earlier, and what Console did at its place among them.
// TERMINAL_NOTE_NONE where one is no terminal, TERMINAL_NOTE_FULL where there
// is no place for another. One caller at a time, for all of these.
enum { TERMINAL_NOTE_NONE = 0, TERMINAL_NOTE_FULL = -1 };
static int64_t terminal_note_open(int64_t input, int64_t output);
// The bytes to write as the program ends, and as it goes on after it was
// stopped, in place of those before; false for more than there is room for.
static bool terminal_note_write(int64_t note, const char *ending, size_t ending_length, const char *resuming, size_t resuming_length);
// Whether it is yet to be undone; and undone now, if it is.
static bool terminal_note_is(int64_t note);
static void terminal_note_close(int64_t note);

// The signals that would end the program watched, when there is anything to
// undo: called where one is no longer caught.
static void terminal_watch(void);

// A byte of what is typed, within so many milliseconds (however long for
// less than none): or that there was none, or will be no more.
enum { TERMINAL_ENDED = -1, TERMINAL_NOTHING = -2 };
static int terminal_read(int64_t milliseconds);

// Standard input waited for by a thread, which another can end: NULL where
// there is none to wait for.
typedef struct InputWait InputWait;
static InputWait *input_wait_open(void);
// Waits until something may have been typed or the input ended, within so many
// milliseconds (however long for less than none), or the wait was ended. False
// for the time passed; what came may be nothing terminal_read gives.
static bool input_wait(InputWait *wait, int64_t milliseconds);
// Before input_read on the thread that waits: false where it was ended. On
// Windows the read itself waits, and is ended too; then it gives -1.
static bool input_wait_begin(InputWait *wait);
static void input_wait_end(InputWait *wait);
// The wait ended, called by any thread; and whether it was.
static void input_wait_stop(InputWait *wait);
static bool input_wait_stopped(const InputWait *wait);
static void input_wait_close(InputWait *wait);
// Whether input_read would give something, or the input's end, at once.
static bool input_is_ready(void);

// A pseudoterminal: a terminal whose other end is this program's, which
// types at it and reads what is written to it. NULL where there is none.
typedef struct Pty Pty;
enum { PTY_LINES = 1, PTY_ECHO = 2, PTY_SIGNALS = 4 };
static Pty *pty_open(void);
static const char *pty_name(const Pty *pty);
static void pty_close(Pty *pty);
static int pty_read(Pty *pty, int64_t milliseconds);
static bool pty_write(Pty *pty, int byte);
static bool pty_resize(Pty *pty, int columns, int rows);
// PTY_LINES, PTY_ECHO and PTY_SIGNALS as they are; -1 where it does not say.
static int pty_mode(const Pty *pty);
// What a ProcessSpec's terminal is, for a program to be started in it.
static intptr_t pty_terminal(const Pty *pty);
static bool pty_attach(const char *name, bool controlling);

static char *current_directory(void);
static bool change_directory(const char *name, FileError *error);
static int64_t process_id(void);
// The path the program can be started by again, from its arguments or the system.
static char *executable_path(int argc, char **argv);

// ---- Randomness ----------------------------------------------------------

// 'length' bytes, however many, from the system's secure random source;
// false, the buffer's contents then not to be used, when it gives fewer.
static bool random_bytes(void *buffer, size_t length);

#endif
