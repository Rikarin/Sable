// The Sable runtime: the operating system as Sable.IO sees it — arguments, standard streams, files, the environment.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- The operating system (Sable.IO's floor) ----------------------------

// A call that can fail gives a value either way — an empty string, an empty
// array — and sets this; the compiler reads it straight after, to make the
// optional. One task runs at a time, so one flag serves them all.
static _Thread_local bool io_last_failed;

bool sable_io_succeeded(void) {
    return !io_last_failed;
}

static int saved_argc;
static char **saved_argv;

// The program's arguments, as main() is given them, or as the platform
// has them (platform_arguments).
void sable_set_arguments(int32_t argc, char **argv) {
    saved_argv = platform_arguments(argc, argv, &saved_argc);
}

// The arguments after the program's own name.
int64_t sable_io_argument_count(void) {
    return saved_argc > 1 ? saved_argc - 1 : 0;
}

SableString *sable_io_argument(int64_t index) {
    if (index < 0 || index >= sable_io_argument_count()) {
        trap_here("argument index out of range");
    }

    return make_ctext(saved_argv[index + 1]);
}

// A string as a C path: its bytes, NUL-terminated, in memory the caller frees.
static char *c_string(const SableString *s) {
    char *text = malloc((size_t)s->length + 1);
    if (text == NULL) {
        sable_trap("out of memory");
    }

    memcpy(text, s->bytes, (size_t)s->length);
    text[s->length] = '\0';
    return text;
}

void sable_io_write(const SableString *s) {
    output_wrote(fwrite(s->bytes, 1, (size_t)s->length, stdout) == (size_t)s->length);
}

void sable_io_write_error(const SableString *s) {
    fflush(stdout);
    fwrite(s->bytes, 1, (size_t)s->length, stderr);
}

static FileError *file_error_cleared(void);

// ---- Standard input ----------------------------------------------------------

// Standard input is read here, by the runtime, not through C's stdio: a
// read of stdin waiting for input holds stdin's lock there, and glibc's
// exit() takes every stream's lock to flush it (2.39, Ubuntu 24.04's), so
// on Linux a thread waiting for input kept Process.exit from ending the
// process (#1130). A line and bytes are read through this one buffer, so
// neither loses what the other read ahead; its lock is the runtime's own,
// which nothing at exit takes.
// What was read and not taken is from 'at' to 'end': as much as a line that
// is being waited for has (standard_input_gather).
static struct {
    PlatformMutex lock;
    int64_t at;
    int64_t end;
    int64_t room;
    char *bytes;
    int over; // a read while a line was waited for gave the end (1) or failed (2): not yet said
    FileError failure;
} standard_input;

static void standard_input_start(void) {
    mutex_init(&standard_input.lock);
}

// Set in a session's process whose entries have an empty input in place of
// the session's own (session.c): the first of them that reads it is told so,
// as nothing else tells it from an input that has ended.
static bool standard_input_replaced;

// 'input_read', the lock held.
static int64_t standard_input_more(void *into, int64_t most, FileError *error) {
    int64_t got = input_read(into, most, error);
    if (got == 0 && most > 0 && standard_input_replaced) {
        standard_input_replaced = false;
        fflush(stdout);
        fputs("sable repl: an entry's standard input is empty, as the session's own is not a terminal\n", stderr);
        fflush(stderr);
    }

    return got;
}

// With SABLE_LINE_BUFFERED set (to anything but '0'), standard output is
// written out as each line ends, as stdio does for a terminal, whatever it
// is: a program on a pipe whose reader shows each line as it comes (an
// editor's console; 'sable run --message-format json' sets it, docs/05
// §5.1). Microsoft's C library buffers _IOLBF as _IOFBF, so there it is
// not buffered at all: print writes a line in one call or two.
static void standard_output_start(void) {
    const char *lines = getenv("SABLE_LINE_BUFFERED");
    if (lines == NULL || strcmp(lines, "0") == 0) {
        return;
    }

#ifdef _WIN32
    setvbuf(stdout, NULL, _IONBF, 0);
#else
    setvbuf(stdout, NULL, _IOLBF, BUFSIZ);
#endif
}

// What the last read gave that was no bytes, said once: 0 or -1, as
// input_read says it.
static int64_t standard_input_over(FileError *error) {
    int over = standard_input.over;
    standard_input.over = 0;
    if (over == 1) {
        return 0;
    }

    *error = standard_input.failure;
    return -1;
}

// Room for more after what is held, which is from the start.
static void standard_input_grow(void) {
    if (standard_input.room - standard_input.end >= 2048) {
        return;
    }

    standard_input.room = standard_input.room == 0 ? 4096 : standard_input.room * 2;
    standard_input.bytes = realloc(standard_input.bytes, (size_t)standard_input.room);
    if (standard_input.bytes == NULL) {
        sable_trap("out of memory");
    }
}

// The next byte of standard input, -1 at its end, or -2 on a failure; the
// lock held.
static int standard_input_byte(FileError *error) {
    if (standard_input.at == standard_input.end) {
        if (standard_input.over != 0) {
            return standard_input_over(error) == 0 ? -1 : -2;
        }

        standard_input.at = standard_input.end = 0;
        standard_input_grow();
        int64_t got = standard_input_more(standard_input.bytes, standard_input.room, error);
        if (got <= 0) {
            return got == 0 ? -1 : -2;
        }

        standard_input.end = got;
    }

    return (unsigned char)standard_input.bytes[standard_input.at++];
}

// Whole lines, or the input's end, read ahead for the next line asked for, so
// that reading it waits for nothing; the lock held. Waited for where there is
// a wait, which may be ended; else only what is there is read. Whether the
// next line is there.
static bool standard_input_gather(InputWait *wait) {
    int64_t looked = standard_input.at;
    while (standard_input.over == 0 && (looked == standard_input.end || memchr(standard_input.bytes + looked, '\n', (size_t)(standard_input.end - looked)) == NULL)) {
        int64_t held = standard_input.end - standard_input.at;
        if (held > 0) {
            memmove(standard_input.bytes, standard_input.bytes + standard_input.at, (size_t)held);
        }

        standard_input.at = 0;
        standard_input.end = looked = held;
        standard_input_grow();
        if (wait == NULL ? !input_is_ready() : !input_wait_begin(wait)) {
            return false;
        }

        FileError error = { 0 };
        int64_t got = standard_input_more(standard_input.bytes + held, standard_input.room - held, &error);
        if (wait != NULL) {
            input_wait_end(wait);
            if (got < 0 && input_wait_stopped(wait)) {
                return false;
            }
        }

        if (got > 0) {
            standard_input.end += got;
        } else {
            standard_input.over = got == 0 ? 1 : 2;
            standard_input.failure = error;
        }
    }

    return true;
}

// Up to 'most' bytes of standard input into 'into', as soon as there are
// any, as file_read of any other file: those a line read ahead, or else what
// one read of it gives. How many, 0 at its end, or -1 for a failure.
static int64_t standard_input_read(char *into, int64_t most, FileError *error) {
    mutex_lock(&standard_input.lock);
    int64_t got = standard_input.end - standard_input.at;
    if (got > 0) {
        got = got < most ? got : most;
        memcpy(into, standard_input.bytes + standard_input.at, (size_t)got);
        standard_input.at += got;
    } else if (standard_input.over != 0) {
        got = standard_input_over(error);
    } else {
        got = standard_input_more(into, most, error);
    }

    mutex_unlock(&standard_input.lock);
    return got;
}

// A line of standard input without its line ending; none at the end of input,
// and none, sable_file_error saying why, where reading it failed: what came
// of the line before that is no whole one, and is dropped.
SableString *sable_io_read_line(void) {
    FileError *error = file_error_cleared();
    fflush(stdout);
    size_t capacity = 128;
    size_t length = 0;
    char *line = malloc(capacity);
    if (line == NULL) {
        sable_trap("out of memory");
    }

    int c;
    bool any = false;
    mutex_lock(&standard_input.lock);
    while ((c = standard_input_byte(error)) >= 0) {
        any = true;
        if (c == '\n') {
            break;
        }

        if (length + 1 >= capacity) {
            capacity *= 2;
            char *grown = realloc(line, capacity);
            if (grown == NULL) {
                free(line);
                sable_trap("out of memory");
            }

            line = grown;
        }

        line[length++] = (char)c;
    }

    mutex_unlock(&standard_input.lock);
    if (c == -2) {
        any = false;
        length = 0;
    }

    if (length > 0 && line[length - 1] == '\r') {
        length--;
    }

    io_last_failed = !any;
    SableString *result = make_text(line, (int64_t)length);
    free(line);
    return result;
}

SableString *sable_io_read_file(const SableString *path) {
    char *name = c_string(path);
    FILE *file = open_file(name, "rb");
    free(name);
    if (file == NULL) {
        io_last_failed = true;
        return make_string("", 0);
    }

    size_t capacity = 4096;
    size_t length = 0;
    char *bytes = malloc(capacity);
    if (bytes == NULL) {
        sable_trap("out of memory");
    }

    size_t read;
    while ((read = fread(bytes + length, 1, capacity - length, file)) > 0) {
        length += read;
        if (length == capacity) {
            capacity *= 2;
            char *grown = realloc(bytes, capacity);
            if (grown == NULL) {
                free(bytes);
                sable_trap("out of memory");
            }

            bytes = grown;
        }
    }

    io_last_failed = ferror(file) != 0;
    fclose(file);
    SableString *result = make_text(bytes, (int64_t)length);
    free(bytes);
    return result;
}

bool sable_io_write_file(const SableString *path, const SableString *text, bool append) {
    char *name = c_string(path);
    FILE *file = open_file(name, append ? "ab" : "wb");
    free(name);
    if (file == NULL) {
        return false;
    }

    bool written = fwrite(text->bytes, 1, (size_t)text->length, file) == (size_t)text->length;
    return fclose(file) == 0 && written;
}

bool sable_io_file_exists(const SableString *path) {
    char *name = c_string(path);
    bool exists = file_exists(name);
    free(name);
    return exists;
}

bool sable_io_is_directory(const SableString *path) {
    char *name = c_string(path);
    bool directory = is_directory(name);
    free(name);
    return directory;
}

// A file, or an empty directory.
bool sable_io_remove_file(const SableString *path) {
    char *name = c_string(path);
    bool removed = remove_file(name);
    free(name);
    return removed;
}

bool sable_io_make_directory(const SableString *path) {
    char *name = c_string(path);
    bool made = make_directory(name);
    free(name);
    return made;
}

static int compare_names(const void *a, const void *b) {
    return strcmp(*(char *const *)a, *(char *const *)b);
}

// The entries' names, sorted byte by byte so that every platform agrees;
// '.' and '..' left out.
SableArray *sable_io_list_directory(const SableString *path) {
    char *name = c_string(path);
    NameList list = { 0 };
    bool read = list_directory(name, &list);
    free(name);
    SableArray *entries = NULL;
    if (!read) {
        io_last_failed = true;
        return entries;
    }

    if (list.count > 0) {
        qsort(list.names, list.count, sizeof(char *), compare_names);
    }

    for (size_t i = 0; i < list.count; i++) {
        *(SableString **)sable_array_append_slot(&entries, &string_array_metadata) = make_ctext(list.names[i]);
        free(list.names[i]);
    }

    free(list.names);
    io_last_failed = false;
    return entries;
}

SableString *sable_io_environment(const SableString *variable) {
    char *name = c_string(variable);
    char *value = environment_variable(name);
    free(name);
    io_last_failed = value == NULL;
    if (value == NULL) {
        return make_string("", 0);
    }

    SableString *result = make_ctext(value);
    free(value);
    return result;
}

// ---- Lines of status --------------------------------------------------------

// What erases the lines of status at the foot of standard error's terminal
// (terminal_show), here, as every runtime profile's terminal_restore may
// call it: the cursor up to the first of the lines, then to its start, and
// the screen erased from there. No more than a signal's handler may do.
__attribute__((unused)) static size_t terminal_status_erasing(int lines, char *text) {
    size_t length = 0;
    if (lines > 1) {
        char digits[12];
        int count = 0;
        for (int up = lines - 1; up > 0 && count < 10; up /= 10) {
            digits[count++] = (char)('0' + up % 10);
        }

        text[length++] = '\x1b';
        text[length++] = '[';
        while (count > 0) {
            text[length++] = digits[--count];
        }

        text[length++] = 'A';
    }

    text[length++] = '\r';
    text[length++] = '\x1b';
    text[length++] = '[';
    text[length++] = 'J';
    return length;
}

// ---- Traps and backtraces ------------------------------------------------

// A trap the program asks for, with a message and place it made as it ran:
// what fatalError and precondition stop with. An empty place is none.
__attribute__((noinline)) _Noreturn void sable_trap_with(const SableString *message, const SableString *site) {
    char place[512];
    snprintf(place, sizeof place, "%.*s", (int)site->length, site->bytes);
    trap_report(message->bytes, (int)message->length, site->length == 0 ? NULL : place, 3, 0, true);
}

// An error main threw, which nothing caught (Sable.Core's uncaughtError):
// said as a trap is, through the panic hook, but the program ends with
// status 1, as Rust's and Swift's do, not as an abort.
__attribute__((noinline)) _Noreturn void sable_trap_uncaught(const SableString *message, const SableString *site) {
    char place[512];
    snprintf(place, sizeof place, "%.*s", (int)site->length, site->bytes);
    trap_report(message->bytes, (int)message->length, site->length == 0 ? NULL : place, 3, 1, false);
}

// The frames from 'first' on, a line of text each.
static SableArray *frame_lines(void **frames, int first, int count) {
    SableArray *lines = NULL;
    for (int i = first; i < count; i++) {
        char text[600];
        name_frame(frames[i], text, sizeof text);
        *(SableString **)sable_array_append_slot(&lines, &string_array_metadata) = make_ctext(text);
    }

    return lines;
}

// The frames of the calls that led to the caller, a line of text each, the
// caller's first (this function's own is left out): what
// Backtrace.capture() holds.
__attribute__((noinline)) SableArray *sable_backtrace_capture(void) {
    void *frames[BACKTRACE_DEPTH];
    int count = capture_frames(frames, BACKTRACE_DEPTH);
    return frame_lines(frames, 1, count);
}

// The return addresses of the frames last captured on the thread
// (sable_backtrace_take), or its last trap was told with, to its hook or to
// what caught it: what a BacktraceFrame is asked about by.
static _Thread_local void *kept_frames[BACKTRACE_DEPTH];
static _Thread_local int kept_frame_count;

static void frames_keep(void **frames, int first, int count) {
    kept_frame_count = count > first ? count - first : 0;
    memcpy(kept_frames, frames + first, (size_t)kept_frame_count * sizeof *frames);
}

// The first 'count' of them.
void sable_frames_kept(int64_t *addresses, int64_t count) {
    for (int64_t i = 0; i < count; i++) {
        addresses[i] = i < kept_frame_count ? (int64_t)(intptr_t)kept_frames[i] : 0;
    }
}

// The frames of the calls that led to the caller, its caller's first, kept
// for sable_frames_kept; how many. Backtrace.capture() calls it itself, so
// that what is left out is its own frame and this one.
__attribute__((noinline)) int64_t sable_backtrace_take(void) {
    void *frames[BACKTRACE_DEPTH];
    int count = capture_frames(frames, BACKTRACE_DEPTH);
    frames_keep(frames, 2, count);
    return kept_frame_count;
}

// A frame by its address: its line of text (part 0, name_frame's), its
// function (1) or its file (2), whole where the debug information says the
// directory. At most 'capacity' bytes; how many, 0 where it is not known.
int64_t sable_frame_text(int64_t address, int64_t part, uint8_t *text, int64_t capacity) {
    char line[600];
    FramePlace place;
    name_frame_placed((void *)(intptr_t)address, line, sizeof line, &place);
    const char *wanted = part == 0 ? line : part == 1 ? place.function : place.file;
    int64_t length = (int64_t)strlen(wanted);
    length = length < capacity ? length : capacity;
    memcpy(text, wanted, (size_t)length);
    return length;
}

// Its line in the file, or its column; 0 where it is not known.
int64_t sable_frame_line(int64_t address, bool column) {
    char line[600];
    FramePlace place;
    name_frame_placed((void *)(intptr_t)address, line, sizeof line, &place);
    return (int64_t)(column ? place.column : place.line);
}

// ---- Catching a panic ----------------------------------------------------

// Task.catchingPanic (Sable.Diagnostics), through Sable.Core's
// Runtime.catchPanic: 'code(context)', the closure borrowed, run with a place
// for a trap in it to go back to (traps.c's catch_trap). None if it
// returned; if it trapped, the trap's message, its place ('file:line:column',
// or empty) and the frames of the calls that led to it, a line each.
//
// What the frames dropped held is leaked; what the runtime keeps of the
// thread that they may have changed is put back: the accesses in progress,
// how deep releases nest, the epoch pinned, the descriptions being written,
// the plugins it was loading, the place a trap says. Under
// WASI the closure is run and nothing caught (trap_report says so).
SableArray *sable_panic_catch(void (*code)(void *), void *context) {
    PanicCatch point;
    point.previous = panic_catches;
    point.frame = (uintptr_t)__builtin_frame_address(0);
    point.barrier = panic_barrier;
    point.accesses = sable_access_state.count;
    SableThread *thread = current_thread();
    point.release_nesting = thread->release_nesting;
    point.release_outer = thread->release_outer;
    point.release_base = thread->release_base;
    point.epoch_depth = thread->epoch_depth;
    point.describing = describing_depth;
    point.described_once = described_once.scopes;
    point.globals = globals_making;
    point.handlers = handlers_running;
    point.lent = lent_places;
    point.regions = NULL;
    point.regions_outer = region_loans;
    region_loans = &point.regions;
    point.trap_site = sable_trap_site;
    point.images = images_held();
    point.registering_image = registering_image;
#if SABLE_CAN_JUMP
    if (PLATFORM_JUMP_SET(point.place) == 0) {
        platform_jump_ready(point.place);
        panic_catches = &point;
        code(context);
        panic_catches = point.previous;
        region_loans_close(&point.regions, point.regions_outer, false);
        return NULL;
    }

    // Gone back to: catch_trap has taken the point off the list.
    loans_drop(&sable_access_state, point.accesses);
    if (sable_access_state.count > point.accesses) {
        sable_access_state.count = point.accesses;
    }

    thread = current_thread();
    thread->release_nesting = point.release_nesting;
    thread->release_outer = point.release_outer;
    thread->release_base = point.release_base;
    if (thread->epoch_depth > point.epoch_depth) {
        thread->epoch_depth = point.epoch_depth;
        if (point.epoch_depth == 0) {
            __atomic_store_n(&thread->epoch_local, 0, __ATOMIC_RELEASE);
        }
    }

    region_loans_close(&point.regions, point.regions_outer, true);
    describing_as_it_was(point.describing, point.described_once);

    sable_trap_site = point.trap_site;
    SableArray *caught = NULL;
    *(SableString **)sable_array_append_slot(&caught, &string_array_metadata) = make_string(point.message, point.message_length);
    *(SableString **)sable_array_append_slot(&caught, &string_array_metadata) = make_ctext(point.site != NULL ? point.site : "");
    frames_keep(point.frames, point.first_frame, point.frame_count);
    for (int i = point.first_frame; i < point.frame_count; i++) {
        char text[600];
        name_frame(point.frames[i], text, sizeof text);
        *(SableString **)sable_array_append_slot(&caught, &string_array_metadata) = make_ctext(text);
    }

    // Out of a plugin's start, or its globals' deinit: once its functions
    // are named, as it may go.
    if (images_held() > point.images) {
        registering_image = point.registering_image;
        plugins_abandon(point.images);
        images_restore(point.images);
    }

    free(point.message);
    free(point.site);
    return caught;
#else
    panic_catches = &point;
    code(context);
    panic_catches = point.previous;
    region_loans_close(&point.regions, point.regions_outer, false);
    return NULL;
#endif
}

// ---- The panic hook ------------------------------------------------------

// What Panic.setHook (Sable.Diagnostics) sets, through Sable.Core's
// Runtime.setTrapHook: a closure given a trap's message, its place
// ('file:line:column', or empty) and the frames of the calls that led to
// it, a line each, all borrowed. Its context is shared — a trap can happen
// on any thread — and held here until the hook is replaced or taken, or
// the program ends.
typedef void (*TrapHookCode)(SableString *message, SableString *site, SableArray *frames, void *context);

static TrapHookCode trap_hook_code;
static void *trap_hook_context;
static SpinLock trap_hook_lock;

// The hook set, in place of the one before; the closure is borrowed.
void sable_trap_hook_set(TrapHookCode code, void *context) {
    sable_share(context);
    sable_retain(context);
    spin_lock(&trap_hook_lock);
    void *replaced = trap_hook_context;
    trap_hook_code = code;
    trap_hook_context = context;
    spin_unlock(&trap_hook_lock);
    sable_release(replaced);
}

// The hook taken out, leaving none: written to 'taken' as a closure is
// laid out (code, context), owned by the caller. With none set, the
// closure 'otherwise' (borrowed) is given instead: the default report.
void sable_trap_hook_take(void **taken, TrapHookCode otherwise, void *context) {
    spin_lock(&trap_hook_lock);
    TrapHookCode code = trap_hook_code;
    void *held = trap_hook_context;
    trap_hook_code = NULL;
    trap_hook_context = NULL;
    spin_unlock(&trap_hook_lock);
    if (code == NULL) {
        code = otherwise;
        held = context;
        sable_retain(held);
    }

    taken[0] = (void *)code;
    taken[1] = held;
}

// The hook run with a trap (traps.c's trap_report), its frames from the
// caller of the runtime's trap; false when there is none.
__attribute__((noinline)) static bool run_trap_hook(const char *message, int message_length, const char *site, int own) {
    spin_lock(&trap_hook_lock);
    TrapHookCode code = trap_hook_code;
    void *context = trap_hook_context;
    sable_retain(context);
    spin_unlock(&trap_hook_lock);
    if (code == NULL) {
        return false;
    }

    void *frames[BACKTRACE_DEPTH];
    int count = capture_frames(frames, BACKTRACE_DEPTH);
    SableArray *lines = frame_lines(frames, own, count);
    frames_keep(frames, own, count);
    SableString *text = make_text(message, message_length);
    SableString *place = make_ctext(site == NULL ? "" : site);
    code(text, place, lines, context);
    fflush(stdout);
    return true;
}

// A hook of an image's own, let go of as the image goes: none is set then.
static void trap_hook_leave(int64_t image) {
    spin_lock(&trap_hook_lock);
    bool owned = image_owns(image, (const void *)(uintptr_t)trap_hook_code);
    void *context = owned ? trap_hook_context : NULL;
    if (owned) {
        trap_hook_code = NULL;
        trap_hook_context = NULL;
    }

    spin_unlock(&trap_hook_lock);
    sable_release(context);
}

// The hook let go of as the program ends, before what is left is counted.
static void trap_hook_forget(void) {
    void *context = trap_hook_context;
    trap_hook_code = NULL;
    trap_hook_context = NULL;
    sable_release(context);
}

// ---- File handles (Sable.IO's FileHandle) ----------------------------------------
//
// Over the platform's file calls (platform.h, "File handles"). A call that
// fails returns -1, NULL or false, and 'sable_file_error' then says why,
// by IoError's kinds, and 'sable_file_error_code' the system's own code;
// both are the calling thread's, and a call that succeeds clears them.

static _Thread_local FileError file_last_error;

int64_t sable_file_error(void) {
    return file_last_error.kind;
}

int64_t sable_file_error_code(void) {
    return file_last_error.code;
}

static FileError *file_error_cleared(void) {
    file_last_error.kind = FILE_ERROR_NONE;
    file_last_error.code = 0;
    return &file_last_error;
}

int64_t sable_file_open(const SableString *path, int64_t flags, int64_t permissions) {
    char *name = c_string(path);
    PlatformFile file = file_open(name, (int)flags, (int)permissions, file_error_cleared());
    free(name);
    return file;
}

// Standard output and error go through C's stdio too (print, Console): what
// it holds back is written before bytes go to the same stream directly.
// Standard input is the runtime's own (standard_input_read).
static bool is_standard(PlatformFile file, int which) {
    return file == file_standard(which);
}

// The room made at once for a read of up to so many bytes: a mebibyte at
// most, or what is left of the file where that is known, as "up to" may be
// any count at all.
enum { FILE_READ_STEP = 1 << 20, FILE_READ_LEAST = 1 << 16, FILE_READ_MOST = 1 << 30 };

static int64_t file_read_room(PlatformFile file, int64_t most, int64_t offset) {
    if (most <= FILE_READ_STEP) {
        return most;
    }

    // What has no size or position (a pipe, a terminal) is read by the step;
    // so is a file that says it is empty and may not be (Linux's /proc).
    FileError ignored = { 0 };
    FileMetadata metadata;
    int64_t room = FILE_READ_STEP;
    if (file_metadata(file, &metadata, &ignored) && metadata.size > 0) {
        int64_t at = offset >= 0 ? offset : file_seek(file, 0, 1, &ignored);
        if (at >= 0) {
            room = metadata.size - at;
            room = room > FILE_READ_LEAST ? room : FILE_READ_LEAST;
        }
    }

    room = room < FILE_READ_MOST ? room : FILE_READ_MOST;
    // Nearly as much as was asked for is as much: what is read again and
    // again keeps to one size of buffer (memory.c's spare).
    return room < most / 2 ? room : most < FILE_READ_MOST ? most : FILE_READ_MOST;
}

// Up to 'most' bytes, read from the position (offset < 0) or the offset, as
// a new array, with no more than 4 KiB of room, or what was read again, to
// spare: NULL at the end, or on failure.
SableArray *sable_file_read(int64_t file, int64_t most, int64_t offset, const SableMetadata *type) {
    FileError *error = file_error_cleared();
    if (most <= 0) {
        return NULL;
    }

    most = file_read_room(file, most, offset);
    char *buffer = buffer_alloc(most);
    int64_t got;
    if (offset < 0 && is_standard(file, 0)) {
        got = standard_input_read(buffer, most, error);
    } else {
        got = file_read(file, buffer, most, offset, error);
    }

    if (got <= 0) {
        buffer_free(buffer, most);
        return NULL;
    }

    if (most - got > 4096 && most - got > got) {
        buffer = buffer_resize(buffer, most, got);
        most = got;
    }

    SableArray *bytes = array_alloc(type);
    bytes->elements = buffer;
    bytes->capacity = most;
    bytes->count = got;
    return bytes;
}

// Up to 'most' bytes read into 'into', from the position (offset < 0) or
// the offset: how many, 0 at the end, -1 on failure (bytes_file_read).
int64_t sable_file_read_into(int64_t file, char *into, int64_t most, int64_t offset) {
    FileError *error = file_error_cleared();
    if (most <= 0) {
        return 0;
    }

    int64_t got;
    if (offset < 0 && is_standard(file, 0)) {
        got = standard_input_read(into, most, error);
    } else {
        got = file_read(file, into, most, offset, error);
    }

    return got < 0 ? -1 : got;
}

// Some of the slice's bytes written at the position (offset < 0) or the
// offset: how many, or -1.
int64_t sable_file_write(int64_t file, const SableArray *buffer, int64_t start, int64_t count, int64_t offset) {
    FileError *error = file_error_cleared();
    if (is_standard(file, 1)) {
        output_flush();
    } else if (is_standard(file, 2)) {
        fflush(stderr);
    }

    if (count == 0) {
        return 0;
    }

    return file_write(file, slice_bytes(buffer, start), count, offset, error);
}

#if SABLE_RUNTIME_STANDARD
// ---- File reads and writes a task waits for (Sable.IO's AsyncFileHandle) ----
//
// A read or write of a file, which may block for as long as the disk takes,
// done on the blocking pool (tasks.c) while the task that asked for it
// waits for its event as for a socket's: no worker waits. No system offers
// a readiness for a file that a reactor could watch, and the handle is one
// opened for synchronous use, which Windows' completion port cannot take;
// io_uring and IOCP may take over here, where measured to be worth it.
//
// The request is the caller's to end once it is done (file_request_end),
// and the bytes are the caller's till then: the task keeps them while it
// waits, and waits for the request to be done even once canceled. With no
// event to wait for (WASI, whose reactor there is none of) or no thread to
// do it on, it is done at once, here.
typedef struct FileRequest {
    BlockingJob job;
    int64_t file, count, offset, result;
    char *bytes;
    bool writing;
    bool done;
    int64_t event;
    FileError error;
} FileRequest;

static void file_request_run(BlockingJob *job) {
    FileRequest *request = (FileRequest *)job;
    int64_t done;
    if (request->writing) {
        FileError *error = file_error_cleared();
        if (is_standard(request->file, 1)) {
            output_flush();
        } else if (is_standard(request->file, 2)) {
            fflush(stderr);
        }

        done = request->count == 0 ? 0 : file_write(request->file, request->bytes, request->count, request->offset, error);
    } else {
        done = sable_file_read_into(request->file, request->bytes, request->count, request->offset);
    }

    request->result = done < 0 ? -1 : done;
    request->error = file_last_error;
    // Once done, the request may be ended and freed: the event is read first.
    int64_t event = request->event;
    __atomic_store_n(&request->done, true, __ATOMIC_RELEASE);
    io_event(event);
}

// 'count' bytes at the address read into (or written from) the file at
// its position (an offset of -1) or the offset, on the blocking pool: the
// request, which file_request_end ends.
int64_t sable_file_request(int64_t file, int64_t address, int64_t count, int64_t offset, int64_t writing) {
    FileRequest *request = calloc(1, sizeof *request);
    if (request == NULL) {
        sable_trap("out of memory");
    }

    request->file = file;
    request->bytes = (char *)(intptr_t)address;
    request->count = count;
    request->offset = offset;
    request->writing = writing != 0;
    request->job.run = file_request_run;
    request->event = count > 0 ? io_event_open(false) : 0;
    if (request->event == 0) {
        file_request_run(&request->job);
    } else {
        blocking_job(&request->job);
    }

    return (int64_t)(intptr_t)request;
}

// What the request waits for: its event, ready once it is done.
int64_t sable_file_request_event(int64_t handle) {
    return ((FileRequest *)(intptr_t)handle)->event;
}

// The request ended, if it is done: how many bytes it read or wrote, or -1,
// which sable_file_error then says why; -2, and nothing ended, while it is
// not done yet.
int64_t sable_file_request_end(int64_t handle) {
    FileRequest *request = (FileRequest *)(intptr_t)handle;
    if (!__atomic_load_n(&request->done, __ATOMIC_ACQUIRE)) {
        return -2;
    }

    int64_t result = request->result;
    file_last_error = request->error;
    if (request->event != 0) {
        io_source_close(request->event);
    }

    free(request);
    return result;
}
#endif

int64_t sable_file_seek(int64_t file, int64_t offset, int64_t whence) {
    return file_seek(file, offset, (int)whence, file_error_cleared());
}

bool sable_file_sync(int64_t file) {
    return file_sync(file, file_error_cleared());
}

bool sable_file_set_length(int64_t file, int64_t length) {
    return file_set_length(file, length, file_error_cleared());
}

// The file's permissions, a time of it (FILE_TIME_) and its group set.
bool sable_file_set_permissions(int64_t file, int64_t permissions) {
    return file_set_permissions(file, (int)permissions, file_error_cleared());
}

bool sable_file_set_time(int64_t file, int64_t which, int64_t seconds, int64_t nanoseconds) {
    return file_set_time(file, (int)which, seconds, nanoseconds, file_error_cleared());
}

bool sable_file_set_group(int64_t file, int64_t group) {
    return file_set_group(file, group, file_error_cleared());
}

// A lock on the file's bytes from 'start', 'length' of them or (0) to any
// end, as platform.h's file_lock: 'how' none (0), shared (1) or exclusive
// (2), and 4 to wait. 1 done, 0 another's in the way, -1 failing.
int64_t sable_file_lock(int64_t file, int64_t start, int64_t length, int64_t how) {
    FileError *error = file_error_cleared();
    if (start < 0 || length < 0) {
        error->kind = FILE_ERROR_INVALID;
        return -1;
    }

    return file_lock(file, start, length, (int)how, error);
}

// What the file is, as the integers of platform.h's FileMetadata: none
// on failure.
static SableArray *metadata_array(const FileMetadata *metadata, const SableMetadata *type) {
    SableArray *array = array_alloc(type);
    array->elements = buffer_alloc((int64_t)sizeof *metadata);
    memcpy(array->elements, metadata, sizeof *metadata);
    array->capacity = (int64_t)(sizeof *metadata / sizeof(int64_t));
    array->count = array->capacity;
    return array;
}

SableArray *sable_file_metadata(int64_t file, const SableMetadata *type) {
    FileMetadata metadata;
    return file_metadata(file, &metadata, file_error_cleared()) ? metadata_array(&metadata, type) : NULL;
}

bool sable_file_close(int64_t file) {
    close_hold();
    return file_close(file, file_error_cleared());
}

int64_t sable_file_standard(int64_t which) {
    return file_standard((int)which);
}

static void stream_leave(int which);

// Standard output (1) or error (2) made the file, what C's stdio holds back
// written first where it was: what it was, for sable_io_restore; 0 on
// failure.
int64_t sable_io_redirect(int64_t which, int64_t file) {
    FileError *error = file_error_cleared();
    if (which != 1 && which != 2) {
        error->kind = FILE_ERROR_INVALID;
        return 0;
    }

    stream_leave((int)which);
    return stream_redirect((int)which, file, error);
}

// The stream put back as it was before sable_io_redirect gave 'saved'.
bool sable_io_restore(int64_t which, int64_t saved) {
    stream_leave((int)which);
    return stream_restore((int)which, saved, file_error_cleared());
}

// What sable_io_redirect gave let go, the stream left as it is now.
void sable_io_redirect_forget(int64_t saved) {
    stream_forget(saved);
}

bool sable_file_copy(const SableString *from, const SableString *to, bool replace) {
    char *source = c_string(from);
    char *target = c_string(to);
    bool copied = file_copy(source, target, replace, file_error_cleared());
    free(source);
    free(target);
    return copied;
}

// The path made absolute with every link resolved; empty when it is not
// there, sable_file_error then saying why.
SableString *sable_file_canonical(const SableString *path) {
    char *name = c_string(path);
    char *resolved = file_canonical(name, file_error_cleared());
    free(name);
    if (resolved == NULL) {
        return make_string("", 0);
    }

    // A path's bytes are the system's, text or not: FilePath has them so.
    SableString *result = make_cstring(resolved);
    free(resolved);
    return result;
}

// What stdio holds back for the stream (1 output, 2 error), written now:
// sable_file_error then says why where it could not be, or what was written
// before could not.
void sable_file_flush_standard(int64_t which) {
    FileError *error = file_error_cleared();
    FILE *stream = which == 2 ? stderr : stdout;
    if (!(which == 2 ? fflush(stderr) == 0 : output_flush())) {
        stream_failed(errno, error);
    } else if (ferror(stream)) {
        int before = which == 2 ? 0 : __atomic_load_n(&output_error, __ATOMIC_RELAXED);
        stream_failed(before == 0 ? EIO : before, error);
    }
}

// Before the stream is made another file's: what is held back is this one's,
// and so is its failure.
static void stream_leave(int which) {
    if (which != 1) {
        fflush(stderr);
        return;
    }

    output_flush();
    clearerr(stdout);
}

// As the program ends, all it had to do done: a standard output that did not
// take what was written is said, and makes the status 1 where Process.exit
// gave none but 0 (what main gave is not known here). Only in a program: a
// library's end is not its host's.
static void output_finish(void) {
    if (saved_argv == NULL) {
        return;
    }

    output_flush();
    int code = __atomic_load_n(&output_error, __ATOMIC_RELAXED);
    if (code == 0 && (!ferror(stdout) || stream_unheard(0))) {
        return;
    }

    fprintf(stderr, "sable: standard output could not be written%s%s\n", code == 0 ? "" : ": ", code == 0 ? "" : strerror(code));
    fflush(stderr);
    terminal_restore();
    // Not a loaded library's code, which may wait for a thread that is gone
    // (#6561), nor the rest of what runs at exit.
    stop_at_once(exiting_status == 0 ? 1 : exiting_status);
}

// ---- Mapped files ----------------------------------------------------------

// The file's 'length' bytes from 'offset' on mapped as the mode says
// (platform.h's FILE_MAP_): an array whose elements are the mapping,
// unmapped at its last release. The system maps from a multiple of its
// granularity, the bytes before the offset too; the array starts at the
// offset. None for a length of zero, sable_file_error then zero; none with
// an error when the system will not map it.
static SableArray *file_map_array(int64_t file, int64_t offset, int64_t length, int64_t mode) {
    FileError *error = file_error_cleared();
    if (length <= 0) {
        return NULL;
    }

    if (offset < 0 || length > INT64_MAX - offset) {
        error->kind = FILE_ERROR_INVALID;
        return NULL;
    }

    int64_t granularity = file_map_granularity();
    int64_t lead = offset % granularity;
    char *base = file_map((PlatformFile)file, offset - lead, length + lead, (int)mode, error);
    if (base == NULL) {
        return NULL;
    }

    const SableMetadata *type = mode == FILE_MAP_READ_ONLY ? &mapped_metadata : &mapped_writable_metadata;
    MappedArray *mapped = sable_alloc(type, (int64_t)sizeof(MappedArray));
    mapped->array.elements = base + lead;
    mapped->array.count = length;
    mapped->array.capacity = length;
    mapped->lead = lead;
    return &mapped->array;
}

// The file's first 'length' bytes mapped: file_map_array's from the start.
SableArray *sable_file_map(int64_t file, int64_t length, int64_t mode) {
    return file_map_array(file, 0, length, mode);
}

// The file's 'length' bytes from 'offset' on mapped (Sable.IO's MappedFile),
// the array written to '*cell' (an uninitialized slot of a [U8], which the
// library takes it from): false when the system will not map them,
// sable_file_error saying why, the cell then empty.
// (The addresses are integers, as the library passes them.)
bool sable_file_map_range(int64_t at, int64_t file, int64_t offset, int64_t length, int64_t mode) {
    SableArray *array = file_map_array(file, offset, length, mode);
    *(SableArray **)(intptr_t)at = array;
    return array != NULL || (length == 0 && offset >= 0);
}

// The slice's bytes written into a mapping made to be written, from 'at'
// on: false, writing nothing, for one made to read or a run past its end.
bool sable_file_map_store(SableArray *mapped, int64_t at, const SableArray *buffer, int64_t start, int64_t count) {
    if (mapped == NULL || mapped->header.type != &mapped_writable_metadata || at < 0 || count < 0 || at > mapped->count - count) {
        return false;
    }

    if (count > 0) {
        memmove(mapped->elements + at, slice_bytes(buffer, start), (size_t)count);
    }

    return true;
}

// The bytes from 'at' on written to the file now; false, sable_file_error
// saying why, when they could not be.
bool sable_file_map_flush(SableArray *mapped, int64_t at, int64_t count) {
    FileError *error = file_error_cleared();
    if (mapped == NULL || !is_mapped(mapped) || at < 0 || count < 0 || at > mapped->count - count) {
        error->kind = FILE_ERROR_INVALID;
        return false;
    }

    return count == 0 || file_map_flush(mapped->elements, at, count, error);
}

// How the mapping will be read, for the system to read ahead or let go.
void sable_file_map_advise(SableArray *mapped, int64_t advice) {
    if (mapped != NULL && is_mapped(mapped)) {
        // madvise takes the start of a page: the mapping's own.
        int64_t lead = ((MappedArray *)mapped)->lead;
        file_map_advise(mapped->elements - lead, mapped->capacity + lead, (int)advice);
    }
}

// ---- The environment and the system ----------------------------------------

// The variable set; false when the system refused the name.
bool sable_env_set(const SableString *name, const SableString *value) {
    char *key = c_string(name);
    char *text = c_string(value);
    bool set = set_environment_variable(key, text);
    free(key);
    free(text);
    return set;
}

// The variable removed; false when the system refused the name.
bool sable_env_remove(const SableString *name) {
    char *key = c_string(name);
    bool removed = set_environment_variable(key, NULL);
    free(key);
    return removed;
}

// Every variable, as "NAME=value".
SableArray *sable_env_all(void) {
    size_t count = 0;
    char **entries = environment_entries(&count);
    SableArray *all = NULL;
    for (size_t i = 0; i < count; i++) {
        *(SableString **)sable_array_append_slot(&all, &string_array_metadata) = make_ctext(entries[i]);
        free(entries[i]);
    }

    free(entries);
    return all;
}

// A text about the system (0 the host's name, 1 the user's, 2 the home
// directory, 3 the temporary one, 4 the OS version, 5 the user's locale, 6
// its time zone as a POSIX TZ rule, 7 its time zone's Windows id, 8 the
// user's region, 9 to 16 a folder of the user's, known_folder's 0 to 7, and
// from 1 << 32 what the error whose code are the lower 32 bits is, error_text):
// empty where it gives none.
SableString *sable_system_text(int64_t which) {
    char *text = which >= INT64_C(1) << 32 ? error_text((int32_t)(uint32_t)which)
        : which == 0        ? host_name()
        : which == 1        ? user_name()
        : which == 2        ? home_directory()
        : which == 3        ? temporary_directory()
        : which == 4        ? os_version()
        : which == 5        ? user_locale()
        : which == 6        ? system_time_zone()
        : which == 7        ? system_time_zone_id()
        : which == 8        ? user_region()
        : which >= 9        ? known_folder(which - 9)
                            : NULL;
    if (text == NULL) {
        return make_string("", 0);
    }

    SableString *result = make_ctext(text);
    free(text);
    return result;
}

// The name of the user, or for 'of_group' of the group, of the number put at
// 'text', as many of its bytes as the 'capacity' takes: how many it has,
// which may be more; -1 where the system has no such one, -2 on failure
// (sable_file_error).
int64_t sable_account_name(bool of_group, int64_t id, uint8_t *text, int64_t capacity) {
    char *name;
    if (!account_name(of_group, id, &name, file_error_cleared())) {
        return -2;
    }

    if (name == NULL) {
        return -1;
    }

    int64_t length = (int64_t)strlen(name);
    memcpy(text, name, (size_t)(length < capacity ? length : capacity));
    free(name);
    return length;
}

// The number of the user, or the group, of the name of 'length' bytes at
// 'text'; -1 where the system has no such one, as for a name with a NUL,
// which would be cut short to another's; -2 on failure.
int64_t sable_account_id(bool of_group, const uint8_t *text, int64_t length) {
    FileError *error = file_error_cleared();
    if (length <= 0 || memchr(text, '\0', (size_t)length) != NULL) {
        return -1;
    }

    char *name = malloc((size_t)length + 1);
    if (name == NULL) {
        sable_trap("out of memory");
    }

    memcpy(name, text, (size_t)length);
    name[length] = '\0';
    int64_t id;
    bool said = account_id(of_group, name, &id, error);
    free(name);
    return said ? id : -2;
}

// '#available(macos: "14", *)' where the build's minimum does not settle it:
// whether the system running the program is at least major.minor.patch.
// Only macOS and Windows have versions to ask; elsewhere the compiler folds
// every check, so this is false.
bool sable_os_version_at_least(int64_t major, int64_t minor, int64_t patch) {
#if defined(__APPLE__) || defined(_WIN32)
    char *text = os_version();
    if (text == NULL) {
        return false;
    }

    int64_t parts[3] = { 0, 0, 0 };
    const char *at = text;
    for (int i = 0; i < 3 && *at >= '0' && *at <= '9'; i++) {
        while (*at >= '0' && *at <= '9') {
            parts[i] = parts[i] * 10 + (*at++ - '0');
        }
        if (*at == '.') {
            at++;
        }
    }

    free(text);
    int64_t asked[3] = { major, minor, patch };
    for (int i = 0; i < 3; i++) {
        if (parts[i] != asked[i]) {
            return parts[i] > asked[i];
        }
    }

    return true;
#else
    (void)major;
    (void)minor;
    (void)patch;
    return false;
#endif
}

// A number about the system: 0 its processors, 1 its page size, 2 its
// physical memory in bytes, 3 the size of the vector registers its
// '@vectorized' functions' builds run with (processor.c).
int64_t sable_system_number(int64_t which) {
    if (which == 4 || which == 5) {
        return check_asked(which == 4 ? "SABLE_CHECK_SHARED" : "SABLE_CHECK_LEAKS");
    }

    return which == 0 ? processor_count() : which == 1 ? page_size() : which == 2 ? physical_memory() : which == 3 ? processor_vector_bytes() : 0;
}

static SableArray *make_bytes(const char *text, size_t length, const SableMetadata *type) {
    if (length == 0) {
        return NULL;
    }

    SableArray *bytes = array_alloc(type);
    bytes->elements = buffer_alloc((int64_t)length);
    memcpy(bytes->elements, text, length);
    bytes->capacity = (int64_t)length;
    bytes->count = (int64_t)length;
    return bytes;
}

// The argument's bytes as the system gave them (its UTF-16 as WTF-8 on
// Windows), whatever they are: what a String of them would replace.
SableArray *sable_io_argument_bytes(int64_t index, const SableMetadata *type) {
    if (index < 0 || index >= sable_io_argument_count()) {
        trap_here("argument index out of range");
    }

    const char *text = saved_argv[index + 1];
    return make_bytes(text, strlen(text), type);
}

// Every variable so, as "NAME=value", a NUL after each.
SableArray *sable_env_bytes(const SableMetadata *type) {
    size_t count = 0;
    char **entries = environment_entries(&count);
    Buffer all = { 0 };
    for (size_t i = 0; i < count; i++) {
        buffer_add(&all, entries[i], strlen(entries[i]) + 1);
        free(entries[i]);
    }

    free(entries);
    SableArray *bytes = make_bytes(all.bytes, all.length, type);
    free(all.bytes);
    return bytes;
}

// The memory manager's counts (0 objects allocated by every thread, 1 alive
// now, 2 retains and 3 releases — counted only under SABLE_STATS — 4 slabs
// held, 5 the most held at once, 6 given back to the system, 7 bytes allocated,
// objects' and buffers', counted as retains are, 8 and 9 raw memory's blocks
// and bytes, counted so too, 10 and 11 blocks retired through the epochs and
// freed of them, counted always: epochs.c, 12 the process's resident memory
// now and 13 the most it has held, each 0 where the system does not say, 14
// whether what is counted only under SABLE_STATS is counted now).
int64_t sable_memory_statistic(int64_t which) {
    switch (which) {
        case 0:
            return thread_sum(offsetof(SableThread, allocations));
        case 1:
            return live_object_count();
        case 2:
            return __atomic_load_n(&sable_retains, __ATOMIC_RELAXED);
        case 3:
            return __atomic_load_n(&sable_releases, __ATOMIC_RELAXED);
        case 4:
            return __atomic_load_n(&slabs_held, __ATOMIC_RELAXED);
        case 5:
            return __atomic_load_n(&slabs_most, __ATOMIC_RELAXED);
        case 6:
            return __atomic_load_n(&slabs_returned, __ATOMIC_RELAXED);
        case 7:
            return __atomic_load_n(&bytes_allocated, __ATOMIC_RELAXED);
        case 8:
            return __atomic_load_n(&native_allocations, __ATOMIC_RELAXED);
        case 9:
            return __atomic_load_n(&native_bytes, __ATOMIC_RELAXED);
        case 10:
            return __atomic_load_n(&blocks_retired, __ATOMIC_RELAXED);
        case 11:
            return __atomic_load_n(&blocks_reclaimed, __ATOMIC_RELAXED);
        case 12:
            return resident_memory();
        case 13:
            return peak_memory();
        case 14:
            return sable_counting ? 1 : 0;
        default:
            return 0;
    }
}

// Counting retains, releases and bytes from now on, or not: what SABLE_STATS
// asks for a whole run, for a part of one (a benchmark's memory pass).
void sable_memory_counting(bool on) {
    counting_set(&counting_own, on);
}

// What a benchmark measures by besides the clock: 0 this process's processor
// time in nanoseconds, 1 that of the processes it has waited for, 2 the
// instructions all its threads have run and 3 the processor's cycles they
// took, on Linux from the first time each is asked for; -1 where the system
// does not say.
int64_t sable_measurement(int64_t which) {
    return which == 0 || which == 1 ? processor_time(which == 1) : which == 2 || which == 3 ? hardware_counter(which == 3) : -1;
}
