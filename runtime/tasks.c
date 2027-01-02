// The Sable runtime: tasks — the executor.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Tasks -----------------------------------------------------------------

// Concurrency (docs/02 §2.7): tasks are stackless (#276). The compiler makes
// each async function a coroutine (AsyncLowering): a frame, on its task's
// slab (frames.c), a resume function that runs it until it finishes or must
// wait, and a drop function that destroys what it holds part-way. A task is
// the root of such a chain: its body's start function, which makes the root
// frame, and its resume and drop functions.
//
// The pool. Tasks run on a pool of worker threads, one per core (or as
// many as SABLE_WORKERS says), started as the first task is spawned. Each
// worker has a run queue of its own for each band of priority — a
// Chase–Lev deque, which the worker pushes to and which every worker,
// itself included, takes from at the far end, so that a worker runs its
// tasks in the order they became ready and an idle one steals the oldest.
// A task made ready on the program's own thread goes to a queue of the main
// thread's, which only the workers take from, half of it at a time; one made ready on another thread that is no worker —
// a timer firing, the blocking pool — or put behind the rest by
// Task.yield(), goes to the global injection queue, one per band. A worker
// looking for work takes the highest band first: its own queue, the
// injection queue, the main thread's, then the others'. A worker with
// nothing to do parks
// on a condition, until a task is queued or the earliest sleeper is due.
// Tasks never block a worker: they wait by suspending.
//
// Waiting. A task that must wait says so where it waits — on a task not yet
// finished, a group's next child, Task.yield(), a sleep, an actor, a wait
// list — and returns all the way up to the worker, having only noted what
// it waits for (task->pending). Only once its resume function has returned
// does the worker put it where it will be woken: until then another worker
// must not resume it. Whatever it waits for may have happened meanwhile;
// the worker checks, under the lock that guards it, and queues the task at
// once if so — the task asks again as it resumes.
//
// The task tree. A task is spawned and finishes without a lock. Its parent's
// 'children' is a list only ever pushed to, where it stays, finished or not,
// held by a reference of the list's, until the parent spawns enough to look
// the list over (sweep_children) or finishes; 'live' counts the body and the
// children not yet finished, and whoever counts it to nothing finishes the
// task (complete). A group's finished children are behind its own lock, and
// a wait list's tasks behind its own. One lock, tree_lock, is for whoever
// goes from task to task: an escalation, a cancellation and a drop. What
// they reach stays: they hold a handle of the task they begin with, or it
// waits for them; a child is held by its parent's list, which is taken apart
// only under the lock; and a task that another waits for, or that has held
// an actor, where an escalation may have found it, takes the lock once as it
// finishes, before it may be freed. A task that begins to wait for another
// does so under the lock too. Taken first of tree_lock, then a wait list's or
// timers.lock.
// The sleepers are a heap by deadline under a lock of their own, served by
// whichever worker looks for work first once one is due; a parked worker
// waits no longer than until the earliest.
//
// Actors. Each actor has a serial executor in three words after its fields
// (SableExecutor, below; compiler/src/SIL/SilGenActors.sb), whose address names the actor here: an inbox, which a task that finds the actor busy
// pushes itself onto without a lock, with a bit for 'held'; and a queue,
// which only the task holding the actor touches. A call into an actor from
// outside it hops (sable_actor_hop): the task takes the actor if no one
// holds it, and runs on; otherwise it waits in the inbox, and is handed the
// actor as its holder lets go — when the holder hops away, finishes, or
// suspends, since actors are reentrant (docs/06 §6.7): a task suspended
// inside an actor's method lets other calls in until it resumes, when it
// must take the actor again. Hopping to the actor the task is already on costs a
// comparison. The waiting tasks are handed the actor in the order of
// their priority bands, then of their arrival.
//
// The main executor. The program's own thread runs its entry (the main
// task) and every task on the main actor ('@MainActor' code): such tasks
// go to the main queue, which the main thread runs while the main task
// waits, and as the program ends. With SABLE_WORKERS=0 there is no pool:
// the main thread runs every task, one at a time, in the order they become
// ready — stage 2's single executor, deterministic, which the interpreter
// reproduces.
//
// Tasks are structured (SYNTAX.md §19). A task spawned from another is its
// child: it starts with its parent's priority, it is canceled when its
// parent is, and its parent, once its own body has finished, finishes only
// when every child has. A detached task has no parent. Canceling is
// cooperative: a canceled task is marked, the cancellation handlers it has
// installed run there and then, a sleep it is in ends at once, and so on
// down through its children; the task itself goes on until it asks.
//
// A cancellation shield (sable_task_shield_enter) keeps the running task from
// seeing that it is canceled: 'canceled', which all its waits ask, is false
// while it is in one, and 'cancel_held' says what it is again once it is
// out. So a wait asks no more than it did, and only a cancellation looks for
// a shield: it wakes nothing of a shielded task, and runs only the handlers
// installed, and reaches only the children made, outside the shield. The
// children made in it are canceled as the task leaves it, if any still run.
//
// Priorities order the run queues, by band (high, medium, low,
// background), and a lower band has a turn now and then all the same
// (lower_turn). A task waiting for another of a lower priority escalates it,
// and what it waits for and its children, to its own: they are queued in
// the higher band from then on. Task.currentPriority is the priority a task
// was given, escalated or not.
//
// A library's own executor (Sable.Core's LocalExecutor, executors.c) runs the
// tasks started on it where the library says, on the thread of the code that
// has it: 'local' is such a task's place there. Wherever it is woken from, it
// goes to its executor's queue (local_push), but while it is on an actor.
//
// The program ends once every task has finished or can no longer go on
// (sable_tasks_drain): with nothing queued, running or asleep, a task still
// waiting — on something no task will ever give — is dropped, its frames
// destroyed by their drop functions, so what they held is given back. A task
// may say that its sleeps are in the background (sable_task_background_sleep):
// these keep no program going, and the one it is in as the program ends is cut
// short, the task canceled, so that it does what it does last. As main
// returns it ends early too, once: what it does may be what the program is
// kept waiting by, a connection still open.

struct SableHandler {
    void (*run)(void *context);   // a cancellation handler: run as the task is canceled
    void *context;
    struct SableHandler *next;    // the one installed before it
    bool shielded;                // installed in a cancellation shield: a cancellation does not run it
    int32_t references;           // its task's list, and a cancellation that is to run it
    int32_t state;                // HANDLER_*
    bool waited;                  // a thread waits until it has run
    struct SableThread *runner;   // HANDLER_RUNS: where
    struct SableHandler *outer;   // the one the thread ran that this one is run from
};

// A handler: installed; found by a cancellation, which is to run it; being
// run, by the cancellation or by its own task, whichever comes to it first;
// and run.
enum { HANDLER_WAITS, HANDLER_TAKEN, HANDLER_RUNS, HANDLER_RAN };

typedef struct SableGroup SableGroup;

// What a task waits for, noted where it suspends, acted on once it has.
enum {
    PENDING_NONE,
    PENDING_WAIT,   // a task to finish
    PENDING_GROUP,  // a group's child to finish
    PENDING_YIELD,  // the others queued to run
    PENDING_SLEEP,  // its deadline
    PENDING_HOP,    // an actor, or the main thread
    PENDING_PARK,   // a wait list to be woken
    PENDING_IO,     // a socket to be ready
    PENDING_BLOCKING, // its blocking work to be done, on the blocking pool
};

// An actor's serial executor: three words at the end of the actor object.
typedef struct SableExecutor {
    uintptr_t inbox;          // tasks waiting, the latest first, with EXECUTOR_HELD and EXECUTOR_RAISED
    struct SableTask *queue;  // tasks waiting, in turn order: the holder's alone
    uintptr_t holder;         // the task holding it, when known, with its band: what a waiter escalates
} SableExecutor;

// In the inbox's low bits, a task's address having none: a task holds the
// actor; and one that waits for it was escalated since, so that the holder
// looks for it in the queue as it lets the actor go.
enum { EXECUTOR_HELD = 1, EXECUTOR_RAISED = 2, EXECUTOR_BITS = EXECUTOR_HELD | EXECUTOR_RAISED };

// In 'waiting_for', beside an actor's address: that it is one, not a task's;
// and that the waiting task's escalation is at the actor, which has to stay.
enum { WAITS_FOR_ACTOR = 1, WAITS_BUSY = 2 };

// The main actor, as compiled code names it: an actor identity, not an object.
#define MAIN_ACTOR ((void *)1)

// Work for the blocking pool, in its queue: a task's, or the runtime's own.
typedef struct BlockingJob {
    void (*run)(struct BlockingJob *job);
    struct BlockingJob *next;
} BlockingJob;

typedef struct SableTask {
    void *(*start)(void *context);   // makes the root frame
    bool (*resume)(void *frame);     // runs it: whether it finished
    void (*drop)(void *frame);       // destroys what it holds, part-way
    void *context;
    void *frame;                     // the root frame, once begun
    struct SableTask *next;          // in the main queue, or in its own executor's
    struct LocalTask *local;         // a LocalExecutor's: its place there (executors.c); else NULL
    struct SableTask *next_injected, *previous_injected; // in an injection queue
    struct SableTask *next_mail;     // in an actor's inbox or queue
    struct SableTask *waiters;       // tasks waiting for this one, the last to come first, through 'next_waiter'; WAITERS_DONE once it has finished
    struct SableWaitList *finish_list; // tasks waiting for this one until they are canceled; made for the first
    struct SableTask *next_waiter;   // there, or in a wait list, by when it parked
    union {
        struct SableTask *previous_waiter; // in a wait list
        struct SableTask *mail_tail;       // the first of its band in an actor's queue, and so in no list: the last of it there
    };
    union {                          // what its escalation reaches:
        struct SableTask *waiting_on; // the task it waits for; read by task_awaited, as it may be
        uintptr_t waiting_for;       // the actor it waits for, or is about to, with WAITS_FOR_ACTOR: whose holder it reaches
    };
    struct SableTask *parent;        // NULL for a detached task, and for one that has finished, which its parent need not outlive
    struct SableTask *children;      // children, some finished, through 'next_sibling': pushed to without a lock
    struct SableTask *next_sibling;  // changed, once it is in the list, only under tree_lock
    int32_t child_count;             // how many that is, and
    int32_t sweep_at;                // how many there are before the finished are taken out
    struct SableTask *next_alive, *previous_alive; // every task not yet freed, by 'alive_list'
    int64_t serial;                  // how many were spawned before it
    SableGroup *group;               // the group it was spawned in; GROUP_DONE if it finished before it was told
    struct SableTask *next_done;     // among its group's finished children
    SableAccesses accesses;          // those in progress as it waits (exclusivity.c)
    SableHandler *handlers;          // its cancellation handlers, the latest first
    void *actor;                     // where it runs: NULL (anywhere), MAIN_ACTOR, or an actor's executor
    void *held;                      // the actor's executor it holds, or NULL
    void *pending_on;                // what it waits for
    int32_t pending;                 // PENDING_*
    int32_t suspended;               // what it is suspended for, PENDING_* (PENDING_NONE once it has run on, not as it is queued to): for 'sable diag tasks'
    int32_t io_direction;            // PENDING_IO: 0 to read, 1 to write
    bool io_background;              // and what it waits for is a background event
    void *io_source;                 // the socket it waits on, or NULL; under the source's lock
    int64_t io_handle;               // the handle it named it by, which a close since makes stale
    union {                          // it waits for one of the two at most:
        struct SableTask *next_io;   // among the tasks waiting on one socket the same way
        void *blocking_context;      // PENDING_BLOCKING: what its work is given,
    };
    void (*blocking_run)(void *context); // the work,
    BlockingJob blocking_job;        // and that in the blocking pool's queue
    int32_t runnable;                // queued and not yet taken: the first to take it runs it
    int32_t inject_band;             // the injection queue it is in, or -1; under inject_lock
    int32_t references;              // what may reach it still: task_release
    uint32_t shields;                // the cancellation shields it is in, one in another; changed by the task, under tree_lock
    int64_t deadline;                // asleep until this monotonic time
    int64_t sleeper;                 // its place among the sleepers, or -1
    uint8_t background_sleep;        // its sleeps keep no program going (sable_task_background_sleep): 1, or 2 once main's return has ended one
    bool timed;                      // it sleeps until its deadline or a child's word (sable_task_timed_end), and
    bool timed_woken;                // has had it: set under timers.lock
    int32_t entry;                   // the session's entry it was spawned in, or by a task of (session.c); below 0 once that is to end
    int64_t base_priority;           // as given: Task.currentPriority
    int64_t priority;                // as escalated: its band
    int64_t live;                    // its children not yet finished, and its body
    struct TaskLocalValue *locals;   // the task-locals bound where it is, the innermost first (below)
    bool done;
    bool held_actor;                 // it has: an escalation may look at it
    uint8_t mail_band;               // the band it is in an actor's queue in: its own as it came there
    uint8_t alive_list;              // the list of those alive it is on
    bool canceled;                  // asked to stop, as its own code sees it: it asks Task.isCanceled, and sleeps end at once
    bool cancel_held;                // asked to stop, and in a shield, which keeps it from its code: 'canceled' once it is out
    uint16_t made_in;                // its parent's shield it was made in, or 0
    int64_t park_ticket;             // PENDING_PARK: not parked if the list was woken since (-1: no ticket)
    bool park_cancellable;           // PENDING_PARK: not parked if canceled, and woken by a cancellation
    bool granted;                    // its last park for a grant ended with one, and not with a cancellation
    uint16_t shield;                 // the outermost shield it is in, or was in last, numbered from 1 and round again: a child
                                     // of one 65 535 shields ago is at worst canceled as this one ends
    struct SableWaitList *parked_in; // the list it is parked in so that a cancellation wakes it; changed under the list's lock
    FrameSlab frames;
    _Alignas(FRAME_ALIGN) char first_frames[FRAME_FIRST_CHUNK];
} SableTask;

// A task group's children (Sable.Core's TaskGroup): those finished, in the
// order they finished, until taken; how many are still running; and the
// task waiting for the next, if one is.
struct SableGroup {
    SpinLock lock;
    SableTask *waiter;               // under the lock
    SableTask *done_head, *done_tail; // changed under the lock
    int64_t running;
    // The task's whose group it is, which alone adds to it and waits: the
    // priority it has raised its children to as it waited, and the least one
    // of them may have.
    int64_t raised, least;
};

// In the place of a list of waiters, and of a group: the task has finished.
#define WAITERS_DONE ((SableTask *)1)
#define GROUP_DONE ((SableGroup *)1)

// Tasks parked until woken: what Channel's receivers wait in; and how many
// times it has been woken, the ticket a park can be made conditional on.
//
// The list is behind its lock, and a wake takes it only if a task is there:
// it counts itself in 'ticket' first, then looks at 'head', where a task that
// parks puts itself in the list first, then looks at 'ticket'. In the one
// order of the sequentially consistent operations, one sees the other.
typedef struct SableWaitList {
    SpinLock lock;
    int32_t kept; // how many have it beside the WaitList (executors.c)
    SableTask *head, *tail;
    int64_t ticket;
    int64_t grants; // given while no task was parked to take one, less those taken back before they came; under the lock
} SableWaitList;

// A park's ticket that is none: it ends with a grant, its own.
enum { PARK_GRANT = -3 };

// The least tickets there are ask for something else (WaitList): a grant; a
// grant or a cancellation; and, without a park, that a grant the last such
// park ended with is given on, or that one is taken back. With the last, it
// is not a list that is given, but a task: until it finishes, or this one is
// canceled.
#define TICKET_GRANT INT64_MIN
#define TICKET_GRANT_CANCELLABLE (INT64_MIN + 1)
#define TICKET_GIVE_ON (INT64_MIN + 2)
#define TICKET_TAKE_BACK (INT64_MIN + 3)
#define TICKET_FINISH (INT64_MIN + 4)

// Out of a wait list. Under its lock.
static void waitlist_remove(SableWaitList *list, SableTask *task) {
    if (task->previous_waiter != NULL) {
        task->previous_waiter->next_waiter = task->next_waiter;
    } else {
        __atomic_store_n(&list->head, task->next_waiter, __ATOMIC_SEQ_CST);
    }

    *(task->next_waiter != NULL ? &task->next_waiter->previous_waiter : &list->tail) = task->previous_waiter;
    task->next_waiter = task->previous_waiter = NULL;
}

// A task parked cancellably, taken out of its list. Under tree_lock, under
// which alone a list is freed: what 'parked_in' says is one still. Whether
// it was parked, and no wake came first.
static bool unpark(SableTask *task) {
    SableWaitList *list = __atomic_load_n(&task->parked_in, __ATOMIC_SEQ_CST);
    if (list == NULL) {
        return false;
    }

    spin_lock(&list->lock);
    bool parked = task->parked_in == list;
    if (parked) {
        waitlist_remove(list, task);
        __atomic_store_n(&task->parked_in, NULL, __ATOMIC_RELAXED);
    }

    spin_unlock(&list->lock);
    return parked;
}

// Whether the task was canceled, whatever a shield keeps from its own code.
// Entering one sets the first before it clears the second, and leaving it the
// other way about, so they are read in turn until one says so or neither
// changed: 'canceled', what is held, and 'canceled' again.
static bool asked_to_stop(SableTask *task) {
    return __atomic_load_n(&task->canceled, __ATOMIC_SEQ_CST) || __atomic_load_n(&task->cancel_held, __ATOMIC_SEQ_CST)
           || __atomic_load_n(&task->canceled, __ATOMIC_SEQ_CST);
}

// TaskPriority.medium: the main task's, and a detached task's unless it says.
enum { PRIORITY_MEDIUM = 21, BANDS = 4 };

static int band_of(int64_t priority) {
    return priority >= 25 ? 0 : priority >= 21 ? 1 : priority >= 17 ? 2 : 3;
}

// On cache lines of its own, its frames among them, which the main thread
// writes all the time: the program's other globals are read by every thread.
static struct {
    _Alignas(128) SableTask task;
    _Alignas(128) char after[1];
} main_tasks;

#define main_task (main_tasks.task)

static _Thread_local SableTask *current_task = &main_task;
static _Thread_local bool on_main_thread;

// What every thread that runs tasks, or wakes one, writes: each group of
// them on cache lines of its own, so that writing one takes no other's line
// from the threads that use it, nor that of what is only read.
static struct {
    // The task tree (above).
    _Alignas(128) SpinLock tree_lock;

    // Tasks made ready off the workers, by band, in order, and how many in
    // all; and what goes on, or will (active_begin).
    _Alignas(128) SpinLock inject_lock;
    SableTask *inject_head[BANDS], *inject_tail[BANDS];
    int64_t inject_count[BANDS];
    int64_t injected;
    uint64_t active;

    // Tasks for the main thread: the main task, and those on the main
    // actor; and whether it waits on its condition: only then is it signaled.
    _Alignas(128) SpinLock main_lock;
    SableTask *main_head, *main_tail;
    int32_t main_waiting;

    // The workers parked, the latest first, and how many; the workers
    // looking for work ('searching'); who waits in the reactor (POLLING_*).
    // A worker searches while it spins before it parks, or once woken to
    // look. While one does, a task queued will be found without waking
    // another; and one that finds work, and more queued, wakes the next. So
    // a burst of tasks wakes the workers one after another, for as long as
    // there is work for them, rather than each task one.
    _Alignas(128) SpinLock idle_lock;
    struct Worker *idle_head;
    int32_t parked, searching, polling, watched;
    int32_t quick; // how many workers are (left_to_others)
    int64_t task_time; // what each of their tasks took, of late
    struct Worker *timekeeper;

    // The number of the next tasks spawned (task_serial).
    _Alignas(128) int64_t next_serial;
} hot;

// Every task not yet freed, for what is left as the program ends: in lists,
// each under a lock of its own, a thread's tasks on one of them, so that
// threads that spawn do not wait for each other.
enum { ALIVE_LISTS = 16 };

typedef struct AliveList {
    SpinLock lock;
    SableTask *head;
    char padding[112];
} AliveList;

static _Alignas(128) AliveList alive_lists[ALIVE_LISTS];

// What the executor has done, for SABLE_STATS: counted
// only if it asks, how many there are and were at most; and, under the tree's
// lock, how many were dropped, and actors' holders escalated.
static int64_t worker_wakes, reactor_wakes, main_wakes, worker_watches, task_steals;
static int64_t locks_contended, locks_slept; // locks.c's
static int64_t tasks_alive, tasks_most, tasks_dropped, actor_escalations;

// ---- Sharing -----------------------------------------------------------------

// An object, and every object it reaches, marked as reachable from more
// than one thread: their counts are atomic from now on (objects.c). Called
// where a value crosses from one task to another — a spawned task's
// closure, a task's result, an actor call's arguments and result — before
// the other can see it. An object already marked was marked with what it
// held then; the walk stops there. What an object holds is walked at once,
// so that an array of a million small objects takes no memory for the walk;
// but only so deep, so that a long list is no deep recursion: an object past
// that is put on a list of the thread's, and walked from none again.
enum { SHARE_NESTING = 16 };
static _Thread_local SableObject **share_stack;
static _Thread_local int64_t share_count, share_capacity;
static _Thread_local int share_nesting;

// The longest list a thread keeps for its next walk: 64 KiB of it.
enum { SHARE_KEPT = (64 << 10) / (int)sizeof(SableObject *) };

static void share_push(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL || (object_flags(object) & (SABLE_IMMORTAL | SABLE_SHARED))) {
        return;
    }

    region_array_share(object);
    flags_set(object, SABLE_SHARED);
    if (share_nesting < SHARE_NESTING) {
        share_nesting++;
        visit_object(object);
        share_nesting--;
        return;
    }

    if (share_count == share_capacity) {
        share_capacity = share_capacity < 64 ? 64 : share_capacity * 2;
        share_stack = realloc(share_stack, (size_t)share_capacity * sizeof *share_stack);
        if (share_stack == NULL) {
            sable_trap("out of memory");
        }
        if (__builtin_expect(sable_counting, 0)) {
            count_native(share_capacity * (int64_t)sizeof *share_stack);
        }
    }

    share_stack[share_count++] = object;
}

// Visits what is on the list past 'base', and what that puts there. A list
// that has grown long is let go of as the outermost walk ends.
static void share_follow(int64_t base) {
    while (share_count > base) {
        visit_object(share_stack[--share_count]);
    }

    if (__builtin_expect(share_capacity > SHARE_KEPT, 0) && share_count == 0) {
        free(share_stack);
        share_stack = NULL;
        share_capacity = 0;
    }
}

SABLE_SLOW void sable_share(void *pointer) {
    if (pointer == NULL || (object_flags(pointer) & (SABLE_IMMORTAL | SABLE_SHARED))) {
        return;
    }

    void (*saved)(void *) = visit_hook;
    visit_hook = share_push;
    int64_t base = share_count;
    share_push(pointer);
    share_follow(base);

    visit_hook = saved;
}

static void share_one(void *pointer) {
    sable_share(pointer);
}

// Every thread reaches the globals: what they hold is shared as the first
// thread but the main one is started, and what is put in them after that as
// it is put there (compiled code tests sable_threaded before it stores to a
// global). Until then there is one thread, and nothing is counted atomically
// for being in a global. Each image registers a function that shares what
// its globals hold, before its code runs.
bool sable_threaded;

typedef struct SableGlobals {
    void (*share)(void);
    int64_t image;
    struct SableGlobals *next;
} SableGlobals;

static SableGlobals *all_globals;
static SpinLock globals_lock;

// A global set up on first use, linked here by its initializer: one the
// program never reaches is named by nothing. The record is the program's own,
// in its data, and linked once, though the global is made anew after its
// deinit. 'next' is NULL in one not linked, and the last one's the end.
typedef struct SableSharedGlobal {
    void (*share)(void);
    struct SableSharedGlobal *next;
} SableSharedGlobal;

static SableSharedGlobal last_shared_global;
static SableSharedGlobal *shared_globals = &last_shared_global;

// Called with the value stored: once there are other threads it was shared as
// it was put there, and until then this is the only one.
void sable_global_shared(SableSharedGlobal *global) {
    if (!__atomic_load_n(&sable_threaded, __ATOMIC_RELAXED) && global->next == NULL) {
        global->next = shared_globals;
        shared_globals = global;
    }
}

void sable_register_globals(void (*share)(void)) {
    SableGlobals *globals = malloc(sizeof *globals);
    if (globals == NULL) {
        sable_trap("out of memory");
    }

    globals->share = share;
    globals->image = registering_image;
    spin_lock(&globals_lock);
    globals->next = all_globals;
    all_globals = globals;
    spin_unlock(&globals_lock);
}

// A plugin's (#243), started after the program's threads were: what its
// globals hold shared now, as the program's were when they began.
static void share_image_globals(int64_t image) {
    if (!__atomic_load_n(&sable_threaded, __ATOMIC_RELAXED)) {
        return;
    }

    for (SableGlobals *globals = all_globals; globals != NULL; globals = globals->next) {
        if (globals->image == image) {
            globals->share();
        }
    }
}

// A plugin's, forgotten as it is unloaded.
static void forget_image_globals(int64_t image) {
    spin_lock(&globals_lock);
    for (SableGlobals **at = &all_globals; *at != NULL;) {
        if ((*at)->image == image) {
            SableGlobals *gone = *at;
            *at = gone->next;
            free(gone);
        } else {
            at = &(*at)->next;
        }
    }

    spin_unlock(&globals_lock);
}

// Before a thread that runs the program's code is started, by the only one
// that does; or by a library as it is loaded, whose callers' threads it does
// not know.
void sable_threads_begin(void) {
    if (__atomic_exchange_n(&sable_threaded, true, __ATOMIC_RELAXED)) {
        return;
    }

    for (SableGlobals *globals = all_globals; globals != NULL; globals = globals->next) {
        globals->share();
    }

    for (SableSharedGlobal *global = shared_globals; global != &last_shared_global; global = global->next) {
        global->share();
    }

    spin_lock(&tracked_lock);
    for (int64_t i = 0; i < immortal_count; i++) {
        share_held(immortals[i]);
    }

    spin_unlock(&tracked_lock);
}

// What an immortal object holds, shared: every thread can reach it, as it
// reaches a global, but the walk that shares stops at the immortal object,
// which is never counted. What it holds is counted, as any other object is.
static void share_held(SableObject *object) {
    void (*saved)(void *) = visit_hook;
    visit_hook = share_push;
    int64_t base = share_count;
    visit_object(object);
    share_follow(base);

    visit_hook = saved;
}

// What an unowned reference names, for a walk that comes to one: with the
// rest, if the walk shares.
static void share_unowned(void *pointer) {
    if (visit_hook == share_push) {
        share_push(pointer);
    } else {
        sable_share(pointer);
    }
}

// Shares each object so many elements of an array of the type hold.
static void share_run(const SableMetadata *type, char *elements, int64_t count) {
    void (*saved)(void *) = visit_hook;
    visit_hook = share_one;
    for (int64_t i = 0; i < count; i++) {
        element_visit(type, elements + i * type->element_size);
    }

    visit_hook = saved;
}

// Shares each object a value of a type known only by its metadata holds
// (#297): what its visit witness hands sable_heap_visit.
void sable_opaque_share(void *value, const SableTypeMetadata *type) {
    if ((type->flags & SABLE_TYPE_TRIVIAL) != 0) {
        return;
    }

    void (*saved)(void *) = visit_hook;
    visit_hook = share_one;
    SABLE_WITNESS(type, visit)(value, type);
    visit_hook = saved;
}

// ---- Run queues: Chase–Lev deques ---------------------------------------------

// A worker's queue for one band: it pushes at the bottom; every worker,
// itself included, takes from the top. Its buffer grows as it fills; an old
// buffer may still be read by a thief, so it is kept until the program ends.
typedef struct DequeBuffer {
    int64_t size; // a power of two
    struct DequeBuffer *older;
    SableTask *tasks[];
} DequeBuffer;

typedef struct Deque {
    int64_t top;
    char pad1[56];
    int64_t bottom;
    char pad2[56];
    DequeBuffer *buffer;
} Deque;

static DequeBuffer *deque_buffer(int64_t size, DequeBuffer *older) {
    DequeBuffer *buffer = calloc(1, sizeof(DequeBuffer) + (size_t)size * sizeof(SableTask *));
    if (buffer == NULL) {
        sable_trap("out of memory");
    }

    buffer->size = size;
    buffer->older = older;
    return buffer;
}

static void deque_push(Deque *deque, SableTask *task) {
    int64_t bottom = __atomic_load_n(&deque->bottom, __ATOMIC_RELAXED);
    int64_t top = __atomic_load_n(&deque->top, __ATOMIC_ACQUIRE);
    DequeBuffer *buffer = __atomic_load_n(&deque->buffer, __ATOMIC_RELAXED);
    if (bottom - top > buffer->size - 1) {
        DequeBuffer *grown = deque_buffer(buffer->size * 2, buffer);
        for (int64_t i = top; i < bottom; i++) {
            grown->tasks[i & (grown->size - 1)] = __atomic_load_n(&buffer->tasks[i & (buffer->size - 1)], __ATOMIC_RELAXED);
        }

        __atomic_store_n(&deque->buffer, grown, __ATOMIC_RELEASE);
        buffer = grown;
    }

    __atomic_store_n(&buffer->tasks[bottom & (buffer->size - 1)], task, __ATOMIC_RELAXED);
    // A release store rather than a fence: the same order, and one
    // ThreadSanitizer sees.
    __atomic_store_n(&deque->bottom, bottom + 1, __ATOMIC_RELEASE);
}

// How many are in it, as of a moment ago.
static int64_t deque_count(Deque *deque) {
    int64_t top = __atomic_load_n(&deque->top, __ATOMIC_RELAXED);
    return __atomic_load_n(&deque->bottom, __ATOMIC_RELAXED) - top;
}

// The oldest task, or NULL when there is none — or when another took it
// first, which the caller sees as none for now.
static SableTask *deque_take(Deque *deque) {
    int64_t top = __atomic_load_n(&deque->top, __ATOMIC_ACQUIRE);
    // Most are empty, and need no fence to say so: 'top' only grows, so one
    // that looks empty was, at some moment since 'top' was read; and a task
    // pushed since is seen by the worker's last look, fenced, before it parks.
    if (top >= __atomic_load_n(&deque->bottom, __ATOMIC_RELAXED)) {
        return NULL;
    }

    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    int64_t bottom = __atomic_load_n(&deque->bottom, __ATOMIC_ACQUIRE);
    if (top >= bottom) {
        return NULL;
    }

    DequeBuffer *buffer = __atomic_load_n(&deque->buffer, __ATOMIC_ACQUIRE);
    SableTask *task = __atomic_load_n(&buffer->tasks[top & (buffer->size - 1)], __ATOMIC_RELAXED);
    if (!__atomic_compare_exchange_n(&deque->top, &top, top + 1, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)) {
        return NULL;
    }

    return task;
}

// Half of the main thread's queue, the oldest, as Go's thieves take: the
// first to run, the rest into 'into', the thief's own of the band, where any
// worker may take them; how many in 'stolen'. Its tasks have no owner that
// would run them, so a task taken at a time would cost a search each for
// tasks often shorter than one. A worker's queue is not taken from so:
// the tasks there were made ready by the one it runs, and are run fastest
// where they are, which half a queue taken away undoes (channel-bounded
// took 15 % more processor time). At most STEAL_MOST, so that what is
// copied fits on the stack. The tasks are read before 'top' is claimed past them:
// while it is not, the owner has not grown past or written over their slots
// (deque_push grows rather than wrap onto them).
enum { STEAL_MOST = 32 };

static SableTask *deque_steal_half(Deque *deque, Deque *into, int64_t *stolen) {
    int64_t top = __atomic_load_n(&deque->top, __ATOMIC_ACQUIRE);
    if (top >= __atomic_load_n(&deque->bottom, __ATOMIC_RELAXED)) {
        return NULL;
    }

    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    int64_t bottom = __atomic_load_n(&deque->bottom, __ATOMIC_ACQUIRE);
    int64_t count = bottom - top;
    if (count <= 0) {
        return NULL;
    }

    count = count - count / 2;
    if (count > STEAL_MOST) {
        count = STEAL_MOST;
    }

    SableTask *taken[STEAL_MOST];
    DequeBuffer *buffer = __atomic_load_n(&deque->buffer, __ATOMIC_ACQUIRE);
    for (int64_t i = 0; i < count; i++) {
        taken[i] = __atomic_load_n(&buffer->tasks[(top + i) & (buffer->size - 1)], __ATOMIC_RELAXED);
    }

    if (!__atomic_compare_exchange_n(&deque->top, &top, top + count, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)) {
        return NULL;
    }

    for (int64_t i = 1; i < count; i++) {
        deque_push(into, taken[i]);
    }

    *stolen = count;
    return taken[0];
}

// ---- The pool ----------------------------------------------------------------

// Whose turn it is below the highest band (lower_turn): every FAIR_TAKEN
// tasks a thread takes, a lower band that has waited since the last such
// time is where it looks next, each of them in turn, so that none waits for
// ever while tasks of a higher one are always ready (#1995).
enum { FAIR_TAKEN = 64 };

typedef struct Turns {
    uint32_t taken;  // tasks, ever
    uint8_t waited;  // a bit for each band that had one waiting, the last time
    uint8_t last;    // the band whose turn was last, less one
    uint8_t due;     // the one whose turn is next, or 0
} Turns;

typedef struct Worker {
    Deque queues[BANDS];
    int index;
    // Where it parks: its own lock and condition, so that waking one
    // worker contends with no other.
    PlatformMutex lock;
    PlatformCondition condition;
    uint32_t ran;             // tasks, since it last found none, and
    int64_t since;            // when it had run the last eight,
    bool quick;               // in little time (left_to_others)
    uint32_t searches;        // how often it has looked for work,
    uint32_t polls;           // and, having found it, at the reactor
    Turns turns;
    bool notified;
    bool idle;                // on the idle list, under idle_lock
    struct Worker *next_idle;
} Worker;

static Turns main_turns; // the main thread's, with no pool
static Worker *workers;
static int worker_count = -1;        // -1 until the pool is started

// The pool's workers: any thread may ask while another starts the pool.
static inline int workers_running(void) {
    return __atomic_load_n(&worker_count, __ATOMIC_ACQUIRE);
}

static _Thread_local Worker *current_worker;

// Tasks made ready on the program's own thread while there is a pool: the
// main thread pushes to these as a worker to its own, by band, and only the
// workers take from them, half a queue at a time (deque_steal_half), without
// the injection queue's lock. The main thread runs the main actor's tasks
// alone, from the main queue (main_push), not these. Each counts as active
// until a worker takes it, as an injected one does.
static struct {
    _Alignas(128) Deque queues[BANDS];
    _Alignas(128) char after[1];
} main_spawned;

// How many are queued there, as of a moment ago.
static int64_t main_spawned_count(void) {
    int64_t count = 0;
    for (int band = 0; band < BANDS; band++) {
        count += deque_count(&main_spawned.queues[band]);
    }

    return count;
}

// How many are queued that are no worker's own: injected, or the main thread's.
static int64_t queued_off_workers(void) {
    return __atomic_load_n(&hot.injected, __ATOMIC_RELAXED) + main_spawned_count();
}

// The system started no thread, and the program cannot go on without: said
// with the system's reason.
_Noreturn static void trap_no_thread(const char *what) {
    char *reason;
    int error = thread_start_error(&reason);
    char message[400];
    snprintf(message, sizeof message, "%s: %s (error %d)", what, reason != NULL ? reason : "out of memory", error);
    sable_trap(message);
}

static PlatformMutex park_lock;
static PlatformCondition main_condition;  // the main thread waiting

// The sleepers: a heap by deadline under its lock, and the earliest
// deadline, read without it.
typedef struct Sleeper {
    int64_t deadline;
    uint64_t sequence; // when it began to sleep, for ties
    SableTask *task;
} Sleeper;

static struct {
    _Alignas(128) SpinLock lock;
    Sleeper *sleepers;
    int64_t count, capacity;
    int64_t holding; // those of them that keep the program going
    bool ended;      // nothing else is left to happen: none sleeps in the background
    uint64_t sequence;
    // Read by every worker each time round, and changed less.
    _Alignas(128) int64_t earliest;
    _Alignas(128) char after[1];
} timers = { .earliest = INT64_MAX };

// The I/O reactor (platform.h), opened as the pool starts or a socket is
// first watched. One thread at a time waits in it — a parked worker, or
// with no pool the main thread — until a socket it watches is ready or the
// earliest sleeper is due ('polling' says one is); the others park on
// their conditions. A wake for the thread in it is a reactor_wake, by
// whoever first makes POLLING_WOKEN of 'polling': the thread comes back
// from the reactor once, however many wake it.
enum { POLLING_NONE, POLLING_WAITS, POLLING_WOKEN };

static bool reactor_on;

// Tasks waiting for a socket, and tasks whose blocking work is on the
// blocking pool: neither is queued or asleep, but each will go on.
static struct {
    _Alignas(128) int64_t io_waiting, blocking_running;
    // Waiting for a background event, or asleep in the background: neither
    // alone keeps a program going.
    int64_t background_waiting;
    // How many times a task has begun, or ended, such a wait.
    int64_t background_changes;
    // Those of them that wait for an event.
    int64_t background_io;
    _Alignas(128) char after[1];
} waits;

// Tasks that wait until no other can go on (Task.settle()), the first to
// wait first: woken one at a time, each as 'active' comes to nothing. While
// the main thread runs the entry's own code it is not counted in 'active',
// so 'main_running' says it, which it writes each time it waits.
static struct {
    _Alignas(128) SpinLock lock;
    SableTask *head, *tail;
    int64_t settling;
    int32_t main_running;
    _Alignas(128) char after[1];
} settle = { .main_running = 1 };

#ifdef SABLE_BROWSER
// The browser's (docs/05 §5.2.16): the page's one thread is the program's,
// and the program cannot wait on it for what the page does, a promise
// settled or a timer, as the page does nothing until the program returns.
// When no task can run until a call of the page's is settled (page.c) or a
// sleeper is due, the main thread leaves the executor ('main_away'), and
// the page's call into the program returns. The page calls again
// (sable_run) once it has settled a call, or when the earliest sleeper is
// due, and the tasks run on from where they were.
static int64_t page_waits; // the page's calls not yet settled
static bool main_away;
#endif

// The blocking pool's queue (below).
static PlatformMutex blocking_lock;
static PlatformCondition blocking_condition;

// Where a thread waits until another has run a cancellation handler.
static PlatformMutex handler_lock;
static PlatformCondition handler_ran;

static void tasks_start(void) {
    slab_init(&main_task.frames, main_task.first_frames, sizeof main_task.first_frames);
    main_task.sleeper = -1;
    main_task.live = 1;
    main_task.inject_band = -1;
    main_task.base_priority = main_task.priority = PRIORITY_MEDIUM;
    main_task.actor = MAIN_ACTOR;
    current_frames = &main_task.frames;
    on_main_thread = true;
    mutex_init(&park_lock);
    condition_init(&main_condition);
    mutex_init(&blocking_lock);
    condition_init(&blocking_condition);
    mutex_init(&handler_lock);
    condition_init(&handler_ran);
}

static void switch_to(SableTask *task) {
    current_task = task;
    current_frames = &task->frames;
}

// executors.c's: whether a LocalExecutor's task goes on there, put in its
// queue; whether the code that runs it there is on the actor already; the
// task made; and what is done with it as it finishes, has finished, is
// dropped, and is freed.
static bool local_bound(const SableTask *task);
static void local_push(SableTask *task, bool behind, bool counted);
static bool local_lent(const SableTask *task, void *actor);
static SableTask *local_spawn(void *(*start)(void *), bool (*resume)(void *), void (*drop)(void *), void *context);
static void local_leave(SableTask *task);
static void local_finished(SableTask *task, bool by_child);
static void local_discard(SableTask *task);

// The LocalExecutor the next task this thread spawns is started on, or NULL.
static _Thread_local struct LocalExecutor *spawn_local;

// What a LocalExecutor's task has beside what every task has. The task's own
// but for the list, which is under the executor's lock.
typedef struct LocalTask {
    struct LocalExecutor *executor;
    SableTask *runner;                   // the task whose code it was last run in, there
    bool here;                           // it runs there now, or did as it was last run: not on a worker, on an actor
    bool lent;                           // the actor it is on is the one of the code that runs it, not its own to hold
    struct LocalGroup *group;            // whose list it is in, until it finishes
    SableTask *next, *previous;          // there
} LocalTask;

// A task runs here only on the main thread.
static bool main_bound(const SableTask *task) {
    return task == &main_task || __atomic_load_n(&task->actor, __ATOMIC_RELAXED) == MAIN_ACTOR;
}

// Counted for SABLE_STATS.
static void count_executor(int64_t *count) {
    if (sable_counting) {
        __atomic_fetch_add(count, 1, __ATOMIC_RELAXED);
    }
}

// The thread waiting in the reactor, if one is, comes back from it.
static void wake_reactor(void) {
    int32_t waits = POLLING_WAITS;
    if (__atomic_load_n(&hot.polling, __ATOMIC_SEQ_CST) == POLLING_WAITS
        && __atomic_compare_exchange_n(&hot.polling, &waits, POLLING_WOKEN, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)) {
        count_executor(&reactor_wakes);
        reactor_wake();
    }
}

static void wake_main(void) {
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    // With no pool, the main thread may be the one in the reactor.
    if (workers_running() <= 0) {
        wake_reactor();
    }

    // One waker signals; the others see it no longer waiting.
    if (__atomic_load_n(&hot.main_waiting, __ATOMIC_SEQ_CST) && __atomic_exchange_n(&hot.main_waiting, 0, __ATOMIC_SEQ_CST)) {
        count_executor(&main_wakes);
        mutex_lock(&park_lock);
        condition_broadcast(&main_condition);
        mutex_unlock(&park_lock);
    }
}

// A short spin, for work that often comes right after: so many rounds of so
// many pauses, a few microseconds in all (an x86 pause is several of ARM's).
enum { SPIN_TURNS = 6 };

static void spin_turn(void) {
#if defined(__aarch64__)
    enum { PAUSES = 64 };
#else
    enum { PAUSES = 16 };
#endif
    for (int i = 0; i < PAUSES; i++) {
        spin_pause();
    }
}

// Whether a task for the main thread came.
static bool spin_for_main(void) {
    for (int turn = 0; turn < SPIN_TURNS; turn++) {
        if (__atomic_load_n(&hot.main_head, __ATOMIC_RELAXED) != NULL) {
            return true;
        }

        spin_turn();
    }

    thread_yield();
    return __atomic_load_n(&hot.main_head, __ATOMIC_RELAXED) != NULL;
}

// A parked worker, taken off the idle list, or NULL. It is searching from
// now on.
static Worker *idle_pop(void) {
    spin_lock(&hot.idle_lock);
    Worker *worker = hot.idle_head;
    if (worker != NULL) {
        hot.idle_head = worker->next_idle;
        worker->idle = false;
        __atomic_fetch_sub(&hot.parked, 1, __ATOMIC_SEQ_CST);
        __atomic_fetch_add(&hot.searching, 1, __ATOMIC_SEQ_CST);
    }

    spin_unlock(&hot.idle_lock);
    return worker;
}

// The worker's lock is let go first, so that it does not wake only to wait
// for it: the workers, and their conditions, last as long as the program.
static void notify(Worker *worker) {
    count_executor(&worker_wakes);
    mutex_lock(&worker->lock);
    worker->notified = true;
    mutex_unlock(&worker->lock);
    condition_signal(&worker->condition);
}

// How many tasks are in a worker's queues, as of a moment ago; exactly
// whether any, for the worker itself, which alone adds to them.
static int64_t own_queued(Worker *worker) {
    int64_t count = 0;
    for (int band = 0; band < BANDS; band++) {
        count += deque_count(&worker->queues[band]);
    }

    return count;
}

// Whether a task is queued that a worker may take. Whoever queues one says
// so after in a way that a full fence orders (wake_worker): looked at after
// a worker has said it parks, and another fence, none is missed.
static bool any_queued(void) {
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (queued_off_workers() > 0) {
        return true;
    }

    for (int i = 0; i < workers_running(); i++) {
        if (own_queued(&workers[i]) > 0) {
            return true;
        }
    }

    return false;
}

// The loops open to more threads (parallel.c), which a worker that finds no
// task helps with: how many.
static struct {
    _Alignas(128) int32_t open;
    _Alignas(128) char after[1];
} loops;

static bool loops_open(void) {
    return __atomic_load_n(&loops.open, __ATOMIC_RELAXED) > 0;
}

// Whether a worker about to park must not: as 'any_queued', but a worker's
// only task is not a reason while another watches, whose it is to find
// (search). Asked after that task was seen: whoever watches says it no longer
// does, and then looks.
static bool must_look(void) {
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (queued_off_workers() > 0 || loops_open()) {
        return true;
    }

    bool lone = false;
    for (int i = 0; i < workers_running(); i++) {
        int64_t count = own_queued(&workers[i]);
        if (count > 1) {
            return true;
        }

        lone |= count == 1;
    }

    return lone && __atomic_load_n(&hot.watched, __ATOMIC_SEQ_CST) == 0;
}

static bool quiescent(void);

// And whether the main thread, about to wait in the reactor as the thread
// that runs every task, must not: a task of its own is queued, the pool has
// been started, what it waits for is done, or nothing more will happen, as
// the last thread may have ended since it looked (main_loop). Whoever does
// one of them then wakes the reactor. With nothing more to happen it waits
// all the same for a signal or a file's change that a task waits for, unless
// the program 'ends'.
static bool main_must_look(const int32_t *done, bool ends) {
    return __atomic_load_n(&hot.main_head, __ATOMIC_SEQ_CST) != NULL || __atomic_load_n(&worker_count, __ATOMIC_SEQ_CST) > 0
           || (done != NULL && __atomic_load_n(done, __ATOMIC_SEQ_CST))
           || (quiescent() && (ends || __atomic_load_n(&waits.background_waiting, __ATOMIC_SEQ_CST) == 0));
}

// Tasks that are left to the workers that run, while one watches — sleeps for
// a moment, and then looks, and takes what is there still (worker_main). So
// no other is woken for the only task a worker sees, made ready by the one it
// runs: it will take it as a rule at once. Nor for a backlog, by a worker or
// by a thread that is none ('self' NULL), while a worker is quick — it has
// run so many tasks in so short a time — and the backlog is short in time,
// not in count: as many of the tasks quick workers ran last as take less
// than LEAVE, about what a wake and the search after it cost. A burst of
// tasks each shorter than a wake runs fastest, and cheapest, on the worker
// that has it; one that takes longer, or more of them, wakes another.
// Looked at after the task was queued, and a fence: whoever watches says it
// no longer does before it looks.
enum { QUICK_TASKS = 8, QUICK_LEFT = 4 };

// What a task takes, at most, on the whole, of those a quick worker ran last.
static const int64_t QUICK = 4000;

// How long a backlog is left to a quick worker, in nanoseconds.
static const int64_t LEAVE = 50000;

static bool left_to_others(Worker *self) {
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (__atomic_load_n(&hot.watched, __ATOMIC_RELAXED) == 0) {
        return false;
    }

    int64_t queued = queued_off_workers() + (self != NULL ? own_queued(self) : 0);
    if (queued <= 1 && self != NULL) {
        return true;
    }

    if (__atomic_load_n(&hot.quick, __ATOMIC_RELAXED) == 0) {
        return false;
    }

    int64_t each = __atomic_load_n(&hot.task_time, __ATOMIC_RELAXED);
    return queued <= QUICK_LEFT || queued * each <= LEAVE;
}

// A worker has found a task: whether it is quick, from now on.
static void note_task(Worker *self) {
    if ((++self->ran & (QUICK_TASKS - 1)) != 0) {
        return;
    }

    int64_t now = sable_time_monotonic();
    int64_t each = (now - self->since) / QUICK_TASKS;
    bool quick = each < QUICK;
    self->since = now;
    // What a quick worker's tasks take, written only as it changes by half
    // or more, so that the line is mostly read.
    int64_t known = __atomic_load_n(&hot.task_time, __ATOMIC_RELAXED);
    if (quick && (each * 2 < known || each > known * 2 || known == 0)) {
        __atomic_store_n(&hot.task_time, each > 0 ? each : 1, __ATOMIC_RELAXED);
    }

    if (quick != self->quick) {
        self->quick = quick;
        __atomic_fetch_add(&hot.quick, quick ? 1 : -1, __ATOMIC_RELAXED);
    }
}

// It has found none.
static void note_none(Worker *self) {
    self->ran = 0;
    if (self->quick) {
        self->quick = false;
        __atomic_fetch_sub(&hot.quick, 1, __ATOMIC_RELAXED);
    }
}

// A worker to look for work, if one is parked and none is looking; with no
// pool, the main thread.
// Looked at after the task is queued, and a fence.
static void wake_worker_fenced(void) {
    if (workers_running() <= 0) {
        wake_main();
        return;
    }

    if (__atomic_load_n(&hot.searching, __ATOMIC_SEQ_CST) != 0) {
        return;
    }

    Worker *worker = __atomic_load_n(&hot.parked, __ATOMIC_SEQ_CST) > 0 ? idle_pop() : NULL;
    if (worker != NULL) {
        notify(worker);
    } else {
        // The one parked may be waiting in the reactor.
        wake_reactor();
    }
}

static void wake_worker(void) {
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    wake_worker_fenced();
}

// The workers that wait for the earliest sleeper — the parked one that keeps
// the time, and the one in the reactor — wait for an earlier one.
static void wake_timekeepers(void) {
    spin_lock(&hot.idle_lock);
    Worker *worker = hot.timekeeper;
    spin_unlock(&hot.idle_lock);
    if (worker != NULL) {
        notify(worker);
    }

    wake_reactor();
}

// A worker about to run a task, for however long: with sleepers to wake, and
// workers parked of which none keeps the time, one of those is woken, to
// park again as the one that does — or to take a task, when it leaves it to
// the next. A worker that parks is the timekeeper if there is none.
static void leave_time(void) {
    if (__atomic_load_n(&timers.earliest, __ATOMIC_SEQ_CST) == INT64_MAX || __atomic_load_n(&hot.timekeeper, __ATOMIC_SEQ_CST) != NULL
        || __atomic_load_n(&hot.polling, __ATOMIC_SEQ_CST) == POLLING_WAITS || __atomic_load_n(&hot.parked, __ATOMIC_SEQ_CST) == 0) {
        return;
    }

    Worker *worker = idle_pop();
    if (worker != NULL) {
        notify(worker);
    }
}

// Off the injection queue's band it is in. Under inject_lock.
static void inject_unlink(SableTask *task) {
    int band = task->inject_band;
    if (task->previous_injected != NULL) {
        task->previous_injected->next_injected = task->next_injected;
    } else {
        __atomic_store_n(&hot.inject_head[band], task->next_injected, __ATOMIC_RELAXED);
    }

    *(task->next_injected != NULL ? &task->next_injected->previous_injected : &hot.inject_tail[band]) = task->previous_injected;
    hot.inject_count[band]--;
    __atomic_store_n(&hot.injected, hot.injected - 1, __ATOMIC_RELAXED);
    task->inject_band = -1;
}

// At the back of its band's injection queue. A task there already — an
// escalation queued it again — moves to its band now. Whether it added an
// entry.
static bool inject_push(SableTask *task) {
    int band = band_of(__atomic_load_n(&task->priority, __ATOMIC_RELAXED));
    spin_lock(&hot.inject_lock);
    bool added = task->inject_band < 0;
    if (!added) {
        inject_unlink(task);
    }

    task->next_injected = NULL;
    task->previous_injected = hot.inject_tail[band];
    if (hot.inject_tail[band] != NULL) {
        hot.inject_tail[band]->next_injected = task;
    } else {
        __atomic_store_n(&hot.inject_head[band], task, __ATOMIC_RELAXED);
    }

    hot.inject_tail[band] = task;
    hot.inject_count[band]++;
    __atomic_store_n(&hot.injected, hot.injected + 1, __ATOMIC_RELAXED);
    task->inject_band = band;
    spin_unlock(&hot.inject_lock);
    return added;
}

// The oldest injected; and, for a worker, its share of the others, as many
// as each would have, to the back of its own queue, where any worker may
// take them: it need not come back, past the lock, for each. A quick one
// takes a few even when that is more.
enum { INJECT_SHARE = 32 };

static SableTask *inject_take(int band, Worker *self) {
    if (__atomic_load_n(&hot.inject_head[band], __ATOMIC_RELAXED) == NULL) {
        return NULL;
    }

    SableTask *share[INJECT_SHARE];
    int64_t count = 0;
    spin_lock(&hot.inject_lock);
    SableTask *task = hot.inject_head[band];
    if (task != NULL) {
        int64_t most = self != NULL ? hot.inject_count[band] / workers_running() : 0;
        if (self != NULL && self->quick && most < QUICK_LEFT) {
            most = QUICK_LEFT;
        }

        if (most > INJECT_SHARE) {
            most = INJECT_SHARE;
        }

        SableTask *rest = task->next_injected;
        task->inject_band = -1;
        for (; count < most && rest != NULL; rest = rest->next_injected) {
            rest->inject_band = -1;
            share[count++] = rest;
        }

        __atomic_store_n(&hot.inject_head[band], rest, __ATOMIC_RELAXED);
        hot.inject_count[band] -= count + 1;
        __atomic_store_n(&hot.injected, hot.injected - count - 1, __ATOMIC_RELAXED);
        *(rest != NULL ? &rest->previous_injected : &hot.inject_tail[band]) = NULL;
    }

    spin_unlock(&hot.inject_lock);
    if (self != NULL && task != NULL) {
        // The worker goes on in their place.
        __atomic_fetch_sub(&hot.active, (uint64_t)(count + 1), __ATOMIC_SEQ_CST);
    }

    for (int64_t i = 0; i < count; i++) {
        deque_push(&self->queues[band], share[i]);
    }

    return task;
}

// No longer reached from somewhere it was: the program's handle, the
// executor, which lets it go as it finishes, its parent's list, or an entry
// of a queue beside the one that runs it (requeue). The last frees it.
static void free_task(SableTask *task);

static void task_release(SableTask *task) {
    if (__atomic_sub_fetch(&task->references, 1, __ATOMIC_ACQ_REL) == 0) {
        free_task(task);
    }
}

static void active_begin(void);
static void active_done(void);

static void inject(SableTask *task, bool counted) {
    // Before it is there: a worker may take it at once.
    if (!counted) {
        active_begin();
    }

    if (!inject_push(task)) {
        // Its entry is the one it had in the injection queue already, which an
        // escalation left there: no longer one beside another.
        active_done();
        task_release(task);
    }
}

static void main_push(SableTask *task, bool counted) {
    // With a pool of no workers the main thread runs everything in one order.
    // Before the pool is started (-1) the main task is the only one, and goes
    // where no worker finds it, should another thread start the pool now.
    if (__atomic_load_n(&worker_count, __ATOMIC_SEQ_CST) == 0) {
        inject(task, counted);
        wake_main();
        return;
    }

    if (!counted) {
        active_begin();
    }

    task->next = NULL;
    spin_lock(&hot.main_lock);
    if (hot.main_tail != NULL) {
        hot.main_tail->next = task;
    } else {
        __atomic_store_n(&hot.main_head, task, __ATOMIC_RELAXED);
    }

    hot.main_tail = task;
    spin_unlock(&hot.main_lock);
    wake_main();
}

static SableTask *main_take(void) {
    spin_lock(&hot.main_lock);
    SableTask *task = hot.main_head;
    if (task != NULL) {
        __atomic_store_n(&hot.main_head, task->next, __ATOMIC_RELAXED);
        if (hot.main_head == NULL) {
            hot.main_tail = NULL;
        }
    }

    spin_unlock(&hot.main_lock);
    if (task != NULL) {
        // Taken: an escalation from now on finds it running.
        __atomic_store_n(&task->runnable, 0, __ATOMIC_RELEASE);
    }

    return task;
}

// Runnable: queued where a thread that may run it will find it.
// 'behind' puts it behind every task queued in its band, as Task.yield()
// asks: in the injection queue, which every worker takes from.
// 'counted' is of one counted active already (hold_active).
static void schedule_at(SableTask *task, bool behind, bool counted) {
    if (task->local != NULL && local_bound(task)) {
        local_push(task, behind, counted);
        return;
    }

    __atomic_store_n(&task->runnable, 1, __ATOMIC_RELEASE);
    if (main_bound(task)) {
        main_push(task, counted);
        return;
    }

    int band = band_of(__atomic_load_n(&task->priority, __ATOMIC_RELAXED));
    if (current_worker != NULL && !behind) {
        deque_push(&current_worker->queues[band], task);
    } else if (on_main_thread && !behind && workers_running() > 0) {
        // Before it is there: a worker may take it at once.
        if (!counted) {
            active_begin();
        }

        deque_push(&main_spawned.queues[band], task);
    } else {
        inject(task, counted);
    }

    if (!left_to_others(current_worker)) {
        wake_worker_fenced();
    }
}

static void schedule(SableTask *task) {
    schedule_at(task, false, false);
}

// A task queued, and since escalated: queued again in its new band, in
// the injection queue. Whichever of its entries is taken first runs it;
// the other is passed over (find_work), however much later: it is one of
// the task's references. Under tree_lock, the task not finished.
static void requeue(SableTask *task) {
    if (task->local != NULL || main_bound(task) || !__atomic_load_n(&task->runnable, __ATOMIC_ACQUIRE)) {
        return;
    }

    __atomic_fetch_add(&task->references, 1, __ATOMIC_RELAXED);
    inject(task, false);
    wake_worker();
}

// What goes on, or will: each worker that is not parked — it is among them
// before it looks for work, and until it has found none, its own queues
// empty, which it alone adds to — and each task in the injection queue or
// the main thread's, until a worker, which is one of them, takes it, or the
// main thread has run it. So with none of them no task is queued or runs,
// and a worker that makes tasks ready and runs them changes no count that
// others do. In the high half, how many were begun, ever.
enum { ACTIVE_BITS = 32 };

static const uint64_t ACTIVE_ONE = (UINT64_C(1) << ACTIVE_BITS) + 1;

static void active_begin(void) {
    __atomic_fetch_add(&hot.active, ACTIVE_ONE, __ATOMIC_SEQ_CST);
}

static bool none_active(uint64_t active) {
    return (uint32_t)active == 0;
}

// Nothing queued, running, asleep but in the background, waiting for a
// socket or blocking: nothing more will happen. Looked at twice, as a task may go from one of
// those to another meanwhile: whatever wakes one is active first.
static bool quiescent(void) {
    uint64_t active = __atomic_load_n(&hot.active, __ATOMIC_SEQ_CST);
    return none_active(active) && __atomic_load_n(&timers.holding, __ATOMIC_SEQ_CST) == 0
           && __atomic_load_n(&waits.io_waiting, __ATOMIC_SEQ_CST) == 0 && __atomic_load_n(&waits.blocking_running, __ATOMIC_SEQ_CST) == 0
           && __atomic_load_n(&settle.settling, __ATOMIC_SEQ_CST) == 0 && __atomic_load_n(&hot.active, __ATOMIC_SEQ_CST) == active;
}

// Nothing may be queued or running any more: if so, the first of the tasks
// that wait for that goes on. Whoever makes it so calls this after, and two
// that do both look under the lock, where the first leaves a task active.
static void wake_settler(void) {
    if (__atomic_load_n(&settle.settling, __ATOMIC_SEQ_CST) == 0) {
        return;
    }

    spin_lock(&settle.lock);
    SableTask *task = settle.head;
    if (task != NULL && none_active(__atomic_load_n(&hot.active, __ATOMIC_SEQ_CST)) && !__atomic_load_n(&settle.main_running, __ATOMIC_SEQ_CST)) {
        settle.head = task->next_waiter;
        if (settle.head == NULL) {
            settle.tail = NULL;
        }

        // Active first, so that the program never looks finished between:
        // injected, and so counted, as the worker this may be is parking.
        schedule_at(task, true, false);
        __atomic_fetch_sub(&settle.settling, 1, __ATOMIC_SEQ_CST);
    }

    spin_unlock(&settle.lock);
}

// One that went on does no more: a task that waits for that goes on, or
// else the main thread hears when it leaves nothing to do.
static void active_done(void) {
    if (none_active(__atomic_sub_fetch(&hot.active, 1, __ATOMIC_SEQ_CST))) {
        wake_settler();
        if (quiescent()) {
            wake_main();
        }
    }
}

// Around a wake of a task counted as waiting for something else: what wakes
// it is active before it is no longer counted there. A worker is already.
static void hold_active(void) {
    if (current_worker == NULL) {
        active_begin();
    }
}

// The task so woken, queued: counted from before.
static void schedule_held(SableTask *task) {
    if (current_worker == NULL) {
        schedule_at(task, false, true);
        return;
    }

    schedule_at(task, false, false);
}

// The main thread's oldest, and half of the rest (deque_steal_half).
static SableTask *main_spawned_take(int band, Worker *self) {
    int64_t stolen = 0;
    SableTask *task = deque_steal_half(&main_spawned.queues[band], &self->queues[band], &stolen);
    if (task != NULL) {
        // The worker goes on in their place, as for the injected.
        __atomic_fetch_sub(&hot.active, (uint64_t)stolen, __ATOMIC_SEQ_CST);
    }

    return task;
}

// A task taken: every so many, the lower band that is to have a turn.
static void lower_turn(Worker *self) {
    Turns *turns = self != NULL ? &self->turns : &main_turns;
    turns->due = 0;
    if (__builtin_expect((++turns->taken & (FAIR_TAKEN - 1)) != 0, 1)) {
        return;
    }

    uint8_t waits = 0;
    for (int band = 1; band < BANDS; band++) {
        if (__atomic_load_n(&hot.inject_head[band], __ATOMIC_RELAXED) != NULL
            || (self != NULL && (deque_count(&self->queues[band]) > 0 || deque_count(&main_spawned.queues[band]) > 0))) {
            waits |= (uint8_t)(1 << band);
        }
    }

    uint8_t due = waits & turns->waited;
    turns->waited = waits;
    for (int i = 1; i < BANDS && turns->due == 0; i++) {
        int band = (turns->last + i) % (BANDS - 1) + 1;
        if (due & (1 << band)) {
            turns->due = (uint8_t)band;
            turns->last = (uint8_t)(band - 1);
        }
    }
}

// The highest band's oldest task: a worker's own, then the injected, the
// main thread's, then another worker's — the injected and the main
// thread's first every so often, so that a worker
// whose own tasks keep it busy does not starve them. With no pool, the
// injected alone. Every so often a lower band is looked at first (lower_turn).
//
// A worker that is not 'patient' leaves another the only task of its queue:
// the one the task it runs made ready last, which it will run itself as soon
// as that one waits, often at once (an actor's call, a channel's value), and
// taken by another is only passed from core to core. One that has looked for
// a while takes it, as that worker must be busy.
static SableTask *find_work(Worker *self, bool patient) {
    bool injected_first = self != NULL && (++self->searches & 15) == 0;
    int due = self != NULL ? self->turns.due : main_turns.due;
    for (int turn = due > 0 ? -1 : 0; turn < BANDS; turn++) {
        int band = turn < 0 ? due : turn;
        SableTask *task = NULL;
        if (injected_first) {
            task = inject_take(band, self);
            if (task == NULL) {
                task = main_spawned_take(band, self);
            }
        }

        if (task == NULL && self != NULL) {
            task = deque_take(&self->queues[band]);
        }

        if (task == NULL && !injected_first) {
            task = inject_take(band, self);
            if (task == NULL && self != NULL) {
                task = main_spawned_take(band, self);
            }
        }

        for (int i = 1; task == NULL && self != NULL && i < workers_running(); i++) {
            Deque *queue = &workers[(self->index + i) % workers_running()].queues[band];
            if (patient || deque_count(queue) > 1) {
                task = deque_take(queue);
                if (task != NULL) {
                    count_executor(&task_steals);
                }
            }
        }

        if (task != NULL) {
            int32_t was = 1;
            if (__atomic_compare_exchange_n(&task->runnable, &was, 0, false, __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
                if (self == NULL || !main_bound(task)) {
                    lower_turn(self);
                    return task;
                }

                // The main thread's: it is in its queue, and this is an
                // entry from before.
            }

            // Run already, by an entry an escalation added: this one is passed over.
            task_release(task);
            if (self == NULL) {
                active_done();
            }

            turn--;
        }
    }

    return NULL;
}

// ---- The sleepers: a binary heap, the earliest deadline first ----------------

// Each with its deadline beside it, so that the heap is kept in order
// without a look at the tasks, which are in other cores' caches.
static bool sleeps_less(const Sleeper *a, const Sleeper *b) {
    return a->deadline < b->deadline || (a->deadline == b->deadline && a->sequence < b->sequence);
}

static void sleeper_place(int64_t index, Sleeper sleeper) {
    timers.sleepers[index] = sleeper;
    sleeper.task->sleeper = index;
}

static void sleepers_up(int64_t index, Sleeper sleeper) {
    while (index > 0) {
        int64_t parent = (index - 1) / 2;
        if (!sleeps_less(&sleeper, &timers.sleepers[parent])) {
            break;
        }

        sleeper_place(index, timers.sleepers[parent]);
        index = parent;
    }

    sleeper_place(index, sleeper);
}

static void sleepers_down(int64_t index, Sleeper sleeper) {
    for (;;) {
        int64_t child = index * 2 + 1;
        if (child >= timers.count) {
            break;
        }

        if (child + 1 < timers.count && sleeps_less(&timers.sleepers[child + 1], &timers.sleepers[child])) {
            child++;
        }

        if (!sleeps_less(&timers.sleepers[child], &sleeper)) {
            break;
        }

        sleeper_place(index, timers.sleepers[child]);
        index = child;
    }

    sleeper_place(index, sleeper);
}

// Written only when it changes: every worker reads it each time round.
static void earliest_update(void) {
    int64_t earliest = timers.count > 0 ? timers.sleepers[0].deadline : INT64_MAX;
    if (__atomic_load_n(&timers.earliest, __ATOMIC_RELAXED) != earliest) {
        __atomic_store_n(&timers.earliest, earliest, __ATOMIC_SEQ_CST);
    }
}

// Under timers.lock: one sleeper more, or less, of the task's kind.
static void sleepers_count(const SableTask *task, int64_t change) {
    __atomic_store_n(&timers.count, timers.count + change, __ATOMIC_SEQ_CST);
    if (__builtin_expect(task->background_sleep, 0)) {
        __atomic_fetch_add(&waits.background_changes, 1, __ATOMIC_SEQ_CST);
        __atomic_fetch_add(&waits.background_waiting, change, __ATOMIC_SEQ_CST);
    } else {
        __atomic_store_n(&timers.holding, timers.holding + change, __ATOMIC_SEQ_CST);
    }
}

// Under timers.lock. Whether its deadline is earlier than any before: the
// parked, whose waits end at the earliest they knew of, are to be woken
// (sleep_sooner) once the lock is let go.
static bool sleepers_add(SableTask *task) {
    if (timers.count == timers.capacity) {
        int64_t capacity = timers.capacity == 0 ? 64 : timers.capacity * 2;
        Sleeper *grown = realloc(timers.sleepers, (size_t)capacity * sizeof *timers.sleepers);
        if (grown == NULL) {
            sable_trap("out of memory");
        }

        timers.sleepers = grown;
        timers.capacity = capacity;
    }

    Sleeper sleeper = { task->deadline, timers.sequence++, task };
    sleepers_count(task, 1);
    sleepers_up(timers.count - 1, sleeper);
    bool earlier = task->deadline < __atomic_load_n(&timers.earliest, __ATOMIC_SEQ_CST);
    earliest_update();
    return earlier;
}

static void sleep_sooner(void) {
    wake_timekeepers();
    leave_time();
    if (workers_running() <= 0) {
        mutex_lock(&park_lock);
        condition_broadcast(&main_condition);
        mutex_unlock(&park_lock);
    }
}

// Under timers.lock.
static void sleepers_remove(SableTask *task) {
    int64_t index = task->sleeper;
    task->sleeper = -1;
    Sleeper last = timers.sleepers[timers.count - 1];
    sleepers_count(task, -1);
    if (index != timers.count) {
        sleepers_up(index, last);
        sleepers_down(last.task->sleeper, last);
    }

    earliest_update();
}

// Every sleeper whose time has come, queued in the order of their
// deadlines — each made active before it stops sleeping, so that the
// program never looks finished between.
static void wake_sleepers(void) {
    int64_t earliest = __atomic_load_n(&timers.earliest, __ATOMIC_SEQ_CST);
    if (earliest == INT64_MAX || sable_time_monotonic() < earliest) {
        return;
    }

    // One worker at a time: another would wait only to find them gone. One
    // due after the last look of the worker that serves them is seen to by
    // whoever comes next, which a timekeeper does at once, its time past.
    static int32_t serving;
    if (__atomic_load_n(&serving, __ATOMIC_RELAXED) || __atomic_exchange_n(&serving, 1, __ATOMIC_ACQUIRE)) {
        return;
    }

    // Some at a time, so that the lock is not held for long.
    SableTask *due[64];
    int count;
    do {
        count = 0;
        spin_lock(&timers.lock);
        int64_t now = sable_time_monotonic();
        while (count < 64 && timers.count > 0 && timers.sleepers[0].deadline <= now) {
            SableTask *task = timers.sleepers[0].task;
            hold_active();
            sleepers_remove(task);
            due[count++] = task;
        }

        if (timers.count == 0) {
            free(timers.sleepers);
            timers.sleepers = NULL;
            timers.capacity = 0;
        }

        spin_unlock(&timers.lock);
        for (int i = 0; i < count; i++) {
            schedule_held(due[i]);
        }
    } while (count == 64);

    __atomic_store_n(&serving, 0, __ATOMIC_RELEASE);
}

// ---- I/O: sockets the reactor watches ----------------------------------------

// A socket a task may wait on (Sable.IO's TcpListener and TcpStream, net.c):
// added to the reactor once, edge-triggered for both directions, as Tokio's
// and Go's are. What the reactor has said is kept here, so a readiness that
// comes while no task waits is not lost: 'ready' has a bit per direction,
// set as the reactor reports it and cleared only when a call finds the
// socket would block with no report since it began ('ticks'). A task waits
// only while its direction is not ready.
//
// A source is never given back to the system: closed, it goes to a free
// list and is used again for another socket, its generation bumped. A
// handle is where the source is in the table of them, and the generation it
// was made with, so one kept past its close names nothing; and a report the
// reactor had already gathered for the old socket finds a source that is
// still memory, where at worst it marks the new socket ready for nothing —
// whose call then finds it would block, and waits.
//
// A call on the socket is one of the source's users from io_begin to
// io_end, and a close waits for them before the system's own: the number of
// a socket closed while another thread is about to read it is the next one
// opened's, and the read would take that one's bytes. No user waits for
// anything (every socket is nonblocking), so nor, for long, does the close.
//
// A source may be a pipe (a child's stream) rather than a socket; or an
// event, which the reactor does not watch: reactor_ready says when it
// happens (a child ended, a signal came). A background event is one that
// may never happen, and the program need not wait for: one the main task
// waits for is waited for, but a program whose main has returned ends,
// whatever other tasks still wait for one. A watch is background too, but a
// descriptor the reactor does watch: files changing (inotify).
enum { SOURCE_SOCKET, SOURCE_PIPE, SOURCE_EVENT, SOURCE_BACKGROUND, SOURCE_WATCH };

typedef struct IoSource {
    SpinLock lock;
    PlatformSocket socket;      // or the pipe; -1 once closed
    uint8_t kind;               // SOURCE_*
    uint8_t ready;              // REACTOR_* reported and not yet used up
    uint8_t ecn;                // NET_OPTION_ECN's: 4 and the codepoint, or 0
    uint8_t coalesce;           // NET_OPTION_COALESCE's
    bool held;                  // whether the next receive is to fail as 'failure' says
    int32_t users;              // calls on it now
    int64_t generation;
    int64_t closing;            // the handle whose close goes on, or 0
    int64_t index;              // in the table
    uint64_t ticks[2];          // reports, to read and to write
    SableTask *waiter[2];       // the tasks waiting to read, to write, through 'next_io'
    NetFailure failure;
    struct IoSource *next_free;
} IoSource;

// Every source, in chunks made as they are needed and never moved.
enum { SOURCE_CHUNK = 1024, SOURCE_CHUNKS = 1 << 14, SOURCE_INDEX_BITS = 24 };

static const int64_t SOURCE_GENERATIONS = INT64_C(1) << (62 - SOURCE_INDEX_BITS);

static SpinLock sources_lock;
static IoSource *free_sources;
static IoSource *source_chunks[SOURCE_CHUNKS];
static int64_t source_count;

// A handle: the source's place, from 1, its generation in the bits above.
static int64_t source_handle(const IoSource *source) {
    return (source->generation << SOURCE_INDEX_BITS) | (source->index + 1);
}

// The source a handle was made for, which may be another's by now, or NULL.
static IoSource *source_at(int64_t handle) {
    int64_t index = (handle & ((INT64_C(1) << SOURCE_INDEX_BITS) - 1)) - 1;
    if (handle <= 0 || index < 0 || index / SOURCE_CHUNK >= SOURCE_CHUNKS) {
        return NULL;
    }

    IoSource *chunk = __atomic_load_n(&source_chunks[index / SOURCE_CHUNK], __ATOMIC_ACQUIRE);
    return chunk == NULL ? NULL : &chunk[index % SOURCE_CHUNK];
}

// The source a handle names, or NULL once it is closed.
static IoSource *source_of(int64_t handle) {
    IoSource *source = source_at(handle);
    if (source == NULL || handle >> SOURCE_INDEX_BITS != __atomic_load_n(&source->generation, __ATOMIC_ACQUIRE)) {
        return NULL;
    }

    return source;
}

// A source no socket has.
static IoSource *io_source_take(void) {
    spin_lock(&sources_lock);
    IoSource *source = free_sources;
    if (source != NULL) {
        free_sources = source->next_free;
    } else {
        int64_t index = source_count;
        if (index / SOURCE_CHUNK >= SOURCE_CHUNKS) {
            spin_unlock(&sources_lock);
            sable_trap("too many sockets are open");
        }

        if (index % SOURCE_CHUNK == 0) {
            IoSource *chunk = calloc(SOURCE_CHUNK, sizeof(IoSource));
            if (chunk == NULL) {
                sable_trap("out of memory");
            }

            __atomic_store_n(&source_chunks[index / SOURCE_CHUNK], chunk, __ATOMIC_RELEASE);
        }

        source = &source_chunks[index / SOURCE_CHUNK][index % SOURCE_CHUNK];
        source->index = index;
        source->socket = -1;
        source_count++;
    }

    spin_unlock(&sources_lock);
    return source;
}

// Under the source's lock: handles made for it name nothing from now on.
static void io_source_retire(IoSource *source) {
    __atomic_store_n(&source->socket, -1, __ATOMIC_RELEASE);
    __atomic_store_n(&source->generation, (source->generation + 1) % SOURCE_GENERATIONS, __ATOMIC_RELEASE);
}

// The reactor, opened the first time it is needed.
static bool reactor_start(void) {
    if (__atomic_load_n(&reactor_on, __ATOMIC_ACQUIRE)) {
        return true;
    }

    static SpinLock opening;
    spin_lock(&opening);
    if (!reactor_on && reactor_open()) {
        __atomic_store_n(&reactor_on, true, __ATOMIC_RELEASE);
    }

    spin_unlock(&opening);
    return reactor_on;
}

static void io_source_free(IoSource *source) {
    spin_lock(&sources_lock);
    source->next_free = free_sources;
    free_sources = source;
    spin_unlock(&sources_lock);
}

static void source_close(PlatformSocket socket, uint8_t kind) {
    if (kind == SOURCE_SOCKET) {
        socket_close(socket);
    } else if (kind == SOURCE_PIPE) {
        pipe_close(socket);
    }
}

// The socket watched from now on: its handle, or 0 — the socket closed —
// when the reactor will not take it, with why in reactor_refusal. 'ready' is what it is taken to be
// ready for until the reactor says more: both, to be tried first; for a
// connection still being made, not writing.
static int64_t io_source_open(PlatformSocket socket, uint8_t kind, uint8_t ready) {
    reactor_refusal = 0;
    if (!reactor_start()) {
        source_close(socket, kind);
        return 0;
    }

    IoSource *source = io_source_take();
    spin_lock(&source->lock);
    __atomic_store_n(&source->socket, socket, __ATOMIC_RELEASE);
    source->kind = kind;
    source->ready = ready;
    source->ecn = 0;
    source->coalesce = 0;
    source->held = false;
    source->waiter[0] = source->waiter[1] = NULL;
    int64_t handle = source_handle(source);
    spin_unlock(&source->lock);
    bool watched = kind == SOURCE_SOCKET || kind == SOURCE_WATCH ? reactor_add(socket, source) : kind == SOURCE_PIPE ? pipe_watch(socket, source) : true;
    if (!watched) {
        spin_lock(&source->lock);
        io_source_retire(source);
        spin_unlock(&source->lock);
        source_close(socket, kind);
        io_source_free(source);
        return 0;
    }

    return handle;
}

// One task more, or less, that waits on a source, of the task's kind.
static void io_count(const SableTask *task, int64_t change) {
    if (task->io_background) {
        __atomic_fetch_add(&waits.background_changes, 1, __ATOMIC_SEQ_CST);
        __atomic_fetch_add(&waits.background_io, change, __ATOMIC_RELAXED);
        __atomic_fetch_add(&waits.background_waiting, change, __ATOMIC_SEQ_CST);
    } else {
        __atomic_fetch_add(&waits.io_waiting, change, __ATOMIC_SEQ_CST);
    }
}

// A task taken from a source's waiters, queued: active before it stops
// waiting, so the program never looks finished between.
static void io_resume(SableTask *task) {
    hold_active();
    io_count(task, -1);
    schedule_held(task);
}

// Under the source's lock: the tasks waiting in that direction, taken.
static SableTask *io_take_waiters(IoSource *source, int direction) {
    SableTask *tasks = source->waiter[direction];
    source->waiter[direction] = NULL;
    for (SableTask *task = tasks; task != NULL; task = task->next_io) {
        __atomic_store_n(&task->io_source, NULL, __ATOMIC_SEQ_CST);
    }

    return tasks;
}

// Under the source's lock: the task no longer waits on it. Whether it did.
static bool io_remove_waiter(IoSource *source, SableTask *task) {
    for (int direction = 0; direction < 2; direction++) {
        for (SableTask **at = &source->waiter[direction]; *at != NULL; at = &(*at)->next_io) {
            if (*at == task) {
                *at = task->next_io;
                __atomic_store_n(&task->io_source, NULL, __ATOMIC_SEQ_CST);
                return true;
            }
        }
    }

    return false;
}

// Tasks taken, queued: each may run, and wait again, as soon as it is.
static void io_resume_all(SableTask *tasks) {
    while (tasks != NULL) {
        SableTask *next = tasks->next_io;
        io_resume(tasks);
        tasks = next;
    }
}

// A call on the handle's socket begins: its source, whose socket is not
// closed until io_end; or NULL, the handle naming nothing. The reports in
// the direction so far, for io_would_block, if the call has one.
static IoSource *io_begin(int64_t handle, PlatformSocket *socket, int direction, uint64_t *ticks) {
    IoSource *source = source_of(handle);
    if (source == NULL) {
        return NULL;
    }

    spin_lock(&source->lock);
    if (source->socket == -1 || source_handle(source) != handle) {
        spin_unlock(&source->lock);
        return NULL;
    }

    __atomic_fetch_add(&source->users, 1, __ATOMIC_RELAXED);
    *socket = source->socket;
    if (ticks != NULL) {
        *ticks = source->ticks[direction];
    }

    spin_unlock(&source->lock);
    return source;
}

static void io_end(IoSource *source) {
    __atomic_fetch_sub(&source->users, 1, __ATOMIC_RELEASE);
}

// A turn of waiting for another thread to be done with a socket: soon, but
// where the system's close waits for what was written to be sent.
static void io_close_wait(int spins) {
    if (spins > 4096) {
        sable_time_sleep(1000000);
    } else if (spins > 64) {
        thread_yield();
    }
}

// Tests alone: closes that this thread begins (a socket's, a file's, a
// pipe's) wait, their handles naming nothing already, while it is not 0; it
// is made 2 once one does.
static _Thread_local int32_t *closes_held;

void sable_net_hold_closes_for_tests(int64_t held) {
    closes_held = (int32_t *)(intptr_t)held;
}

// Where a close is held: its handle is given up, and is not closed yet.
static void close_hold(void) {
    if (__builtin_expect(closes_held != NULL, 0) && __atomic_load_n(closes_held, __ATOMIC_SEQ_CST) != 0) {
        __atomic_store_n(closes_held, 2, __ATOMIC_SEQ_CST);
        while (__atomic_load_n(closes_held, __ATOMIC_SEQ_CST) != 0) {
            thread_yield();
        }
    }
}

// Whether a close waits, which may go on from now on if 'go_on'.
bool sable_net_close_held_for_tests(int64_t held, bool go_on) {
    int32_t *at = (int32_t *)(intptr_t)held;
    return (go_on ? __atomic_exchange_n(at, 0, __ATOMIC_SEQ_CST) : __atomic_load_n(at, __ATOMIC_SEQ_CST)) == 2;
}

// The socket closed: no longer watched, and whoever waits on it woken, to
// find it closed. Its handle names nothing from now on.
//
// It is closed once this returns, whichever thread began to close it: its
// address or name may be bound again. A close waits for one that goes on in
// another thread, which itself waits for no task and runs none of the
// program's code: for calls on the socket, none of which waits, for the
// pipe's callback, which only queues tasks, and for the system.
//
// With 'gives' the socket itself is left open, the caller's from now on, and
// given; -1 where another closed it, or took it, first.
static PlatformSocket io_source_end(int64_t handle, bool gives) {
    IoSource *source = source_at(handle);
    if (source == NULL) {
        return -1;
    }

    spin_lock(&source->lock);
    if (source_handle(source) != handle) {
        spin_unlock(&source->lock);
        for (int spins = 0; __atomic_load_n(&source->closing, __ATOMIC_ACQUIRE) == handle; spins++) {
            io_close_wait(spins);
        }

        return -1;
    }

    PlatformSocket socket = source->socket;
    uint8_t kind = source->kind;
    __atomic_store_n(&source->closing, handle, __ATOMIC_RELEASE);
    io_source_retire(source);
    SableTask *readers = io_take_waiters(source, 0);
    SableTask *writers = io_take_waiters(source, 1);
    spin_unlock(&source->lock);
    if (kind == SOURCE_SOCKET || kind == SOURCE_WATCH) {
        reactor_remove(socket);
    } else if (kind == SOURCE_PIPE) {
        pipe_unwatch(socket);
    }

    close_hold();
    for (int spins = 0; __atomic_load_n(&source->users, __ATOMIC_ACQUIRE) > 0; spins++) {
        io_close_wait(spins);
    }

    if (!gives) {
        source_close(socket, kind);
    }

    __atomic_store_n(&source->closing, 0, __ATOMIC_RELEASE);
    io_resume_all(readers);
    io_resume_all(writers);
    io_source_free(source);
    return gives ? socket : -1;
}

static void io_source_close(int64_t handle) {
    io_source_end(handle, false);
}

// The call found the socket would block: not ready that way, unless the
// reactor has said otherwise since it began.
static void io_would_block(IoSource *source, int direction, uint64_t ticks) {
    spin_lock(&source->lock);
    if (source->ticks[direction] == ticks) {
        source->ready &= (uint8_t) ~(direction == 0 ? REACTOR_READABLE : REACTOR_WRITABLE);
    }

    spin_unlock(&source->lock);
}

// A failure that came after datagrams a receive gives, which the socket will
// not report again: kept for the next receive.
static void io_hold_failure(IoSource *source, NetFailure failure) {
    spin_lock(&source->lock);
    source->failure = failure;
    __atomic_store_n(&source->held, true, __ATOMIC_RELEASE);
    spin_unlock(&source->lock);
}

// Whether a receive is to report a failure kept, and no other after it:
// net_last_failure says it then.
static bool io_take_failure(IoSource *source) {
    if (!__atomic_load_n(&source->held, __ATOMIC_ACQUIRE)) {
        return false;
    }

    spin_lock(&source->lock);
    bool taken = source->held;
    if (taken) {
        net_last_failure = source->failure;
        __atomic_store_n(&source->held, false, __ATOMIC_RELEASE);
    }

    spin_unlock(&source->lock);
    return taken;
}

// Under the source's lock: the reactor asked to report what its tasks
// wait for, if it is one that reports once (reactor_arm).
static void io_arm(IoSource *source) {
    int waiting = (source->waiter[0] != NULL ? REACTOR_READABLE : 0) | (source->waiter[1] != NULL ? REACTOR_WRITABLE : 0);
    if (waiting != 0 && source->socket != -1 && (source->kind == SOURCE_SOCKET || source->kind == SOURCE_WATCH)) {
        reactor_arm(source->socket, source, waiting);
    }
}

// The reactor says the socket is ready: noted, and the tasks waiting for it woken.
static void io_ready(IoSource *source, int events) {
    SableTask *woken[2] = { NULL, NULL };
    spin_lock(&source->lock);
    if (source->socket != -1) {
        for (int direction = 0; direction < 2; direction++) {
            if (events & (direction == 0 ? REACTOR_READABLE : REACTOR_WRITABLE)) {
                source->ticks[direction]++;
                source->ready |= (uint8_t)(direction == 0 ? REACTOR_READABLE : REACTOR_WRITABLE);
                woken[direction] = io_take_waiters(source, direction);
            }
        }

        // Those that wait the other way still are to be told.
        io_arm(source);
    }

    spin_unlock(&source->lock);
    for (int direction = 0; direction < 2; direction++) {
        io_resume_all(woken[direction]);
    }
}

static void reactor_ready(void *key, int events) {
    io_ready(key, events);
}

// An event that has not happened: its handle, or 0. No reactor watches it,
// but waiting for one is as waiting for a socket is, and the thread it
// happens on may be any: io_event says it has.
static int64_t io_event_open(bool background) {
    return io_source_open(0, background ? SOURCE_BACKGROUND : SOURCE_EVENT, 0);
}

static void io_event(int64_t handle) {
    IoSource *source = source_of(handle);
    if (source != NULL) {
        reactor_ready(source, REACTOR_READABLE);
    }
}

// The event is to happen again before a task waiting for it goes on.
static void io_event_reset(int64_t handle) {
    IoSource *source = source_of(handle);
    if (source != NULL) {
        spin_lock(&source->lock);
        source->ready = 0;
        spin_unlock(&source->lock);
    }
}

// This thread waits in the reactor — until a socket is ready, a wake, or
// the earliest sleeper's deadline; or, not blocking, only looks — if no
// other thread is in it, and wakes the tasks it says may go on. Whether it
// was this thread's turn. The sleepers due are served by whoever looks for
// work next. The main thread waits here only while it runs every task, and
// says what else it waits for ('done', as main_loop's), and whether it does so
// only until nothing more will happen ('ends').
static bool poll_reactor(bool block, const int32_t *done, bool ends) {
    if (!__atomic_load_n(&reactor_on, __ATOMIC_ACQUIRE) || __atomic_load_n(&hot.polling, __ATOMIC_RELAXED)) {
        return false;
    }

    int32_t free_now = 0;
    if (!__atomic_compare_exchange_n(&hot.polling, &free_now, block ? POLLING_WAITS : POLLING_WOKEN, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)) {
        return false;
    }

    // Looked at after 'polling' is set: a task queued after this sees it
    // set, and wakes the reactor.
    if (block && (must_look() || (current_worker == NULL && main_must_look(done, ends)))) {
        if (current_worker != NULL) {
            active_begin();
        }

        __atomic_store_n(&hot.polling, POLLING_NONE, __ATOMIC_SEQ_CST);
        return true;
    }

    ReactorEvent events[64];
    int64_t earliest = __atomic_load_n(&timers.earliest, __ATOMIC_SEQ_CST);
    int n = reactor_wait(events, 64, !block ? 0 : earliest == INT64_MAX ? -1 : earliest);
    if (block && current_worker != NULL) {
        // Parked until now, and no longer: it wakes tasks.
        active_begin();
    }

    __atomic_store_n(&hot.polling, POLLING_NONE, __ATOMIC_SEQ_CST);
    for (int i = 0; i < n; i++) {
        io_ready(events[i].key, events[i].events);
    }

    return true;
}

// A look at the reactor by a thread that goes on running tasks, every so many
// of them, while a task waits for what the reactor would tell: no thread may
// be parked in it, and a program whose tasks always have something to do, or
// yield until something has come, would hear of nothing.
static void poll_in_passing(uint32_t *polls) {
    if ((__atomic_load_n(&waits.io_waiting, __ATOMIC_RELAXED) | __atomic_load_n(&waits.background_waiting, __ATOMIC_RELAXED)) != 0
        && (++*polls & 63) == 0) {
        poll_reactor(false, NULL, false);
    }
}

// How often a thread that is no worker has come to look.
static _Thread_local uint32_t polls_off_workers;

// 'await Task.waitForIO(handle, writable)': whether the running task must
// wait for the socket to be ready that way. Not when it is ready already,
// nor when it is closed — the call made next says so.
bool sable_task_io_wait(int64_t handle, bool writable) {
    IoSource *source = source_of(handle);
    if (source == NULL) {
        return false;
    }

    int bit = writable ? REACTOR_WRITABLE : REACTOR_READABLE;
    spin_lock(&source->lock);
    bool ready = (source->ready & bit) != 0 || source->socket == -1 || source_handle(source) != handle;
    spin_unlock(&source->lock);
    if (ready) {
        return false;
    }

    current_task->pending = PENDING_IO;
    current_task->pending_on = source;
    current_task->io_handle = handle;
    current_task->io_direction = writable ? 1 : 0;
    return true;
}

// The task has suspended to wait on the source: among its waiters, unless
// the socket became ready, or closed, or the task was canceled, meanwhile.
// It is among them before it is asked whether it is canceled, and a cancel
// says so before it asks what the task waits on: one of the two sees the
// other's.
static void io_wait_after_suspend(SableTask *task, IoSource *source) {
    int direction = task->io_direction;
    spin_lock(&source->lock);
    task->io_background = source->kind == SOURCE_BACKGROUND || source->kind == SOURCE_WATCH;
    io_count(task, 1);
    bool go_on = (source->ready & (direction == 0 ? REACTOR_READABLE : REACTOR_WRITABLE)) != 0 || source->socket == -1
                 || source_handle(source) != task->io_handle;
    if (!go_on) {
        task->next_io = source->waiter[direction];
        source->waiter[direction] = task;
        __atomic_store_n(&task->io_source, source, __ATOMIC_SEQ_CST);
        if (__atomic_load_n(&task->canceled, __ATOMIC_SEQ_CST)) {
            io_remove_waiter(source, task);
            go_on = true;
        } else {
            io_arm(source);
        }
    }

    spin_unlock(&source->lock);
    if (go_on) {
        io_resume(task);
    }
}

// A task canceled, or dropped, while it waits on a socket: woken, or
// forgotten, now.
static void io_cancel(SableTask *task, bool resume) {
    IoSource *source = __atomic_load_n(&task->io_source, __ATOMIC_SEQ_CST);
    if (source == NULL) {
        return;
    }

    spin_lock(&source->lock);
    bool taken = io_remove_waiter(source, task);
    spin_unlock(&source->lock);
    if (taken && resume) {
        io_resume(task);
    } else if (taken) {
        io_count(task, -1);
    }
}

// ---- The blocking pool ---------------------------------------------------------

// Work that must block — a call into C that waits, a file read whole —
// runs on threads of its own, as Tokio's spawn_blocking does, so that no
// worker waits: 'await Task.blocking { … }' suspends its task, the work
// runs on a blocking thread, and the task is queued again once it is done.
// Threads are made as work comes and none is free, up to BLOCKING_MOST
// (or SABLE_BLOCKING_THREADS), and kept, waiting for more. The runtime's
// own work that blocks runs there too, as a job (blocking_job) of no task:
// a file read or write that a task waits for the event of (io.c).
enum { BLOCKING_MOST = 512 };

// All are in one queue, and begun in the order they were asked for.
static BlockingJob *blocking_head, *blocking_tail;
static int32_t blocking_threads, blocking_idle, blocking_queued, blocking_most;

// The work of a task in the blocking pool, run; the task queued again.
static void blocking_work(BlockingJob *job) {
    SableTask *task = (SableTask *)((char *)job - offsetof(SableTask, blocking_job));
    // The work runs as its task: Task.isCanceled asks it.
    SableTask *previous = current_task;
    switch_to(task);
    task->blocking_run(task->blocking_context);
    switch_to(previous);

    hold_active();
    __atomic_fetch_sub(&waits.blocking_running, 1, __ATOMIC_SEQ_CST);
    schedule_held(task);
}

static void blocking_main(void *argument) {
    (void)argument;
    for (;;) {
        mutex_lock(&blocking_lock);
        while (blocking_head == NULL) {
            // What it freed goes back to the slabs, and the slabs it took
            // blocks from to the other threads.
            SableThread *state = this_thread_get();
            if (state != NULL) {
                cache_flush(state);
            }

            blocking_idle++;
            thread_rests(true);
            condition_wait(&blocking_condition, &blocking_lock, -1);
            thread_rests(false);
            blocking_idle--;
        }

        blocking_queued--;
        BlockingJob *job = blocking_head;
        blocking_head = job->next;
        if (blocking_head == NULL) {
            blocking_tail = NULL;
        }

        mutex_unlock(&blocking_lock);
        job->run(job);
    }
}

// Under the blocking lock, work just queued: a thread woken for it, and
// whether one is to be made, none being free.
static bool blocking_queued_one(void) {
    if (blocking_most == 0) {
        const char *setting = getenv("SABLE_BLOCKING_THREADS");
        blocking_most = setting != NULL && atoi(setting) > 0 ? atoi(setting) : BLOCKING_MOST;
    }

    blocking_queued++;
    bool more = blocking_queued > blocking_idle && blocking_threads < blocking_most;
    if (more) {
        blocking_threads++;
    }

    condition_signal(&blocking_condition);
    return more;
}

// A thread made for the blocking pool, if one is to be.
static void blocking_grow(bool more) {
    if (more) {
        sable_threads_begin();
    }

    if (more && !thread_start(blocking_main, NULL)) {
        trap_no_thread("cannot start a thread for blocking work");
    }
}

// The work run on the blocking pool, after what was queued before it; here,
// now, where there is no thread to give it to.
static void blocking_job(BlockingJob *job) {
    if (!PLATFORM_THREADS) {
        job->run(job);
        return;
    }

    mutex_lock(&blocking_lock);
    job->next = NULL;
    if (blocking_tail != NULL) {
        blocking_tail->next = job;
    } else {
        blocking_head = job;
    }

    blocking_tail = job;
    bool more = blocking_queued_one();
    mutex_unlock(&blocking_lock);
    blocking_grow(more);
}

static void blocking_submit(SableTask *task) {
    __atomic_fetch_add(&waits.blocking_running, 1, __ATOMIC_SEQ_CST);
    task->blocking_job.run = blocking_work;
    blocking_job(&task->blocking_job);
}

// 'await Task.blocking { … }': the running task suspends, and 'run(context)'
// runs on the blocking pool; the task goes on once it has. The context is
// the closure's, which another thread runs: shared. Always a suspension.
bool sable_task_blocking(void (*run)(void *), void *context) {
    sable_share(context);
    current_task->pending = PENDING_BLOCKING;
    current_task->blocking_run = run;
    current_task->blocking_context = context;
    return true;
}

// ---- Actors' executors -------------------------------------------------------

// An actor is named by its executor's address.
static SableExecutor *executor_of(void *actor) {
    return actor;
}

static void escalate(SableTask *task, int64_t priority);

// What an executor's 'holder' says: the task, and the band it took the actor
// in, below the bits of its address. A holder escalated since says a lower
// band than it is in, which costs a waiter only a look.
static void executor_hold(SableExecutor *executor, SableTask *task) {
    task->held_actor = true;
    int band = band_of(__atomic_load_n(&task->priority, __ATOMIC_RELAXED));
    __atomic_store_n(&executor->holder, (uintptr_t)task | (uintptr_t)band, __ATOMIC_RELEASE);
}

// The actor taken by the task, if no one holds it. Held by a task with no
// one waiting, it is tried again for a moment: a call to an actor is often
// over before a task could be put to wait for it and woken.
static bool executor_try_take(SableExecutor *executor, SableTask *task) {
    for (int turn = 0; workers_running() > 1 && turn < 4 && __atomic_load_n(&executor->inbox, __ATOMIC_RELAXED) == EXECUTOR_HELD; turn++) {
        for (int i = 0; i < (4 << turn); i++) {
            spin_pause();
        }
    }

    uintptr_t free_now = 0;
    if (!__atomic_compare_exchange_n(&executor->inbox, &free_now, EXECUTOR_HELD, false, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
        return false;
    }

    executor_hold(executor, task);
    return true;
}

// The task waits for its actor no more. An escalation that is at the actor is
// waited for, a few steps: the actor may go once the task runs on.
static void executor_awaited(SableTask *task) {
    uintptr_t waits = __atomic_load_n(&task->waiting_for, __ATOMIC_RELAXED);
    while (waits != 0) {
        if (waits & WAITS_BUSY) {
            spin_pause();
            waits = __atomic_load_n(&task->waiting_for, __ATOMIC_RELAXED);
        } else if (__atomic_compare_exchange_n(&task->waiting_for, &waits, 0, true, __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
            return;
        }
    }
}

// The task it waits for, or NULL, as where it waits for an actor. Under
// tree_lock.
static SableTask *task_awaited(SableTask *task) {
    uintptr_t waits = __atomic_load_n(&task->waiting_for, __ATOMIC_ACQUIRE);
    return waits & WAITS_FOR_ACTOR ? NULL : (SableTask *)waits;
}

// An escalated task that waits for an actor: the holder is told to look for
// it in the queue, and is given back, to be escalated too, or NULL. The task
// is not handed the actor meanwhile, so that the actor is there; the holder
// is until tree_lock is let go of, as executor_take_or_wait has it. Under
// tree_lock.
static SableTask *executor_escalated(SableTask *task) {
    uintptr_t waits = __atomic_load_n(&task->waiting_for, __ATOMIC_SEQ_CST);
    do {
        if (!(waits & WAITS_FOR_ACTOR)) {
            return NULL;
        }
    } while (!__atomic_compare_exchange_n(&task->waiting_for, &waits, waits | WAITS_BUSY, true, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED));

    SableExecutor *executor = (SableExecutor *)(waits & ~(uintptr_t)(WAITS_FOR_ACTOR | WAITS_BUSY));
    // Not held, it is the task's to take, or another's who puts it in the
    // queue by the priority it has now.
    uintptr_t inbox = __atomic_load_n(&executor->inbox, __ATOMIC_RELAXED);
    while ((inbox & EXECUTOR_BITS) == EXECUTOR_HELD
           && !__atomic_compare_exchange_n(&executor->inbox, &inbox, inbox | EXECUTOR_RAISED, true, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) {
    }

    SableTask *holder = (SableTask *)(__atomic_load_n(&executor->holder, __ATOMIC_ACQUIRE) & ~(uintptr_t)(BANDS - 1));
    __atomic_store_n(&task->waiting_for, waits, __ATOMIC_RELEASE);
    return holder == task ? NULL : holder;
}

// The actor taken for the task, or the task in its inbox, to be handed it.
// A task that waits escalates the holder to its own priority, so that a
// lower-priority holder, queued behind others, does not keep it waiting
// (docs/06 §6.7). The holder is read under the tree's lock: a task that has
// held an actor takes it before it may be freed, and lets the actor go —
// clearing 'holder' — before that. It is
// read before the task is in the inbox: once it is, another thread may run
// it, and the actor go with it. (One that takes the actor in between is not
// escalated.)
static bool executor_take_or_wait(SableExecutor *executor, SableTask *task) {
    int64_t priority = 0;
    uintptr_t inbox = __atomic_load_n(&executor->inbox, __ATOMIC_RELAXED);
    bool waiting = false;
    for (;;) {
        if (inbox == 0) {
            if (__atomic_compare_exchange_n(&executor->inbox, &inbox, EXECUTOR_HELD, true, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
                if (waiting) {
                    executor_awaited(task);
                }

                executor_hold(executor, task);
                return true;
            }

            continue;
        }

        // Where it waits first, then its priority: escalate() sets that and
        // then looks here, so one of them sees the other. Read now: once in
        // the inbox, the task is another thread's to run.
        if (!waiting) {
            waiting = true;
            __atomic_store_n(&task->waiting_for, (uintptr_t)executor | WAITS_FOR_ACTOR, __ATOMIC_SEQ_CST);
            priority = __atomic_load_n(&task->priority, __ATOMIC_SEQ_CST);
        }

        // With no lower band to escalate, no lock is needed to wait.
        uintptr_t waits_there = (uintptr_t)task | (inbox & EXECUTOR_BITS);
        task->next_mail = (SableTask *)(inbox & ~(uintptr_t)EXECUTOR_BITS);
        uintptr_t held = __atomic_load_n(&executor->holder, __ATOMIC_ACQUIRE);
        if ((int)(held & (BANDS - 1)) <= band_of(priority)) {
            if (__atomic_compare_exchange_n(&executor->inbox, &inbox, waits_there, true, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) {
                return false;
            }

            continue;
        }

        spin_lock(&hot.tree_lock);
        SableTask *holder = (SableTask *)(__atomic_load_n(&executor->holder, __ATOMIC_ACQUIRE) & ~(uintptr_t)(BANDS - 1));
        bool waits = __atomic_compare_exchange_n(&executor->inbox, &inbox, waits_there, true, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
        if (waits && holder != NULL && holder != task && __atomic_load_n(&holder->priority, __ATOMIC_RELAXED) < priority) {
            escalate(holder, priority);
            actor_escalations++;
        }

        spin_unlock(&hot.tree_lock);
        if (waits) {
            return false;
        }
    }
}

// A task that waits, put in an actor's queue: behind those of its band and of
// the higher. The queue is a run of tasks for each band there is, the first
// of which knows the last, so that however many wait it is found in as many
// steps as there are bands (#1997).
static void executor_enqueue(SableExecutor *executor, SableTask *task) {
    int band = band_of(__atomic_load_n(&task->priority, __ATOMIC_RELAXED));
    task->mail_band = (uint8_t)band;
    SableTask **at = &executor->queue;
    while (*at != NULL && (*at)->mail_band < band) {
        at = &(*at)->mail_tail->next_mail;
    }

    SableTask *first = *at;
    if (first != NULL && first->mail_band == band) {
        task->next_mail = first->mail_tail->next_mail;
        first->mail_tail->next_mail = task;
        first->mail_tail = task;
    } else {
        task->next_mail = first;
        task->mail_tail = task;
        *at = task;
    }
}

// Those of an actor's queue escalated since they came there, put behind the
// others of the band they are in now: every task put in the queue again, in
// its order, once however many were escalated, and only where one was.
static void executor_reorder(SableExecutor *executor) {
    SableTask *task = executor->queue;
    executor->queue = NULL;
    while (task != NULL) {
        SableTask *after = task->next_mail;
        executor_enqueue(executor, task);
        task = after;
    }
}

// The first of an actor's queue, which has one, taken out of it.
static SableTask *executor_dequeue(SableExecutor *executor) {
    SableTask *task = executor->queue;
    if (task->mail_tail != task) {
        task->next_mail->mail_tail = task->mail_tail;
    }

    executor->queue = task->next_mail;
    return task;
}

// The holder lets the actor go: to the next waiting, by band and then in
// the order they came, who is queued holding it; or to no one.
static void executor_release(void *actor) {
    SableExecutor *executor = executor_of(actor);
    for (;;) {
        uintptr_t inbox = __atomic_load_n(&executor->inbox, __ATOMIC_ACQUIRE);
        if (inbox != EXECUTOR_HELD) {
            // Waiters came, or were escalated: all of them taken, the latest first, into the queue.
            inbox = __atomic_exchange_n(&executor->inbox, EXECUTOR_HELD, __ATOMIC_ACQUIRE);
            if (inbox & EXECUTOR_RAISED) {
                executor_reorder(executor);
            }

            SableTask *arrived = (SableTask *)(inbox & ~(uintptr_t)EXECUTOR_BITS);
            SableTask *in_order = NULL;
            while (arrived != NULL) {
                SableTask *after = arrived->next_mail;
                arrived->next_mail = in_order;
                in_order = arrived;
                arrived = after;
            }

            while (in_order != NULL) {
                SableTask *task = in_order;
                in_order = task->next_mail;
                executor_enqueue(executor, task);
            }
        }

        if (executor->queue != NULL) {
            break;
        }

        __atomic_store_n(&executor->holder, 0, __ATOMIC_RELEASE);
        uintptr_t held = EXECUTOR_HELD;
        if (__atomic_compare_exchange_n(&executor->inbox, &held, 0, false, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) {
            return;
        }
    }

    SableTask *next = executor_dequeue(executor);
    executor_awaited(next);
    next->held = actor;
    executor_hold(executor, next);
    schedule(next);
}

// Whether a task waits for the actor, which the running one holds: in no run
// queue, as any_queued() asks, but in the actor's own.
static bool executor_wanted(void *actor) {
    SableExecutor *executor = executor_of(actor);
    return executor->queue != NULL || __atomic_load_n(&executor->inbox, __ATOMIC_RELAXED) != EXECUTOR_HELD;
}

// ---- Task-locals ---------------------------------------------------------------

// What 'TaskLocal.withValue' binds, for as long as it runs: the value in raw
// memory of its own, and what destroys it. A task has a list of them, the
// innermost first; a child begins with its parent's — the same nodes, each
// counted by what holds it, a task or the node bound after it — so one is
// changed by no one, and read without a lock.
typedef struct TaskLocalValue {
    int32_t references;
    int64_t key;                   // the TaskLocal's, never another's
    int64_t cell;
    void (*destroy)(void *holder);
    void *holder;
    struct TaskLocalValue *outer;
} TaskLocalValue;

// A binding's node, from the size classes (memory.c) as a task's memory is:
// one is made and let go of for every 'withValue' and every span.
static TaskLocalValue *task_local_alloc(void) {
    unsigned class = small_class(sizeof(TaskLocalValue));
    TaskLocalValue *value = class != 0 ? small_alloc(current_thread(), class) : malloc(sizeof(TaskLocalValue));
    if (value == NULL) {
        sable_trap("out of memory");
    }

    return value;
}

static void task_local_free(TaskLocalValue *value) {
    unsigned class = small_class(sizeof(TaskLocalValue));
    if (class != 0) {
        small_release(current_thread(), value, class);
    } else {
        free(value);
    }
}

static void task_locals_release(TaskLocalValue *value) {
    while (value != NULL && __atomic_sub_fetch(&value->references, 1, __ATOMIC_ACQ_REL) == 0) {
        TaskLocalValue *outer = value->outer;
        value->destroy(value->holder);
        sable_release(value->holder);
        task_local_free(value);
        value = outer;
    }
}

// A value bound, over whatever the key was bound to: 'cell' is where it is,
// and 'destroy(holder)' destroys it, once the binding has ended and no task
// spawned meanwhile has it any more.
void sable_task_local_push(void (*destroy)(void *), void *holder, int64_t key, int64_t cell) {
    TaskLocalValue *value = task_local_alloc();

    // The last task to have it may be another thread's.
    sable_share(holder);
    *value = (TaskLocalValue){ .references = 1, .key = key, .cell = cell, .destroy = destroy, .holder = holder, .outer = current_task->locals };
    current_task->locals = value;
}

// The innermost binding ends.
void sable_task_local_pop(void) {
    TaskLocalValue *value = current_task->locals;
    current_task->locals = value->outer;
    if (value->outer != NULL) {
        __atomic_fetch_add(&value->outer->references, 1, __ATOMIC_RELAXED);
    }

    task_locals_release(value);
}

// Where the value the key is bound to is, or 0. Below 0, which no key is, it
// counts the bindings from the innermost, -1: the key of that one, or 0 past
// the last, by which 'TaskLocals.capture' goes through what is bound.
int64_t sable_task_local_find(int64_t key) {
    if (key < 0) {
        TaskLocalValue *value = current_task->locals;
        while (value != NULL && ++key < 0) {
            value = value->outer;
        }

        return value != NULL ? value->key : 0;
    }

    for (TaskLocalValue *value = current_task->locals; value != NULL; value = value->outer) {
        if (value->key == key) {
            return value->cell;
        }
    }

    return 0;
}

// A key no other has.
int64_t sable_task_local_key(void) {
    static int64_t keys;
    return __atomic_add_fetch(&keys, 1, __ATOMIC_RELAXED);
}

// Those of a task that has finished, or is dropped, let go of.
static void leave_locals(SableTask *task) {
    TaskLocalValue *locals = task->locals;
    if (__builtin_expect(locals != NULL, 0)) {
        task->locals = NULL;
        task_locals_release(locals);
    }
}

// ---- Running a task ------------------------------------------------------------

// A task's memory, from the size classes (memory.c) if one is large enough.
// A thread that spawns tasks and others that free them then pass blocks in
// batches, where a malloc may go to the system for what it has just given
// back to it.
static SableTask *task_alloc(void) {
    unsigned class = small_class(sizeof(SableTask));
    return class != 0 ? small_alloc(current_thread(), class) : malloc(sizeof(SableTask));
}

static void task_free(SableTask *task) {
    unsigned class = small_class(sizeof(SableTask));
    if (class != 0) {
        small_release(current_thread(), task, class);
    } else {
        free(task);
    }
}

void *sable_waitlist_new(void);
void sable_waitlist_free(void *pointer);
void sable_waitlist_wake(void *pointer);

static void free_task(SableTask *task) {
    if (task->local != NULL) {
        local_discard(task);
    }

    if (task->finish_list != NULL) {
        sable_waitlist_free(task->finish_list);
    }

    AliveList *list = &alive_lists[task->alive_list];
    spin_lock(&list->lock);
    if (task->previous_alive != NULL) {
        task->previous_alive->next_alive = task->next_alive;
    } else {
        list->head = task->next_alive;
    }

    if (task->next_alive != NULL) {
        task->next_alive->previous_alive = task->previous_alive;
    }

    spin_unlock(&list->lock);
    slab_destroy(&task->frames);
    loans_drop(&task->accesses, 0);
    free(task->accesses.list);
    task_free(task);
    if (sable_counting) {
        __atomic_fetch_sub(&tasks_alive, 1, __ATOMIC_RELAXED);
    }
}

// Among its parent's children. A list that has grown has its finished
// children taken out: when there are as many again as were left the last
// time, so that each spawn pays for a look at two.
enum { SWEEP_LEAST = 64 };

static void sweep_children(SableTask *task);

static void join_parent(SableTask *task, SableTask *parent) {
    task->made_in = __atomic_load_n(&parent->shields, __ATOMIC_RELAXED) > 0 ? __atomic_load_n(&parent->shield, __ATOMIC_RELAXED) : 0;
    __atomic_fetch_add(&parent->live, 1, __ATOMIC_RELAXED);
    SableTask *first = __atomic_load_n(&parent->children, __ATOMIC_RELAXED);
    do {
        task->next_sibling = first;
    } while (!__atomic_compare_exchange_n(&parent->children, &first, task, true, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED));

    // Canceled since it was asked: a cancellation marks the parent and then
    // goes through its children, and this is the other way about, so one of
    // the two marks the child.
    if (__atomic_load_n(&parent->canceled, __ATOMIC_SEQ_CST)) {
        __atomic_store_n(&task->canceled, true, __ATOMIC_SEQ_CST);
    }

    // A thread that is no task's spawns the main task's children, as it may
    // itself at the time: counted roughly.
    int32_t count = __atomic_add_fetch(&parent->child_count, 1, __ATOMIC_RELAXED);
    int32_t limit = __atomic_load_n(&parent->sweep_at, __ATOMIC_RELAXED);
    if (count >= (limit > SWEEP_LEAST ? limit : SWEEP_LEAST)) {
        sweep_children(parent);
    }
}

// The children finished, but for the first, where others are pushed, taken
// out of the list, which lets them go.
static void sweep_children(SableTask *task) {
    SableTask *gone = NULL;
    int32_t left = 1;
    spin_lock(&hot.tree_lock);
    SableTask *at = __atomic_load_n(&task->children, __ATOMIC_ACQUIRE);
    for (SableTask *next = at != NULL ? at->next_sibling : NULL; next != NULL; next = at->next_sibling) {
        if (__atomic_load_n(&next->done, __ATOMIC_ACQUIRE)) {
            at->next_sibling = next->next_sibling;
            next->next_sibling = gone;
            gone = next;
        } else {
            at = next;
            left++;
        }
    }

    __atomic_store_n(&task->child_count, left, __ATOMIC_RELAXED);
    __atomic_store_n(&task->sweep_at, left < INT32_MAX / 2 ? left * 2 : INT32_MAX, __ATOMIC_RELAXED);
    spin_unlock(&hot.tree_lock);
    while (gone != NULL) {
        SableTask *next = gone->next_sibling;
        task_release(gone);
        gone = next;
    }
}

// Every child let go of: the task has finished, or is dropped, and so have
// they, or will be.
static void leave_children(SableTask *task) {
    spin_lock(&hot.tree_lock);
    SableTask *child = __atomic_exchange_n(&task->children, NULL, __ATOMIC_ACQ_REL);
    spin_unlock(&hot.tree_lock);
    while (child != NULL) {
        SableTask *next = child->next_sibling;
        task_release(child);
        child = next;
    }
}

// Among its group's finished children, the last. Under the group's lock.
static void group_done(SableGroup *group, SableTask *task) {
    task->next_done = NULL;
    if (group->done_tail != NULL) {
        group->done_tail->next_done = task;
    } else {
        __atomic_store_n(&group->done_head, task, __ATOMIC_RELEASE);
    }

    group->done_tail = task;
}

// Whether a child has finished, or none is running: either stays so until
// the task that asks takes a child, or adds one.
static bool group_ready(const SableGroup *group) {
    return __atomic_load_n(&group->running, __ATOMIC_ACQUIRE) == 0 || __atomic_load_n(&group->done_head, __ATOMIC_ACQUIRE) != NULL;
}

// Finished, its children too: whoever waits for it may go on, its group
// hears of it, and a parent waiting only for it finishes as well.
static void complete(SableTask *task) {
    for (bool by_child = false; task != NULL; by_child = true) {
        // Before the last of the lists: a child still in one may be swept
        // out of it as soon as it is done.
        if (__atomic_load_n(&task->children, __ATOMIC_RELAXED) != NULL) {
            leave_children(task);
        }

        // Given back now: its parent's list may hold the task for longer.
        slab_destroy(&task->frames);
        leave_locals(task);
        if (task->local != NULL) {
            local_leave(task);
        }

        __atomic_store_n(&task->done, true, __ATOMIC_SEQ_CST);
        SableTask *waiters = __atomic_exchange_n(&task->waiters, WAITERS_DONE, __ATOMIC_ACQ_REL);
        if (waiters != NULL || task->held_actor) {
            // Whoever looks at it, having come from a waiter or an actor, is done.
            spin_lock(&hot.tree_lock);
            // The first to wait goes on first: the list turned round.
            SableTask *first = NULL;
            while (waiters != NULL) {
                SableTask *before = waiters->next_waiter;
                waiters->waiting_on = NULL;
                waiters->next_waiter = first;
                first = waiters;
                waiters = before;
            }

            spin_unlock(&hot.tree_lock);
            while (first != NULL) {
                SableTask *after = first->next_waiter;
                schedule(first);
                first = after;
            }
        }

        // 'done' is set before this looks, and a waiter looks at it after it
        // has made the list: one of the two sees the other.
        SableWaitList *finish_list = __atomic_load_n(&task->finish_list, __ATOMIC_SEQ_CST);
        if (finish_list != NULL) {
            sable_waitlist_wake(finish_list);
        }

        SableGroup *group = __atomic_exchange_n(&task->group, GROUP_DONE, __ATOMIC_ACQ_REL);
        if (group != NULL) {
            // Once it has let go of the lock the group may be freed.
            spin_lock(&group->lock);
            group_done(group, task);
            __atomic_fetch_sub(&group->running, 1, __ATOMIC_RELEASE);
            SableTask *waiter = group->waiter;
            group->waiter = NULL;
            spin_unlock(&group->lock);
            if (waiter != NULL) {
                schedule(waiter);
            }
        }

        if (task->local != NULL) {
            local_finished(task, by_child);
        }

        // Followed no more: from here on the parent may be freed.
        SableTask *parent = task->parent;
        __atomic_store_n(&task->parent, NULL, __ATOMIC_RELAXED);
        task_release(task);
        task = parent != NULL && __atomic_sub_fetch(&parent->live, 1, __ATOMIC_ACQ_REL) == 0 ? parent : NULL;
    }
}

// The tasks above the one a walk down a tree of them is at, each with the
// children it has still to go to: in memory of its own past the first few, as
// tasks that wait for their children may be nested deeper than a stack is.
typedef struct WalkedTask {
    SableTask *task, *first, *next;
    bool shielded;
} WalkedTask;

typedef struct TaskWalk {
    int64_t depth, capacity; // those in 'more', from where 'few' ends
    WalkedTask *more;
    WalkedTask few[16];
} TaskWalk;

static WalkedTask *walk_top(TaskWalk *walk) {
    const int64_t few = sizeof walk->few / sizeof walk->few[0];
    return walk->depth <= few ? &walk->few[walk->depth - 1] : &walk->more[walk->depth - 1 - few];
}

// A place for the next task down.
static WalkedTask *walk_down(TaskWalk *walk) {
    const int64_t few = sizeof walk->few / sizeof walk->few[0];
    walk->depth++;
    if (walk->depth - few > walk->capacity) {
        walk->capacity = walk->capacity == 0 ? 64 : walk->capacity * 2;
        walk->more = realloc(walk->more, (size_t)walk->capacity * sizeof(WalkedTask));
        if (walk->more == NULL) {
            sable_trap("out of memory");
        }
    }

    return walk_top(walk);
}

// The list of children from here, the other way about. Under tree_lock, where
// all go through it; a child pushed meanwhile is before the first, which it
// names, and is not in it.
static SableTask *siblings_reversed(SableTask *at) {
    SableTask *before = NULL;
    while (at != NULL) {
        SableTask *next = at->next_sibling;
        at->next_sibling = before;
        before = at;
        at = next;
    }

    return before;
}

// The task's children raised, or those of one group (NULL: of any): the one
// spawned first before the others, as they go to the back of a queue in turn,
// and the list has the last first. Nothing comes to the same list again
// meanwhile: the task has the priority itself. Under tree_lock.
static void escalate_children(SableTask *task, const SableGroup *group, int64_t priority) {
    SableTask *last = __atomic_load_n(&task->children, __ATOMIC_ACQUIRE);
    if (last == NULL) {
        return;
    }

    SableTask *first = siblings_reversed(last);
    for (SableTask *child = first; child != NULL; child = child->next_sibling) {
        if (group == NULL || __atomic_load_n(&child->group, __ATOMIC_ACQUIRE) == group) {
            escalate(child, priority);
        }
    }

    siblings_reversed(first);
}

// Raised to at least this priority, if it had a lower one: whether it had.
// One queued already moves to its new band now.
static bool raise_priority(SableTask *task, int64_t priority) {
    if (task == NULL || __atomic_load_n(&task->done, __ATOMIC_ACQUIRE) || __atomic_load_n(&task->priority, __ATOMIC_RELAXED) >= priority) {
        return false;
    }

    bool higher_band = band_of(priority) < band_of(task->priority);
    __atomic_store_n(&task->priority, priority, __ATOMIC_SEQ_CST);
    if (higher_band) {
        requeue(task);
    }

    return true;
}

// What a task raised waits for, which is raised next: a task, or the holder
// of an actor.
static SableTask *raised_next(SableTask *task, int64_t priority) {
    SableTask *holder = executor_escalated(task);
    if (holder != NULL && __atomic_load_n(&holder->priority, __ATOMIC_RELAXED) < priority) {
        actor_escalations++;
    }

    return holder != NULL ? holder : task_awaited(task);
}

// Raised to at least this priority, with its children and then what it waits
// for: a higher-priority task waits for it. One that waits for an actor moves
// to its new band as that is let go of next. Under tree_lock.
static void escalate(SableTask *task, int64_t priority) {
    TaskWalk walk;
    walk.depth = walk.capacity = 0;
    walk.more = NULL;
    for (;;) {
        while (raise_priority(task, priority)) {
            SableTask *last = __atomic_load_n(&task->children, __ATOMIC_ACQUIRE);
            if (last != NULL) {
                // As escalate_children goes through them.
                SableTask *first = siblings_reversed(last);
                *walk_down(&walk) = (WalkedTask){ .task = task, .first = first, .next = first };
                break;
            }

            task = raised_next(task, priority);
        }

        if (walk.depth == 0) {
            break;
        }

        WalkedTask *above = walk_top(&walk);
        task = above->next;
        if (task != NULL) {
            above->next = task->next_sibling;
            continue;
        }

        siblings_reversed(above->first);
        task = raised_next(above->task, priority);
        walk.depth--;
    }

    if (walk.more != NULL) {
        free(walk.more);
    }
}

// Whether the entry point has returned: what still runs are the tasks and the
// threads it left.
static bool main_returned;

// The task has suspended: it is put where it will be woken, now that no
// frame of it runs, and the actor it held is let go — after, so that a wait
// list it parks in under the actor misses nothing.
static void after_suspend(SableTask *task) {
    int32_t pending = task->pending;
    __atomic_store_n(&task->suspended, pending, __ATOMIC_RELEASE);
    void *on = task->pending_on;
    void *release = task->held;
    task->pending = PENDING_NONE;
    task->held = NULL;

    switch (pending) {
        case PENDING_WAIT: {
            SableTask *target = on;
            spin_lock(&hot.tree_lock);
            SableTask *waiters = __atomic_load_n(&target->waiters, __ATOMIC_ACQUIRE);
            bool waits = waiters != WAITERS_DONE;
            if (waits) {
                // Before it is among them: from then it has the lock to take
                // before this goes on, and is not freed while it is escalated.
                int64_t priority = __atomic_load_n(&task->priority, __ATOMIC_RELAXED);
                task->waiting_on = target;
                do {
                    task->next_waiter = waiters;
                } while (!__atomic_compare_exchange_n(&target->waiters, &waiters, task, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)
                         && waiters != WAITERS_DONE);
                waits = waiters != WAITERS_DONE;
                if (waits) {
                    escalate(target, priority);
                } else {
                    task->waiting_on = NULL;
                }
            }

            spin_unlock(&hot.tree_lock);
            if (!waits) {
                schedule(task);
            }

            break;
        }

        case PENDING_GROUP: {
            SableGroup *group = on;
            spin_lock(&group->lock);
            bool ready = group_ready(group);
            if (!ready) {
                group->waiter = task;
            }

            spin_unlock(&group->lock);
            if (ready) {
                schedule(task);
            }

            break;
        }

        case PENDING_SLEEP: {
            spin_lock(&timers.lock);
            if (task->background_sleep && timers.ended) {
                __atomic_store_n(&task->canceled, true, __ATOMIC_SEQ_CST);
            }

            // Main returned before it slept, which is to end the sleep early
            // (sleepers_stop), once.
            bool ending = task->background_sleep == 1 && __atomic_load_n(&main_returned, __ATOMIC_ACQUIRE);
            if (ending) {
                task->background_sleep = 2;
            }

            bool canceled = ending || __atomic_load_n(&task->canceled, __ATOMIC_ACQUIRE) || (__atomic_load_n(&task->timed, __ATOMIC_RELAXED) && __atomic_load_n(&task->timed_woken, __ATOMIC_RELAXED));
            bool earlier = !canceled && sleepers_add(task);
            spin_unlock(&timers.lock);
            if (canceled) {
                schedule(task);
            } else if (earlier) {
                sleep_sooner();
            }

            break;
        }

        case PENDING_PARK: {
            SableWaitList *list = on;
            if (list == NULL) {
                // Until no other task can go on: woken as this one, and
                // every other, stops being active.
                spin_lock(&settle.lock);
                task->next_waiter = NULL;
                if (settle.tail != NULL) {
                    settle.tail->next_waiter = task;
                } else {
                    settle.head = task;
                }

                settle.tail = task;
                __atomic_fetch_add(&settle.settling, 1, __ATOMIC_SEQ_CST);
                spin_unlock(&settle.lock);
                break;
            }

            // Read before it can go on, as it may then at once, on another
            // thread, and park again.
            int64_t ticket = task->park_ticket;
            bool cancellable = task->park_cancellable;
            spin_lock(&list->lock);
            if (ticket == PARK_GRANT && list->grants > 0) {
                list->grants--;
                task->granted = true;
                spin_unlock(&list->lock);
                schedule(task);
                break;
            }

            task->next_waiter = NULL;
            task->previous_waiter = list->tail;
            if (cancellable) {
                __atomic_store_n(&task->parked_in, list, __ATOMIC_SEQ_CST);
            }

            if (list->tail != NULL) {
                list->tail->next_waiter = task;
            } else {
                __atomic_store_n(&list->head, task, __ATOMIC_SEQ_CST);
            }

            list->tail = task;
            // In the list before it looks: woken since its ticket, or
            // canceled, it goes on at once — the wake or the cancellation
            // may not have seen it there.
            bool goes_on = (ticket >= 0 && __atomic_load_n(&list->ticket, __ATOMIC_SEQ_CST) != ticket)
                           || (cancellable && __atomic_load_n(&task->canceled, __ATOMIC_SEQ_CST));
            if (goes_on) {
                waitlist_remove(list, task);
                __atomic_store_n(&task->parked_in, NULL, __ATOMIC_RELAXED);
            }

            spin_unlock(&list->lock);
            if (goes_on) {
                schedule(task);
            }

            break;
        }

        case PENDING_YIELD:
            // Behind its worker's own tasks is behind all that wait for this
            // worker, when none is injected.
            schedule_at(task, task->local != NULL || current_worker == NULL || __atomic_load_n(&hot.injected, __ATOMIC_RELAXED) > 0, false);
            break;

        case PENDING_IO:
            io_wait_after_suspend(task, on);
            break;

        case PENDING_BLOCKING:
            blocking_submit(task);
            break;

        default:
            // A hop: queued again, to take its actor as it runs. The one it
            // leaves is let go first: what the task holds keeps it there,
            // until another thread runs the task.
            if (release != NULL) {
                executor_release(release);
                release = NULL;
            }

            schedule(task);
            break;
    }

    if (release != NULL) {
        executor_release(release);
    }
}

// Whether this is a process a session's entries run in, and a task resumed
// there: false where it trapped (session.c).
static bool session_serving;
static bool session_resume(SableTask *task, bool *finished);

// Makes the task's root frame, which says what runs it and what destroys it
// where its spawner did not (sable_task_spawn).
static void task_begin(SableTask *task) {
    task->frame = task->start(task->context);
    if (task->resume == NULL) {
        void *const *head = (void *const *)((char *)task->frame + sizeof(SableObject));
        memcpy(&task->resume, head, sizeof task->resume);
        memcpy(&task->drop, head + 1, sizeof task->drop);
    }
}

// Resumes a task until it finishes or waits: its root frame made the first time.
static void step(SableTask *task) {
    // One dropped as the program ends (drain) is not begun again, nor
    // resumed, by a wake that comes as another is dropped (#347).
    if (__atomic_load_n(&task->done, __ATOMIC_ACQUIRE)) {
        return;
    }

    SableTask *previous = current_task;
    switch_to(task);
    // A trap in the task goes back no further than a place set in it
    // (Task.catchingPanic): past here is the executor's.
    panic_barrier_enter();
    if (task->frame == NULL) {
        task_begin(task);
    }

    // The task's accesses in progress are the thread's while it runs; with
    // none on either side, as nearly always, there are none to swap.
    // Run by its LocalExecutor it is run in the middle of other code, as a
    // closure it calls would be, whose accesses stay in progress.
    bool within = task->local != NULL && task->local->here;
    int64_t around = sable_access_state.count;
    bool apart = !within && (around > 0 || task->accesses.count > 0);
    if (within) {
        accesses_join(&task->accesses);
    } else if (apart) {
        accesses_swap(&task->accesses);
    }

    __atomic_store_n(&task->suspended, PENDING_NONE, __ATOMIC_RELEASE);
    bool finished = false;
    if (__builtin_expect(!session_serving, 1)) {
        finished = task->resume(task->frame);
    } else if (!session_resume(task, &finished)) {
        // It trapped, which ends its entry and not the process: it never
        // finishes, and holds its actor no longer.
        panic_barrier_leave();
        if (within) {
            accesses_part(&task->accesses, around);
        } else if (apart || sable_access_state.count > 0) {
            accesses_swap(&task->accesses);
        }

        switch_to(previous);
        void *held = task->held;
        task->held = NULL;
        if (held != NULL) {
            executor_release(held);
        }

        return;
    }

    panic_barrier_leave();
    if (within) {
        accesses_part(&task->accesses, around);
    } else if (apart || sable_access_state.count > 0) {
        accesses_swap(&task->accesses);
    }

    if (finished) {
        // Its body is done, and its frames go; it is done once its children are.
        slab_pop(&task->frames, task->frame);
        task->frame = NULL;
    }

    switch_to(previous);
    if (!finished) {
        after_suspend(task);
        return;
    }

    void *release = task->held;
    task->held = NULL;
    if (release != NULL) {
        executor_release(release);
    }

    if (__atomic_sub_fetch(&task->live, 1, __ATOMIC_ACQ_REL) == 0) {
        complete(task);
    }
}

// A task taken from a queue: on its actor, if it has one, then resumed —
// or, if another holds the actor, left in its inbox to be handed it.
static void run_task(SableTask *task) {
    if (task->local != NULL) {
        task->local->here = false;
    }

    if (task->actor != NULL && task->actor != MAIN_ACTOR && task->held != task->actor) {
        if (!executor_take_or_wait(executor_of(task->actor), task)) {
            return;
        }

        task->held = task->actor;
    }

    step(task);
}

// ---- Workers -----------------------------------------------------------------

// How long a worker that watches sleeps before it looks.
static const int64_t WATCH = 100000;

// Parks until there may be work: a task queued, or, for the one that keeps
// the time, the earliest sleeper due; or, watching, for a moment.
// On the idle list first, then a last look at the queues: a task queued
// after that finds the worker there and notifies it. Whether it was taken
// off the list to look for work: it is searching. It is not active
// meanwhile, and is when this returns.
static bool park(Worker *self, bool watches) {
    // One parked worker waits in the reactor instead, for sockets and timers.
    if (!watches && poll_reactor(true, NULL, false)) {
        return false;
    }

    mutex_lock(&self->lock);
    self->notified = false;
    spin_lock(&hot.idle_lock);
    self->next_idle = hot.idle_head;
    hot.idle_head = self;
    self->idle = true;
    __atomic_fetch_add(&hot.parked, 1, __ATOMIC_SEQ_CST);
    bool keeps_time = !watches && hot.timekeeper == NULL;
    if (keeps_time) {
        __atomic_store_n(&hot.timekeeper, self, __ATOMIC_SEQ_CST);
    }

    spin_unlock(&hot.idle_lock);

    if (!must_look()) {
        int64_t until = watches ? sable_time_monotonic() + WATCH : INT64_MAX;
        if (keeps_time) {
            // Read once it is the timekeeper: an earlier one since notifies it.
            until = __atomic_load_n(&timers.earliest, __ATOMIC_SEQ_CST);
        }

        while (!self->notified) {
            condition_wait(&self->condition, &self->lock, until == INT64_MAX ? -1 : until);
            if (until != INT64_MAX && sable_time_monotonic() >= until) {
                break;
            }
        }
    }

    active_begin();

    // Off the idle list, unless a waker took it off.
    spin_lock(&hot.idle_lock);
    bool woken = !self->idle;
    if (!woken) {
        Worker **at = &hot.idle_head;
        while (*at != self) {
            at = &(*at)->next_idle;
        }

        *at = self->next_idle;
        self->idle = false;
        __atomic_fetch_sub(&hot.parked, 1, __ATOMIC_SEQ_CST);
    }

    if (keeps_time) {
        __atomic_store_n(&hot.timekeeper, NULL, __ATOMIC_SEQ_CST);
    }

    spin_unlock(&hot.idle_lock);
    mutex_unlock(&self->lock);
    return woken;
}

// Work for a worker that found none at first: looked for while it spins,
// work often coming right after — by one worker at a time, as more only
// contend for what is queued — and then once more, patiently, if it watched
// or none does. It is counted in 'searching'.
static SableTask *search(Worker *self, bool watched) {
    if (__atomic_load_n(&hot.searching, __ATOMIC_RELAXED) <= 1) {
        for (int turn = 0; turn < SPIN_TURNS; turn++) {
            spin_turn();
            SableTask *task = find_work(self, false);
            if (task != NULL || loops_open()) {
                return task;
            }
        }

        thread_yield();
    }

    return find_work(self, watched || __atomic_load_n(&hot.watched, __ATOMIC_SEQ_CST) == 0);
}

static bool loop_help(void); // parallel.c

static void worker_main(void *argument) {
    Worker *self = argument;
    current_worker = self;
    char name[32];
    snprintf(name, sizeof name, "sable-worker-%d", self->index);
    thread_set_name(name);
    active_begin();
    bool searches = false; // counted in 'searching'
    bool watches = false;  // it is the one 'watched' says
    int32_t placed = 0;    // the pool's placement it has taken (topology.c)
    for (;;) {
        placed = placement_follow(placed);
        // A quick worker asks the time only now and then (note_task).
        if (!self->quick || (self->ran & (QUICK_TASKS - 1)) == 0) {
            wake_sleepers();
        }

        SableTask *task = find_work(self, false);
        if (task == NULL) {
            if (!searches) {
                searches = true;
                __atomic_fetch_add(&hot.searching, 1, __ATOMIC_SEQ_CST);
            }

            task = search(self, watches);
            watches = false;
        }

        bool searched = searches;
        if (searches) {
            searches = false;
            __atomic_fetch_sub(&hot.searching, 1, __ATOMIC_SEQ_CST);
        }

        if (task == NULL && loops_open()) {
            // A parallel loop is open: helped with until it has no more to do.
            note_none(self);
            leave_time();
            if (loop_help()) {
                continue;
            }
        }

        if (task == NULL) {
            note_none(self);
            // It may have lost one of its own to another, and have more.
            if (own_queued(self) > 0) {
                continue;
            }

            active_done();
            // While tasks run, one worker watches; while none does, all park.
            // Not one that must be told first of a socket.
            int32_t unwatched = 0;
            watches = workers_running() > 1 && !none_active(__atomic_load_n(&hot.active, __ATOMIC_SEQ_CST))
                      && (__atomic_load_n(&hot.polling, __ATOMIC_SEQ_CST) != POLLING_NONE
                          || (__atomic_load_n(&waits.io_waiting, __ATOMIC_SEQ_CST) == 0 && __atomic_load_n(&waits.background_waiting, __ATOMIC_SEQ_CST) == 0))
                      && __atomic_compare_exchange_n(&hot.watched, &unwatched, 1, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED);
            if (!watches) {
                // What it freed goes back to the slabs, and from there to the system.
                cache_flush(current_thread());
            }

            thread_rests(true);
            searches = park(self, watches);
            thread_rests(false);
            self->since = sable_time_monotonic();
            if (watches) {
                count_executor(&worker_watches);
                // Then it looks: a task queued and left to it is seen.
                __atomic_store_n(&hot.watched, 0, __ATOMIC_SEQ_CST);
            }

            continue;
        }

        note_task(self);

        // More is queued: another worker to take it, if none is looking.
        // One that was looking asks of every queue, after it stopped: a task
        // queued while it looked woke no one.
        if ((searched ? any_queued() : own_queued(self) > 0 || queued_off_workers() > 0) && !left_to_others(self)) {
            wake_worker_fenced();
        }

        poll_in_passing(&self->polls);
        leave_time();
        run_task(task);
    }
}

// The pool, as the first task is spawned: SABLE_WORKERS threads, by
// default one per core, less those WorkerPool.configure reserved
// (placement_workers); 0, none — the main thread runs every task, as it
// always does where there are no threads (WASI).
static void pool_start(void) {
    int count = PLATFORM_THREADS ? workers_set() : 0;
    if (count < 0) {
        count = placement_workers(processor_count());
    }

    if (count > 0) {
        sable_threads_begin();
        workers = calloc((size_t)count, sizeof(Worker));
        if (workers == NULL) {
            sable_trap("out of memory");
        }

        for (int i = 0; i < count; i++) {
            workers[i].index = i;
            mutex_init(&workers[i].lock);
            condition_init(&workers[i].condition);
            for (int band = 0; band < BANDS; band++) {
                workers[i].queues[band].buffer = deque_buffer(64, NULL);
            }
        }

        for (int band = 0; band < BANDS; band++) {
            main_spawned.queues[band].buffer = deque_buffer(64, NULL);
        }
    }

    reactor_start();
    __atomic_store_n(&worker_count, count, __ATOMIC_SEQ_CST);
    // The main thread may wait as the one that runs every task, in the
    // reactor even: a worker's place from now on (main_loop).
    if (!on_main_thread) {
        wake_reactor();
        wake_main();
    }

    for (int i = 0; i < count; i++) {
        if (!thread_start(worker_main, &workers[i])) {
            trap_no_thread("cannot start the executor's threads");
        }
    }
}

// ---- Spawning and waiting ------------------------------------------------------

// The next task this thread spawns starts canceled: a canceled group's
// child, canceled before any thread can run it.
static _Thread_local bool spawn_canceled;

void sable_task_spawn_canceled(void) {
    spawn_canceled = true;
}

// How many were spawned before a task, for the order those left are dropped
// in: exact among a thread's, which takes some numbers at a time, so that
// threads that spawn need not each pass the count around.
static int64_t task_serial(void) {
    enum { SERIALS = 32 };
    static _Thread_local int64_t next, end;
    if (next == end) {
        next = __atomic_fetch_add(&hot.next_serial, SERIALS, __ATOMIC_RELAXED);
        end = next + SERIALS;
    }

    return next++;
}

static void pool_start_once(void) {
    if (__builtin_expect(__atomic_load_n(&worker_count, __ATOMIC_ACQUIRE) < 0, 0)) {
        static SpinLock starting;
        spin_lock(&starting);
        if (workers_running() < 0) {
            pool_start();
        }

        spin_unlock(&starting);
    }
}

// A new task, queued: 'start(context)' makes its root frame when it first
// runs, 'resume' runs it, and 'drop' destroys it should it never finish: both
// NULL from compiled code, whose frames say theirs (task_begin). A
// child of the running task unless detached; its priority its parent's (or
// medium, detached) unless given, 0 or more. It runs on no actor, as
// Swift's child tasks do, whatever its parent's. The program holds the handle until it releases
// it. The context — the Task object, with the body in it — is shared: the
// spawner and the task both hold it.
static SableTask *task_make(void *(*start)(void *), bool (*resume)(void *), void (*drop)(void *), void *context, int64_t priority, SableTask *parent);

void *sable_task_spawn(void *(*start)(void *), bool (*resume)(void *), void (*drop)(void *), void *context,
    int64_t priority, bool detached) {
    pool_start_once();
    if (spawn_local != NULL) {
        return local_spawn(start, resume, drop, context);
    }

    sable_share(context);
    SableTask *task = task_make(start, resume, drop, context, priority, detached ? NULL : current_task);
    schedule(task);
    return task;
}

// The task made, and not queued: a child of 'parent', if one is given.
static SableTask *task_make(void *(*start)(void *), bool (*resume)(void *), void (*drop)(void *), void *context, int64_t priority, SableTask *parent) {
    SableTask *task = task_alloc();
    if (task == NULL) {
        sable_trap("out of memory");
    }

    memset(task, 0, offsetof(SableTask, first_frames));
    task->start = start;
    task->resume = resume;
    task->drop = drop;
    task->context = context;
    task->sleeper = -1;
    task->inject_band = -1;
    slab_init(&task->frames, task->first_frames, sizeof task->first_frames);

    task->base_priority = priority >= 0 ? priority : parent != NULL ? parent->base_priority : PRIORITY_MEDIUM;
    task->priority = task->base_priority;
    task->canceled = spawn_canceled;
    spawn_canceled = false;
    task->live = 1; // its body
    task->references = parent != NULL ? 3 : 2; // the program's, the executor's, and its parent's list's
    task->entry = current_task != NULL ? __atomic_load_n(&current_task->entry, __ATOMIC_RELAXED) : 0;
    task->serial = task_serial();
    thread_count(&current_thread()->tasks_spawned, 1);
    task->alive_list = (uint8_t)(current_thread()->index % ALIVE_LISTS);
    AliveList *list = &alive_lists[task->alive_list];
    spin_lock(&list->lock);
    task->next_alive = list->head;
    if (list->head != NULL) {
        list->head->previous_alive = task;
    }

    list->head = task;
    spin_unlock(&list->lock);
    if (sable_counting) {
        int64_t count = __atomic_add_fetch(&tasks_alive, 1, __ATOMIC_RELAXED);
        int64_t most = __atomic_load_n(&tasks_most, __ATOMIC_RELAXED);
        while (count > most && !__atomic_compare_exchange_n(&tasks_most, &most, count, true, __ATOMIC_RELAXED, __ATOMIC_RELAXED)) {
        }
    }

    if (parent != NULL) {
        task->parent = parent;
        if (__builtin_expect(parent->locals != NULL, 0)) {
            __atomic_fetch_add(&parent->locals->references, 1, __ATOMIC_RELAXED);
            task->locals = parent->locals;
        }

        join_parent(task, parent);
    }

    return task;
}

// 'await task.value': whether the running task must wait for it — if so,
// it is among the task's waiters once it has suspended, and queued once
// the task has finished.
bool sable_task_wait(void *handle) {
    SableTask *task = handle;
    if (__atomic_load_n(&task->done, __ATOMIC_ACQUIRE)) {
        return false;
    }

    current_task->pending = PENDING_WAIT;
    current_task->pending_on = task;
    return true;
}

// 'await Task.yield()': whether the running task must let others run — if
// so, it is queued behind every task queued now. With none queued, it goes
// on, unless another waits for the actor it is on, which it has to let go:
// having looked, as its worker does between tasks, whether a sleeper is due
// or, now and then, a socket ready.
bool sable_task_yield(void) {
    // Each looked up once: a loop may do nothing else.
    SableTask *task = current_task;
    Worker *self = current_worker;

    // Until its executor runs what is ready the next time, whatever else is.
    if (task->local != NULL && local_bound(task)) {
        task->pending = PENDING_YIELD;
        return true;
    }

    // A worker with a task of its own to run next sees to the sleepers then.
    if (self == NULL || own_queued(self) == 0) {
        wake_sleepers();
        poll_in_passing(self != NULL ? &self->polls : &polls_off_workers);
        if (!any_queued() && !(on_main_thread && __atomic_load_n(&hot.main_head, __ATOMIC_SEQ_CST) != NULL)
            && !(task->held != NULL && executor_wanted(task->held))) {
            return false;
        }
    }

    task->pending = PENDING_YIELD;
    return true;
}

// 'await Task.sleep(nanoseconds:)': off the run queue for at least this
// long, while the other tasks run. A canceled task does not sleep. Under
// 0, for as long above it, or until a child says it has finished what it is
// waited for (sable_task_timed_end).
bool sable_task_sleep(int64_t nanoseconds) {
    __atomic_store_n(&current_task->timed, nanoseconds < 0, __ATOMIC_RELAXED);
    if (nanoseconds < 0) {
        nanoseconds = nanoseconds == INT64_MIN ? INT64_MAX : -nanoseconds;
    }

    bool canceled = __atomic_load_n(&current_task->canceled, __ATOMIC_ACQUIRE);
    if (canceled && current_task->local != NULL && local_bound(current_task)) {
        // There a yield is until the next time: it ends now.
        return false;
    }

    if (nanoseconds <= 0 || canceled) {
        return sable_task_yield();
    }

    // One that has been raised, and waits for a child given so long
    // (Task.limited), which it made last and with the priority it was given:
    // the child is raised as well.
    int64_t priority = __atomic_load_n(&current_task->priority, __ATOMIC_RELAXED);
    if (__builtin_expect(priority > current_task->base_priority && __atomic_load_n(&current_task->timed, __ATOMIC_RELAXED), 0)) {
        spin_lock(&hot.tree_lock);
        escalate(__atomic_load_n(&current_task->children, __ATOMIC_ACQUIRE), priority);
        spin_unlock(&hot.tree_lock);
    }

    // A sleep past the clock's end is one that only a cancellation ends.
    if (__builtin_add_overflow(sable_time_monotonic(), nanoseconds, &current_task->deadline)) {
        current_task->deadline = INT64_MAX;
    }

    current_task->pending = PENDING_SLEEP;
    return true;
}

int64_t sable_tasks_ending(void) {
    return __atomic_load_n(&main_returned, __ATOMIC_ACQUIRE);
}

// Whether the running task's sleeps are in the background from now on; and
// whether they were. Such a sleep keeps no program going: it ends early as
// main returns, and once nothing else is left to happen, the task then
// canceled (sleepers_stop).
int64_t sable_task_background_sleep(int64_t background) {
    int64_t before = current_task->background_sleep;
    current_task->background_sleep = background == 0 ? 0 : (sable_tasks_ending() ? 2 : 1);
    return before;
}

// A wait for a child with a limit (withTimeout): the task says it begins,
// and spawns the child; it sleeps, 'timed'; the child, as it ends, says so,
// which ends the sleep, or keeps it from beginning; and the task asks whether
// it did. The task has no other such child at the time.
void sable_task_timed_begin(void) {
    __atomic_store_n(&current_task->timed_woken, false, __ATOMIC_RELAXED);
}

bool sable_task_timed_woken(void) {
    return __atomic_load_n(&current_task->timed_woken, __ATOMIC_ACQUIRE);
}

void sable_task_timed_end(void) {
    // Not finished while its child has not.
    SableTask *parent = current_task->parent;
    if (parent == NULL) {
        return;
    }

    spin_lock(&timers.lock);
    __atomic_store_n(&parent->timed_woken, true, __ATOMIC_RELEASE);
    bool wakes = __atomic_load_n(&parent->timed, __ATOMIC_RELAXED) && parent->sleeper >= 0;
    if (wakes) {
        // Active before it stops sleeping, as the sleepers due are.
        hold_active();
        sleepers_remove(parent);
    }

    spin_unlock(&timers.lock);
    if (wakes) {
        schedule_held(parent);
    }
}

// A call into an actor ('actor' its executor), onto the main actor
// (MAIN_ACTOR), or back out to run anywhere (NULL): whether the running
// task must suspend to get there. It does not when it is there already,
// when the actor is free — taken now — or when leaving for anywhere from
// a worker. The actor it held is let go as it leaves it.
bool sable_actor_hop(void *actor) {
    SableTask *task = current_task;
    if (task->actor == actor) {
        return false;
    }

    void *previous = task->held;
    // An escalation may ask meanwhile whether it is the main thread's.
    __atomic_store_n(&task->actor, actor, __ATOMIC_RELAXED);
    bool here = false;
    if (task->local != NULL) {
        task->local->lent = task->local->here && actor != NULL && local_lent(task, actor);
    }

    if (task->local != NULL && (actor == NULL || task->local->lent)) {
        // Back to its LocalExecutor; or onto the actor of the code that runs it there.
        here = task->local->here;
    } else if (actor == NULL) {
        // Off the main thread, unless no other thread runs tasks.
        here = !on_main_thread || workers_running() <= 0 || task == &main_task;
    } else if (actor == MAIN_ACTOR) {
        here = on_main_thread;
    } else if (executor_try_take(executor_of(actor), task)) {
        task->held = actor;
        here = true;
    }

    if (!here) {
        // Let go of once it has suspended.
        task->pending = PENDING_HOP;
        return true;
    }

    if (previous != NULL) {
        if (task->held == previous) {
            task->held = NULL;
        }

        executor_release(previous);
    }

    return false;
}

// Where the running task runs: an actor's executor, MAIN_ACTOR, or NULL —
// what a call into an actor hops back to.
void *sable_actor_current(void) {
    return current_task->actor;
}

// Whether the running code is on an actor ('actor' as in sable_actor_hop),
// so that it may read what is that actor's alone (#2190): its task holds it,
// or is lent it by the code that runs it in a LocalExecutor. Not so of a
// thread that runs no task, nor of a task's work in the blocking pool, which
// has let go of it.
bool sable_task_on_actor(void *actor) {
    const SableTask *task = current_task;
    if (task->actor != actor) {
        return false;
    }

    if (actor == MAIN_ACTOR) {
        return on_main_thread;
    }

    return task->held == actor || (task->local != NULL && task->local->here && task->local->lent);
}

// 'task.cancel()': marked; its handlers run, the latest first; woken now if
// it sleeps; and so on through its children, which have not finished.
// Under tree_lock: the handlers to run are collected, each context retained,
// and run once the lock is let go.
typedef struct HandlerList {
    SableHandler **items;
    int64_t count, capacity;
} HandlerList;

static void handler_release(SableHandler *handler) {
    if (__atomic_sub_fetch(&handler->references, 1, __ATOMIC_ACQ_REL) == 0) {
        sable_release(handler->context);
        free(handler);
    }
}

static void handler_ended(SableHandler *handler) {
    __atomic_store_n(&handler->state, HANDLER_RAN, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&handler->waited, __ATOMIC_SEQ_CST)) {
        mutex_lock(&handler_lock);
        condition_broadcast(&handler_ran);
        mutex_unlock(&handler_lock);
    }
}

// The handlers the thread was in, down to 'outer', left by a panic that was
// caught (traps.c's catch_trap): they run no more, and no one waits for them.
static void handlers_leave(SableHandler *outer) {
    while (handlers_running != outer) {
        SableHandler *handler = handlers_running;
        handlers_running = handler->outer;
        handler_ended(handler);
    }
}

// A handler a cancellation has taken, run if no other thread has begun to;
// else waited for, unless this thread is in it. The caller has a reference.
static void handler_finish(SableHandler *handler) {
    int32_t taken = HANDLER_TAKEN;
    SableThread *self = current_thread();
    if (__atomic_compare_exchange_n(&handler->state, &taken, HANDLER_RUNS, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) {
        __atomic_store_n(&handler->runner, self, __ATOMIC_SEQ_CST);
        handler->outer = handlers_running;
        handlers_running = handler;
        handler->run(handler->context);
        handlers_running = handler->outer;
        handler_ended(handler);
        return;
    }

    if (taken == HANDLER_RAN || __atomic_load_n(&handler->runner, __ATOMIC_SEQ_CST) == self) {
        return;
    }

    mutex_lock(&handler_lock);
    __atomic_store_n(&handler->waited, true, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(&handler->state, __ATOMIC_SEQ_CST) != HANDLER_RAN) {
        condition_wait(&handler_ran, &handler_lock, -1);
    }

    mutex_unlock(&handler_lock);
}

// One task canceled, of those below: whether it was not before. In a shield, which
// '*shielded_now' says, it is once it is out of it.
static bool cancel_one(SableTask *task, HandlerList *handlers, bool *shielded_now) {
    if (__atomic_load_n(&task->done, __ATOMIC_ACQUIRE) || __atomic_load_n(&task->canceled, __ATOMIC_RELAXED)
        || __atomic_load_n(&task->cancel_held, __ATOMIC_RELAXED)) {
        return false;
    }

    bool shielded = __atomic_load_n(&task->shields, __ATOMIC_RELAXED) > 0;
    __atomic_store_n(shielded ? &task->cancel_held : &task->canceled, true, __ATOMIC_SEQ_CST);
    for (SableHandler *handler = task->handlers; handler != NULL; handler = handler->next) {
        if (handler->shielded) {
            continue;
        }

        if (handlers->count == handlers->capacity) {
            handlers->capacity = handlers->capacity < 8 ? 8 : handlers->capacity * 2;
            handlers->items = realloc(handlers->items, (size_t)handlers->capacity * sizeof(SableHandler *));
            if (handlers->items == NULL) {
                sable_trap("out of memory");
            }
        }

        __atomic_fetch_add(&handler->references, 1, __ATOMIC_RELAXED);
        __atomic_store_n(&handler->state, HANDLER_TAKEN, __ATOMIC_SEQ_CST);
        handlers->items[handlers->count++] = handler;
    }

    if (!shielded) {
        spin_lock(&timers.lock);
        bool slept = task->sleeper >= 0;
        if (slept) {
            hold_active();
            sleepers_remove(task);
        }

        spin_unlock(&timers.lock);
        if (slept) {
            schedule_held(task);
        }

        io_cancel(task, true);
        if (unpark(task)) {
            schedule(task);
        }
    }

    *shielded_now = shielded;
    return true;
}

static void cancel(SableTask *task, HandlerList *handlers) {
    TaskWalk walk;
    walk.depth = walk.capacity = 0;
    walk.more = NULL;
    for (;;) {
        bool shielded;
        if (task != NULL && cancel_one(task, handlers, &shielded)) {
            *walk_down(&walk) = (WalkedTask){ .task = task, .next = __atomic_load_n(&task->children, __ATOMIC_SEQ_CST), .shielded = shielded };
        }

        if (walk.depth == 0) {
            break;
        }

        WalkedTask *above = walk_top(&walk);
        task = above->next;
        if (task == NULL) {
            walk.depth--;
            continue;
        }

        above->next = task->next_sibling;
        if (above->shielded && task->made_in == above->task->shield) {
            task = NULL; // made in the shield, which keeps it too
        }
    }

    if (walk.more != NULL) {
        free(walk.more);
    }
}

// The handlers a cancellation found, run now that tree_lock is let go: each
// has run as this returns, on this thread or its task's.
static void run_handlers(HandlerList *handlers) {
    for (int64_t i = 0; i < handlers->count; i++) {
        handler_finish(handlers->items[i]);
        handler_release(handlers->items[i]);
    }

    free(handlers->items);
}

// 'withTaskCancellationShield': until sable_task_shield_leave, the running
// task does not see that it is canceled, nor that it is meanwhile. It
// cannot be waiting, so nothing is woken here.
void sable_task_shield_enter(void) {
    SableTask *task = current_task;
    spin_lock(&hot.tree_lock);
    if (task->shields == 0) {
        __atomic_store_n(&task->shield, (uint16_t)(task->shield == UINT16_MAX ? 1 : task->shield + 1), __ATOMIC_RELAXED);
        // Held first: whoever asks by its handle sees one of the two.
        if (__atomic_load_n(&task->canceled, __ATOMIC_RELAXED)) {
            __atomic_store_n(&task->cancel_held, true, __ATOMIC_SEQ_CST);
            __atomic_store_n(&task->canceled, false, __ATOMIC_SEQ_CST);
        }
    }

    __atomic_store_n(&task->shields, task->shields + 1, __ATOMIC_RELAXED);
    spin_unlock(&hot.tree_lock);
}

// Out of the shield, the task is canceled again if it was, or has been
// since, and the children made in it with it.
void sable_task_shield_leave(void) {
    SableTask *task = current_task;
    HandlerList handlers = { 0 };
    spin_lock(&hot.tree_lock);
    __atomic_store_n(&task->shields, task->shields - 1, __ATOMIC_RELAXED);
    if (task->shields == 0 && __atomic_load_n(&task->cancel_held, __ATOMIC_RELAXED)) {
        __atomic_store_n(&task->canceled, true, __ATOMIC_SEQ_CST);
        __atomic_store_n(&task->cancel_held, false, __ATOMIC_SEQ_CST);
        for (SableTask *child = __atomic_load_n(&task->children, __ATOMIC_SEQ_CST); child != NULL; child = child->next_sibling) {
            cancel(child, &handlers);
        }
    }

    spin_unlock(&hot.tree_lock);
    run_handlers(&handlers);
}

void sable_task_cancel(void *handle) {
    if (handle == NULL) {
        return;
    }

    // Finished: there is nothing to cancel.
    if (__atomic_load_n(&((SableTask *)handle)->done, __ATOMIC_ACQUIRE)) {
        return;
    }

    HandlerList handlers = { 0 };
    spin_lock(&hot.tree_lock);
    cancel(handle, &handlers);
    spin_unlock(&hot.tree_lock);
    run_handlers(&handlers);
}

// A Task's 'isFinished' and 'isCanceled', by its handle, which the Task
// keeps alive (its reference, "the program's"): whether it has finished,
// children and all, and whether it was asked to stop, which a shield it is in
// does not hide. A handle of none has no task running for it.
bool sable_task_handle_finished(int64_t handle) {
    SableTask *task = (SableTask *)(intptr_t)handle;
    return task == NULL || __atomic_load_n(&task->done, __ATOMIC_ACQUIRE);
}

bool sable_task_handle_canceled(int64_t handle) {
    SableTask *task = (SableTask *)(intptr_t)handle;
    return task != NULL && asked_to_stop(task);
}

// 'Task.isCanceled': whether the running task has been canceled, as it
// sees it: not in a shield.
bool sable_task_is_canceled(void) {
    return __atomic_load_n(&current_task->canceled, __ATOMIC_ACQUIRE);
}

// 'Task.currentPriority': the running task's, as it was given.
int64_t sable_task_priority(void) {
    return current_task->base_priority;
}

// 'withTaskCancellationHandler': a handler for the running task, run as it
// is canceled — at once, if it already is — until it is removed. Another
// thread may run it: its context is shared.
void sable_task_handler_push(void (*run)(void *), void *context) {
    SableHandler *handler = malloc(sizeof(SableHandler));
    if (handler == NULL) {
        sable_trap("out of memory");
    }

    sable_share(context);
    *handler = (SableHandler){ .run = run, .context = context, .references = 1 };
    spin_lock(&hot.tree_lock);
    handler->shielded = current_task->shields > 0;
    handler->next = current_task->handlers;
    current_task->handlers = handler;
    bool canceled = __atomic_load_n(&current_task->canceled, __ATOMIC_RELAXED);
    spin_unlock(&hot.tree_lock);
    if (canceled) {
        run(context);
    }
}

// The latest handler removed, and the object it was given, which it held,
// released. One that a cancellation has taken has run as this returns, so
// that none runs after what it was installed for (#2005): if the thread that
// cancels has not come to it, it is run here.
void sable_task_handler_pop(void) {
    spin_lock(&hot.tree_lock);
    SableHandler *handler = current_task->handlers;
    current_task->handlers = handler->next;
    bool taken = __atomic_load_n(&handler->state, __ATOMIC_RELAXED) != HANDLER_WAITS;
    spin_unlock(&hot.tree_lock);
    if (taken) {
        handler_finish(handler);
    }

    handler_release(handler);
}

void sable_task_release(void *handle) {
    SableTask *task = handle;
    if (task == NULL) {
        return;
    }

    task_release(task);
}

// ---- Groups ------------------------------------------------------------------

void *sable_group_new(void) {
    SableGroup *group = calloc(1, sizeof(SableGroup));
    if (group == NULL) {
        sable_trap("out of memory");
    }

    group->raised = INT64_MIN;
    group->least = INT64_MAX;
    return group;
}

// A task just spawned, a child of the group's: it hears when it finishes.
void sable_group_add(void *group_handle, void *task_handle) {
    SableGroup *group = group_handle;
    SableTask *task = task_handle;
    // Counted first: the child may finish as soon as it is told.
    __atomic_fetch_add(&group->running, 1, __ATOMIC_RELAXED);
    SableGroup *none = NULL;
    if (!__atomic_compare_exchange_n(&task->group, &none, group, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        // Finished already, on another thread: as complete() would have. The
        // task that waits is this one, so none does.
        spin_lock(&group->lock);
        group_done(group, task);
        __atomic_fetch_sub(&group->running, 1, __ATOMIC_RELEASE);
        spin_unlock(&group->lock);
        return;
    }

    // One added to a group that has been waited for is raised as those then
    // were, so that a wait has all of them to look at only where the task
    // has a higher priority than at the one before. The handle keeps it.
    int64_t priority = __atomic_load_n(&task->priority, __ATOMIC_RELAXED);
    if (__builtin_expect(priority < group->raised, 0)) {
        spin_lock(&hot.tree_lock);
        escalate(task, group->raised);
        spin_unlock(&hot.tree_lock);
    } else if (priority < group->least) {
        group->least = priority;
    }
}

// The running task is to wait for the group's children, some of a lower
// priority than its own: they are raised to it, as a task awaited is.
static SABLE_SLOW void group_raise(SableGroup *group, int64_t priority) {
    spin_lock(&hot.tree_lock);
    escalate_children(current_task, group, priority);
    spin_unlock(&hot.tree_lock);
    group->raised = group->least = priority;
}

// 'await group.next()': whether the running task must wait for a child to
// finish — not if one has, or none is running.
bool sable_group_wait(void *group_handle) {
    SableGroup *group = group_handle;
    if (group_ready(group)) {
        return false;
    }

    // Raised as it waits already, its children are too (escalate).
    int64_t priority = __atomic_load_n(&current_task->priority, __ATOMIC_RELAXED);
    if (__builtin_expect(group->least < priority, 0)) {
        group_raise(group, priority);
    }

    current_task->pending = PENDING_GROUP;
    current_task->pending_on = group;
    return true;
}

// The child that finished first and has not been taken, or NULL.
void *sable_group_take(void *group_handle) {
    SableGroup *group = group_handle;
    if (__atomic_load_n(&group->done_head, __ATOMIC_ACQUIRE) == NULL) {
        return NULL;
    }

    spin_lock(&group->lock);
    SableTask *task = group->done_head;
    __atomic_store_n(&group->done_head, task->next_done, __ATOMIC_RELEASE);
    if (group->done_head == NULL) {
        group->done_tail = NULL;
    }

    spin_unlock(&group->lock);
    return task;
}

// Every child has finished; the lock, for the last of them to have let go of it.
void sable_group_free(void *group_handle) {
    SableGroup *group = group_handle;
    spin_lock(&group->lock);
    spin_unlock(&group->lock);
    free(group);
}

// ---- Wait lists ----------------------------------------------------------------

void *sable_waitlist_new(void) {
    SableWaitList *list = calloc(1, sizeof(SableWaitList));
    if (list == NULL) {
        sable_trap("out of memory");
    }

    return list;
}

void sable_waitlist_free(void *pointer) {
    SableWaitList *list = pointer;
    if (__atomic_fetch_sub(&list->kept, 1, __ATOMIC_ACQ_REL) > 0) {
        return;
    }

    // A cancellation may be at the list, under tree_lock; a waker, under its own.
    spin_lock(&hot.tree_lock);
    spin_lock(&list->lock);
    for (SableTask *task = list->head; task != NULL; task = task->next_waiter) {
        __atomic_store_n(&task->parked_in, NULL, __ATOMIC_RELAXED);
    }

    spin_unlock(&list->lock);
    spin_unlock(&hot.tree_lock);
    free(list);
}

// The running task parks in the list until it is woken: always a
// suspension. No list is Task.settle()'s: until no other task can go on.
bool sable_task_park(void *list) {
    current_task->pending = PENDING_PARK;
    current_task->pending_on = list;
    current_task->park_ticket = -1;
    current_task->park_cancellable = false;
    return true;
}

// How many times the list has been woken: taken before a look at what a
// task waits for, so that a wake between that look and the park is not
// missed (WaitList.parkCancellably(since:)). Read without a lock: the look
// that follows, under the state's own lock, is ordered after the read, and a
// wake after the look after it.
int64_t sable_waitlist_ticket(void *pointer) {
    SableWaitList *list = pointer;
    return __atomic_load_n(&list->ticket, __ATOMIC_ACQUIRE);
}

void sable_waitlist_grant(void *pointer);

// The list of the tasks that wait for 'target' until they are canceled, for
// the running task to park in, and its ticket: NULL if it has finished. What
// it waits for has its priority, as with 'await task.value'.
static SableWaitList *finish_list_of(SableTask *target, int64_t *ticket) {
    if (__atomic_load_n(&target->done, __ATOMIC_ACQUIRE)) {
        return NULL;
    }

    SableWaitList *list = __atomic_load_n(&target->finish_list, __ATOMIC_ACQUIRE);
    if (list == NULL) {
        SableWaitList *made = sable_waitlist_new();
        if (__atomic_compare_exchange_n(&target->finish_list, &list, made, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) {
            list = made;
        } else {
            sable_waitlist_free(made);
        }
    }

    // Taken before 'done' is looked at: a wake since is one it has missed.
    *ticket = __atomic_load_n(&list->ticket, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&target->done, __ATOMIC_SEQ_CST)) {
        return NULL;
    }

    int64_t priority = __atomic_load_n(&current_task->priority, __ATOMIC_RELAXED);
    if (__atomic_load_n(&target->priority, __ATOMIC_RELAXED) < priority) {
        spin_lock(&hot.tree_lock);
        escalate(target, priority);
        spin_unlock(&hot.tree_lock);
    }

    return list;
}

// The running task parks in the list until it is woken, or canceled —
// unless it is canceled already, or the list has been woken since the
// ticket (-1: no ticket). Decided as it suspends, once it is in the list
// (after_suspend): neither is missed. Under -1, the ticket is that much
// under -2, and a cancellation is nothing to it; the least are TICKET_GRANT
// and those after it.
bool sable_task_park_cancellable(void *list, int64_t ticket) {
    if (ticket == TICKET_GIVE_ON) {
        if (current_task->granted) {
            current_task->granted = false;
            sable_waitlist_grant(list);
        }

        return false;
    }

    if (ticket == TICKET_TAKE_BACK) {
        SableWaitList *given = list;
        spin_lock(&given->lock);
        given->grants--;
        spin_unlock(&given->lock);
        return false;
    }

    if (ticket == TICKET_FINISH) {
        list = finish_list_of(list, &ticket);
        if (list == NULL) {
            return false;
        }
    }

    bool cancellable = ticket >= -1 || ticket == TICKET_GRANT_CANCELLABLE;
    current_task->granted = false;
    if (cancellable && __atomic_load_n(&current_task->canceled, __ATOMIC_ACQUIRE)) {
        return false;
    }

    current_task->pending = PENDING_PARK;
    current_task->pending_on = list;
    current_task->park_ticket = ticket <= TICKET_GRANT_CANCELLABLE ? PARK_GRANT : cancellable ? ticket : -2 - ticket;
    current_task->park_cancellable = cancellable;
    return true;
}

// Every task parked in the list, queued — in the order they parked. Queued
// once the lock is let go: parked nowhere now, they wait for this alone.
void sable_waitlist_wake(void *pointer) {
    SableWaitList *list = pointer;
    __atomic_fetch_add(&list->ticket, 1, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&list->head, __ATOMIC_SEQ_CST) == NULL) {
        return;
    }

    spin_lock(&list->lock);
    SableTask *task = list->head;
    __atomic_store_n(&list->head, NULL, __ATOMIC_SEQ_CST);
    list->tail = NULL;
    for (SableTask *at = task; at != NULL; at = at->next_waiter) {
        at->previous_waiter = NULL;
        __atomic_store_n(&at->parked_in, NULL, __ATOMIC_RELAXED);
    }

    spin_unlock(&list->lock);
    while (task != NULL) {
        SableTask *after = task->next_waiter;
        task->next_waiter = NULL;
        schedule(task);
        task = after;
    }
}

// A grant, for one task: the one that parked first, or the next to park for
// one; for none where one was taken back before it came. The tasks parked in
// a list that is given grants all park for one.
void sable_waitlist_grant(void *pointer) {
    SableWaitList *list = pointer;
    spin_lock(&list->lock);
    SableTask *task = list->grants < 0 ? NULL : list->head;
    if (task != NULL) {
        waitlist_remove(list, task);
        __atomic_store_n(&task->parked_in, NULL, __ATOMIC_RELAXED);
        task->granted = true;
    } else {
        list->grants++;
    }

    spin_unlock(&list->lock);
    if (task != NULL) {
        schedule(task);
    }
}

// The one that parked first alone.
void sable_waitlist_wake_one(void *pointer) {
    SableWaitList *list = pointer;
    __atomic_fetch_add(&list->ticket, 1, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&list->head, __ATOMIC_SEQ_CST) == NULL) {
        return;
    }

    spin_lock(&list->lock);
    SableTask *task = list->head;
    if (task != NULL) {
        waitlist_remove(list, task);
        __atomic_store_n(&task->parked_in, NULL, __ATOMIC_RELAXED);
    }

    spin_unlock(&list->lock);
    if (task != NULL) {
        schedule(task);
    }
}

// ---- The main thread ---------------------------------------------------------

// The main thread runs what is its to run — the main task, tasks on the
// main actor, and, with no pool, every task — until the main task can go
// on ('until'), or it is 'done' that it waits for (Thread.blockOn); with
// neither, until nothing more will happen.
//
// Another thread may start the pool meanwhile, by spawning the first task:
// it is asked for each time round, and again once 'main_waiting' or 'polling'
// says that this thread waits, as pool_start wakes it after.
static void main_loop(SableTask *until, const int32_t *done) {
#ifdef SABLE_BROWSER
    main_away = false;
#endif
    __atomic_store_n(&settle.main_running, 0, __ATOMIC_SEQ_CST);
    wake_settler();
    for (;;) {
        if (done != NULL && __atomic_load_n(done, __ATOMIC_SEQ_CST)) {
            __atomic_store_n(&settle.main_running, 1, __ATOMIC_SEQ_CST);
            return;
        }

        int pool = __atomic_load_n(&worker_count, __ATOMIC_SEQ_CST);
        if (pool <= 0) {
            wake_sleepers();
        }

        SableTask *task = pool > 0 || __atomic_load_n(&hot.main_head, __ATOMIC_SEQ_CST) != NULL ? main_take() : NULL;
        if (task == NULL && pool <= 0) {
            task = find_work(NULL, true);
        }

        if (task != NULL) {
            if (task == until) {
                // Back to the entry, which resumes it, on its actor.
                if (task->actor != NULL && task->actor != MAIN_ACTOR && task->held != task->actor) {
                    if (!executor_take_or_wait(executor_of(task->actor), task)) {
                        active_done();
                        continue;
                    }

                    task->held = task->actor;
                }

                __atomic_store_n(&settle.main_running, 1, __ATOMIC_SEQ_CST);
                active_done();
                return;
            }

            // With no pool it is the one that hears of the sockets.
            if (pool <= 0) {
                poll_in_passing(&polls_off_workers);
            }

            run_task(task);
            active_done();
            continue;
        }

        if (pool > 0 && !quiescent() && spin_for_main()) {
            continue;
        }

        mutex_lock(&park_lock);
        __atomic_store_n(&hot.main_waiting, 1, __ATOMIC_SEQ_CST);
        if (done != NULL && __atomic_load_n(done, __ATOMIC_SEQ_CST)) {
            __atomic_store_n(&hot.main_waiting, 0, __ATOMIC_SEQ_CST);
            mutex_unlock(&park_lock);
            continue;
        }

        pool = __atomic_load_n(&worker_count, __ATOMIC_SEQ_CST);
        int64_t changes = __atomic_load_n(&waits.background_changes, __ATOMIC_SEQ_CST);
        bool background = __atomic_load_n(&waits.background_waiting, __ATOMIC_SEQ_CST) != 0;
        bool idle = __atomic_load_n(&hot.main_head, __ATOMIC_SEQ_CST) == NULL && (pool > 0 || !any_queued());
#ifdef SABLE_BROWSER
        // Nothing to run until the page settles a call or a sleeper is due:
        // back to the page, which calls again then. Thread.blockOn ('done')
        // waits where it is: its caller is on the stack.
        if (idle && done == NULL && (page_waits > 0 || __atomic_load_n(until != NULL ? &timers.count : &timers.holding, __ATOMIC_SEQ_CST) > 0)) {
            __atomic_store_n(&hot.main_waiting, 0, __ATOMIC_SEQ_CST);
            mutex_unlock(&park_lock);
            __atomic_store_n(&settle.main_running, 1, __ATOMIC_SEQ_CST);
            main_away = true;
            return;
        }
#endif
        if (idle && quiescent()) {
            if (until == NULL && done == NULL) {
                __atomic_store_n(&hot.main_waiting, 0, __ATOMIC_SEQ_CST);
                mutex_unlock(&park_lock);
                return;
            }

            // None runs, and none waits for what may yet come — a signal, a
            // file's change: so it was throughout, if no such wait began or
            // ended as it was asked. One that did is asked about again.
            if (!background || __atomic_load_n(&waits.background_waiting, __ATOMIC_SEQ_CST) == 0) {
                bool still = !background && __atomic_load_n(&waits.background_waiting, __ATOMIC_SEQ_CST) == 0
                             && __atomic_load_n(&waits.background_changes, __ATOMIC_SEQ_CST) == changes;
                __atomic_store_n(&hot.main_waiting, 0, __ATOMIC_SEQ_CST);
                mutex_unlock(&park_lock);
                if (still && session_serving) {
                    // A session's entry waits so: it ends, and not the session.
                    sable_trap_at("every task is waiting: the entry cannot go on", "");
                }

                if (still) {
                    sable_trap("every task is waiting: the program cannot go on");
                }

                continue;
            }
        }

        if (idle && pool <= 0 && __atomic_load_n(&reactor_on, __ATOMIC_ACQUIRE)) {
            // With no pool, the main thread is the one that waits in the reactor.
            __atomic_store_n(&hot.main_waiting, 0, __ATOMIC_SEQ_CST);
            mutex_unlock(&park_lock);
            poll_reactor(true, done, until == NULL && done == NULL);
            continue;
        }

        if (idle) {
            int64_t deadline = __atomic_load_n(&timers.earliest, __ATOMIC_SEQ_CST);
            condition_wait(&main_condition, &park_lock, pool <= 0 && deadline != INT64_MAX ? deadline : -1);
        }

        __atomic_store_n(&hot.main_waiting, 0, __ATOMIC_SEQ_CST);
        mutex_unlock(&park_lock);
    }
}

// An async entry point waits: it has suspended, and is put where it will
// be woken; the main thread runs what is its until the main task can go on.
void sable_task_run_until_main(void) {
    after_suspend(&main_task);
    main_loop(&main_task, NULL);
    __atomic_store_n(&main_task.suspended, PENDING_NONE, __ATOMIC_RELEASE);
}

#ifdef SABLE_BROWSER
// A browser's async entry (AsyncLowering's enterForThePage): its frame,
// while it has not finished, and what to call once it has, which reads its
// status, gives the frame back and drains the tasks. Kept between the
// page's calls, as the entry returns to the page while it waits for it.
static void *main_frame;
static int64_t (*main_finish)(void *);
static int64_t main_status;

// Polls the entry's frame, the other tasks run while it waits ('waiting':
// it has suspended), until it has finished, giving its status, or the main
// thread is to go back to the page ('main_away'), giving 0.
static int64_t main_go(bool waiting) {
    for (;;) {
        if (waiting) {
            main_loop(&main_task, NULL);
            if (main_away) {
                return 0;
            }

            __atomic_store_n(&main_task.suspended, PENDING_NONE, __ATOMIC_RELEASE);
        }

        void *frame = main_frame;
        // Of the type the compiler defines it with ('i1 (ptr)', a Bool
        // returned as C's bool is): once LTO has made this a call of the
        // entry's own resume, one of another type is no call wasm-ld can
        // make, and it links a trap in its place.
        bool (*resume)(void *) = *(bool (**)(void *))((char *)frame + sizeof(SableObject));
        if (resume(frame)) {
            main_frame = NULL;
            main_status = main_finish(frame);
            return main_status;
        }

        after_suspend(&main_task);
        waiting = true;
    }
}

int64_t sable_task_main_browser(void *frame, int64_t (*finish)(void *)) {
    main_frame = frame;
    main_finish = finish;
    return main_go(false);
}
#endif

// A task that can no longer go on: its frames destroyed, from the root, as
// their drop functions say, and given back. Its waiters are dropped too.
static void drop_task(SableTask *task) {
    io_cancel(task, false);
    spin_lock(&hot.tree_lock);
    unpark(task);
    spin_unlock(&hot.tree_lock);
    if (task->frame != NULL) {
        SableTask *previous = current_task;
        switch_to(task);
        task->drop(task->frame);
        slab_pop(&task->frames, task->frame);
        task->frame = NULL;
        switch_to(previous);
    }

    // The cancellation handlers its frames had still installed, let go of
    // and not run: nothing will cancel it now (#1247).
    spin_lock(&hot.tree_lock);
    SableHandler *handler = task->handlers;
    task->handlers = NULL;
    spin_unlock(&hot.tree_lock);
    while (handler != NULL) {
        SableHandler *next = handler->next;
        handler_release(handler);
        handler = next;
    }

    tasks_dropped++;
    leave_locals(task);
    if (task->local != NULL) {
        local_leave(task);
    }

    __atomic_store_n(&task->done, true, __ATOMIC_SEQ_CST);
    __atomic_store_n(&task->waiters, WAITERS_DONE, __ATOMIC_SEQ_CST);
    task->parent = NULL;
    leave_children(task);
    task_release(task);
}

static void signals_stop(void);
static void watches_stop(void);

static int spawned_before(const void *a, const void *b) {
    int64_t left = (*(SableTask *const *)a)->serial, right = (*(SableTask *const *)b)->serial;
    return left < right ? -1 : left > right;
}

static bool threads_started; // parallel.c: a program's own thread was
static bool locals_end(void);

static void drain(void);

// Main has returned: each task that sleeps in the background goes on. Or
// nothing else is left to happen ('ended'): each is canceled as well, and none
// sleeps so any more (after_suspend). One in a cancellation shield is only
// woken.
static void sleepers_stop(bool ended) {
    spin_lock(&timers.lock);
    timers.ended = ended;
    uint64_t begun = timers.sequence;
    spin_unlock(&timers.lock);
    for (;;) {
        // Active before it stops sleeping, as the sleepers due are; and it
        // does not finish before it is canceled, as it is not yet queued. One
        // that sleeps again meanwhile is let be.
        SableTask *task = NULL;
        spin_lock(&timers.lock);
        for (int64_t i = 0; i < timers.count && task == NULL; i++) {
            if (timers.sleepers[i].task->background_sleep && timers.sleepers[i].sequence < begun) {
                task = timers.sleepers[i].task;
                hold_active();
                sleepers_remove(task);
                task->background_sleep = 2;
            }
        }

        spin_unlock(&timers.lock);
        if (task == NULL) {
            return;
        }

        if (ended) {
            sable_task_cancel(task);
        }

        schedule_held(task);
    }
}

// As the entry point returns: every task still to run, run, the sleepers
// too, and every thread the program started, ended; then every task still
// waiting, which nothing will ever wake, dropped; and the thread-locals of
// the threads that do not end, whose deinits may yet set off others.
void sable_tasks_drain(void) {
#ifdef SABLE_BROWSER
    main_away = false;
#endif
    __atomic_store_n(&main_returned, true, __ATOMIC_RELEASE);
    sleepers_stop(false);
    do {
        drain();
#ifdef SABLE_BROWSER
        // Tasks wait for the page: they stay, and run on as it calls again.
        if (main_away) {
            return;
        }
#endif
    } while (locals_end());
}

static void drain(void) {
    if (workers_running() < 0 && !__atomic_load_n(&threads_started, __ATOMIC_ACQUIRE)) {
        return;
    }

    main_loop(NULL, NULL);
#ifdef SABLE_BROWSER
    if (main_away) {
        return;
    }
#endif

    // A signal may have come as the last task stopped, or a watched file
    // changed: no more are told of, and what the last woke runs, and what
    // slept in the background does what it does last, before any task waiting
    // is dropped.
    signals_stop();
    watches_stop();
    sleepers_stop(true);
    main_loop(NULL, NULL);
#ifdef SABLE_BROWSER
    if (main_away) {
        return;
    }
#endif

    // No thread runs tasks now; a deinit on another may yet free one.
    SableTask **stuck = NULL;
    int64_t count = 0, capacity = 0;
    for (int i = 0; i < ALIVE_LISTS; i++) {
        AliveList *list = &alive_lists[i];
        spin_lock(&list->lock);
        for (SableTask *task = list->head; task != NULL; task = task->next_alive) {
            if (__atomic_load_n(&task->done, __ATOMIC_ACQUIRE)) {
                continue;
            }

            if (count == capacity) {
                capacity = capacity < 64 ? 64 : capacity * 2;
                stuck = realloc(stuck, (size_t)capacity * sizeof *stuck);
                if (stuck == NULL) {
                    sable_trap("out of memory");
                }
            }

            stuck[count++] = task;
        }

        spin_unlock(&list->lock);
    }

    leave_children(&main_task);
    if (count == 0) {
        cache_flush(current_thread());
        return;
    }

    // Each done before any is dropped: what a drop runs — a deinit that
    // wakes or cancels another of them — then sets none of them going
    // again on a worker while it is dropped here (#347).
    for (int64_t i = 0; i < count; i++) {
        __atomic_store_n(&stuck[i]->done, true, __ATOMIC_SEQ_CST);
    }

    // The earliest spawned first. Dropping one may release others, but
    // frees none still to drop, which the executor holds.
    qsort(stuck, (size_t)count, sizeof *stuck, spawned_before);
    for (int64_t i = 0; i < count; i++) {
        drop_task(stuck[i]);
    }

    free(stuck);
}

// ---- Async backtraces ----------------------------------------------------------

// A trap's backtrace (traps.c) shows the thread's frames: the running task's
// async calls among them, each its function's resume function, polled from
// the task's root, then the executor's. What it cannot show is where the
// task came from: the task that spawned it is suspended, its calls on no
// thread's stack. They are in its slab, though — a frame for each call not
// yet finished, from the root up, each starting with its object header,
// whose count says its size (frames.c), then its resume function and its
// state (AsyncLowering's frame head) — so
// they are read from there: the running task's, then its parent's, and so on
// up to the program's own task. Read as the program stops, or is only looked
// at ('sable diag tasks', the watchdog), while the other threads run on:
// another may resume the task and give its frames back meanwhile. So they are
// copied, by what fails where the memory has gone (copy_if_mapped), and looked
// at again to see that they are still what was copied (task_calls).
enum { ASYNC_DEPTH = 64 };

// A call: its function's resume function, and the state it is in, which is
// the await it was last suspended at.
typedef struct AsyncCall {
    void *resume;
    int64_t state;
} AsyncCall;

// The calls whose frames are in the 'length' bytes at 'from', a chunk's or the
// task's own, put before the 'count' there are in 'calls', the innermost
// first: how many there are then, or -1 where the memory has gone. '*all'
// counts those there was no place for too.
static int region_calls(const char *from, size_t length, AsyncCall *calls, int count, int64_t *all) {
    char *copy = length == 0 ? NULL : malloc(length);
    if (copy == NULL) {
        return count;
    }

    if (!copy_if_mapped(copy, from, length)) {
        free(copy);
        return -1;
    }

    // From the oldest, as each says where the next is: the newest are kept.
    const size_t least = sizeof(SableObject) + 3 * sizeof(void *);
    AsyncCall newest[ASYNC_DEPTH];
    int64_t found = 0;
    for (size_t at = 0; length - at >= least;) {
        uint32_t size = ((const SableObject *)(copy + at))->strong;
        if (size < least || size > length - at) {
            break;
        }

        AsyncCall *call = &newest[found++ % ASYNC_DEPTH];
        memcpy(&call->resume, copy + at + sizeof(SableObject), sizeof(void *));
        memcpy(&call->state, copy + at + sizeof(SableObject) + 2 * sizeof(void *), sizeof(int64_t));
        at += frame_round(size);
    }

    free(copy);
    *all += found;
    for (int64_t i = found - 1; i >= 0 && i >= found - ASYNC_DEPTH && count < ASYNC_DEPTH; i--) {
        calls[count++] = newest[i % ASYNC_DEPTH];
    }

    return count;
}

// The calls a slab has frames of, the innermost first, at most ASYNC_DEPTH:
// how many, or -1 where the slab changed meanwhile. '*outer' is how many there
// are beyond those.
static int slab_calls(const FrameSlab *slab, const char *first, AsyncCall *calls, int64_t *outer) {
    const char *top = __atomic_load_n(&slab->top, __ATOMIC_ACQUIRE), *end = top;
    FrameChunk *newest = __atomic_load_n(&slab->chunk, __ATOMIC_ACQUIRE);
    int count = 0;
    int64_t all = 0;
    for (FrameChunk *chunk = newest; chunk != NULL;) {
        FrameChunk head;
        const char *start = chunk_frames(chunk);
        if (!copy_if_mapped(&head, chunk, sizeof head) || end < start || (size_t)(end - start) > head.size) {
            return -1;
        }

        count = region_calls(start, (size_t)(end - start), calls, count, &all);
        if (count < 0) {
            return -1;
        }

        end = head.previous_top;
        chunk = head.previous;
    }

    if (end < first || end - first > FRAME_FIRST_CHUNK) {
        // Its chunks were not all followed, or are another task's now.
        return -1;
    }

    count = region_calls(first, (size_t)(end - first), calls, count, &all);
    *outer = all - count;
    bool same = __atomic_load_n(&slab->top, __ATOMIC_ACQUIRE) == top && __atomic_load_n(&slab->chunk, __ATOMIC_ACQUIRE) == newest;
    return same ? count : -1;
}

// The calls of a task that waits, the innermost first: how many, or -1 where
// it runs, whose frames change under the reader. One resumed as it is looked
// at is looked at again. The task is alive. '*outer' as slab_calls says it.
static int task_calls(SableTask *task, AsyncCall *calls, int64_t *outer) {
    for (int attempt = 0; attempt < 4; attempt++) {
        int32_t pending = __atomic_load_n(&task->suspended, __ATOMIC_SEQ_CST);
        if (pending == PENDING_NONE) {
            return -1;
        }

        int count = slab_calls(&task->frames, task->first_frames, calls, outer);
        if (count >= 0 && __atomic_load_n(&task->suspended, __ATOMIC_SEQ_CST) == pending) {
            return count;
        }
    }

    return -1;
}

// A call's function, by its resume function's name less '$resume'.
static void name_async_call(const AsyncCall *call, char *text, size_t size) {
    name_frame((char *)call->resume + 1, text, size);
    char *suffix = strstr(text, "$resume");
    if (suffix != NULL) {
        *suffix = '\0';
    }

    if (strstr(text, "$task.run") != NULL) {
        snprintf(text, size, "(the task's body)");
    }
}

// A line for a call of a task, of that number. One that runs is where it is;
// another is at the await it was last suspended at.
enum { ASYNC_CALL_LINE = 660 };
#define OUTER_CALLS_LINE "      (%lld outer calls not shown)\n"

static void async_call_line(char line[ASYNC_CALL_LINE], const AsyncCall *call, int index, bool running) {
    char text[600];
    name_async_call(call, text, sizeof text);
    if (running || call->state <= 0) {
        snprintf(line, ASYNC_CALL_LINE, "  %2d  %s\n", index, text);
    } else {
        snprintf(line, ASYNC_CALL_LINE, "  %2d  %s, at await %lld\n", index, text, (long long)call->state);
    }
}

// Where the program's tasks are, and how each is laid out: what a debugger's
// formatters (tools/lldb/sable_lldb.py's 'sable-async') read the callers of an
// async function by, running nothing (docs/04 "Debugging, as implemented").
// They check 'version', which changes with what this says.
const struct {
    int32_t version, lists, list_stride, list_head;
    int32_t next_alive, parent, waiters, next_waiter, group, group_waiter, serial, suspended;
    int32_t slab_top, slab_chunk, first_frames, chunk_previous, chunk_previous_top, chunk_frames;
    const void *program_task;
    const void *alive_lists;
} sable_debug_tasks = {
    .version = 1,
    .lists = ALIVE_LISTS,
    .list_stride = sizeof(AliveList),
    .list_head = offsetof(AliveList, head),
    .next_alive = offsetof(SableTask, next_alive),
    .parent = offsetof(SableTask, parent),
    .waiters = offsetof(SableTask, waiters),
    .next_waiter = offsetof(SableTask, next_waiter),
    .group = offsetof(SableTask, group),
    .group_waiter = offsetof(SableGroup, waiter),
    .serial = offsetof(SableTask, serial),
    .suspended = offsetof(SableTask, suspended),
    .slab_top = offsetof(SableTask, frames) + offsetof(FrameSlab, top),
    .slab_chunk = offsetof(SableTask, frames) + offsetof(FrameSlab, chunk),
    .first_frames = offsetof(SableTask, first_frames),
    .chunk_previous = offsetof(FrameChunk, previous),
    .chunk_previous_top = offsetof(FrameChunk, previous_top),
    .chunk_frames = (sizeof(FrameChunk) + FRAME_ALIGN - 1) & ~(size_t)(FRAME_ALIGN - 1),
    .program_task = &main_task,
    .alive_lists = alive_lists,
};

static void print_task_backtrace(void) {
    // Named here, in code every program has, for no linker to drop it.
    __asm__ volatile("" : : "r"(&sable_debug_tasks));
    SableTask *task = current_task;
    int index = 0;
    for (int depth = 0; task != NULL && depth < 16; depth++) {
        // The running task's are this thread's, and its parents are all alive.
        AsyncCall calls[ASYNC_DEPTH];
        int64_t outer = 0;
        int count = depth == 0 ? slab_calls(&task->frames, task->first_frames, calls, &outer) : task_calls(task, calls, &outer);
        if (count > 0 && index == 0) {
            fprintf(stderr, "async backtrace:\n");
        }

        if (count > 0 && depth > 0) {
            fprintf(stderr, "  in the task that spawned it, waiting:\n");
        }

        for (int i = 0; i < count; i++) {
            char line[ASYNC_CALL_LINE];
            async_call_line(line, &calls[i], index++, depth == 0 && i == 0);
            fputs(line, stderr);
        }

        if (count > 0 && outer > 0) {
            fprintf(stderr, OUTER_CALLS_LINE, (long long)outer);
            index += (int)outer;
        }

        task = task->parent;
    }
}

// Every task alive but the main one, or as many as there is memory to name,
// each kept until 'tasks_let_go'. No lock is held once
// this returns, so what is made of them may take its time.
static SableTask **tasks_keep(int64_t *kept) {
    SableTask **found = NULL;
    int64_t count = 0, capacity = 0;
    for (int i = 0; i < ALIVE_LISTS; i++) {
        AliveList *list = &alive_lists[i];
        spin_lock(&list->lock);
        for (SableTask *task = list->head; task != NULL; task = task->next_alive) {
            if (count == capacity) {
                int64_t more = capacity == 0 ? 64 : capacity * 2;
                SableTask **grown = realloc(found, (size_t)more * sizeof *found);
                if (grown == NULL) {
                    break;
                }

                found = grown;
                capacity = more;
            }

            // But for one being freed now.
            int32_t references = __atomic_load_n(&task->references, __ATOMIC_ACQUIRE);
            while (references > 0 && !__atomic_compare_exchange_n(&task->references, &references, references + 1, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            }

            if (references > 0) {
                found[count++] = task;
            }
        }

        spin_unlock(&list->lock);
    }

    *kept = count;
    return found;
}

static void tasks_let_go(SableTask **kept, int64_t count) {
    for (int64_t i = 0; i < count; i++) {
        task_release(kept[i]);
    }

    free(kept);
}

static int compare_tasks(const void *a, const void *b) {
    uintptr_t x = (uintptr_t)*(SableTask *const *)a, y = (uintptr_t)*(SableTask *const *)b;
    return x < y ? -1 : x > y;
}

// The number a task is shown by: -1 the main one's, -2 for none, or for one
// that is not among those kept (sorted), which may be freed.
static int64_t task_number(SableTask *task, SableTask *const *kept, int64_t count) {
    if (task == NULL || task == &main_task) {
        return task == NULL ? -2 : -1;
    }

    return count > 0 && bsearch(&task, kept, (size_t)count, sizeof *kept, compare_tasks) != NULL ? task->serial : -2;
}

// One task as 'sable diag tasks' shows it (diagnostics.c's "tasks"), a
// line of tab-separated fields: "task", its number (how many were spawned
// before it; the main task's is -1), its parent's (-2 for none, as one that
// has finished), what it is
// doing — running, queued, done, or what it is suspended for — the number of the
// task it waits for (-2 for none), and 1 if it was canceled; then a line
// for each of its async calls, the innermost first: "call", its number, the
// function, and the await it is suspended at (0 where it runs, or where
// that is not known); one more in place of the outer calls there was no room
// for says how many. Its calls are read only while it waits (task_calls).
// 'kept' is every task that may be named.
static void task_write(Buffer *out, SableTask *task, SableTask *const *kept, int64_t kept_count) {
    static const char *const doing[] = {
        [PENDING_NONE] = "running",
        [PENDING_WAIT] = "waiting for a task",
        [PENDING_GROUP] = "waiting for a group's child",
        [PENDING_YIELD] = "yielding",
        [PENDING_SLEEP] = "sleeping",
        [PENDING_HOP] = "waiting for its actor",
        [PENDING_PARK] = "waiting to be woken",
        [PENDING_IO] = "waiting for input or output",
        [PENDING_BLOCKING] = "waiting for blocking work",
    };
    int32_t pending = __atomic_load_n(&task->suspended, __ATOMIC_ACQUIRE);
    // The task waited for lets go of those that wait under the lock.
    spin_lock(&hot.tree_lock);
    SableTask *waited = pending == PENDING_WAIT ? task_awaited(task) : NULL;
    int64_t waited_number = waited == NULL ? -2 : waited == &main_task ? -1 : waited->serial;
    spin_unlock(&hot.tree_lock);
    int64_t parent = task_number(__atomic_load_n(&task->parent, __ATOMIC_ACQUIRE), kept, kept_count);
    bool done = __atomic_load_n(&task->done, __ATOMIC_ACQUIRE);
    AsyncCall calls[ASYNC_DEPTH];
    int64_t outer = 0;
    int count = done || pending == PENDING_NONE ? -1 : task_calls(task, calls, &outer);
    bool queued = __atomic_load_n(&task->runnable, __ATOMIC_ACQUIRE) != 0;
    const char *state = done ? "done"
        : queued ? "queued"
        : count < 0 ? "running"
        : pending >= 0 && pending < (int32_t)(sizeof doing / sizeof doing[0]) && doing[pending] != NULL ? doing[pending]
        : "waiting";
    int64_t number = task == &main_task ? -1 : task->serial;
    char line[256];
    snprintf(line, sizeof line, "task\t%lld\t%lld\t%s\t%lld\t%d\n", (long long)number, (long long)parent, state,
        (long long)waited_number, asked_to_stop(task) ? 1 : 0);
    buffer_text(out, line);
    for (int i = 0; i < count; i++) {
        char text[600];
        name_async_call(&calls[i], text, sizeof text);
        char *tab;
        while ((tab = strchr(text, '\t')) != NULL) {
            *tab = ' ';
        }

        snprintf(line, sizeof line, "call\t%lld\t", (long long)number);
        buffer_text(out, line);
        // A compiled function's symbol, without the prefix every one has.
        buffer_text(out, strncmp(text, "sable.", 6) == 0 ? text + 6 : text);
        snprintf(line, sizeof line, "\t%lld\n", (long long)(calls[i].state > 0 ? calls[i].state : 0));
        buffer_text(out, line);
    }

    if (count > 0 && outer > 0) {
        snprintf(line, sizeof line, "call\t%lld\t(%lld outer calls not shown)\t0\n", (long long)number, (long long)outer);
        buffer_text(out, line);
    }
}

// Every task alive, the main one first (task_write), then as the lists of
// them have them.
static void tasks_write(Buffer *out) {
    int64_t count = 0;
    SableTask **kept = tasks_keep(&count);
    SableTask **sorted = malloc((size_t)(count > 0 ? count : 1) * sizeof *sorted);
    int64_t named = sorted == NULL ? 0 : count;
    if (named > 0) {
        memcpy(sorted, kept, (size_t)count * sizeof *sorted);
        qsort(sorted, (size_t)count, sizeof *sorted, compare_tasks);
    }

    task_write(out, &main_task, sorted, named);
    for (int64_t i = 0; i < count; i++) {
        task_write(out, kept[i], sorted, named);
    }

    free(sorted);
    tasks_let_go(kept, count);
}

// The executor's counts (TaskStatistics): 0 tasks spawned, 1 alive now, 2
// the most alive at once (counted only under SABLE_STATS), 3 workers, 4
// tasks queued now, 5 taken from another worker's queue and 6 wakes of the
// reactor (both counted only so), 7 the reactor's sources in use (sockets,
// pipes, events), 8 the tasks suspended waiting for one and 9 those asleep.
int64_t sable_task_statistic(int64_t which);

// Counting begins, or begins again, in a program that has tasks: from how
// many are alive now, as none was counted while it did not.
static void tasks_count_from_now(void) {
    int64_t alive = sable_task_statistic(1);
    __atomic_store_n(&tasks_alive, alive, __ATOMIC_RELAXED);
    if (alive > __atomic_load_n(&tasks_most, __ATOMIC_RELAXED)) {
        __atomic_store_n(&tasks_most, alive, __ATOMIC_RELAXED);
    }
}

int64_t sable_task_statistic(int64_t which) {
    switch (which) {
        case 0:
            return thread_sum(offsetof(SableThread, tasks_spawned));
        case 1: {
            int64_t alive = 0;
            for (int i = 0; i < ALIVE_LISTS; i++) {
                spin_lock(&alive_lists[i].lock);
                for (SableTask *task = alive_lists[i].head; task != NULL; task = task->next_alive) {
                    // One that has ended is there until nothing can reach it.
                    alive += !__atomic_load_n(&task->done, __ATOMIC_ACQUIRE);
                }

                spin_unlock(&alive_lists[i].lock);
            }

            return alive;
        }
        case 2:
            return __atomic_load_n(&tasks_most, __ATOMIC_RELAXED);
        case 3: {
            int count = __atomic_load_n(&worker_count, __ATOMIC_ACQUIRE);
            return count < 0 ? 0 : count;
        }
        case 4: {
            int count = __atomic_load_n(&worker_count, __ATOMIC_ACQUIRE);
            int64_t queued = queued_off_workers();
            for (int i = 0; i < count; i++) {
                queued += own_queued(&workers[i]);
            }

            return queued;
        }
        case 5:
            return __atomic_load_n(&task_steals, __ATOMIC_RELAXED);
        case 6:
            return __atomic_load_n(&reactor_wakes, __ATOMIC_RELAXED);
        case 7: {
            spin_lock(&sources_lock);
            int64_t open = source_count;
            for (IoSource *source = free_sources; source != NULL; source = source->next_free) {
                open--;
            }

            spin_unlock(&sources_lock);
            return open;
        }
        case 8:
            return __atomic_load_n(&waits.io_waiting, __ATOMIC_ACQUIRE) + __atomic_load_n(&waits.background_io, __ATOMIC_RELAXED);
        case 9:
            return __atomic_load_n(&timers.count, __ATOMIC_ACQUIRE);
        default:
            return 0;
    }
}

static void report_tasks(void) {
    fprintf(stderr, "sable: tasks %lld, %lld at most at once, %lld dropped, %lld bytes each, %d workers, %lld actor holders escalated\n",
        (long long)thread_sum(offsetof(SableThread, tasks_spawned)), (long long)tasks_most, (long long)tasks_dropped, (long long)sizeof(SableTask),
        workers_running() < 0 ? 0 : workers_running(), (long long)actor_escalations);
    fprintf(stderr, "sable: wakes %lld of workers, %lld of the reactor, %lld of the main thread; %lld watches\n",
        (long long)worker_wakes, (long long)reactor_wakes, (long long)main_wakes, (long long)worker_watches);
    fprintf(stderr, "sable: locks found held %lld, slept for %lld\n", (long long)locks_contended, (long long)locks_slept);
}
