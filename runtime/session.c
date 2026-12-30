// The Sable runtime: the process a session's entries run in ('sable repl').
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- A session's process -------------------------------------------------------

// 'sable repl' compiles each entry to an image, a shared library of its own,
// and has a process it started load the image and run it there: what an entry
// made stays in that process for the entries after it. The process is an
// ordinary program (compiler/src/Driver/Repl/SessionBuild.sb) whose main
// calls sable_session_serve, linked with a table of every symbol of its own,
// its libraries' and its runtime's (sable_plugin_host, as a program that loads
// plugins has of its runtime's). An image is what a patch is (plugins.c): it
// asks for what it calls and does not define by name, once, as it is first
// needed. But its functions and its globals are its own, and stay: it has a
// table of them, by name, in which the images loaded after it find them.
// None is ever unloaded.
//
// What it is told comes a line at a time on the standard input it was started
// with, which the entries do not see (theirs is the terminal, or empty):
//
//     load <path>            an image, whose start is run
//     run <symbol> <path>    the same, then the function of it that is an entry
//     stop <n>               the entry that runs is to end, where it is the nth
//                            thing asked: one that has ended is not
//
// and the input's end is the process's. It answers on its standard output,
// among what the entries write there and in order with it, and says on its
// standard error too where an entry's end is. An answer is a 0x01, the word
// SABLE_SESSION gave (which no entry can guess, and none is shown), what it
// is, how many bytes follow the line, and those bytes:
//
//     ready, loaded, done    nothing follows
//     failed                 why the image could not be loaded
//     trap                   the trap's message, its place and the frames it
//                            was in, a NUL after each of the first two
//
// An entry is stopped where its own code is about to begin a function or go
// round a loop again (sable_session_poll, which the compiler puts there), by a
// trap that ends the entry as any other of its traps does; its tasks are
// canceled and stopped the same way. A call into a library that does not
// return, and a loop in one, cannot be: whoever asked ends the process then.

#if SABLE_CAN_JUMP
static struct {
    SpinLock lock;
    char word[64];

    // What was asked, in order, a line each; read by the main thread.
    char **lines;
    int64_t line_count, line_capacity;
    int32_t asked;

    // The entry that runs, numbered from 1, and whether one does.
    int32_t entry;
    bool running;

    // It is to end: asked to, or a task of its own trapped, how then in
    // 'trapped' (sable_panic_catch's lines).
    bool stopping;
    SableArray *trapped;

    // What the main thread waits for in an entry (Thread.blockOn).
    TaskBlock *block;

    // Once any entry was to end: sable_session_poll looks.
    int32_t raised;
} session;

// The images' own symbols, by name: open addressing, at most half full.
static struct {
    const SablePluginSymbol **slots;
    size_t capacity, count;
} session_symbols;

static size_t session_hash(const char *name) {
    uint64_t hash = 14695981039346656037u;
    for (; *name != 0; name++) {
        hash = (hash ^ (unsigned char)*name) * 1099511628211u;
    }

    return (size_t)(hash ^ (hash >> 32));
}

// Where a name is, or would go. Under session.lock.
static const SablePluginSymbol **session_slot(const char *name) {
    size_t at = session_hash(name) & (session_symbols.capacity - 1);
    while (session_symbols.slots[at] != NULL && strcmp(session_symbols.slots[at]->name, name) != 0) {
        at = (at + 1) & (session_symbols.capacity - 1);
    }

    return &session_symbols.slots[at];
}

static void session_add(const SablePluginSymbol *symbols, int64_t count) {
    spin_lock(&session.lock);
    size_t wanted = session_symbols.count + (size_t)count;
    if (session_symbols.capacity < wanted * 2) {
        const SablePluginSymbol **before = session_symbols.slots;
        size_t had = session_symbols.capacity;
        size_t capacity = had == 0 ? 256 : had;
        while (capacity < wanted * 2) {
            capacity *= 2;
        }

        session_symbols.slots = calloc(capacity, sizeof *session_symbols.slots);
        if (session_symbols.slots == NULL) {
            sable_trap("out of memory");
        }

        session_symbols.capacity = capacity;
        for (size_t i = 0; i < had; i++) {
            if (before[i] != NULL) {
                *session_slot(before[i]->name) = before[i];
            }
        }

        free(before);
    }

    for (int64_t i = 0; i < count; i++) {
        const SablePluginSymbol **slot = session_slot(symbols[i].name);
        session_symbols.count += *slot == NULL ? 1 : 0;
        *slot = &symbols[i];
    }

    spin_unlock(&session.lock);
}

static void *session_find(const char *name) {
    void *found = NULL;
    spin_lock(&session.lock);
    if (session_symbols.capacity > 0) {
        const SablePluginSymbol *symbol = *session_slot(name);
        found = symbol != NULL ? symbol->address : NULL;
    }

    spin_unlock(&session.lock);
    return found != NULL ? found : host_symbol(name);
}

static bool session_symbol(const void *at, const char **symbol, const void **start) {
    const void *image = session_symbols.count == 0 ? NULL : image_of(at);
    if (image == NULL) {
        return false;
    }

    const SablePluginSymbol *nearest = NULL;
    spin_lock(&session.lock);
    for (size_t i = 0; i < session_symbols.capacity; i++) {
        const SablePluginSymbol *each = session_symbols.slots[i];
        if (each != NULL && (const char *)each->address <= (const char *)at && (nearest == NULL || (const char *)each->address > (const char *)nearest->address)) {
            nearest = each;
        }
    }

    spin_unlock(&session.lock);
    if (nearest == NULL || image_of(nearest->address) != image) {
        return false;
    }

    *symbol = nearest->name;
    *start = nearest->address;
    return true;
}

// What an image asks for: an earlier image's, or the program's.
static void *session_lookup(const char *name) {
    void *found = session_find(name);
    if (found == NULL) {
        char message[512];
        snprintf(message, sizeof message, "this entry needs '%s', which the session's program does not have", name);
        sable_trap(message);
    }

    return found;
}

// ---- Answers -------------------------------------------------------------------

static void session_say(FILE *to, const char *what, const void *bytes, size_t count) {
    fprintf(to, "\x01%s %s %zu\n", session.word, what, count);
    if (count > 0) {
        fwrite(bytes, 1, count, to);
    }

    fflush(to);
}

// How an entry ended, or an image was loaded, on both streams: whoever reads
// has then read all it wrote before.
static void session_answer(const char *what, const void *bytes, size_t count) {
    session_say(stdout, what, bytes, count);
    session_say(stderr, "done", NULL, 0);
}

// What sable_panic_catch gave, as an answer has it; freed by the caller.
static char *session_trap_text(SableArray *lines, size_t *length) {
    SableString **given = (SableString **)lines->elements;
    size_t total = 0;
    for (int64_t i = 0; i < lines->count; i++) {
        total += (size_t)given[i]->length + 1;
    }

    char *text = malloc(total + 1);
    if (text == NULL) {
        sable_trap("out of memory");
    }

    size_t at = 0;
    for (int64_t i = 0; i < lines->count; i++) {
        memcpy(text + at, given[i]->bytes, (size_t)given[i]->length);
        at += (size_t)given[i]->length;
        text[at++] = i < 2 ? 0 : '\n';
    }

    *length = at;
    return text;
}

// ---- Entries -------------------------------------------------------------------

// The tasks an entry spawned, and theirs, are to end: each canceled, which
// wakes one that sleeps, and stopped where it next asks (its number made
// negative, which those it spawns take from it).
static void session_end_tasks(int32_t entry) {
    SableTask **found = NULL;
    size_t count = 0, capacity = 0;
    for (int i = 0; i < ALIVE_LISTS; i++) {
        AliveList *list = &alive_lists[i];
        spin_lock(&list->lock);
        for (SableTask *task = list->head; task != NULL; task = task->next_alive) {
            if (__atomic_load_n(&task->entry, __ATOMIC_RELAXED) != entry) {
                continue;
            }

            __atomic_store_n(&task->entry, -entry, __ATOMIC_RELAXED);
            // Kept while it is canceled, but for one being freed now.
            int32_t references = __atomic_load_n(&task->references, __ATOMIC_ACQUIRE);
            while (references > 0 && !__atomic_compare_exchange_n(&task->references, &references, references + 1, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            }

            if (references <= 0) {
                continue;
            }

            if (count == capacity) {
                capacity = capacity == 0 ? 16 : capacity * 2;
                found = realloc(found, capacity * sizeof *found);
                if (found == NULL) {
                    sable_trap("out of memory");
                }
            }

            found[count++] = task;
        }

        spin_unlock(&list->lock);
    }

    for (size_t i = 0; i < count; i++) {
        sable_task_cancel(found[i]);
        task_release(found[i]);
    }

    free(found);
}

// The entry that runs is to end: it looks as its code next asks
// (sable_session_poll), or, where it waits for a task, now.
static void session_raise(void) {
    __atomic_store_n(&session.raised, 1, __ATOMIC_SEQ_CST);
    if (session.block != NULL) {
        __atomic_store_n(&session.block->done, 1, __ATOMIC_SEQ_CST);
    }
}

// By the thread that reads what is asked.
static void session_stop(int32_t entry) {
    spin_lock(&session.lock);
    bool running = session.running && session.entry == entry;
    if (running) {
        session.stopping = true;
        session_raise();
    }

    spin_unlock(&session.lock);
    if (running) {
        wake_main();
        session_end_tasks(entry);
    }
}

// A task trapped (step): the entry it is of, if it runs still, ends as if it
// had; else it is said.
static void session_task_trapped(SableTask *task, SableArray *lines) {
    int32_t entry = __atomic_load_n(&task->entry, __ATOMIC_RELAXED);
    if (entry < 0) {
        // Stopped, as it was to be.
        sable_release(lines);
        return;
    }

    spin_lock(&session.lock);
    bool ends = session.running && entry == session.entry && !session.stopping;
    if (ends) {
        session.stopping = true;
        session.trapped = lines;
        session_raise();
    }

    spin_unlock(&session.lock);
    if (ends) {
        wake_main();
        session_end_tasks(entry);
        return;
    }

    SableString **given = (SableString **)lines->elements;
    fprintf(stderr, "a task an earlier entry left running trapped: %.*s\n", (int)given[0]->length, given[0]->bytes);
    fflush(stderr);
    sable_release(lines);
}

typedef struct {
    SableTask *task;
    bool finished;
} SessionStep;

static void session_step_code(void *context) {
    SessionStep *step = context;
    if (step->task->frame == NULL) {
        step->task->frame = step->task->start(step->task->context);
    }

    step->finished = step->task->resume(step->task->frame);
}

// step's resumption of a task, a trap in it caught: false where it trapped,
// and the task is never resumed again. What it held is leaked.
static bool session_resume(SableTask *task, bool *finished) {
    SessionStep step = { task, false };
    SableArray *lines = sable_panic_catch(session_step_code, &step);
    *finished = step.finished;
    if (lines != NULL) {
        session_task_trapped(task, lines);
    }

    return lines == NULL;
}

// The main thread waits in an entry for a task (Thread.blockOn): from the
// first to the second, session_raise ends the wait.
static void session_blocks(TaskBlock *block) {
    spin_lock(&session.lock);
    session.block = block;
    if (session.stopping) {
        session_raise();
    }

    spin_unlock(&session.lock);
}

static void session_unblocked(void) {
    spin_lock(&session.lock);
    session.block = NULL;
    bool stopping = session.stopping;
    spin_unlock(&session.lock);
    if (stopping) {
        sable_trap_at("interrupted", "");
    }
}

// How near the end of the thread's stack an entry's function may begin: what
// it calls of the libraries, and the trap that says so, have that much.
enum { SESSION_STACK_LEFT = 192 * 1024 };

static _Thread_local uintptr_t session_floor;

// Called by an entry's code as each of its functions begins, and as a loop in
// one goes round.
void sable_session_poll(void) {
    uintptr_t floor = session_floor;
    if (__builtin_expect(floor == 0, 0)) {
        floor = session_floor = stack_floor() + SESSION_STACK_LEFT;
    }

    if (__builtin_expect((uintptr_t)__builtin_frame_address(0) < floor, 0)) {
        sable_trap_at("stack overflow: calls nested too deeply", "");
    }

    if (__builtin_expect(__atomic_load_n(&session.raised, __ATOMIC_RELAXED) == 0, 1)) {
        return;
    }

    bool ends = on_main_thread && current_task == &main_task
        ? __atomic_load_n(&session.stopping, __ATOMIC_ACQUIRE)
        : current_task != NULL && __atomic_load_n(&current_task->entry, __ATOMIC_RELAXED) < 0;

    // Not out of work of the runtime's own (a parallel loop's), which nothing
    // can be thrown out of: the loop's caller looks again.
    if (ends && panic_catches != NULL && panic_catches->barrier == panic_barrier) {
        sable_trap_at("interrupted", "");
    }
}

// An image loaded, its start run, and its symbols there to be found; false
// where it could not be, which is answered.
static bool session_load(const char *path) {
    char *message = NULL;
    void *start = NULL, *symbols = NULL, *count = NULL;
    void *library = library_open(path, LIBRARY_STAYS, &message);
    if (library == NULL || !library_symbol(library, "sable_plugin_start", &start, &message) || !library_symbol(library, "sable_session_symbols", &symbols, &message)
        || !library_symbol(library, "sable_session_symbol_count", &count, &message)) {
        const char *why = message != NULL ? message : "it is no entry's image";
        session_answer("failed", why, strlen(why));
        free(message);
        return false;
    }

    session_add(symbols, *(const int64_t *)count);
    if (!images_begin()) {
        session_answer("failed", plugin_message, strlen(plugin_message));
        return false;
    }

    ((void (*)(void *(*)(const char *)))start)(session_lookup);
    images_end();
    return true;
}

typedef struct {
    const char *symbol, *path;
    bool failed;
} SessionRun;

static void session_run_code(void *context) {
    SessionRun *run = context;
    if (!session_load(run->path)) {
        run->failed = true;
        return;
    }

    if (run->symbol != NULL) {
        ((void (*)(void))session_lookup(run->symbol))();
    }
}

static void session_run(const char *symbol, const char *path) {
    spin_lock(&session.lock);
    session.entry++;
    session.stopping = false;
    session.running = true;
    spin_unlock(&session.lock);
    __atomic_store_n(&main_task.entry, session.entry, __ATOMIC_RELAXED);

    SessionRun run = { symbol, path, false };
    SableArray *lines = sable_panic_catch(session_run_code, &run);

    spin_lock(&session.lock);
    session.running = false;
    session.block = NULL;
    SableArray *trapped = session.trapped;
    session.trapped = NULL;
    spin_unlock(&session.lock);
    if (trapped != NULL) {
        // A task's trap ended it, unless it had ended by then.
        sable_release(lines);
        lines = trapped;
    }

    if (run.failed) {
        return;
    }

    if (lines == NULL) {
        session_answer(symbol != NULL ? "done" : "loaded", NULL, 0);
        return;
    }

    size_t length = 0;
    char *text = session_trap_text(lines, &length);
    session_answer("trap", text, length);
    free(text);
    sable_release(lines);
}

// ---- What is asked -------------------------------------------------------------

static void session_heard(const char *line, size_t length) {
    char *copy = malloc(length + 1);
    if (copy == NULL) {
        sable_trap("out of memory");
    }

    memcpy(copy, line, length);
    copy[length] = 0;
    if (strncmp(copy, "stop ", 5) == 0) {
        session_stop((int32_t)strtol(copy + 5, NULL, 10));
        free(copy);
        return;
    }

    spin_lock(&session.lock);
    if (session.line_count == session.line_capacity) {
        session.line_capacity = session.line_capacity == 0 ? 8 : session.line_capacity * 2;
        session.lines = realloc(session.lines, (size_t)session.line_capacity * sizeof *session.lines);
        if (session.lines == NULL) {
            sable_trap("out of memory");
        }
    }

    session.lines[session.line_count++] = copy;
    __atomic_store_n(&session.asked, 1, __ATOMIC_SEQ_CST);
    spin_unlock(&session.lock);
    wake_main();
}

static void session_listen(void *argument) {
    int input = (int)(intptr_t)argument;
    char *line = NULL;
    size_t length = 0, capacity = 0;
    char bytes[4096];
    for (;;) {
        int64_t got = session_read(input, bytes, sizeof bytes);
        if (got <= 0) {
            // No one asks any more: whoever did has ended, or is done.
            fflush(stdout);
            fflush(stderr);
            terminal_restore();
            // In the midst of whatever the program does, and so with none of
            // a loaded library's code (#6561).
            stop_at_once(0);
        }

        for (int64_t i = 0; i < got; i++) {
            if (bytes[i] == '\n') {
                session_heard(line, length);
                length = 0;
                continue;
            }

            if (length == capacity) {
                capacity = capacity == 0 ? 256 : capacity * 2;
                line = realloc(line, capacity);
                if (line == NULL) {
                    sable_trap("out of memory");
                }
            }

            line[length++] = bytes[i];
        }
    }
}

// The next line asked. The main actor's tasks run meanwhile, and that every
// other waits too is no fault while an entry may still come.
static char *session_next(void) {
    __atomic_fetch_add(&waits.background_waiting, 1, __ATOMIC_SEQ_CST);
    __atomic_fetch_add(&waits.background_changes, 1, __ATOMIC_SEQ_CST);
    main_loop(NULL, &session.asked);
    __atomic_fetch_sub(&waits.background_waiting, 1, __ATOMIC_SEQ_CST);
    __atomic_fetch_add(&waits.background_changes, 1, __ATOMIC_SEQ_CST);

    spin_lock(&session.lock);
    char *line = session.lines[0];
    session.line_count--;
    memmove(&session.lines[0], &session.lines[1], (size_t)session.line_count * sizeof *session.lines);
    if (session.line_count == 0) {
        __atomic_store_n(&session.asked, 0, __ATOMIC_SEQ_CST);
    }

    spin_unlock(&session.lock);
    return line;
}

// What the session's program's main is: never returns.
void sable_session_serve(void) {
    char *word = environment_variable("SABLE_SESSION");
    if (word == NULL) {
        sable_trap("this program is 'sable repl''s: it runs a session's entries");
    }

    snprintf(session.word, sizeof session.word, "%s", word);
    free(word);
    set_environment_variable("SABLE_SESSION", NULL);
    char *terminal = environment_variable("SABLE_SESSION_TERMINAL");
    int input = session_input(terminal != NULL);
    standard_input_replaced = terminal == NULL;
    free(terminal);
    set_environment_variable("SABLE_SESSION_TERMINAL", NULL);
    if (input < 0 || !thread_start_sized(session_listen, (void *)(intptr_t)input, 0)) {
        sable_trap("a session's program cannot read what it is asked");
    }

    session_serving = true;
    session_say(stdout, "ready", NULL, 0);
    for (;;) {
        char *line = session_next();
        if (strncmp(line, "load ", 5) == 0) {
            session_run(NULL, line + 5);
        } else if (strncmp(line, "run ", 4) == 0) {
            char *path = strchr(line + 4, ' ');
            if (path != NULL) {
                *path = 0;
                session_run(line + 4, path + 1);
            }
        }

        free(line);
    }
}
#else
// WASI has neither processes nor libraries to load, nor a trap that is caught.
static bool session_resume(SableTask *task, bool *finished) {
    *finished = task->resume(task->frame);
    return true;
}

static void session_blocks(TaskBlock *block) {
    (void)block;
}

static void session_unblocked(void) {
}

void sable_session_poll(void) {
}

void sable_session_serve(void) {
    sable_trap("'sable repl' runs no entries under WASI");
}
#endif
