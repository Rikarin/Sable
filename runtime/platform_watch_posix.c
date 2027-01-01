// The Sable runtime: watching files on macOS and Linux — what platform.h's
// "Watching" says each platform gives. Part of platform_posix.c, which
// includes it after platform_fs_posix.c.

// A path and a name in it, in memory the caller frees.
static char *watch_join(const char *directory, const char *name) {
    size_t length = strlen(directory);
    size_t more = strlen(name);
    char *path = malloc(length + more + 2);
    if (path == NULL) {
        sable_trap("out of memory");
    }

    memcpy(path, directory, length);
    if (length > 0 && more > 0 && directory[length - 1] != '/') {
        path[length++] = '/';
    }

    memcpy(path + length, name, more + 1);
    return path;
}

static char *watch_copy(const char *text) {
    char *copy = strdup(text);
    if (copy == NULL) {
        sable_trap("out of memory");
    }

    return copy;
}

static bool watch_is_directory(const char *path) {
    struct stat info;
    return lstat(path, &info) == 0 && S_ISDIR(info.st_mode);
}

// ---- What is there ----------------------------------------------------------
//
// The paths inside the one watched that are remembered: on macOS all that are
// there, on Linux the directories. Each is kept in the one it is in, and found
// there by its name through a table, so that no path takes longer to find for
// there being many, a directory renamed takes along what is in it, and one
// removed costs what was in it alone.

typedef struct PathNode {
    char *name;                       // in its parent
    struct PathNode *parent;          // NULL for the path watched itself
    struct PathNode *children;        // the first of what is in it
    struct PathNode *next, *previous; // what is beside it there
    struct PathNode *same;            // the next at its place in the table
#if defined(__APPLE__)
    bool there;                 // and not only what is in it, as far as was told
#else
    int descriptor;             // inotify's, -1 while it is not watched
    struct PathNode *same_watch; // the next at its place in the table of those
#endif
} PathNode;

typedef struct PathTree {
    PathNode root;
    PathNode **places;
    size_t capacity, count;
} PathTree;

static void *watch_zeroed(size_t count, size_t size) {
    void *memory = calloc(count, size);
    if (memory == NULL) {
        sable_trap("out of memory");
    }

    return memory;
}

static size_t path_hash(const PathNode *parent, const char *name, size_t length) {
    uint64_t hash = 14695981039346656037ull ^ (uint64_t)(uintptr_t)parent;
    for (size_t i = 0; i < length; i++) {
        hash = (hash ^ (unsigned char)name[i]) * 1099511628211ull;
    }

    return (size_t)(hash ^ (hash >> 32));
}

// What is there by the name, or NULL.
static PathNode *path_find(const PathTree *tree, const PathNode *parent, const char *name, size_t length) {
    if (tree->capacity == 0) {
        return NULL;
    }

    PathNode *node = tree->places[path_hash(parent, name, length) & (tree->capacity - 1)];
    while (node != NULL && (node->parent != parent || strncmp(node->name, name, length) != 0 || node->name[length] != '\0')) {
        node = node->same;
    }

    return node;
}

static void path_place(PathTree *tree, PathNode *node) {
    PathNode **place = &tree->places[path_hash(node->parent, node->name, strlen(node->name)) & (tree->capacity - 1)];
    node->same = *place;
    *place = node;
}

// The node, whose name and parent are set, put there.
static void path_link(PathTree *tree, PathNode *node) {
    if (tree->count == tree->capacity) {
        size_t before = tree->capacity;
        PathNode **places = tree->places;
        tree->capacity = before == 0 ? 64 : before * 2;
        tree->places = watch_zeroed(tree->capacity, sizeof(PathNode *));
        for (size_t i = 0; i < before; i++) {
            for (PathNode *at = places[i], *next; at != NULL; at = next) {
                next = at->same;
                path_place(tree, at);
            }
        }

        free(places);
    }

    path_place(tree, node);
    tree->count++;
    node->previous = NULL;
    node->next = node->parent->children;
    if (node->next != NULL) {
        node->next->previous = node;
    }
    node->parent->children = node;
}

static void path_unlink(PathTree *tree, PathNode *node) {
    PathNode **place = &tree->places[path_hash(node->parent, node->name, strlen(node->name)) & (tree->capacity - 1)];
    while (*place != node) {
        place = &(*place)->same;
    }

    *place = node->same;
    tree->count--;
    if (node->next != NULL) {
        node->next->previous = node->previous;
    }

    if (node->previous != NULL) {
        node->previous->next = node->next;
    } else {
        node->parent->children = node->next;
    }
}

static PathNode *path_add(PathTree *tree, PathNode *parent, const char *name) {
    PathNode *node = watch_zeroed(1, sizeof *node);
    node->name = watch_copy(name);
    node->parent = parent;
#if !defined(__APPLE__)
    node->descriptor = -1;
#endif
    path_link(tree, node);
    return node;
}

// The node, with nothing in it, no longer there.
static void path_drop(PathTree *tree, PathNode *node) {
    path_unlink(tree, node);
    free(node->name);
    free(node);
}

// One with nothing in it, of all there is from the node down.
static PathNode *path_last(PathNode *node) {
    while (node->children != NULL) {
        node = node->children;
    }

    return node;
}

// The path, inside the one watched, of the name in the directory, or of the
// directory itself for "": the caller frees it.
static char *path_text(const PathNode *directory, const char *name) {
    size_t length = strlen(name);
    size_t size = length == 0 ? 0 : length + 1;
    for (const PathNode *at = directory; at->parent != NULL; at = at->parent) {
        size += strlen(at->name) + 1;
    }

    char *text = malloc(size == 0 ? 1 : size);
    if (text == NULL) {
        sable_trap("out of memory");
    }

    char *at = text + (size == 0 ? 0 : size - 1);
    *at = '\0';
    if (length == 0 && directory->parent != NULL) {
        name = directory->name;
        directory = directory->parent;
    }

    for (;;) {
        length = strlen(name);
        at -= length;
        memcpy(at, name, length);
        if (at == text) {
            return text;
        }

        *--at = '/';
        name = directory->name;
        directory = directory->parent;
    }
}

// Directories still to be gone into, and what is to be said of what is in
// each: a list and no recursion, as one is closed before those in it are
// opened, however deep they are (#6336).
typedef struct PathStep {
    PathNode *directory;
    int say;
} PathStep;

typedef struct PathSteps {
    PathStep *steps;
    size_t count, capacity;
} PathSteps;

static void path_step(PathSteps *steps, PathNode *directory, int say) {
    if (steps->count == steps->capacity) {
        steps->capacity = steps->capacity == 0 ? 16 : steps->capacity * 2;
        steps->steps = realloc(steps->steps, steps->capacity * sizeof(PathStep));
        if (steps->steps == NULL) {
            sable_trap("out of memory");
        }
    }

    steps->steps[steps->count++] = (PathStep){ directory, say };
}

// Whether a directory could not be opened for want of descriptors or memory,
// of the program's or the system's, which says nothing of the directory.
static bool watch_ran_out(int code) {
    return code == EMFILE || code == ENFILE || code == ENOMEM;
}

#if defined(__APPLE__)

// ---- FSEvents ----------------------------------------------------------------
//
// FSEvents is CoreServices', loaded only by a program that watches: one that
// does not links and loads nothing more. It says which paths something
// happened to, its flags gathered over a while — a file made and written
// and one only written may look the same — so the paths that are there are
// remembered, and what happened is told from whether the path is there now
// and was before. A file is watched by the directory it is in, the rest of
// which is ignored: watched itself, what takes its place a second time goes
// unsaid.

#include <dispatch/dispatch.h>

typedef void *FsEventStream;
typedef void (*FsEventCallback)(FsEventStream stream, void *context, size_t count, void *paths, const uint32_t *flags, const uint64_t *ids);

typedef struct FsEventContext {
    long version;
    void *info;
    const void *retain, *release, *describe;
} FsEventContext;

enum {
    FSEVENT_CREATE_FLAGS = 0x2 /* NoDefer */ | 0x4 /* WatchRoot */ | 0x10 /* FileEvents */,
    FSEVENT_MUST_SCAN = 0x1 | 0x2 | 0x4, // and what was dropped, by the system or by this program
    FSEVENT_ROOT_CHANGED = 0x20,
    FSEVENT_CREATED = 0x100,
    FSEVENT_REMOVED = 0x200,
    FSEVENT_RENAMED = 0x800,
    FSEVENT_MODIFIED = 0x1000,
};

static struct {
    const void *(*string)(const void *allocator, const uint8_t *bytes, long count, uint32_t encoding, unsigned char external);
    const void *(*array)(const void *allocator, const void **values, long count, const void *callbacks);
    void (*release)(const void *object);
    const void *array_callbacks;
    FsEventStream (*create)(const void *allocator, FsEventCallback callback, FsEventContext *context, const void *paths, uint64_t since, double latency, uint32_t flags);
    void (*set_queue)(FsEventStream stream, dispatch_queue_t queue);
    unsigned char (*start)(FsEventStream stream);
    void (*stop)(FsEventStream stream);
    void (*invalidate)(FsEventStream stream);
    void (*let_go)(FsEventStream stream);
    bool loaded;
} fsevents;

static void fsevents_load(void *context) {
    (void)context;
    void *services = dlopen("/System/Library/Frameworks/CoreServices.framework/CoreServices", RTLD_LAZY | RTLD_LOCAL);
    if (services == NULL) {
        return;
    }

    fsevents.string = dlsym(services, "CFStringCreateWithBytes");
    fsevents.array = dlsym(services, "CFArrayCreate");
    fsevents.release = dlsym(services, "CFRelease");
    fsevents.array_callbacks = dlsym(services, "kCFTypeArrayCallBacks");
    fsevents.create = dlsym(services, "FSEventStreamCreate");
    fsevents.set_queue = dlsym(services, "FSEventStreamSetDispatchQueue");
    fsevents.start = dlsym(services, "FSEventStreamStart");
    fsevents.stop = dlsym(services, "FSEventStreamStop");
    fsevents.invalidate = dlsym(services, "FSEventStreamInvalidate");
    fsevents.let_go = dlsym(services, "FSEventStreamRelease");
    fsevents.loaded = fsevents.string && fsevents.array && fsevents.release && fsevents.array_callbacks && fsevents.create
                      && fsevents.set_queue && fsevents.start && fsevents.stop && fsevents.invalidate && fsevents.let_go;
}

// What is at the path, or NULL: one that is there, or only holds one that is.
static PathNode *path_at(PathTree *tree, const char *path, bool add) {
    PathNode *node = &tree->root;
    while (node != NULL && *path != '\0') {
        size_t length = strcspn(path, "/");
        PathNode *inside = path_find(tree, node, path, length);
        if (inside == NULL && add) {
            char *name = strndup(path, length);
            if (name == NULL) {
                sable_trap("out of memory");
            }

            inside = path_add(tree, node, name);
            free(name);
        }

        node = inside;
        path += length + (path[length] == '/');
    }

    return node;
}

// The node no longer there, nor anything that was in it; of the path watched
// itself, what was in it.
static void path_remove(PathTree *tree, PathNode *node) {
    for (PathNode *at = path_last(node), *up; at != node; at = path_last(up)) {
        up = at->parent;
        path_drop(tree, at);
    }

    // And what it was in, if nothing was told of that but this.
    node->there = false;
    while (node->parent != NULL && node->children == NULL && !node->there) {
        PathNode *up = node->parent;
        path_drop(tree, node);
        node = up;
    }
}

typedef struct WatchState {
    void *watch;
    char *root; // its real path, as FSEvents gives paths
    bool recursive, directory;
    bool gone; // the root, as was last said
    FsEventStream stream;
    dispatch_queue_t queue;
    PathTree there;
} WatchState;

// What the directory holds remembered as there, and, when 'report', what
// was not known to be reported as made. False, with errno, where there was
// no descriptor left to read one of them: one that may not be read, or is
// gone, is passed over.
static bool watch_learn(WatchState *state, PathNode *from, bool report) {
    PathSteps left = { 0 };
    path_step(&left, from, report);
    int code = 0;
    while (code == 0 && left.count > 0) {
        PathNode *directory = left.steps[--left.count].directory;
        char *relative = path_text(directory, "");
        char *path = watch_join(state->root, relative);
        DIR *entries = opendir(path);
        if (entries == NULL && watch_ran_out(errno)) {
            code = errno;
        }

        struct dirent *entry;
        while (entries != NULL && (entry = readdir(entries)) != NULL) {
            if (strcmp(entry->d_name, ".") == 0 || strcmp(entry->d_name, "..") == 0) {
                continue;
            }

            bool is_directory = entry->d_type == DT_DIR;
            if (entry->d_type == DT_UNKNOWN) {
                char *whole = watch_join(path, entry->d_name);
                is_directory = watch_is_directory(whole);
                free(whole);
            }

            PathNode *inside = path_find(&state->there, directory, entry->d_name, strlen(entry->d_name));
            if (inside == NULL) {
                inside = path_add(&state->there, directory, entry->d_name);
            }

            if (!inside->there) {
                inside->there = true;
                if (report) {
                    char *text = watch_join(relative, entry->d_name);
                    watch_report(state->watch, WATCH_CREATED, text, strlen(text));
                    free(text);
                }
            }

            if (state->recursive && is_directory) {
                path_step(&left, inside, report);
            }
        }

        if (entries != NULL) {
            closedir(entries);
        }

        free(path);
        free(relative);
    }

    free(left.steps);
    errno = code;
    return code == 0;
}

// The same as it goes on: what could not be read must be looked for.
static void watch_learn_more(WatchState *state, PathNode *from, const char *relative) {
    if (!watch_learn(state, from, true)) {
        watch_report(state->watch, WATCH_RESCAN, relative, strlen(relative));
    }
}

// The root's going and coming, told once each.
static void watch_root(WatchState *state) {
    struct stat info;
    bool gone = lstat(state->root, &info) != 0;
    if (gone != state->gone) {
        state->gone = gone;
        if (gone) {
            path_remove(&state->there, &state->there.root);
        }
        watch_report(state->watch, gone ? WATCH_REMOVED : WATCH_CREATED, "", 0);
        if (!gone && state->directory) {
            watch_learn_more(state, &state->there.root, "");
        }
    }
}

// Whether something there before and now was written, or had its place taken.
static bool watch_is_change(uint32_t flags) {
    return (flags & (FSEVENT_MODIFIED | FSEVENT_RENAMED)) != 0
           || (flags & (FSEVENT_CREATED | FSEVENT_REMOVED)) == (FSEVENT_CREATED | FSEVENT_REMOVED);
}

static void watch_event(WatchState *state, const char *path, uint32_t flags) {
    if (flags & FSEVENT_MUST_SCAN) {
        // What is there is known anew, for what is told of after.
        path_remove(&state->there, &state->there.root);
        if (state->directory) {
            (void)!watch_learn(state, &state->there.root, false);
        }
        watch_report(state->watch, WATCH_RESCAN, "", 0);
        return;
    }

    size_t length = strlen(state->root);
    bool at_root = strcmp(path, state->root) == 0;
    if ((flags & FSEVENT_ROOT_CHANGED) || at_root) {
        watch_root(state);
        if (at_root && !state->directory && !state->gone && watch_is_change(flags)) {
            watch_report(state->watch, WATCH_MODIFIED, "", 0);
        }
        return;
    }

    bool top = length == 1; // the root of the file system
    if (strncmp(path, state->root, length) != 0 || (!top && path[length] != '/')) {
        return;
    }

    const char *relative = path + length + (top ? 0 : 1);
    if (relative[0] == '\0' || (!state->recursive && strchr(relative, '/') != NULL)) {
        return;
    }

    struct stat info;
    bool exists = lstat(path, &info) == 0;
    if (exists && state->gone) {
        watch_root(state);
    }

    PathNode *node = path_at(&state->there, relative, false);
    bool known = node != NULL && node->there;
    if (!exists) {
        if (known) {
            path_remove(&state->there, node);
            watch_report(state->watch, WATCH_REMOVED, relative, strlen(relative));
        } else if (flags & FSEVENT_CREATED) {
            // Made and gone again before it was heard of.
            watch_report(state->watch, WATCH_CREATED, relative, strlen(relative));
            watch_report(state->watch, WATCH_REMOVED, relative, strlen(relative));
        }
    } else if (!known) {
        node = path_at(&state->there, relative, true);
        node->there = true;
        watch_report(state->watch, WATCH_CREATED, relative, strlen(relative));
        if (S_ISDIR(info.st_mode) && state->recursive) {
            watch_learn_more(state, node, relative);
        }
    } else if (!S_ISDIR(info.st_mode) && watch_is_change(flags)) {
        watch_report(state->watch, WATCH_MODIFIED, relative, strlen(relative));
    }
}

static void watch_heard(FsEventStream stream, void *context, size_t count, void *paths, const uint32_t *flags, const uint64_t *ids) {
    (void)stream;
    (void)ids;
    WatchState *state = context;
    for (size_t i = 0; i < count; i++) {
        watch_event(state, ((char **)paths)[i], flags[i]);
    }

    // FSEvents may say nothing of the root's own going or coming where it
    // went with a directory above it, only of what was in it.
    watch_root(state);
}

static void watch_nothing(void *context) {
    (void)context;
}

static void watch_state_free(WatchState *state) {
    path_remove(&state->there, &state->there.root);
    free(state->there.places);
    free(state->root);
    free(state);
}

// Whether there are the descriptors that FSEvents opens to watch the path: one
// for each directory on the way to it, as it watches for its being moved, and
// three besides, and one more to read a directory by after. It is asked
// before, as FSEvents loses one for good each time it has too few to begin.
// False with errno.
static bool watch_has_room(const char *path, size_t length) {
    enum { WATCH_SPARE = 4 };
    size_t count = 1 + WATCH_SPARE;
    for (size_t i = 0; i < length; i++) {
        count += path[i] == '/';
    }

    int *held = malloc(count * sizeof *held);
    if (held == NULL) {
        sable_trap("out of memory");
    }

    size_t have = 0;
    while (have < count && (held[have] = open("/", O_RDONLY | O_CLOEXEC)) >= 0) {
        have++;
    }

    int code = errno;
    for (size_t i = 0; i < have; i++) {
        close(held[i]);
    }

    free(held);
    errno = code;
    return have == count;
}

static void *watch_open(void *watch, const char *name, bool recursive, FileError *error) {
    static dispatch_once_t once;
    dispatch_once_f(&once, NULL, fsevents_load);
    struct stat info;
    if (stat(name, &info) != 0) {
        file_failed(error);
        return NULL;
    }

    char *root = realpath(name, NULL);
    if (root == NULL) {
        file_failed(error);
        return NULL;
    }

    if (!fsevents.loaded) {
        free(root);
        error->kind = FILE_ERROR_UNSUPPORTED;
        error->code = ENOTSUP;
        return NULL;
    }

    WatchState *state = calloc(1, sizeof *state);
    if (state == NULL) {
        sable_trap("out of memory");
    }

    state->watch = watch;
    state->root = root;
    state->recursive = recursive;
    state->directory = S_ISDIR(info.st_mode);
    state->queue = dispatch_queue_create("sable.watch", DISPATCH_QUEUE_SERIAL);
    size_t length = strlen(root);
    if (!state->directory) {
        length = (size_t)(strrchr(root, '/') - root);
        length = length == 0 ? 1 : length;
    }

    if (!watch_has_room(root, length)) {
        file_failed(error);
        dispatch_release(state->queue);
        watch_state_free(state);
        return NULL;
    }

    const void *path = fsevents.string(NULL, (const uint8_t *)root, (long)length, 0x08000100 /* UTF-8 */, 0);
    const void *paths = path == NULL ? NULL : fsevents.array(NULL, &path, 1, fsevents.array_callbacks);
    FsEventContext context = { .info = state };
    if (paths != NULL) {
        state->stream = fsevents.create(NULL, watch_heard, &context, paths, UINT64_MAX /* since now */, 0.02, FSEVENT_CREATE_FLAGS);
        fsevents.release(paths);
    }

    if (path != NULL) {
        fsevents.release(path);
    }

    bool started = false;
    int unread = 0;
    if (state->stream != NULL) {
        // Held back until what is there is known.
        dispatch_suspend(state->queue);
        fsevents.set_queue(state->stream, state->queue);
        started = fsevents.start(state->stream) != 0;
        if (started && state->directory && !watch_learn(state, &state->there.root, false)) {
            unread = errno;
        }
        dispatch_resume(state->queue);
    }

    if (!started) {
        if (state->stream != NULL) {
            fsevents.invalidate(state->stream);
            fsevents.let_go(state->stream);
        }
        dispatch_release(state->queue);
        watch_state_free(state);
        error->kind = FILE_ERROR_OTHER;
        error->code = EIO;
        return NULL;
    }

    if (unread != 0) {
        watch_close(state);
        errno = unread;
        file_failed(error);
        return NULL;
    }

    return state;
}

static PlatformSocket watch_descriptor(void *state) {
    (void)state;
    return -1;
}

static bool watch_read(void *state) {
    (void)state;
    return false;
}

static void watch_close(void *handle) {
    WatchState *state = handle;
    fsevents.stop(state->stream);
    fsevents.invalidate(state->stream);
    // What was being told is told first: nothing is after.
    dispatch_sync_f(state->queue, NULL, watch_nothing);
    fsevents.let_go(state->stream);
    dispatch_release(state->queue);
    watch_state_free(state);
}

#else

// ---- inotify -----------------------------------------------------------------
//
// inotify watches one directory, not what is inside it: each directory is
// watched as it is found, and what one found later already holds is
// reported as made (inotify may say so too: twice is better than not). A
// file is watched by the directory it is in, the rest of which is ignored:
// a watch of its own would be of the file there is now, and not of the one
// that takes its place. Once the root is gone, the nearest directory above it
// that is there is watched until it comes back.

#include <sys/inotify.h>

enum {
    INOTIFY_WANTED = IN_CREATE | IN_DELETE | IN_MODIFY | IN_MOVED_FROM | IN_MOVED_TO | IN_DELETE_SELF | IN_MOVE_SELF | IN_EXCL_UNLINK,
    INOTIFY_ABOVE = IN_CREATE | IN_MOVED_TO | IN_DELETE_SELF | IN_MOVE_SELF | IN_ONLYDIR,
};

typedef struct WatchState {
    void *watch;
    char *root; // its real path, or that of the directory of the file watched
    char *only; // the one name in it watched, or NULL
    bool recursive;
    bool gone; // the one path watched, as was last said
    // While the root is gone: the directory above it watched for its return,
    // -1 for none, and the name in it that is the next of the way to it.
    int above;
    char *awaited;
    int inotify;
    PathTree there; // the directories watched
    PathNode **watched; // and a table of them by their descriptors
    size_t watched_capacity, watched_count;
    // What was moved from, until what it was moved to is read: its path
    // inside the root, its node if it is a directory watched, and the cookie
    // the two halves share.
    char *moved;
    PathNode *moved_directory;
    uint32_t moved_cookie;
} WatchState;

static PathNode *watch_find(const WatchState *state, int descriptor) {
    if (state->watched_capacity == 0) {
        return NULL;
    }

    PathNode *node = state->watched[(size_t)descriptor & (state->watched_capacity - 1)];
    while (node != NULL && node->descriptor != descriptor) {
        node = node->same_watch;
    }

    return node;
}

static void watch_place(WatchState *state, PathNode *node) {
    PathNode **place = &state->watched[(size_t)node->descriptor & (state->watched_capacity - 1)];
    node->same_watch = *place;
    *place = node;
}

// The node's directory is watched, by the descriptor.
static void watch_note(WatchState *state, PathNode *node, int descriptor) {
    if (state->watched_count == state->watched_capacity) {
        size_t before = state->watched_capacity;
        PathNode **watched = state->watched;
        state->watched_capacity = before == 0 ? 64 : before * 2;
        state->watched = watch_zeroed(state->watched_capacity, sizeof(PathNode *));
        for (size_t i = 0; i < before; i++) {
            for (PathNode *at = watched[i], *next; at != NULL; at = next) {
                next = at->same_watch;
                watch_place(state, at);
            }
        }

        free(watched);
    }

    node->descriptor = descriptor;
    watch_place(state, node);
    state->watched_count++;
}

// And no longer is.
static void watch_unnote(WatchState *state, PathNode *node) {
    PathNode **place = &state->watched[(size_t)node->descriptor & (state->watched_capacity - 1)];
    while (*place != node) {
        place = &(*place)->same_watch;
    }

    *place = node->same_watch;
    state->watched_count--;
    node->descriptor = -1;
}

// The node no longer kept, nor those it is in, where nothing needs it: it is
// not watched, and holds none that is.
static void watch_prune(WatchState *state, PathNode *node) {
    while (node->parent != NULL && node->descriptor < 0 && node->children == NULL) {
        PathNode *up = node->parent;
        path_drop(&state->there, node);
        node = up;
    }
}

// The directory no longer watched, nor those in it.
static void watch_leave(WatchState *state, PathNode *node) {
    for (PathNode *at = path_last(node);;) {
        if (at->descriptor >= 0) {
            inotify_rm_watch(state->inotify, at->descriptor);
            watch_unnote(state, at);
        }

        if (at == node) {
            break;
        }

        PathNode *up = at->parent;
        path_drop(&state->there, at);
        at = path_last(up);
    }

    watch_prune(state, node);
}

// The node, with what is in it, at another place; false for one in itself,
// where it can be no longer by the time it is looked for.
static bool watch_move(WatchState *state, PathNode *node, PathNode *parent, const char *name) {
    for (const PathNode *up = parent; up != NULL; up = up->parent) {
        if (up == node) {
            return false;
        }
    }

    char *copy = watch_copy(name);
    path_unlink(&state->there, node);
    free(node->name);
    node->name = copy;
    node->parent = parent;
    path_link(&state->there, node);
    return true;
}

// The node of the name in the directory, watched or not.
static PathNode *watch_node(WatchState *state, PathNode *directory, const char *name) {
    PathNode *node = path_find(&state->there, directory, name, strlen(name));
    return node != NULL ? node : path_add(&state->there, directory, name);
}

// The directory at the node's path watched: its node, which is another where
// it was watched by another path, and 'known' whether it was watched at all.
// A link is not followed, but to the root itself. NULL, with errno, where it
// cannot be.
static PathNode *watch_one(WatchState *state, PathNode *node, bool *known) {
    char *relative = path_text(node, "");
    char *path = watch_join(state->root, relative);
    int descriptor = inotify_add_watch(state->inotify, path, INOTIFY_WANTED | (node->parent == NULL ? 0 : IN_ONLYDIR | IN_DONT_FOLLOW));
    int code = errno;
    free(path);
    free(relative);
    if (descriptor < 0) {
        watch_prune(state, node);
        errno = code;
        return NULL;
    }

    PathNode *there = watch_find(state, descriptor);
    if (there != NULL && there != node && node->parent == NULL) {
        // One that was in the root has its place.
        watch_unnote(state, there);
        watch_prune(state, there);
        there = NULL;
    }

    *known = there != NULL;
    if (there == node) {
        return node;
    }

    if (there == NULL) {
        if (node->descriptor >= 0 && node->parent == NULL) {
            watch_unnote(state, node);
        } else if (node->descriptor >= 0) {
            // In the place of another, which has more still to be told of.
            node = path_add(&state->there, node->parent, node->name);
        }

        watch_note(state, node, descriptor);
        return node;
    }

    bool moved = watch_move(state, there, node->parent, node->name);
    watch_prune(state, node);
    errno = ELOOP;
    return moved ? there : NULL;
}

// What watch_walk reports of what the directories hold: nothing; what those
// hold that were not watched before, which nothing else tells of; or all.
enum { SAY_NOTHING, SAY_NEW, SAY_ALL };

// The directory watched, and, when recursive, those in it, what they hold
// reported as 'say' has it. False, with errno, where the system watches no
// more, or opens none to look for those in it.
static bool watch_walk(WatchState *state, PathNode *from, int say) {
    PathSteps left = { 0 };
    path_step(&left, from, say);
    int code = 0;
    while (code == 0 && left.count > 0) {
        PathStep step = left.steps[--left.count];
        bool root = step.directory->parent == NULL;
        bool known = false;
        PathNode *directory = watch_one(state, step.directory, &known);
        if (directory == NULL) {
            // Gone already, it is no failure; nor one that may not be read,
            // or whose path is too long: it is passed over, and the rest
            // watched.
            bool passed = errno == ENOENT || errno == ENOTDIR || errno == ELOOP || errno == EACCES || errno == EPERM || errno == ENAMETOOLONG;
            code = passed && !root ? 0 : errno;
            continue;
        }

        if (!state->recursive) {
            continue;
        }

        if (step.say == SAY_NEW && !known) {
            step.say = SAY_ALL;
        }

        char *relative = path_text(directory, "");
        char *path = watch_join(state->root, relative);
        DIR *entries = opendir(path);
        if (entries == NULL && watch_ran_out(errno)) {
            code = errno;
        }

        struct dirent *entry;
        while (entries != NULL && (entry = readdir(entries)) != NULL) {
            if (strcmp(entry->d_name, ".") == 0 || strcmp(entry->d_name, "..") == 0) {
                continue;
            }

            if (step.say == SAY_ALL) {
                char *inside = watch_join(relative, entry->d_name);
                watch_report(state->watch, WATCH_CREATED, inside, strlen(inside));
                free(inside);
            }

            bool is_directory = entry->d_type == DT_DIR;
            if (entry->d_type == DT_UNKNOWN) {
                char *whole = watch_join(path, entry->d_name);
                is_directory = watch_is_directory(whole);
                free(whole);
            }

            if (is_directory) {
                path_step(&left, watch_node(state, directory, entry->d_name), step.say);
            }
        }

        if (entries != NULL) {
            closedir(entries);
        }

        free(path);
        free(relative);
    }

    while (left.count > 0) {
        watch_prune(state, left.steps[--left.count].directory);
    }

    free(left.steps);
    errno = code;
    return code == 0;
}

static void watch_close(void *handle) {
    WatchState *state = handle;
    close(state->inotify);
    PathNode *root = &state->there.root;
    for (PathNode *at = path_last(root), *up; at != root; at = path_last(up)) {
        up = at->parent;
        path_drop(&state->there, at);
    }

    free(state->there.places);
    free(state->watched);
    free(state->root);
    free(state->only);
    free(state->awaited);
    free(state->moved);
    free(state);
}

// What was moved from, with nothing read of where to: moved out, removed,
// and, a directory, no longer watched, nor those in it.
static void watch_moved_out(WatchState *state) {
    if (state->moved == NULL) {
        return;
    }

    watch_report(state->watch, WATCH_REMOVED, state->moved, strlen(state->moved));
    if (state->moved_directory != NULL) {
        watch_leave(state, state->moved_directory);
    }

    free(state->moved);
    state->moved = NULL;
}

// The path watched itself gone, or there, told once each.
static void watch_tell(WatchState *state, bool gone) {
    if (state->gone != gone) {
        state->gone = gone;
        watch_report(state->watch, gone ? WATCH_REMOVED : WATCH_CREATED, "", 0);
    }
}

// The directory of the root, gone, watched again with what is in it, if one is
// there by now; else what it is to come back in, which is looked for there
// once more as soon as it is watched. Where that may not be read, or the
// system watches no more, nothing is heard of it again.
static void watch_seek(WatchState *state) {
    for (;;) {
        if (state->above >= 0) {
            inotify_rm_watch(state->inotify, state->above);
            state->above = -1;
        }

        struct stat info;
        if (stat(state->root, &info) == 0 && S_ISDIR(info.st_mode)) {
            bool known;
            PathNode *root = watch_one(state, &state->there.root, &known);
            int code = errno;
            if (root != NULL) {
                // That of a file says nothing of the file.
                char *file = state->only == NULL ? NULL : watch_join(state->root, state->only);
                if (file == NULL || lstat(file, &info) == 0) {
                    watch_tell(state, false);
                }

                free(file);
                if (!watch_walk(state, root, SAY_ALL)) {
                    // Gone again, its own events say so.
                    watch_report(state->watch, WATCH_RESCAN, "", 0);
                }
                return;
            }

            if (code != ENOENT && code != ENOTDIR) {
                watch_report(state->watch, WATCH_RESCAN, "", 0);
                return;
            }
        }

        // Up, until one is there. ("/" always is.)
        char *path = watch_copy(state->root);
        free(state->awaited);
        state->awaited = NULL;
        int code = ENOENT;
        while (state->above < 0 && (code == ENOENT || code == ENOTDIR)) {
            char *last = strrchr(path, '/');
            if (last[1] == '\0') {
                break;
            }

            free(state->awaited);
            state->awaited = watch_copy(last + 1);
            last[last == path ? 1 : 0] = '\0';
            state->above = inotify_add_watch(state->inotify, path, INOTIFY_ABOVE);
            code = errno;
        }

        // What came to be there before it was watched is told by no event.
        bool come = false;
        if (state->above >= 0) {
            char *next = watch_join(path, state->awaited);
            come = stat(next, &info) == 0 && S_ISDIR(info.st_mode);
            free(next);
        }

        free(path);
        if (!come) {
            return;
        }
    }
}

// The root is gone, or moved: nothing in it is watched any more, as what
// happens there is at no path of its old name.
static void watch_lost(WatchState *state) {
    watch_tell(state, true);
    watch_leave(state, &state->there.root);
    watch_seek(state);
}

static void *watch_open(void *watch, const char *name, bool recursive, FileError *error) {
    // Absolute: what is found later is looked for by it, wherever the
    // program's current directory is by then.
    struct stat info;
    char *root = realpath(name, NULL);
    if (root == NULL || stat(root, &info) != 0) {
        file_failed(error);
        free(root);
        return NULL;
    }

    int descriptor = inotify_init1(IN_NONBLOCK | IN_CLOEXEC);
    if (descriptor < 0) {
        file_failed(error);
        free(root);
        return NULL;
    }

    WatchState *state = calloc(1, sizeof *state);
    if (state == NULL) {
        sable_trap("out of memory");
    }

    state->watch = watch;
    state->root = root;
    if (S_ISDIR(info.st_mode)) {
        state->recursive = recursive;
    } else {
        // Absolute, so a separator is before its name.
        char *last = strrchr(root, '/');
        state->only = watch_copy(last + 1);
        last[last == root ? 1 : 0] = '\0';
    }

    state->above = -1;
    state->inotify = descriptor;
    state->there.root.descriptor = -1;
    if (!watch_walk(state, &state->there.root, SAY_NOTHING)) {
        file_failed(error);
        if (error->code == ENOSPC) {
            // Said of a watch, it is no full disk.
            error->kind = FILE_ERROR_WATCHES;
        }
        watch_close(state);
        return NULL;
    }

    return state;
}

static PlatformSocket watch_descriptor(void *state) {
    return ((WatchState *)state)->inotify;
}

static void watch_event(WatchState *state, const struct inotify_event *event) {
    bool renamed = (event->mask & IN_MOVED_TO) && state->moved != NULL && state->moved_cookie == event->cookie;
    if (!renamed) {
        // Said, and what was moved no longer watched, before anything else:
        // this event may be of what is in it.
        watch_moved_out(state);
    }

    if (event->mask & IN_Q_OVERFLOW) {
        // A directory made meanwhile may be watched by no one, and the root
        // may be gone, or another by now.
        if (state->above >= 0) {
            watch_seek(state);
        } else if (!watch_walk(state, &state->there.root, SAY_NOTHING) && (errno == ENOENT || errno == ENOTDIR)) {
            watch_lost(state);
        }
        watch_report(state->watch, WATCH_RESCAN, "", 0);
        return;
    }

    if (event->wd == state->above) {
        if ((event->mask & (IN_DELETE_SELF | IN_MOVE_SELF | IN_IGNORED)) || (event->len > 0 && strcmp(event->name, state->awaited) == 0)) {
            watch_seek(state);
        }
        return;
    }

    PathNode *found = watch_find(state, event->wd);
    if (found == NULL) {
        return;
    }

    bool root = found->parent == NULL;
    if (root && (event->mask & (IN_DELETE_SELF | IN_MOVE_SELF | IN_IGNORED))) {
        // (Ignored before it is known to be gone, its file system is.)
        watch_lost(state);
        return;
    }

    if (event->mask & IN_IGNORED) {
        watch_unnote(state, found);
        watch_prune(state, found);
        return;
    }

    if (event->len == 0 || (state->only != NULL && strcmp(event->name, state->only) != 0)) {
        return;
    }

    char *inside = state->only != NULL ? watch_copy("") : path_text(found, event->name);
    size_t length = strlen(inside);
    if (renamed) {
        watch_report_renamed(state->watch, state->moved, inside);
        // Watched on, as those in it are, by their new paths, which what
        // already happened in them and is still to be read is then told by.
        if (state->moved_directory != NULL) {
            watch_move(state, state->moved_directory, found, event->name);
        }

        free(state->moved);
        state->moved = NULL;
        // Gone through all the same: one made in it just before the move was
        // not found by its old path.
        if ((event->mask & IN_ISDIR) && state->recursive && !watch_walk(state, watch_node(state, found, event->name), SAY_NEW)) {
            watch_report(state->watch, WATCH_RESCAN, inside, length);
        }
    } else if (event->mask & (IN_CREATE | IN_MOVED_TO)) {
        state->gone = false;
        watch_report(state->watch, WATCH_CREATED, inside, length);
        if ((event->mask & IN_ISDIR) && state->recursive && !watch_walk(state, watch_node(state, found, event->name), SAY_ALL)) {
            // No more can be watched: what is in it must be looked for.
            watch_report(state->watch, WATCH_RESCAN, inside, length);
        }
    } else if (event->mask & (IN_DELETE | IN_MOVED_FROM)) {
        if ((event->mask & IN_MOVED_FROM) && state->only == NULL) {
            // Said once where it went is read: a rename, or out. Until then
            // a directory is watched on.
            state->moved = watch_copy(inside);
            state->moved_directory = event->mask & IN_ISDIR ? path_find(&state->there, found, event->name, strlen(event->name)) : NULL;
            state->moved_cookie = event->cookie;
        } else {
            state->gone = state->only != NULL;
            watch_report(state->watch, WATCH_REMOVED, inside, length);
        }
    } else if ((event->mask & IN_MODIFY) && !(event->mask & IN_ISDIR)) {
        watch_report(state->watch, WATCH_MODIFIED, inside, length);
    }

    free(inside);
}

static bool watch_read(void *handle) {
    WatchState *state = handle;
    _Alignas(struct inotify_event) char buffer[16384];
    ssize_t got;
    do {
        got = read(state->inotify, buffer, sizeof buffer);
    } while (got < 0 && errno == EINTR);
    if (got <= 0) {
        // Nothing follows what was moved from: it moved out.
        bool moved = state->moved != NULL;
        watch_moved_out(state);
        return moved;
    }

    for (char *at = buffer; at < buffer + got;) {
        const struct inotify_event *event = (const struct inotify_event *)at;
        watch_event(state, event);
        at += sizeof *event + event->len;
    }

    // A move's two halves come one after the other, but the second may be
    // in the next read.
    return true;
}

#endif
