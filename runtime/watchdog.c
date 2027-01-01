// The Sable runtime: the watchdog — a time limit on the program, kept by a
// thread of its own. Part of sable_runtime.c, which includes every part in
// order (see there).

// ---- The watchdog ------------------------------------------------------------

// What a test's time limit is (Sable.Testing): past it, the message and where
// every thread and task is are written to standard error, and the task that
// asked is canceled; the program is given 'grace' longer to end by itself,
// its teardown done, and is then ended with status 124, as timeout(1) ends
// what it runs. A thread that computes, waits for a lock or is in a call that
// blocks is past its limit like any other, as none of them keeps this thread
// from running. Nor does standard error, a pipe perhaps that nobody reads: what
// is said is written by another thread, and waited for WATCHDOG_WRITING at most.
//
// Under a debugger time is spent at breakpoints: while one is attached the
// limit does not hold.

enum {
    WATCHDOG_STATUS = 124,
    // Tasks shown, at most.
    WATCHDOG_TASKS = 32,
};

// How long what it says is waited for, at most, where nobody reads it.
static const int64_t WATCHDOG_WRITING = 3000000000;

static PlatformMutex watchdog_mutex;
static PlatformCondition watchdog_changed;
static bool watchdog_made;
static int64_t watchdog_until; // 0 while there is no limit
static int64_t watchdog_grace;
static char *watchdog_message;
static bool watchdog_told;
static SableTask *watchdog_task; // whose limit it is
static bool watchdog_canceling;

// What is to be written to standard error, by a thread of its own: the write
// waits for one that is under way, and for whoever reads, and the watchdog
// waits for neither without end.
static Buffer watchdog_unsaid;
static bool watchdog_writing;

static void watchdog_write(void *argument) {
    (void)argument;
    mutex_lock(&watchdog_mutex);
    while (watchdog_unsaid.length > 0) {
        Buffer text = watchdog_unsaid;
        watchdog_unsaid = (Buffer){ 0 };
        mutex_unlock(&watchdog_mutex);
        fwrite(text.bytes, 1, text.length, stderr);
        fflush(stderr);
        free(text.bytes);
        mutex_lock(&watchdog_mutex);
    }

    watchdog_writing = false;
    condition_broadcast(&watchdog_changed);
    mutex_unlock(&watchdog_mutex);
}

// Called with the lock held. With no thread to be had it is written here.
static void watchdog_say(const char *bytes, size_t length) {
    if (length == 0) {
        return;
    }

    buffer_add(&watchdog_unsaid, bytes, length);
    if (!watchdog_writing) {
        watchdog_writing = true;
        if (!thread_start(watchdog_write, NULL)) {
            mutex_unlock(&watchdog_mutex);
            watchdog_write(NULL);
            mutex_lock(&watchdog_mutex);
        }
    }
}

// Where the threads and tasks are, a line at a time.
static Buffer watchdog_stacks;

static void watchdog_line(const char *format, ...) {
    char line[ASYNC_CALL_LINE];
    va_list arguments;
    va_start(arguments, format);
    vsnprintf(line, sizeof line, format, arguments);
    va_end(arguments);
    buffer_add(&watchdog_stacks, line, strlen(line));
}

// A task by the calls it is in as it waits, or, one that has begun and does
// not wait, that it is running: the threads above show where. Whether there
// was anything to say.
static bool print_task(SableTask *task, int number) {
    AsyncCall calls[ASYNC_DEPTH];
    int64_t outer = 0;
    int count = task_calls(task, calls, &outer);
    if (count < 0) {
        count = __atomic_load_n(&task->frames.top, __ATOMIC_ACQUIRE) == task->first_frames ? 0 : count;
    }

    if (count == 0 || number > WATCHDOG_TASKS) {
        return count != 0;
    }

    watchdog_line(count < 0 ? "task %d: running\n" : "task %d:\n", number);
    for (int i = 0; i < count; i++) {
        char line[ASYNC_CALL_LINE];
        async_call_line(line, &calls[i], i, false);
        buffer_add(&watchdog_stacks, line, strlen(line));
    }

    if (count > 0 && outer > 0) {
        watchdog_line(OUTER_CALLS_LINE, (long long)outer);
    }

    return true;
}

// The tasks not done. The program runs on meanwhile, as it does for a trap's
// backtrace, and no lock keeps it: naming them may be slow.
static void print_waiting_tasks(void) {
    // The program's own is in no list.
    int shown = print_task(&main_task, 1) ? 1 : 0;
    int64_t count = 0;
    SableTask **kept = tasks_keep(&count);
    for (int64_t i = 0; i < count && shown <= WATCHDOG_TASKS; i++) {
        if (!__atomic_load_n(&kept[i]->done, __ATOMIC_ACQUIRE) && print_task(kept[i], shown + 1) && ++shown > WATCHDOG_TASKS) {
            watchdog_line("more tasks are not shown\n");
        }
    }

    tasks_let_go(kept, count);
}

// Whether the frame's function has no name and is in the image that the
// program's code is in, the runtime's own.
static bool nameless_in_program(const void *frame, const FramePlace *place) {
#if defined(__wasi__)
    (void)frame;
    (void)place;
    return false;
#else
    const void *at = (const char *)frame - 1;
    return place->function[0] == '\0' && image_of(at) != NULL && image_of(at) == image_of((const void *)(uintptr_t)print_task);
#endif
}

// A thread's frames, the innermost first, if it is in the program's code: the
// pool's own threads, waiting for work, are counted and not shown. An
// optimized program on Windows, and one whose symbols are stripped, has no
// names for its own functions: a thread is in them there if it is in any of
// the program's image, and does not wait for work (#2024); one the runtime
// waits for a child or a name's address on is shown too.
static int watchdog_shown, watchdog_idle;

static void print_thread_frames(void **frames, int count, bool waits, uintptr_t thread) {
    (void)waits;
    static char lines[BACKTRACE_DEPTH][600];
    static FramePlace place;
    bool rests = thread_is_resting(thread);
    bool program = false;
    for (int i = 0; i < count; i++) {
        name_frame_placed(frames[i], lines[i], sizeof lines[i], &place);
        program = program || strncmp(lines[i], "sable.", 6) == 0 || strncmp(lines[i], "main ", 5) == 0 || (!rests && nameless_in_program(frames[i], &place));
    }

    if (!program) {
        watchdog_idle++;
        return;
    }

    watchdog_line("thread %d:\n", ++watchdog_shown);
    for (int i = 0; i < count; i++) {
        watchdog_line("  %2d  %s\n", i, lines[i]);
    }
}

static void print_stacks(void) {
    watchdog_shown = watchdog_idle = 0;
    each_thread_frames(print_thread_frames);
    if (watchdog_idle > 0) {
        watchdog_line("%d more thread%s in none of the program's code\n", watchdog_idle, watchdog_idle == 1 ? " is" : "s are");
    }

    print_waiting_tasks();
}

static void watchdog_main(void *argument) {
    (void)argument;
    mutex_lock(&watchdog_mutex);
    for (;;) {
        if (watchdog_until == 0) {
            condition_wait(&watchdog_changed, &watchdog_mutex, -1);
            continue;
        }

        int64_t now = sable_time_monotonic();
        if (now < watchdog_until) {
            condition_wait(&watchdog_changed, &watchdog_mutex, watchdog_until);
            continue;
        }

        if (sable_debugger_attached()) {
            // Looked at again, in case it leaves.
            watchdog_until = now + 1000000000;
            continue;
        }

        if (watchdog_told) {
            // Not the streams' own flush, which would wait for a thread that
            // is writing, this one's own among them.
            coverage_write();
            profile_write();
            terminal_restore();
            // Nor a loaded library's code, which may wait as well (#6321).
            stop_at_once(WATCHDOG_STATUS);
        }

        watchdog_told = true;
        SableTask *task = watchdog_task;
        watchdog_canceling = true;
        watchdog_say(watchdog_message, strlen(watchdog_message));
        mutex_unlock(&watchdog_mutex);
        print_stacks();
        mutex_lock(&watchdog_mutex);
        watchdog_say(watchdog_stacks.bytes, watchdog_stacks.length);
        watchdog_stacks.length = 0;
        int64_t most = time_after(WATCHDOG_WRITING);
        while (watchdog_writing && sable_time_monotonic() < most) {
            condition_wait(&watchdog_changed, &watchdog_mutex, most);
        }

        mutex_unlock(&watchdog_mutex);
        sable_task_cancel(task);
        mutex_lock(&watchdog_mutex);
        watchdog_canceling = false;
        condition_broadcast(&watchdog_changed);
        if (watchdog_until != 0) {
            watchdog_until = time_after(watchdog_grace);
        }
    }
}

// The program is to end within so many nanoseconds, and 'grace' more once the
// message has been written: 0 for no limit, the one before forgotten, and the
// running task, whose it was, canceled no more. The task lives until then.
// Where there are no threads there is no limit.
void sable_watchdog(int64_t nanoseconds, int64_t grace, const SableString *message) {
    static SpinLock making;
    spin_lock(&making);
    if (!watchdog_made && nanoseconds > 0) {
        mutex_init(&watchdog_mutex);
        condition_init(&watchdog_changed);
        watchdog_made = thread_start(watchdog_main, NULL);
    }

    bool usable = watchdog_made;
    spin_unlock(&making);
    if (!usable) {
        return;
    }

    char *copy = malloc((size_t)message->length + 1);
    if (copy == NULL) {
        sable_trap("out of memory");
    }

    memcpy(copy, message->bytes, (size_t)message->length);
    copy[message->length] = '\0';
    mutex_lock(&watchdog_mutex);
    while (watchdog_canceling) {
        condition_wait(&watchdog_changed, &watchdog_mutex, -1);
    }

    if (watchdog_told && watchdog_task == current_task) {
        __atomic_store_n(&current_task->canceled, false, __ATOMIC_SEQ_CST);
        __atomic_store_n(&current_task->cancel_held, false, __ATOMIC_SEQ_CST);
    }

    watchdog_task = current_task;
    watchdog_until = nanoseconds <= 0 ? 0 : time_after(nanoseconds);
    watchdog_grace = grace;
    watchdog_told = false;
    free(watchdog_message);
    watchdog_message = copy;
    condition_broadcast(&watchdog_changed);
    mutex_unlock(&watchdog_mutex);
}
