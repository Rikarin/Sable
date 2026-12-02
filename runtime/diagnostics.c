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

// The next field of an event as EventSource writes it: up to the next
// unit separator (U+001F), or the end.
static bool event_field(const char **at, const char *end, const char **field, size_t *length) {
    if (*at > end) {
        return false;
    }

    const char *stop = memchr(*at, 0x1f, (size_t)(end - *at));
    if (stop == NULL) {
        stop = end;
    }

    *field = *at;
    *length = (size_t)(stop - *at);
    *at = stop + 1;
    return true;
}

// An event: its source, its name and its attributes, each a key and a
// value whose first letter says its kind ('s' text, 'i' an integer, 'f' a
// number, 'b' true or false), all separated by U+001F. Kept as an instant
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
        if (value_length > 1 && (value[0] == 'i' || value[0] == 'f')) {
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

#if SABLE_RUNTIME_STANDARD
// The events kept, taken: tracing stops.
static Buffer events_take(void) {
    __atomic_store_n(&events_on, false, __ATOMIC_RELEASE);
    spin_lock(&events_lock);
    Buffer taken = events;
    events = (Buffer){ 0 };
    spin_unlock(&events_lock);
    return taken;
}

// ---- Counters --------------------------------------------------------------

// What 'sable diag counters' shows, a "name value" line each: the memory
// manager's (MemoryStatistics) and the executor's (TaskStatistics).
static void counters_write(Buffer *out) {
    static const struct {
        const char *name;
        bool memory;
        int which;
    } counters[] = {
        { "memory.allocations", true, 0 },
        { "memory.live_objects", true, 1 },
        { "memory.bytes_allocated", true, 7 },
        { "memory.retains", true, 2 },
        { "memory.releases", true, 3 },
        { "memory.resident_bytes", true, 12 },
        { "memory.peak_resident_bytes", true, 13 },
        { "memory.slabs_held", true, 4 },
        { "memory.native_allocations", true, 8 },
        { "memory.native_bytes", true, 9 },
        { "tasks.spawned", false, 0 },
        { "tasks.alive", false, 1 },
        { "tasks.most_alive", false, 2 },
        { "tasks.workers", false, 3 },
        { "tasks.queued", false, 4 },
        { "tasks.stolen", false, 5 },
        { "tasks.reactor_wakes", false, 6 },
    };
    for (size_t i = 0; i < sizeof counters / sizeof counters[0]; i++) {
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
// own answers one command a connection, a line each, then hangs up:
//
//     counters      the counters, a "name value" line each; the first asks
//                   the memory manager to count retains, releases and bytes
//     trace-start   events kept from now on: "ok"
//     trace-stop    the events kept since, a line of JSON each; tracing stops
//     heap          the objects alive by type, a "type<TAB>count<TAB>name"
//                   line each, and their bytes, or "unavailable" without
//                   SABLE_CHECK_LEAKS (leaks.c's heap_snapshot)
//     heap-retained the same, and the objects that keep the most alive
//     tasks         every task alive: its parent, what it is doing, what it
//                   waits for, and its async calls (tasks.c's tasks_write)
//
// Anything else is answered "unknown command". On WASI there is no endpoint,
// and the program says so as it starts.
static char diagnostics_path[512];
static intptr_t diagnostics_listener = -1;

static void diagnostics_answer(intptr_t connection) {
    char command[64];
    size_t length = 0;
    while (length < sizeof command - 1) {
        int64_t got = diagnostics_read(connection, command + length, sizeof command - 1 - length);
        if (got <= 0) {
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
    if (strcmp(command, "counters") == 0) {
        if (!sable_counting) {
            sable_memory_counting(true);
        }

        counters_write(&out);
    } else if (strcmp(command, "trace-start") == 0) {
        spin_lock(&events_lock);
        events.length = 0;
        spin_unlock(&events_lock);
        __atomic_store_n(&events_on, true, __ATOMIC_RELEASE);
        buffer_text(&out, "ok\n");
    } else if (strcmp(command, "trace-stop") == 0) {
        out = events_take();
    } else if (strcmp(command, "tasks") == 0) {
        tasks_write(&out);
    } else if (strcmp(command, "heap") == 0 || strcmp(command, "heap-retained") == 0) {
        heap_snapshot(&out, strcmp(command, "heap-retained") == 0);
    } else {
        buffer_text(&out, "unknown command\n");
    }

    if (out.length > 0) {
        diagnostics_write(connection, out.bytes, out.length);
    }

    free(out.bytes);
    diagnostics_hang_up(connection);
}

static void diagnostics_serve(void *argument) {
    (void)argument;
    for (;;) {
        intptr_t connection = diagnostics_accept(diagnostics_listener);
        if (connection >= 0) {
            diagnostics_answer(connection);
        }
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
