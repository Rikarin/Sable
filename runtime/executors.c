// The Sable runtime: a library's own executors.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- A library's own executors ---------------------------------------------------

// Sable.Core's LocalExecutor (docs/06 §6.7): tasks that run where and when the
// code that has it says, a frame loop's or an interface's. A task runs at
// once as it is started, in the middle of the code that starts it, up to its
// first wait (sable_local_executor_begin); and from then on only while
// that code runs what is ready (sable_local_executor_run). Whatever wakes it
// (schedule_at in tasks.c), on whichever thread, puts it in the queue here.
//
// Whose it is. The object is not Sendable, so one part of the program has
// it: an actor's code, the main actor's, or one task's, which may go from
// thread to thread but is on one at a time. What the tasks captured, which
// need not be Sendable either, is that code's too, so they may run nowhere
// else. The compiler holds that; what it cannot see (a lock an executor was
// moved into, 'unsafe') is stopped here: while tasks are unfinished, whoever
// starts or runs some must be who started those ('owner').
//
// On an actor. A task calls into an actor as any does. If the actor is free
// it is taken, there and then, and let go of as the call returns; if the task
// waits in it, it is woken on the pool, holding the actor, and comes back
// here as the call returns. If the code that runs the task is on that actor
// itself, the main one or another, the task is on it too, lent it ('lent'): it
// takes nothing, and once it waits it is woken here, as what it does on
// that actor is that code's to do.
//
// The queue. Those ready run in the order they became so. A task made ready
// by one that runs, in the middle of it, runs the same time, so that one that
// waits for another goes on with it; one woken by another thread meanwhile,
// and one that yields, the next, so that running them comes to an end
// ('later').
//
// A task's end elsewhere. A task has finished once its children have too, and
// the last of them ends on a worker: maybe long after the task's body, and
// also where the body waited for it, as a child wakes who waits for it before
// it lets go of its parent, and the body may run to its end in between. Nothing
// then comes to the queue, and a loop that has seen the task unfinished and
// waits for 'arrivals' would wait for ever. So the end is said as a ready task
// is ('ended', local_finished), until the next turn begins.
//
// None of them counts as active (active_begin): nothing says that they will
// be run. A program whose main task waits for one that only it would run is
// told so, and one that ends drops those unfinished, as it does any task that
// can no longer go on.

// The tasks started by one owner, which are cancelled together
// (LocalTaskGroup), or by none. Under the executor's lock.
typedef struct LocalGroup {
    struct LocalExecutor *executor;
    SableTask *head;       // those unfinished, the latest first
    int64_t count;
    bool cancelled;        // and so is every one started from now on
} LocalGroup;

typedef struct LocalQueue {
    SableTask *head, *tail; // through 'next'
} LocalQueue;

// Who has an executor: an actor, or, on none, a task or a thread.
typedef struct LocalOwner {
    void *actor;
    const void *code;
} LocalOwner;

typedef struct LocalExecutor {
    SpinLock lock;
    int32_t references;    // the object's, each task's until it is freed, and those of who wakes 'arrivals'
    SableWaitList *arrivals; // woken as a task is made ready and none was, or 'ended' is set
    LocalQueue ready, later; // under the lock
    const void *turn;      // the thread that runs those ready, by its current_task's address, or NULL; under the lock
    int64_t unfinished;    // under the lock
    bool ended;            // a task has finished in no turn, since the last began; under the lock
    LocalGroup alone;      // those started in no group
    // The owner's alone:
    LocalOwner owner;      // of those unfinished
    LocalGroup *starting;  // the group the next is started in
    SableTask *begun;      // made, and not run yet
    int32_t depth;         // how many of its tasks run, one in the middle of another
    struct LocalExecutor *next_gone;
} LocalExecutor;

// Those nothing refers to any more. The last to let go of one may hold
// tree_lock or a lock taken after it, which freeing its wait list takes: it
// is freed by whoever makes or gives up another.
static LocalExecutor *local_gone;

static void local_release(LocalExecutor *executor) {
    if (__atomic_sub_fetch(&executor->references, 1, __ATOMIC_ACQ_REL) != 0) {
        return;
    }

    LocalExecutor *first = __atomic_load_n(&local_gone, __ATOMIC_RELAXED);
    do {
        executor->next_gone = first;
    } while (!__atomic_compare_exchange_n(&local_gone, &first, executor, true, __ATOMIC_RELEASE, __ATOMIC_RELAXED));
}

static void local_free_gone(void) {
    LocalExecutor *executor = __atomic_exchange_n(&local_gone, NULL, __ATOMIC_ACQUIRE);
    while (executor != NULL) {
        LocalExecutor *next = executor->next_gone;
        sable_waitlist_free(executor->arrivals);
        free(executor);
        executor = next;
    }
}

int64_t sable_local_executor_new(int64_t arrivals) {
    local_free_gone();
    LocalExecutor *executor = calloc(1, sizeof *executor);
    if (executor == NULL) {
        sable_trap("out of memory");
    }

    executor->references = 1;
    executor->alone.executor = executor;
    executor->arrivals = (SableWaitList *)(intptr_t)arrivals;
    __atomic_fetch_add(&executor->arrivals->kept, 1, __ATOMIC_RELAXED);
    return (intptr_t)executor;
}

static LocalExecutor *local_executor(int64_t handle) {
    return (LocalExecutor *)(intptr_t)handle;
}

// ---- Whose it is ---------------------------------------------------------------------

// The code that runs now, as an executor's owner: the actor it is on; else
// the task, or the thread where it runs none. A task of an executor's, on no
// actor, is the code's that runs it.
static LocalOwner local_owner(void) {
    const SableTask *task = current_task;
    for (;;) {
        if (task == &main_task && !on_main_thread) {
            // A thread of the program's own that has run no task yet.
            return (LocalOwner){ .code = &current_task };
        }

        void *actor = __atomic_load_n(&task->actor, __ATOMIC_RELAXED);
        if (actor != NULL) {
            return (LocalOwner){ .actor = actor };
        }

        if (task->local == NULL || !task->local->here) {
            return (LocalOwner){ .code = task };
        }

        task = task->local->runner;
    }
}

static int64_t local_unfinished(LocalExecutor *executor) {
    spin_lock(&executor->lock);
    int64_t count = executor->unfinished;
    spin_unlock(&executor->lock);
    return count;
}

static bool local_is_owner(LocalExecutor *executor) {
    LocalOwner owner = local_owner();
    return owner.actor == executor->owner.actor && owner.code == executor->owner.code;
}

static void local_enter(LocalExecutor *executor) {
    if (local_unfinished(executor) == 0) {
        executor->owner = local_owner();
    } else if (!local_is_owner(executor)) {
        sable_trap("a LocalExecutor is used by another task or actor than the one that started its unfinished tasks, which may share what is not Sendable with it");
    }
}

// Whether the code that runs the task, in its executor, is on the actor.
static bool local_lent(const SableTask *task, void *actor) {
    if (actor == MAIN_ACTOR) {
        return on_main_thread;
    }

    while (task->local != NULL && task->local->here) {
        task = task->local->runner;
        if (task == &main_task && !on_main_thread) {
            return false;
        }

        if (__atomic_load_n(&task->actor, __ATOMIC_RELAXED) == actor) {
            return true;
        }
    }

    return false;
}

// ---- The queue -----------------------------------------------------------------------

static bool local_bound(const SableTask *task) {
    return __atomic_load_n(&task->actor, __ATOMIC_RELAXED) == NULL || task->local->lent;
}

static void local_append(LocalQueue *queue, SableTask *first, SableTask *last) {
    if (queue->tail != NULL) {
        queue->tail->next = first;
    } else {
        queue->head = first;
    }

    queue->tail = last;
}

static void local_push(SableTask *task, bool behind, bool counted) {
    // Once it is in the queue it may run, finish and be freed.
    LocalExecutor *executor = task->local->executor;
    bool wakes = false;
    if (!__atomic_load_n(&task->done, __ATOMIC_ACQUIRE)) {
        spin_lock(&executor->lock);
        __atomic_store_n(&task->runnable, 1, __ATOMIC_RELEASE);
        task->next = NULL;
        bool turning = executor->turn != NULL;
        bool now = !turning || (!behind && executor->turn == &current_task);
        LocalQueue *queue = now ? &executor->ready : &executor->later;
        wakes = queue->head == NULL && !(turning && now);
        local_append(queue, task, task);
        if (wakes) {
            __atomic_fetch_add(&executor->references, 1, __ATOMIC_RELAXED);
        }

        spin_unlock(&executor->lock);
    }

    // With no lock held: who waits for it may be another executor's task.
    if (wakes) {
        sable_waitlist_wake(executor->arrivals);
        local_release(executor);
    }

    if (counted) {
        active_done();
    }
}

static SableTask *local_take(LocalExecutor *executor) {
    spin_lock(&executor->lock);
    SableTask *task = executor->ready.head;
    if (task != NULL) {
        executor->ready.head = task->next;
        if (task->next == NULL) {
            executor->ready.tail = NULL;
        }

        __atomic_store_n(&task->runnable, 0, __ATOMIC_RELEASE);
    }

    spin_unlock(&executor->lock);
    return task;
}

// Resumed here, in the middle of the code that asks, until it finishes or waits.
static void local_step(LocalExecutor *executor, SableTask *task) {
    LocalTask *local = task->local;
    local->runner = current_task;
    local->here = true;
    if (local->lent && !local_lent(task, task->actor)) {
        local->lent = false;
        schedule(task);
        return;
    }

    executor->depth++;
    step(task);
    executor->depth--;
}

// ---- Tasks -----------------------------------------------------------------------------

// The next task this thread spawns is the executor's: of the group, or of none (0).
void sable_local_executor_prepare(int64_t handle, int64_t group) {
    LocalExecutor *executor = local_executor(handle);
    local_enter(executor);
    executor->starting = group != 0 ? (LocalGroup *)(intptr_t)group : &executor->alone;
    spawn_local = executor;
}

static LocalTask *local_task_alloc(void) {
    unsigned class = small_class(sizeof(LocalTask));
    LocalTask *local = class != 0 ? small_alloc(current_thread(), class) : malloc(sizeof(LocalTask));
    if (local == NULL) {
        sable_trap("out of memory");
    }

    return local;
}

// Made with no parent: it belongs to its executor, and the code that starts it,
// which may not run it again, does not wait for it. It has that code's
// priority and task-locals. What it captured is not shared, as it is run only
// where that code is.
static SableTask *local_spawn(void *(*start)(void *), bool (*resume)(void *), void (*drop)(void *), void *context) {
    LocalExecutor *executor = spawn_local;
    spawn_local = NULL;
    LocalGroup *group = executor->starting;
    executor->starting = NULL;
    if (group->cancelled) {
        spawn_cancelled = true;
    }

    // A thread of the program's own may have no task: the main one is another's.
    SableTask *by = current_task == &main_task && !on_main_thread ? NULL : current_task;
    SableTask *task = task_make(start, resume, drop, context, by != NULL ? by->base_priority : PRIORITY_MEDIUM, NULL);
    if (by != NULL && by->locals != NULL) {
        __atomic_fetch_add(&by->locals->references, 1, __ATOMIC_RELAXED);
        task->locals = by->locals;
    }

    LocalTask *local = local_task_alloc();
    *local = (LocalTask){ .executor = executor, .runner = current_task, .here = true, .group = group };
    task->local = local;
    __atomic_fetch_add(&executor->references, 1, __ATOMIC_RELAXED);
    spin_lock(&executor->lock);
    local->next = group->head;
    if (group->head != NULL) {
        group->head->local->previous = task;
    }

    group->head = task;
    group->count++;
    executor->unfinished++;
    spin_unlock(&executor->lock);
    executor->begun = task;
    return task;
}

// The task just made, run up to its first wait.
void sable_local_executor_begin(int64_t handle) {
    LocalExecutor *executor = local_executor(handle);
    SableTask *task = executor->begun;
    executor->begun = NULL;
    local_step(executor, task);
}

// It has finished, or is dropped, on whichever thread its last child did.
static void local_leave(SableTask *task) {
    LocalTask *local = task->local;
    LocalExecutor *executor = local->executor;
    spin_lock(&executor->lock);
    if (local->previous != NULL) {
        local->previous->local->next = local->next;
    } else {
        local->group->head = local->next;
    }

    if (local->next != NULL) {
        local->next->local->previous = local->previous;
    }

    local->next = local->previous = NULL;
    local->group->count--;
    executor->unfinished--;
    if (__atomic_load_n(&task->runnable, __ATOMIC_RELAXED) != 0) {
        // Dropped, as the program ends, with every other still here: none is
        // run again.
        executor->ready = executor->later = (LocalQueue){ 0 };
    }

    spin_unlock(&executor->lock);
}

// It is done, and says so. By itself, run here, it is the code that runs it
// that sees it next; otherwise that code is told. No order of steps loses it:
// 'done' is set before 'ended', and a turn clears 'ended' before whoever runs
// it looks at 'done' again. So one that finds the task unfinished finds
// 'ended' set later, by has_ready or, 'arrivals' being woken after it is set,
// by that: a wait there takes its ticket before it asks has_ready.
static void local_finished(SableTask *task, bool by_child) {
    if (!by_child && task->local->here) {
        return;
    }

    // The task's reference keeps the executor, and its own the list.
    LocalExecutor *executor = task->local->executor;
    spin_lock(&executor->lock);
    bool wakes = !executor->ended;
    executor->ended = true;
    spin_unlock(&executor->lock);
    if (wakes) {
        sable_waitlist_wake(executor->arrivals);
    }
}

static void local_discard(SableTask *task) {
    LocalTask *local = task->local;
    task->local = NULL;
    local_release(local->executor);
    unsigned class = small_class(sizeof(LocalTask));
    if (class != 0) {
        small_release(current_thread(), local, class);
    } else {
        free(local);
    }
}

static void local_run(LocalExecutor *executor) {
    spin_lock(&executor->lock);
    executor->turn = &current_task;
    executor->ended = false;
    spin_unlock(&executor->lock);
    for (SableTask *task = local_take(executor); task != NULL; task = local_take(executor)) {
        local_step(executor, task);
    }

    spin_lock(&executor->lock);
    executor->turn = NULL;
    if (executor->later.head != NULL) {
        local_append(&executor->ready, executor->later.head, executor->later.tail);
        executor->later = (LocalQueue){ 0 };
    }

    spin_unlock(&executor->lock);
}

// Those ready now, run, and those they make ready.
void sable_local_executor_run(int64_t handle) {
    LocalExecutor *executor = local_executor(handle);
    if (executor->depth > 0) {
        sable_trap("'runReady' is called by a task of the same LocalExecutor, which runs until it waits");
    }

    local_enter(executor);
    if (worker_count <= 0 && on_main_thread) {
        // No worker sees to the sleepers and the sockets: a loop that never
        // waits would hear of none.
        wake_sleepers();
        poll_reactor(false, NULL, false);
    }

    local_run(executor);
}

bool sable_local_executor_has_ready(int64_t handle) {
    LocalExecutor *executor = local_executor(handle);
    spin_lock(&executor->lock);
    bool ready = executor->ready.head != NULL || executor->later.head != NULL || executor->ended;
    spin_unlock(&executor->lock);
    return ready;
}

int64_t sable_local_executor_unfinished(int64_t handle) {
    return local_unfinished(local_executor(handle));
}

// ---- Groups ------------------------------------------------------------------------------

int64_t sable_local_group_new(int64_t handle) {
    LocalGroup *group = calloc(1, sizeof *group);
    if (group == NULL) {
        sable_trap("out of memory");
    }

    group->executor = local_executor(handle);
    return (intptr_t)group;
}

// Each of its tasks cancelled, the first started first: their waits end, and
// they go on as their executor next runs what is ready. A cancellation runs
// handlers, which are the program's code: with no lock held, and each task
// kept meanwhile.
static void local_cancel(LocalGroup *group) {
    LocalExecutor *executor = group->executor;
    spin_lock(&executor->lock);
    int64_t count = 0, most = group->count;
    SableTask **tasks = most > 0 ? malloc((size_t)most * sizeof *tasks) : NULL;
    if (most > 0 && tasks == NULL) {
        sable_trap("out of memory");
    }

    for (SableTask *task = group->head; task != NULL; task = task->local->next) {
        __atomic_fetch_add(&task->references, 1, __ATOMIC_RELAXED);
        tasks[count++] = task;
    }

    spin_unlock(&executor->lock);
    while (count > 0) {
        SableTask *task = tasks[--count];
        sable_task_cancel(task);
        task_release(task);
    }

    free(tasks);
}

void sable_local_group_cancel(int64_t handle) {
    LocalGroup *group = (LocalGroup *)(intptr_t)handle;
    group->cancelled = true;
    local_cancel(group);
}

int64_t sable_local_group_unfinished(int64_t handle) {
    LocalGroup *group = (LocalGroup *)(intptr_t)handle;
    spin_lock(&group->executor->lock);
    int64_t count = group->count;
    spin_unlock(&group->executor->lock);
    return count;
}

// The group is let go of: its tasks cancelled, and then their executor's alone.
void sable_local_group_free(int64_t handle) {
    LocalGroup *group = (LocalGroup *)(intptr_t)handle;
    LocalExecutor *executor = group->executor;
    local_cancel(group);
    spin_lock(&executor->lock);
    SableTask *last = NULL;
    for (SableTask *task = group->head; task != NULL; task = task->local->next) {
        task->local->group = &executor->alone;
        last = task;
    }

    if (last != NULL) {
        SableTask *first = executor->alone.head;
        last->local->next = first;
        if (first != NULL) {
            first->local->previous = last;
        }

        executor->alone.head = group->head;
        executor->alone.count += group->count;
    }

    spin_unlock(&executor->lock);
    free(group);
}

// The object is let go of: its tasks are cancelled, and run once more, so that
// the waits that a cancellation ends do, and what the tasks have to do at
// their end is done, here. One that still waits is run no more: what it
// holds is given back as the program ends. (No group is left: each keeps the object.)
void sable_local_executor_free(int64_t handle) {
    LocalExecutor *executor = local_executor(handle);
    if (local_unfinished(executor) > 0) {
        local_cancel(&executor->alone);
        if (executor->depth == 0 && local_is_owner(executor)) {
            local_run(executor);
        }
    }

    local_release(executor);
    local_free_gone();
}
