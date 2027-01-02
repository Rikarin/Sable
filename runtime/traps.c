// The Sable runtime: traps — how a program stops when it cannot go on.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Stopping and writing -------------------------------------------

// Overflow, division by zero, an unreachable point reached: not catchable,
// not unwound. Say why, then stop (docs/06 §6.6).
//
// With SABLE_BACKTRACE set, a trap says where it happened, a frame per line
// (print_backtrace, over the platform's capture_frames and name_frame). A
// stack overflow is a trap too, which the platform catches (platform_start).

// Where the compiled code is: set just before a call into the runtime that
// can trap (an index checked here, an unowned reference read), so that the
// trap can say which line made the call. A trap the compiled code makes
// itself passes its place to sable_trap_at instead. Each thread has its own.
_Thread_local const char *sable_trap_site;

// Whether a trap prints a backtrace: SABLE_BACKTRACE set to anything but
// '0' ('1', or 'full', which also shows the runtime's own frames). Off by
// default, so that a trap's message is the whole of its output.
static int backtrace_wanted(void) {
    const char *setting = getenv("SABLE_BACKTRACE");
    if (setting == NULL || strcmp(setting, "0") == 0) {
        return 0;
    }

    return strcmp(setting, "full") == 0 ? 2 : 1;
}

// The frames of the calls that led to a trap, on standard error: from the
// caller of the runtime function the compiled code called, unless 'full'
// asks for those too. 'own' is how many frames are the runtime's.
static void print_task_backtrace(void);

__attribute__((noinline)) static void print_backtrace(int own) {
    int wanted = backtrace_wanted();
    if (wanted == 0) {
        return;
    }

    void *frames[BACKTRACE_DEPTH];
    int count = capture_frames(frames, BACKTRACE_DEPTH);
    int first = wanted == 2 ? 0 : own;
    fprintf(stderr, "backtrace:\n");
    for (int i = first; i < count; i++) {
        char text[600];
        name_frame(frames[i], text, sizeof text);
        fprintf(stderr, "  %2d  %s\n", i - first, text);
    }

    print_task_backtrace();
}

// A line of a trap's report: all of the message, a NUL in it too.
static void print_trap_message(const char *before, const char *message, int message_length) {
    fputs(before, stderr);
    fwrite(message, 1, (size_t)message_length, stderr);
    fputc('\n', stderr);
}

// The trap as it is said with no panic hook: the message, and the place
// on the next line.
static void print_trap(const char *message, int message_length, const char *site) {
    print_trap_message("fatal error: ", message, message_length);
    if (site != NULL) {
        fprintf(stderr, "  at %s\n", site);
    }
}

// The program's panic hook (Panic.setHook), run with the trap and the
// frames of the calls that led to it ('own' as for print_backtrace); false
// when the program has none, and the default report is said instead. In
// io.c, where strings and arrays are made.
static bool run_trap_hook(const char *message, int message_length, const char *site, int own);

// The program expects to trap (Runtime.expectTrap): what ends it is no crash
// to report — unless a debugger is attached, which is to stop at it as ever.
void sable_trap_expected(void) {
    if (!sable_debugger_attached()) {
        expect_trap();
    }
}

// How a trap ends the program: with 0 as a trap does (stop_trapped, status
// 134); with another status as main's error does (1), standard output and
// error written out first.
_Noreturn static void stop_with(int status) {
    coverage_write();
    profile_write();
    if (status == 0) {
        stop_trapped();
    }

    fflush(stdout);
    fflush(stderr);
    stop_at_once(status);
}

// ---- Catching ---------------------------------------------------------------

typedef struct SableHandler SableHandler;

// The cancellation handlers the thread is running, the innermost first (tasks.c).
static _Thread_local SableHandler *handlers_running;
static void handlers_leave(SableHandler *outer);

// The array a view was made of, or, where the call put another in its place,
// a copy of that one's run (arrays.c).
typedef struct SableArray SableArray;
typedef struct SableSlice SableSlice;
static SableArray *array_of_view(const SableSlice *view, const SableMetadata *type);

// The buffer of the array, or the slice, at a place given back by a range of it (arrays.c).
static void lent_range_back(const void *place, bool of_slice, int64_t lenders, const SableSlice *view);

// What is out of its place for a call (HeldStorage.sb's lend and move), in
// the frame of the function that moved it, the last lent first on each thread.
// The call returns, and it is put back; or panics, to a place that catches it
// (lent_put_back). Not of what is lent over a wait of its task, which no
// catching call is around.
typedef struct SableLent {
    struct SableLent *previous;
    void *place;
    const void *from;
    int64_t size; // of a range, how many lent its buffer before (sable_slice_lend_range)
    int32_t kind; // LENT_...
    const SableMetadata *view; // the array's, where 'from' is a view of the whole of it (keepViews); else null
} SableLent;

enum {
    LENT_BITS,        // moved out
    LENT_MOVES,       // the same, and it may hold addresses of its own parts
    LENT_ARRAY_RANGE, // still in its place, which is an array's: 'from' is the view of a range of it
    LENT_SLICE_RANGE, // the same, of a slice's
};

static _Thread_local SableLent *lent_places;

void sable_lent_kept(SableLent *lent, void *place, const void *from, int64_t size, int32_t moves) {
    *lent = (SableLent){ lent_places, place, from, size, moves ? LENT_MOVES : LENT_BITS, NULL };
    lent_places = lent;
}

void sable_lent_range_kept(SableLent *lent, void *place, const SableSlice *view, int64_t lenders, int32_t kind) {
    *lent = (SableLent){ lent_places, place, view, lenders, kind, NULL };
    lent_places = lent;
}

void sable_lent_view_kept(SableLent *lent, void *place, const SableSlice *view, const SableMetadata *array) {
    *lent = (SableLent){ lent_places, place, view, sizeof(SableArray *), LENT_BITS, array };
    lent_places = lent;
}

// The last lent, as nearly all are when they are put back; else, where a call
// is lent several places, looked for. The search is in the function, so that a
// caller this is inlined into, a hot loop's as well, has no call here to save
// registers for.
void sable_lent_back(SableLent *lent) {
    if (lent_places == lent) {
        lent_places = lent->previous;
        return;
    }

    SableLent *at = lent_places;
    while (at->previous != lent) {
        at = at->previous;
    }

    at->previous = lent->previous;
}

// As a panic is caught, and the frames that hold what was lent since are there
// still: each back in its place, as the calls had it. What was stored in the
// place meanwhile is leaked, as what the frames held is.
static void lent_put_back(SableLent *outer) {
    for (; lent_places != outer; lent_places = lent_places->previous) {
        SableLent *lent = lent_places;
        if (lent->view != NULL) {
            *(SableArray **)lent->place = array_of_view(lent->from, lent->view);
            continue;
        }

        if (lent->kind >= LENT_ARRAY_RANGE) {
            lent_range_back(lent->place, lent->kind == LENT_SLICE_RANGE, lent->size, lent->from);
            continue;
        }

        memcpy(lent->place, lent->from, (size_t)lent->size);
        if (lent->kind != LENT_MOVES) {
            continue;
        }

        uintptr_t *words = lent->place;
        uintptr_t from = (uintptr_t)lent->from;
        for (size_t i = 0; i < (size_t)lent->size / sizeof *words; i++) {
            if (words[i] - from < (uintptr_t)lent->size) {
                words[i] += (uintptr_t)lent->place - from;
            }
        }
    }
}

// Where a trap goes back to: Task.catchingPanic's call (io.c's
// sable_panic_catch), innermost first, on each thread. A trap with a place in
// the source — the compiled code's, or one the program asks for
// (fatalError, precondition) — on a thread with one goes back there instead
// of ending the program; one with no place (memory run out, every task
// waiting, the runtime's own state broken) and an error main threw still end
// it. Nothing is unwound: the frames between are dropped, and what they held
// is leaked, a lock they held is still held. What the runtime keeps of the
// thread that the frames between could have changed is put back as it was
// (sable_panic_catch).
typedef struct PanicCatch {
    struct PanicCatch *previous;
    uintptr_t frame;              // where the frames a trap drops end: sable_panic_catch's own
    int32_t barrier;              // panic_barrier as it was set
#if SABLE_CAN_JUMP
    PlatformJump place;
#endif
    // What the thread's runtime state was as it was set, to put back.
    int64_t accesses;
    int32_t release_nesting, release_outer;
    int64_t release_base;
    int32_t epoch_depth;
    int32_t images; // images_held, objects.c
    int64_t registering_image;
    int64_t describing, described_once; // metadata.c's
    GlobalMaking *globals; // globals_making, threads.c
    SableHandler *handlers; // handlers_running
    SableLent *lent; // lent_places
    struct SableRegion *regions, **regions_outer; // region_loans, references.c
    const char *trap_site;
    // The trap, once caught: its message and place copied (they may be in
    // the frames dropped), and the frames of the calls that led to it.
    char *message;
    int message_length;
    char *site;
    void *frames[BACKTRACE_DEPTH];
    int frame_count, first_frame;
} PanicCatch;

static _Thread_local PanicCatch *panic_catches;

// How many have been caught, on every thread: what SABLE_CHECK_LEAKS's
// report says leaked by design (leaks.c).
static int64_t panics_caught;

// How deep the thread is in work of the runtime's own that runs compiled
// code and keeps state of its own in the frames between — a task's step,
// a parallel loop, a closure C calls — which a jump back past it would
// leave broken: a trap goes back only to a place set inside the innermost
// of them, never past one.
static _Thread_local int32_t panic_barrier;

static inline void panic_barrier_enter(void) {
    panic_barrier++;
}

static inline void panic_barrier_leave(void) {
    panic_barrier--;
}

static void frames_dropped(uintptr_t low, uintptr_t high); // leaks.c

// The trap, gone back to the innermost place to catch it at, if there is
// one it can go back to; 'own' as for print_backtrace. Returns if not.
__attribute__((noinline)) static void catch_trap(const char *message, int message_length, const char *site, int own) {
#if SABLE_CAN_JUMP
    PanicCatch *point = panic_catches;
    if (point == NULL || point->barrier != panic_barrier) {
        return;
    }

    char *copied = malloc((size_t)message_length + 1);
    char *place = site == NULL ? NULL : strdup(site);
    if (copied == NULL || (site != NULL && place == NULL)) {
        free(copied);
        free(place);
        return;
    }

    memcpy(copied, message, (size_t)message_length);
    copied[message_length] = 0;
    point->message = copied;
    point->message_length = message_length;
    point->site = place;
    point->frame_count = capture_frames(point->frames, BACKTRACE_DEPTH);
    // catch_trap's frame stands where print_backtrace's would.
    point->first_frame = own < point->frame_count ? own : point->frame_count;
    panic_catches = point->previous;
    __atomic_fetch_add(&panics_caught, 1, __ATOMIC_RELAXED);
    // While the frames that say what the thread was in are there still.
    globals_unmake(point->globals);
    handlers_leave(point->handlers);
    lent_put_back(point->lent);
    frames_dropped((uintptr_t)__builtin_frame_address(0), point->frame);
    platform_jump_back(point->place);
#else
    (void)message, (void)message_length, (void)site, (void)own;
#endif
}

// The first trap ends the program: one on another thread at the same time
// — a trap can happen on any of the pool's threads — waits for it to, but
// not without end for a panic hook (trap_second). The
// thread saying a trap remembers it, so that a trap in the panic hook can
// still say what the hook was given.
static int trap_claimed;
static _Thread_local bool trap_reporting;
static const char *first_message, *first_site;
static int first_length;

// While the panic hook runs it may wait for the very thread that traps next,
// a flush's or a sender's, which would wait for the hook in turn: that one
// waits so long, and then ends the program itself.
static int trap_hooked, trap_given_up;
static const int64_t TRAP_HOOK_WAIT = 5000000000;

// The trap of a second thread, while the first's is said.
_Noreturn static void trap_second(const char *message, int message_length, const char *site) {
    const int64_t part = 100000000;
    for (int64_t waited = 0;; waited += part) {
        sable_time_sleep(part);
        if (waited < TRAP_HOOK_WAIT || !__atomic_load_n(&trap_hooked, __ATOMIC_ACQUIRE)
            || __atomic_exchange_n(&trap_given_up, 1, __ATOMIC_ACQ_REL) != 0) {
            continue;
        }

        print_trap(first_message, first_length, first_site);
        print_trap_message("fatal error: another thread trapped while the panic hook ran: ", message, message_length);
        if (site != NULL) {
            fprintf(stderr, "  at %s\n", site);
        }

        stop_with(0);
    }
}

// The trap, said and stopped at; 'own' as for print_backtrace, 'status' as
// for stop_with. The program's panic hook says it, if it set one; a trap
// in the hook falls back to the default report, of the trap the hook was
// given and then of its own.
//
// One that can be caught ('catchable') goes back to Task.catchingPanic's
// call, if the thread is in one it can go back to (catch_trap), and is not
// said. In the hook, only a call the hook made catches. Under WASI, where there is no going back, it is said as ever, and
// that it was not caught.
__attribute__((noinline)) _Noreturn static void trap_report(const char *message, int message_length, const char *site, int own, int status, bool catchable) {
    if (catchable) {
        catch_trap(message, message_length, site, own);
    }

    fflush(stdout);
    if (trap_reporting) {
        print_trap(first_message, first_length, first_site);
        print_trap_message("fatal error: the panic hook trapped: ", message, message_length);
        if (site != NULL) {
            fprintf(stderr, "  at %s\n", site);
        }

        stop_with(0);
    }

    if (__atomic_exchange_n(&trap_claimed, 1, __ATOMIC_ACQ_REL) != 0) {
        trap_second(message, message_length, site);
    }

    terminal_restore();
    bool uncaught = !SABLE_CAN_JUMP && catchable && panic_catches != NULL;
    panic_catches = NULL;
    trap_reporting = true;
    first_message = message;
    first_length = message_length;
    first_site = site;
    // Before the hook, which may end the program itself.
    trap_note(message, (size_t)message_length, site);
    __atomic_store_n(&trap_hooked, 1, __ATOMIC_RELEASE);
    bool said = run_trap_hook(message, message_length, site, own);
    __atomic_store_n(&trap_hooked, 0, __ATOMIC_RELEASE);
    if (!said) {
        print_trap(message, message_length, site);
        print_backtrace(own);
    }

    if (uncaught) {
        fprintf(stderr, "note: not caught: Task.catchingPanic is unsupported under WASI\n");
    }

    stop_with(status);
}

// A trap with the place in the source it happened at, as 'file:line:column',
// or none: the message on one line, and the place on the next.
__attribute__((noinline)) _Noreturn void sable_trap_at(const char *message, const char *site) {
    // print_backtrace (or run_trap_hook), trap_report and this one.
    trap_report(message, (int)strlen(message), site, 3, 0, site != NULL);
}

// An error about to be thrown, which does nothing: where a debugger stops at
// every 'throw' (docs/04 "Debugging, as implemented"), its caller's frame the
// line that throws. Called by code built with debug information alone, with
// where the error is (NULL where it has no bytes) and its type's metadata
// (NULL where that is not at hand), which a debugger reads as the first two
// arguments. The empty instruction keeps the call, and what it is given.
__attribute__((noinline)) void sable_will_throw(const void *error, const SableTypeMetadata *type) {
    __asm__ volatile("" : : "r"(error), "r"(type));
}

// A trap that has no place in the source: one the whole program reaches —
// memory run out, an object kept alive by its own deinit, every task waiting.
_Noreturn void sable_trap(const char *message) {
    sable_trap_at(message, NULL);
}

// A trap in a runtime function the compiled code called: at the call.
_Noreturn static void trap_here(const char *message) {
    sable_trap_at(message, sable_trap_site);
}
