// The Sable runtime: diagnostics — the program's events, kept while a tool
// traces it, and the endpoint 'sable diag' reads counters, events and the
// heap from (Sable.Diagnostics' EventSource; docs/06 §6.4, "Runtime
// diagnostics").
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Events ----------------------------------------------------------------

int64_t sable_task_statistic(int64_t which);

// While a tool traces the program ('sable diag trace'), each event an
// EventSource writes is kept here, as a line of the Chrome trace format's
// JSON, until the tool takes them; at most EVENTS_MOST bytes, the rest
// dropped and counted. With no tool tracing, an event costs one load.
static bool events_on;
static SpinLock events_lock;
static Buffer events;
static int64_t events_dropped;
enum { EVENTS_MOST = 64 << 20 };

bool sable_diagnostics_tracing(void) {
    return __atomic_load_n(&events_on, __ATOMIC_ACQUIRE);
}

// Bytes as a JSON string, quoted and escaped.
static void json_text(Buffer *out, const char *bytes, size_t length) {
    static const char hex[] = "0123456789abcdef";
    buffer_add(out, "\"", 1);
    size_t from = 0;
    for (size_t i = 0; i < length; i++) {
        unsigned char c = (unsigned char)bytes[i];
        if (c >= 0x20 && c != '"' && c != '\\') {
            continue;
        }

        buffer_add(out, bytes + from, i - from);
        char escaped[6] = { '\\', (char)c, 0, 0, 0, 0 };
        size_t size = 2;
        if (c == '\n') {
            escaped[1] = 'n';
        } else if (c == '\r') {
            escaped[1] = 'r';
        } else if (c == '\t') {
            escaped[1] = 't';
        } else if (c < 0x20) {
            escaped[1] = 'u';
            escaped[2] = '0';
            escaped[3] = '0';
            escaped[4] = hex[c >> 4];
            escaped[5] = hex[c & 15];
            size = 6;
        }

        buffer_add(out, escaped, size);
        from = i + 1;
    }

    buffer_add(out, bytes + from, length - from);
    buffer_add(out, "\"", 1);
}

// The next field of an event as EventSource writes it: how many bytes it is
// of, a ':' and the bytes, so that no text is taken for the end of one.
static bool event_field(const char **at, const char *end, const char **field, size_t *length) {
    size_t count = 0;
    const char *from = *at;
    while (from < end && *from >= '0' && *from <= '9') {
        count = count * 10 + (size_t)(*from++ - '0');
    }

    if (from == *at || from == end || *from != ':' || count > (size_t)(end - from - 1)) {
        return false;
    }

    *field = from + 1;
    *length = count;
    *at = from + 1 + count;
    return true;
}

// An event: its source, its name and its attributes, each a key and a
// value whose first letter says its kind ('s' text, 'i' an integer, 'f' a
// number, 'b' true or false, 'j' JSON), each a field (event_field). Kept as an instant
// event of the thread that wrote it, in microseconds of the monotonic clock.
void sable_diagnostics_event(const SableString *fields) {
    if (!__atomic_load_n(&events_on, __ATOMIC_ACQUIRE)) {
        return;
    }

    const char *at = fields->bytes, *end = fields->bytes + fields->length;
    const char *source, *name;
    size_t source_length, name_length;
    if (!event_field(&at, end, &source, &source_length) || !event_field(&at, end, &name, &name_length)) {
        return;
    }

    Buffer line = { 0 };
    char head[160];
    int64_t now = sable_time_monotonic();
    snprintf(head, sizeof head, "{\"ph\":\"i\",\"s\":\"t\",\"ts\":%lld.%03lld,\"pid\":%lld,\"tid\":%lld,\"cat\":",
        (long long)(now / 1000), (long long)(now % 1000), (long long)process_id(), (long long)current_thread()->index);
    buffer_text(&line, head);
    json_text(&line, source, source_length);
    buffer_text(&line, ",\"name\":");
    json_text(&line, name, name_length);
    buffer_text(&line, ",\"args\":{");
    const char *key, *value;
    size_t key_length, value_length;
    bool first = true;
    while (event_field(&at, end, &key, &key_length) && event_field(&at, end, &value, &value_length)) {
        if (!first) {
            buffer_text(&line, ",");
        }

        first = false;
        json_text(&line, key, key_length);
        buffer_text(&line, ":");
        if (value_length > 1 && (value[0] == 'i' || value[0] == 'f' || value[0] == 'j')) {
            buffer_add(&line, value + 1, value_length - 1);
        } else if (value_length > 1 && value[0] == 'b') {
            buffer_text(&line, value[1] == 't' ? "true" : "false");
        } else {
            json_text(&line, value_length > 0 ? value + 1 : value, value_length > 0 ? value_length - 1 : 0);
        }
    }

    buffer_text(&line, "}}\n");
    spin_lock(&events_lock);
    if (events.length + line.length <= EVENTS_MOST) {
        buffer_add(&events, line.bytes, line.length);
    } else {
        events_dropped++;
    }

    spin_unlock(&events_lock);
    free(line.bytes);
}

// without_link, for the tests: the frames as the digits of a hexadecimal
// number, the innermost first, and those that are left.
int64_t sable_diagnostics_frames_for_tests(int64_t digits, int64_t link, bool within) {
    void *frames[16];
    int count = 0;
    for (int shift = 60; shift >= 0; shift -= 4) {
        uintptr_t digit = (uintptr_t)((uint64_t)digits >> shift) & 15;
        if (digit != 0 || count > 0) {
            frames[count++] = (void *)digit;
        }
    }

    count = without_link(frames, count, (const void *)(uintptr_t)link, within);
    int64_t left = 0;
    for (int i = 0; i < count; i++) {
        left = left * 16 + (int64_t)(uintptr_t)frames[i];
    }

    return left;
}

#if SABLE_RUNTIME_STANDARD
// ---- Samples ---------------------------------------------------------------

// While a trace asks for them ("trace-start <microseconds>"), a thread of
// its own takes the frames of every other thread every so often
// (each_thread_frames, as the watchdog does) and keeps them as addresses:
// "sample", the time in microseconds, and the frames, the innermost first,
// in hexadecimal, tab-separated; "waiting" in place of "sample" for a thread
// that was blocked in the system, or is the runtime's own for the tool
// (each_thread_frames). They are named once each as the trace
// stops (frame_write). Every thread is sampled, waiting
// or not: what each is in, by the clock.
//
// The same thread ends a trace whose tool has gone: one that took what was
// kept ("trace-take") and has not for TRACE_IDLE. A tool that never takes, as
// those before 0.11 did not, is waited for without end.
static Buffer samples;
enum { SAMPLES_MOST = 64 << 20 };
static const int64_t TRACE_IDLE = 60000000000;

static PlatformMutex trace_mutex;      // made as the endpoint is
static PlatformCondition trace_changed;
static bool trace_watched;             // whether the thread runs
static int64_t trace_interval;         // between samples, in nanoseconds: 0 for none
static int64_t trace_taken;            // when what was kept was last taken: 0 for never

static int64_t trace_round;            // when the samples being taken were, in microseconds

static void sample_told(void **frames, int count, bool waits, uintptr_t thread) {
    (void)thread;
    char text[40];
    Buffer line = { 0 };
    snprintf(text, sizeof text, "%s\t%lld", waits ? "waiting" : "sample", (long long)trace_round);
    buffer_text(&line, text);
    for (int i = 0; i < count; i++) {
        snprintf(text, sizeof text, "\t%llx", (unsigned long long)(uintptr_t)frames[i]);
        buffer_text(&line, text);
    }

    buffer_text(&line, "\n");
    spin_lock(&events_lock);
    if (samples.length + line.length <= SAMPLES_MOST) {
        buffer_add(&samples, line.bytes, line.length);
    } else {
        events_dropped++;
    }

    spin_unlock(&events_lock);
    free(line.bytes);
}

// Nothing kept: what was, given back.
static void trace_forget(void) {
    spin_lock(&events_lock);
    Buffer kept = events, sampled = samples;
    events = (Buffer){ 0 };
    samples = (Buffer){ 0 };
    spin_unlock(&events_lock);
    free(kept.bytes);
    free(sampled.bytes);
}

static void trace_run(void *argument) {
    (void)argument;
    serves_tool(true);
    int64_t next = 0; // the next sample's time
    mutex_lock(&trace_mutex);
    while (__atomic_load_n(&events_on, __ATOMIC_ACQUIRE)) {
        int64_t now = sable_time_monotonic();
        if (trace_taken != 0 && now - trace_taken >= TRACE_IDLE) {
            __atomic_store_n(&events_on, false, __ATOMIC_RELEASE);
            trace_forget();
            break;
        }

        if (trace_interval == 0) {
            condition_wait(&trace_changed, &trace_mutex, trace_taken == 0 ? -1 : trace_taken + TRACE_IDLE);
            continue;
        }

        // Slept rather than waited for: a condition's wait may be of whole
        // ticks of the system's clock. In parts, so that the end is soon seen.
        int64_t interval = trace_interval;
        mutex_unlock(&trace_mutex);
        if (now >= next) {
            // One time for them all, by which the tool knows what was taken
            // together, and so for how long each stands.
            trace_round = now / 1000;
            each_thread_frames(sample_told);
            // Due an interval after this one was, however long it took: at
            // once where that is over, and no more than one is made up for.
            next = (next == 0 ? now : next) + interval;
            now = sable_time_monotonic();
            next = next > now ? next : now;
        }

        sable_time_sleep(next - now < 50000000 ? next - now : 50000000);
        mutex_lock(&trace_mutex);
    }

    serves_tool(false);
    trace_watched = false;
    condition_broadcast(&trace_changed);
    mutex_unlock(&trace_mutex);
}

// The trace ended, if there is one, and what it kept left.
static void trace_end(void) {
    mutex_lock(&trace_mutex);
    __atomic_store_n(&events_on, false, __ATOMIC_RELEASE);
    condition_broadcast(&trace_changed);
    mutex_unlock(&trace_mutex);
}

// A trace begun, every thread's frames taken every so many microseconds, 0
// for never. One before it that no tool stopped ends: its tool has gone.
static void trace_begin(int64_t interval) {
    trace_end();
    mutex_lock(&trace_mutex);
    while (trace_watched) {
        condition_wait(&trace_changed, &trace_mutex, -1);
    }

    trace_forget();
    trace_interval = interval <= 0 ? 0 : (interval < 100 ? 100 : interval < INT64_MAX / 1000000 ? interval : INT64_MAX / 1000000) * 1000;
    trace_taken = 0;
    __atomic_store_n(&events_on, true, __ATOMIC_RELEASE);
    trace_watched = thread_start_sized(trace_run, NULL, 256 * 1024);
    mutex_unlock(&trace_mutex);
}

// The addresses named so far: a hash table by address, half empty at least.
typedef struct NamedFrames {
    size_t count, capacity;
    uintptr_t *slots; // 0: free
    bool nothing;     // whether 0 was named
} NamedFrames;

static uintptr_t *frame_slot(const NamedFrames *frames, uintptr_t frame) {
    uint64_t at = (uint64_t)frame * 0x9E3779B97F4A7C15u;
    at ^= at >> 32;
    while (frames->slots[at & (frames->capacity - 1)] != 0 && frames->slots[at & (frames->capacity - 1)] != frame) {
        at++;
    }

    return &frames->slots[at & (frames->capacity - 1)];
}

// Whether the frame is not among them yet: it is now.
static bool frame_added(NamedFrames *frames, uintptr_t frame) {
    if (frame == 0) {
        bool added = !frames->nothing;
        frames->nothing = true;
        return added;
    }

    if (frames->count * 2 >= frames->capacity) {
        NamedFrames grown = *frames;
        grown.capacity = frames->capacity == 0 ? 1024 : frames->capacity * 2;
        grown.slots = calloc(grown.capacity, sizeof *grown.slots);
        if (grown.slots == NULL) {
            sable_trap("out of memory");
        }

        for (size_t i = 0; i < frames->capacity; i++) {
            if (frames->slots[i] != 0) {
                *frame_slot(&grown, frames->slots[i]) = frames->slots[i];
            }
        }

        free(frames->slots);
        *frames = grown;
    }

    uintptr_t *slot = frame_slot(frames, frame);
    if (*slot == frame) {
        return false;
    }

    *slot = frame;
    frames->count++;
    return true;
}

// A field of an answer's line: text without the characters that end one.
static void field_add(Buffer *out, char *text) {
    for (char *c = text; *c != '\0'; c++) {
        if (*c == '\t' || *c == '\n') {
            *c = ' ';
        }
    }

    buffer_text(out, text);
}

// A frame named: "frame", 'key' and its name (name_frame's), and where its
// function is known, "place", 'key', the function, the offset in it, and its
// file, line and column, empty and 0 where they are not known (#6475). 'key'
// ends with a tab, or is empty.
static void frame_write(Buffer *out, void *frame, const char *key) {
    char name[600], number[80];
    FramePlace place;
    name_frame_placed(frame, name, sizeof name, &place);
    buffer_text(out, "frame\t");
    buffer_text(out, key);
    field_add(out, name);
    buffer_text(out, "\n");
    if (place.function[0] == '\0') {
        return;
    }

    buffer_text(out, "place\t");
    buffer_text(out, key);
    field_add(out, place.function);
    snprintf(number, sizeof number, "\t%lld\t", (long long)place.offset);
    buffer_text(out, number);
    field_add(out, place.file);
    snprintf(number, sizeof number, "\t%llu\t%llu\n", (unsigned long long)place.line, (unsigned long long)place.column);
    buffer_text(out, number);
}

// The samples kept, each frame they hold named once (frame_write, by its
// address in hexadecimal), then the samples.
static void samples_write(Buffer *out, Buffer taken) {
    NamedFrames named = { 0 };
    for (size_t at = 0; at < taken.length;) {
        char *end = memchr(taken.bytes + at, '\n', taken.length - at);
        size_t stop = end == NULL ? taken.length : (size_t)(end - taken.bytes);
        // The fields after the time: the frames.
        char *field = memchr(taken.bytes + at, '\t', stop - at);
        field = field == NULL ? NULL : memchr(field + 1, '\t', (size_t)(taken.bytes + stop - field - 1));
        while (field != NULL && field < taken.bytes + stop) {
            void *frame = (void *)(uintptr_t)strtoull(field + 1, NULL, 16);
            if (frame_added(&named, (uintptr_t)frame)) {
                char key[24];
                snprintf(key, sizeof key, "%llx\t", (unsigned long long)(uintptr_t)frame);
                frame_write(out, frame, key);
            }

            field = memchr(field + 1, '\t', (size_t)(taken.bytes + stop - field - 1));
        }

        at = stop + 1;
    }

    free(named.slots);
    buffer_add(out, taken.bytes != NULL ? taken.bytes : "", taken.length);
}

// ---- Threads ---------------------------------------------------------------

// Every thread's frames but the endpoint's, named: "thread" and its number
// among them, and "waiting" after it for one that is (each_thread_frames),
// then each, the innermost first (frame_write).
static Buffer *threads_out;
static int threads_told;

static void thread_told(void **frames, int count, bool waits, uintptr_t thread) {
    (void)thread;
    char line[48];
    snprintf(line, sizeof line, "thread\t%d%s\n", threads_told++, waits ? "\twaiting" : "");
    buffer_text(threads_out, line);
    for (int i = 0; i < count; i++) {
        frame_write(threads_out, frames[i], "");
    }
}

static void threads_write(Buffer *out) {
    threads_out = out;
    threads_told = 0;
    each_thread_frames(thread_told);
    threads_out = NULL;
}

// The events and the samples kept, taken: the events, then the samples'
// frames and the samples (samples_write).
static Buffer trace_take(void) {
    mutex_lock(&trace_mutex);
    trace_taken = sable_time_monotonic();
    condition_broadcast(&trace_changed);
    mutex_unlock(&trace_mutex);
    spin_lock(&events_lock);
    Buffer out = events;
    Buffer taken = samples;
    events = (Buffer){ 0 };
    samples = (Buffer){ 0 };
    spin_unlock(&events_lock);
    samples_write(&out, taken);
    free(taken.bytes);
    return out;
}

// ---- Counters --------------------------------------------------------------

// Counting for a tool: from its first "counters" until COUNTING_HOLD, or the
// seconds it says, after its last, when a thread that waits for that ends it
// (#6476). Each count is an atomic add at a counter every thread shares, which
// a program is not to go on paying for once nobody reads it.
static const int64_t COUNTING_HOLD = 10, COUNTING_MOST = 3600; // seconds
static PlatformMutex counting_mutex; // made as the endpoint is
static PlatformCondition counting_changed;
static int64_t counting_until;

static void counting_run(void *argument) {
    (void)argument;
    serves_tool(true);
    mutex_lock(&counting_mutex);
    while (sable_time_monotonic() < counting_until) {
        condition_wait(&counting_changed, &counting_mutex, counting_until);
    }

    serves_tool(false);
    counting_set(&counting_lent, false);
    mutex_unlock(&counting_mutex);
}

static void counting_ask(int64_t seconds) {
    seconds = seconds < 1 ? 1 : seconds < COUNTING_MOST ? seconds : COUNTING_MOST;
    mutex_lock(&counting_mutex);
    int64_t until = sable_time_monotonic() + seconds * 1000000000;
    counting_until = !counting_lent || until > counting_until ? until : counting_until;
    if (!counting_lent) {
        if (!sable_counting) {
            tasks_count_from_now();
        }

        // Where no thread can be had to end it, it goes on.
        counting_set(&counting_lent, true);
        (void)thread_start_sized(counting_run, NULL, 64 * 1024);
    }

    mutex_unlock(&counting_mutex);
}

// What 'sable diag counters' shows, a "name value" line each: the memory
// manager's (MemoryStatistics) and the executor's (TaskStatistics); not
// 'counted', those alone that are kept whether or not anything is counted.
static void counters_write(Buffer *out, bool counted) {
    static const struct {
        const char *name;
        bool memory;
        int which;
        bool counted; // only while sable_counting
    } counters[] = {
        { "memory.allocations", true, 0 },
        { "memory.live_objects", true, 1 },
        { "memory.bytes_allocated", true, 7, true },
        { "memory.retains", true, 2, true },
        { "memory.releases", true, 3, true },
        { "memory.resident_bytes", true, 12 },
        { "memory.peak_resident_bytes", true, 13 },
        { "memory.slabs_held", true, 4 },
        { "memory.native_allocations", true, 8, true },
        { "memory.native_bytes", true, 9, true },
        { "tasks.spawned", false, 0 },
        { "tasks.alive", false, 1 },
        { "tasks.most_alive", false, 2, true },
        { "tasks.workers", false, 3 },
        { "tasks.queued", false, 4 },
        { "tasks.stolen", false, 5, true },
        { "tasks.sleeping", false, 9 },
        { "reactor.wakes", false, 6, true },
        { "reactor.sources", false, 7 },
        { "reactor.waiting", false, 8 },
    };
    for (size_t i = 0; i < sizeof counters / sizeof counters[0]; i++) {
        if (counters[i].counted && !counted) {
            continue;
        }

        int64_t value = counters[i].memory ? sable_memory_statistic(counters[i].which) : sable_task_statistic(counters[i].which);
        char line[96];
        snprintf(line, sizeof line, "%s %lld\n", counters[i].name, (long long)value);
        buffer_text(out, line);
    }

    // And when they were read, in the events' time (a tool's trace places
    // its samples of them by it).
    char line[96];
    snprintf(line, sizeof line, "events.dropped %lld\nclock.microseconds %lld\n", (long long)__atomic_load_n(&events_dropped, __ATOMIC_RELAXED),
        (long long)(sable_time_monotonic() / 1000));
    buffer_text(out, line);
}

// ---- The endpoint ----------------------------------------------------------

// With SABLE_DIAGNOSTICS set (to anything but "" or "0"), the program
// listens, from its start to its end, on a local endpoint named for its pid
// (diagnostics_listen) — like .NET's diagnostics IPC — and a thread of its
// own answers one command a connection, a line each, then "end" in a line of
// its own, by which a tool knows that the answer is whole, and hangs up:
//
//     counters      the counters, a "name value" line each. Retains, releases,
//                   bytes and what the executor does are counted from the
//                   first until ten seconds after the last (counting_ask);
//                   with a number after it, that many seconds, as a tool that
//                   asks seldom gives; "counters uncounted", only those that
//                   need no counting, which starts none
//     trace-start   events kept from now on: "ok"; with a number after it,
//                   every thread's frames sampled every that many
//                   microseconds too (100 at least). A trace before it that
//                   was not stopped ends
//     trace-take    the events and samples kept since the start or the
//                   last take, as trace-stop gives them; tracing goes on,
//                   so that a tool keeps what it took if the program ends,
//                   until none has taken for a minute: its tool has gone, and
//                   the trace ends with nothing kept
//     trace-stop    the events kept since, a line of JSON each, then the
//                   samples' frames and the samples (samples_write);
//                   tracing stops
//     heap          the objects alive by type, a "type<TAB>count<TAB>name"
//                   line each, and their bytes, or "unavailable" without
//                   SABLE_CHECK_LEAKS (leaks.c's heap_snapshot)
//     heap-retained the same, and the objects that keep the most alive
//     tasks         every task alive: its parent, what it is doing, what it
//                   waits for, and its async calls (tasks.c's tasks_write)
//     threads       every thread's frames but the endpoint's, named
//                   (threads_write)
//
// Anything else is answered "unknown command". A client that has not sent its
// command, or has taken nothing of the answer, for DIAGNOSTICS_PATIENCE is hung
// up on, so that it does not keep the next from being answered. On WASI there is no endpoint,
// and the program says so as it starts.
enum { DIAGNOSTICS_PATIENCE = 3000 }; // milliseconds: less than 'sable diag' waits to be taken
static char diagnostics_path[512];
static intptr_t diagnostics_listener = -1;

static void diagnostics_answer(intptr_t connection) {
    char command[64];
    size_t length = 0;
    int64_t until = sable_time_monotonic() + DIAGNOSTICS_PATIENCE * INT64_C(1000000);
    while (length < sizeof command - 1) {
        // What is left of it for the whole command, however it comes.
        int64_t left = (until - sable_time_monotonic()) / 1000000;
        int64_t got = left <= 0 ? -1 : diagnostics_read(connection, command + length, sizeof command - 1 - length, (int)left);
        if (got < 0) {
            diagnostics_hang_up(connection);
            return;
        }

        if (got == 0) {
            break;
        }

        length += (size_t)got;
        if (memchr(command, '\n', length) != NULL) {
            break;
        }
    }

    command[length] = '\0';
    char *end = strpbrk(command, "\r\n");
    if (end != NULL) {
        *end = '\0';
    }

    Buffer out = { 0 };
    if (strcmp(command, "counters uncounted") == 0) {
        counters_write(&out, false);
    } else if (strncmp(command, "counters", 8) == 0 && (command[8] == '\0' || command[8] == ' ')) {
        counting_ask(command[8] == ' ' ? strtoll(command + 9, NULL, 10) : COUNTING_HOLD);
        counters_write(&out, true);
    } else if (strncmp(command, "trace-start", 11) == 0 && (command[11] == '\0' || command[11] == ' ')) {
        trace_begin(command[11] == ' ' ? strtoll(command + 12, NULL, 10) : 0);
        buffer_text(&out, "ok\n");
    } else if (strcmp(command, "trace-take") == 0) {
        out = trace_take();
    } else if (strcmp(command, "trace-stop") == 0) {
        trace_end();
        out = trace_take();
    } else if (strcmp(command, "threads") == 0) {
        threads_write(&out);
    } else if (strcmp(command, "tasks") == 0) {
        tasks_write(&out);
    } else if (strcmp(command, "heap") == 0 || strcmp(command, "heap-retained") == 0) {
        heap_snapshot(&out, strcmp(command, "heap-retained") == 0);
    } else {
        buffer_text(&out, "unknown command\n");
    }

    if (out.length > 0 && out.bytes[out.length - 1] != '\n') {
        buffer_text(&out, "\n");
    }

    buffer_text(&out, "end\n");
    diagnostics_write(connection, out.bytes, out.length, DIAGNOSTICS_PATIENCE);
    free(out.bytes);
    diagnostics_hang_up(connection);
}

// One connection after another. Where none can be taken, as while the program
// is out of descriptors, it is tried again after a while, longer each time.
static void diagnostics_serve(void *argument) {
    (void)argument;
    serves_tool(true);
    const int64_t least = 1000000, most = 1000000000;
    int64_t pause = least;
    for (;;) {
        intptr_t connection = diagnostics_accept(diagnostics_listener);
        if (connection == DIAGNOSTICS_BROKEN) {
            return;
        }

        if (connection < 0) {
            sable_time_sleep(pause);
            pause = pause * 2 < most ? pause * 2 : most;
            continue;
        }

        pause = least;
        diagnostics_answer(connection);
    }
}

static void diagnostics_stop(void) {
    if (diagnostics_listener >= 0) {
        diagnostics_unlisten(diagnostics_path);
    }
}

static void diagnostics_start(void) {
    const char *wanted = getenv("SABLE_DIAGNOSTICS");
    if (wanted == NULL || wanted[0] == '\0' || strcmp(wanted, "0") == 0) {
        return;
    }

    diagnostics_listener = diagnostics_listen(process_id(), diagnostics_path, sizeof diagnostics_path);
    if (diagnostics_listener < 0) {
#if defined(__wasi__)
        fprintf(stderr, "sable: SABLE_DIAGNOSTICS is unsupported on WASI: there is no endpoint to listen on\n");
#else
        fprintf(stderr, "sable: SABLE_DIAGNOSTICS: could not listen on %s\n", diagnostics_path);
#endif
        return;
    }

    mutex_init(&trace_mutex);
    condition_init(&trace_changed);
    mutex_init(&counting_mutex);
    condition_init(&counting_changed);
    atexit(diagnostics_stop);
    if (!thread_start_sized(diagnostics_serve, NULL, 256 * 1024)) {
        diagnostics_stop();
        diagnostics_listener = -1;
    }
}
#else
// No threads: no endpoint.
static void diagnostics_start(void) {}
#endif
