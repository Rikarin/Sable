// The Sable runtime: plugins — Sable libraries loaded as the program runs (#243).
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Plugins -------------------------------------------------------------------

// A plugin is a shared library of Sable units ('sable build --emit plugin',
// docs/06 §6.3): its own code and its own copies of the library's, with no
// runtime of its own. Each runtime function it calls is a thunk that jumps
// through a slot, filled as it is first called by asking the program for the
// function by name (sable_plugin_lookup, which its start is given), and what
// it reads of the runtime's data it reads where the program's is. So one
// runtime, the program's, serves both: one allocator, one executor, one set
// of registries, and a value made on either side is freed on the other.
//
// The program has a table of its runtime's symbols only when it is built to
// load plugins ('--plugin-host'): an object the driver links in, which gives
// the table, and the program's manifest, to sable_plugin_host as it starts.
// Any other program pays nothing, and loading a plugin into it fails.
//
// A plugin's manifest says what it was built against: the toolchain, the
// target, how generic code was compiled, and each module it shares with its
// host by a hash of that module's interface. One the program does not match
// is refused before any of the plugin's code runs: its start, which runs the
// constructors of its units — what they register, its globals — is called
// only after.
//
// What it registers is tagged with its image (objects.c), and forgotten as it
// is unloaded; its globals' deinit, which it registers as an exit hook, runs
// then. Its objects — those whose metadata is in its image, or was made of a
// type that is, which hold its code — are tracked from the moment one is loaded (leaks.c), so that an
// unload while any is alive is refused, and the plugin stays loaded, stopped,
// until an unload finds none.

typedef struct {
    const char *name;
    void *address;
} SablePluginSymbol;

static const SablePluginSymbol *host_symbols;
static int64_t host_symbol_count;
static const char *host_manifest;

// The program's runtime, by name, and its manifest: given by the object a
// host is linked with, as it starts. The names are sorted.
void sable_plugin_host(const SablePluginSymbol *symbols, int64_t count, const char *manifest) {
    images_come = true;
    host_symbols = symbols;
    host_symbol_count = count;
    host_manifest = manifest;
}

// What the program's table has of a name, or null. Only code of another image
// asks, for all it calls of the runtime, before it can make an object.
static void *host_symbol(const char *name) {
    __atomic_store_n(&several_images, true, __ATOMIC_RELAXED);
    int64_t low = 0, high = host_symbol_count - 1;
    while (low <= high) {
        int64_t middle = low + (high - low) / 2;
        int order = strcmp(host_symbols[middle].name, name);
        if (order == 0) {
            return host_symbols[middle].address;
        }

        if (order < 0) {
            low = middle + 1;
        } else {
            high = middle - 1;
        }
    }

    return NULL;
}

// A runtime function or variable, for a plugin's slot.
void *sable_plugin_lookup(const char *name) {
    void *found = host_symbol(name);
    if (found != NULL) {
        return found;
    }

    static char message[256];
    snprintf(message, sizeof message, "a plugin asked for '%s', which this program's runtime does not have", name);
    sable_trap(message);
}

typedef struct {
    int64_t image; // 0: the slot is free
    void *library;
    bool stopped;
    int32_t starting; // in how many images its load is, while its start runs; else 0
    int64_t work;     // what this thread had started before it (work_started)
} SablePlugin;

static SablePlugin plugins[PLUGIN_IMAGES];
static int64_t next_image = 1;
static _Thread_local char *plugin_message; // the last failure of this thread's

static void plugin_failed(const char *format, const char *a, const char *b, const char *c) {
    char text[1024];
    snprintf(text, sizeof text, format, a, b, c);
    free(plugin_message);
    plugin_message = strdup(text);
}

// Why this thread's last load or unload failed: where it says that a library
// was not loaded (PLUGIN_NOT_LOADED, PLUGIN_TOO_MANY) the reason alone, which
// PluginError's description gives the path before, and else the whole of it.
const char *sable_plugin_error(void) {
    return plugin_message != NULL ? plugin_message : "";
}

// Before an image is loaded or unloaded, or a patch applied (images_take,
// objects.c): whether this thread may. Not one in a function of a plugin's that the
// runtime called for it, a description's say, or in an operation of a
// lock-free collection. An unload waits for each thread to leave those, this
// one would for itself, and another's for this one.
static bool images_begin(void) {
    if (current_thread()->epoch_depth != 0) {
        plugin_failed("a plugin cannot be loaded or unloaded by a plugin's code that writes out, casts or boxes a value%s%s%s", "", "", "");
        return false;
    }

    images_take();
    return true;
}

static void images_end(void) {
    registries_collect();
    images_restore(images_held() - 1);
}

// Waits until every thread has left what it was reading, or calling, of the
// registries as they were before this.
static void images_quiet(void) {
    int64_t from = sable_epoch_advance();
    for (int64_t turns = 0; sable_epoch_advance() - from < 2; turns++) {
        if (turns < 64) {
            thread_yield();
        } else {
            sable_time_sleep(100000);
        }
    }
}

enum {
    PLUGIN_NOT_A_HOST = -1,
    PLUGIN_NOT_LOADED = -2,
    PLUGIN_NOT_A_PLUGIN = -3,
    PLUGIN_INCOMPATIBLE = -4,
    PLUGIN_UNSUPPORTED = -5,
    PLUGIN_TOO_MANY = -6,
};

// The value of a manifest's line that starts with the key and a space, its
// length in 'length'; null where there is none.
static const char *manifest_value(const char *manifest, const char *key, size_t *length) {
    size_t key_length = strlen(key);
    for (const char *line = manifest; *line != 0;) {
        const char *end = strchr(line, '\n');
        size_t line_length = end == NULL ? strlen(line) : (size_t)(end - line);
        if (line_length > key_length && strncmp(line, key, key_length) == 0 && line[key_length] == ' ') {
            *length = line_length - key_length - 1;
            return line + key_length + 1;
        }

        if (end == NULL) {
            break;
        }

        line = end + 1;
    }

    return NULL;
}

static bool same_value(const char *a, size_t a_length, const char *b, size_t b_length) {
    return a != NULL && b != NULL && a_length == b_length && memcmp(a, b, a_length) == 0;
}

// Whether a plugin built as its manifest says runs in this program; why not in plugin_message.
static bool plugin_compatible(const char *path, const char *manifest) {
    static const char *const header[] = { "sable-plugin", "toolchain", "target" };
    for (size_t i = 0; i < sizeof header / sizeof header[0]; i++) {
        size_t mine_length = 0, its_length = 0;
        const char *mine = manifest_value(host_manifest, header[i], &mine_length);
        const char *its = manifest_value(manifest, header[i], &its_length);
        if (!same_value(mine, mine_length, its, its_length)) {
            plugin_failed("'%s' was built with another %s than this program", path, header[i], "");
            return false;
        }
    }

    // Each module it shares, with the program's interface of it.
    for (const char *line = manifest; *line != 0;) {
        const char *end = strchr(line, '\n');
        size_t line_length = end == NULL ? strlen(line) : (size_t)(end - line);
        if (line_length > 7 && strncmp(line, "module ", 7) == 0) {
            const char *name = line + 7;
            const char *space = memchr(name, ' ', line_length - 7);
            if (space != NULL) {
                char key[300];
                size_t name_length = (size_t)(space - name);
                if (name_length + 8 < sizeof key) {
                    snprintf(key, sizeof key, "module %.*s", (int)name_length, name);
                    size_t mine_length = 0;
                    const char *mine = manifest_value(host_manifest, key, &mine_length);
                    const char *its = space + 1;
                    size_t its_length = line_length - (size_t)(its - line);
                    char module[256];
                    snprintf(module, sizeof module, "%.*s", (int)name_length, name);
                    if (mine == NULL) {
                        plugin_failed("'%s' was built against the module '%s', which this program does not share", path, module, "");
                        return false;
                    }

                    if (!same_value(mine, mine_length, its, its_length)) {
                        plugin_failed("'%s' was built against another interface of the module '%s' than this program's", path, module, "");
                        return false;
                    }
                }
            }
        }

        if (end == NULL) {
            break;
        }

        line = end + 1;
    }

    return true;
}

static SablePlugin *plugin_of(int64_t image) {
    for (int i = 0; i < PLUGIN_IMAGES; i++) {
        if (plugins[i].image == image && image != 0) {
            return &plugins[i];
        }
    }

    return NULL;
}

// Opens the library at a path, as a file's path is read: one that names no
// directory is of the current one. dlopen alone would look for that name
// where the system keeps its libraries, as Windows does only after it looked
// here.
static void *plugin_open(const char *path, char **message) {
#ifndef _WIN32
    if (strchr(path, '/') == NULL) {
        size_t length = strlen(path);
        char *here = malloc(length + 3);
        if (here == NULL) {
            sable_trap("out of memory");
        }

        memcpy(here, "./", 2);
        memcpy(here + 2, path, length + 1);
        void *library = library_open(here, 0, message);
        free(here);
        return library;
    }
#endif
    return library_open(path, 0, message);
}

// The tasks and threads this thread has started.
static int64_t work_started(void) {
    const SableThread *thread = current_thread();
    return thread->tasks_spawned + thread->threads_spawned;
}

static int64_t plugin_load(const char *path) {
    int slot = -1;
    for (int i = 0; i < PLUGIN_IMAGES && slot < 0; i++) {
        slot = plugins[i].image == 0 ? i : slot;
    }

    if (slot < 0) {
        plugin_failed("%s plugins are loaded, which is as many as can be%s%s", "64", "", "");
        return PLUGIN_TOO_MANY;
    }

    char *message = NULL;
    void *library = plugin_open(path, &message);
    if (library == NULL) {
        plugin_failed("%s%s%s", message != NULL ? message : "the system does not say why", "", "");
        free(message);
        return PLUGIN_NOT_LOADED;
    }

    // The system gives a library it has loaded again, by whatever path: its
    // start would run over the globals the first load's code uses (#1913).
    for (int i = 0; i < PLUGIN_IMAGES; i++) {
        if (plugins[i].image != 0 && plugins[i].library == library) {
            library_close(library);
            plugin_failed("it is loaded already%s%s%s", plugins[i].stopped ? ", stopped, and some of its objects are alive" : "", "", "");
            return PLUGIN_NOT_LOADED;
        }
    }

    void *manifest = NULL, *start = NULL;
    if (!library_symbol(library, "sable_plugin_manifest", &manifest, &message) || manifest == NULL
        || !library_symbol(library, "sable_plugin_start", &start, &message) || start == NULL) {
        free(message);
        library_close(library);
        plugin_failed("'%s' is not a Sable plugin: it has no manifest%s%s", path, "", "");
        return PLUGIN_NOT_A_PLUGIN;
    }

    if (!plugin_compatible(path, manifest)) {
        library_close(library);
        return PLUGIN_INCOMPATIBLE;
    }

    uintptr_t low = 0, high = 0;
    if (!library_bounds(library, manifest, &low, &high)) {
        library_close(library);
        plugin_failed("where it lies in memory cannot be told%s%s%s", "", "", "");
        return PLUGIN_NOT_LOADED;
    }

    int64_t image = next_image++;
    plugins[slot].library = library;
    plugins[slot].stopped = false;
    plugins[slot].image = image;
    plugin_ranges[slot].low = low;
    plugin_ranges[slot].high = high;
    plugin_ranges[slot].leaving = false;
    __atomic_store_n(&plugin_ranges[slot].image, image, __ATOMIC_RELEASE);

    // Its objects tracked from before the first is made.
    tracking = true;
    observing = true;

    int64_t outer = registering_image;
    registering_image = image;
    plugins[slot].work = work_started();
    plugins[slot].starting = images_held();
    ((void (*)(void *(*)(const char *)))start)(sable_plugin_lookup);
    plugins[slot].starting = 0;
    registering_image = outer;
    share_image_globals(image);
    return image;
}

// Loads and starts the plugin at a path: its image, above 0, or one of the
// PLUGIN_ failures below 0, with why in sable_plugin_error.
int64_t sable_plugin_load(const char *path) {
    if (host_symbols == NULL) {
        plugin_failed("this program was not built to load plugins: 'sable build --plugin-host' builds it so%s%s%s", "", "", "");
        return PLUGIN_NOT_A_HOST;
    }

    if (!images_begin()) {
        return PLUGIN_UNSUPPORTED;
    }

    // From here on what a registry replaces is read by other threads, perhaps.
    __atomic_store_n(&several_images, true, __ATOMIC_RELAXED);
    int64_t image = plugin_load(path);
    images_end();
    return image;
}

// Whether a name is one of a list's, 'M.A, M.B'.
static bool lists(const char *list, const char *name) {
    size_t length = strlen(name);
    for (const char *at = list; (at = strstr(at, name)) != NULL; at++) {
        bool starts = at == list || (at >= list + 2 && at[-1] == ' ' && at[-2] == ',');
        bool ends = at[length] == 0 || (at[length] == ',' && at[length + 1] == ' ');
        if (starts && ends) {
            return true;
        }
    }

    return false;
}

// Its immortal objects, which nothing holds once it goes, asked for no more.
static void immortals_leave(int64_t image) {
    ObjectSet leaving = types_leaving(image);
    spin_lock(&tracked_lock);
    int64_t kept = 0;
    for (int64_t i = 0; i < immortal_count; i++) {
        if (!object_needs_image(image, &leaving, immortals[i]->type)) {
            immortals[kept++] = immortals[i];
        }
    }

    immortal_count = kept;
    spin_unlock(&tracked_lock);
    set_clear(&leaving);
}

// The name of an object's type added to a list, unless it is there: how long
// the list is then. A value an existential holds is named by its own type
// rather than its box's: 'any$box$of$T' as compiled, 'any$box$of<T>' as made
// here (box_made).
static size_t object_named(const SableObject *object, char *list, size_t size, size_t used) {
    const char *name = SABLE_AT(object->type->name) != NULL ? SABLE_AT(object->type->name) : "?";
    char held[256];
    size_t length = strlen(name);
    if (strncmp(name, "any$box$of", 10) == 0 && length > 12) {
        bool made = name[10] == '<';
        name += 11;
        if (made && length - 12 < sizeof held) {
            memcpy(held, name, length - 12);
            held[length - 12] = 0;
            name = held;
        }
    }

    if (used + strlen(name) + 3 < size && !lists(list, name)) {
        used += (size_t)snprintf(list + used, size - used, "%s%s", used == 0 ? "" : ", ", name);
    }

    return used;
}

// How many objects that need the image are alive, its own, those of a type
// made of its types, and the boxes held with a table of its (sable_box_tabled),
// each type's named in 'list'.
static int64_t image_objects(int64_t image, char *list, size_t size) {
    ObjectSet leaving = types_leaving(image);
    int64_t count = 0;
    size_t used = 0;
    list[0] = 0;
    spin_lock(&tracked_lock);
    for (size_t i = 0; i < leak_set.capacity; i++) {
        SableObject *object = leak_set.slots[i];
        if (object == NULL || object == TRACKED_GONE || !object_needs_image(image, &leaving, object->type)) {
            continue;
        }

        used = object_named(object, list, size, used);
        count++;
    }

    spin_unlock(&tracked_lock);
    tabled_boxes_collect(0);
    spin_lock(&tabled_lock);
    for (const SableTabledBox *each = tabled_boxes; each != NULL; each = each->next) {
        if (each->image == image) {
            used = object_named(each->box, list, size, used);
            count++;
        }
    }

    spin_unlock(&tabled_lock);
    set_clear(&leaving);
    return count;
}

static int64_t plugin_unload(int64_t image) {
    SablePlugin *plugin = plugin_of(image);
    if (plugin == NULL) {
        return -1;
    }

    // Stopped: its globals destroyed. What it registered stays while any of
    // its objects is alive, which may need it to be copied or destroyed —
    // a box's, a generic class's deinit — and goes with it.
    int slot = (int)(plugin - plugins);
    int64_t outer = image_ending;
    image_ending = image;
    if (!plugin->stopped) {
        plugin->stopped = true;
        __atomic_store_n(&plugin_ranges[slot].leaving, true, __ATOMIC_RELAXED);
        run_image_exit_hooks(image);
        forget_image_globals(image);
    }

    // Those set up on first use, which hold objects as any global does, and
    // whose deinits are the plugin's code: again by a later unload, as an
    // object that was alive may have had one made anew.
    run_global_deinits();
    image_ending = outer;

    // A thread may be in a function of the plugin's that it found before, and
    // make an object of the plugin's in it: waited for, then counted.
    images_quiet();
    char types[512];
    int64_t alive = image_objects(image, types, sizeof types);
    if (alive > 0) {
        plugin_failed("%s%s%s", types, "", "");
        return alive;
    }

    immortals_leave(image);

    // And one may be reading what is forgotten, before the memory goes.
    forget_image_metadata(image);
    forget_image_tables(image);
    images_quiet();
    forget_image_types(image);
    forget_template_instances(image);
    __atomic_store_n(&plugin_ranges[slot].image, 0, __ATOMIC_RELEASE);
    library_close(plugin->library);
    plugin->library = NULL;
    plugin->image = 0;

    bool any = false;
    for (int i = 0; i < PLUGIN_IMAGES; i++) {
        any = any || plugins[i].image != 0;
    }

    if (!any && !tracking_all && watch_depth == 0) {
        tracking = false;
    }

    return 0;
}

// The image's objects that are alive, taken for leaked: no set has them.
static void image_objects_leaked(int64_t image) {
    tabled_boxes_collect(image);
    ObjectSet leaving = types_leaving(image);
    spin_lock(&tracked_lock);
    SableObject **found = calloc(leak_set.count + 1, sizeof *found);
    if (found == NULL) {
        spin_unlock(&tracked_lock);
        sable_trap("out of memory");
    }

    size_t count = 0;
    for (size_t i = 0; i < leak_set.capacity; i++) {
        SableObject *object = leak_set.slots[i];
        if (object != NULL && object != TRACKED_GONE && object_needs_image(image, &leaving, object->type)) {
            found[count++] = object;
        }
    }

    for (size_t i = 0; i < count; i++) {
        set_remove(&leak_set, found[i]);
        set_remove(&watch_set, found[i]);
        free((void *)(uintptr_t)set_remove(&birth_set, found[i]));
    }

    spin_unlock(&tracked_lock);
    free(found);
    set_clear(&leaving);
}

// One whose start trapped is no one's: what it set up is taken down, and it
// can be loaded again. Its globals and the frames the trap dropped are all
// that has its objects, which are leaked as those frames are; but where it
// had started a task or a thread, which may run its code yet, it stays,
// stopped.
static void plugins_abandon(int32_t held) {
    bool any = false;
    for (int i = PLUGIN_IMAGES - 1; i >= 0; i--) {
        if (plugins[i].image != 0 && plugins[i].starting > held) {
            plugins[i].starting = 0;
            trap_hook_leave(plugins[i].image);
            int64_t image = plugins[i].image;
            bool working = work_started() != plugins[i].work;
            if (plugin_unload(image) > 0 && !working) {
                image_objects_leaked(image);
                plugin_unload(image);
            }

            any = true;
        }
    }

    if (any) {
        registries_collect();
    }
}

// Stops the plugin and, once none of its objects is alive, unloads it: 0
// when it is gone; how many of its objects are alive, which keep it loaded
// (stopped), with their types in sable_plugin_error; -1 for no such plugin,
// one that is gone already;
// PLUGIN_UNSUPPORTED, with nothing done, where this thread may not.
int64_t sable_plugin_unload(int64_t image) {
    if (!images_begin()) {
        return PLUGIN_UNSUPPORTED;
    }

    int64_t alive = plugin_unload(image);
    images_end();
    return alive;
}

// A runtime variable each thread has its own of, for the plugin code on this
// thread that reads it (compiler/src/CodeGen/LlvmEmitterPlugins.sb): where this thread's is.
void *sable_plugin_thread_local(const char *name) {
    if (strcmp(name, "sable_trap_site") == 0) {
        return (void *)&sable_trap_site;
    }

    static char message[256];
    snprintf(message, sizeof message, "a plugin asked for the thread-local '%s', which this program's runtime does not give", name);
    sable_trap(message);
}

// ---- Hot reload (#324) ---------------------------------------------------------

// A program built for hot reload ('sable build --hot',
// compiler/src/CodeGen/LlvmEmitterHot.sb) calls each function of its own units through a slot, and each such unit
// registers, as it starts, a table of its slots, of the globals, and of the
// functions of other units it calls, by name, with its manifest. A patch is
// the unit compiled again, as a plugin is but bound to the program: what it
// asks for by name is the program's, from these tables and the runtime's;
// its own functions it exports by name (sable_hot_functions), and applying
// it puts each in the program's slot of the name. Code running in an old
// body runs on in it; every call after goes to the new one. A patch is
// never unloaded: a frame may be in its code.

typedef struct {
    const char *name;
    void *address; // the slot's, or the global's or function's own
    int64_t slot;
    const char *promises; // a slot's: what its callers were checked to bear of its body
} SableHotEntry;

enum { HOT_TABLES = 64 };

static struct {
    const SableHotEntry *entries;
    int64_t count;
} hot_tables[HOT_TABLES];
static int hot_table_count;
static const char *hot_manifest;

void sable_hot_register(const SableHotEntry *entries, int64_t count, const char *manifest) {
    if (hot_table_count < HOT_TABLES) {
        hot_tables[hot_table_count].entries = entries;
        hot_tables[hot_table_count].count = count;
        hot_table_count++;
    }

    hot_manifest = manifest;
}

static const SableHotEntry *hot_entry(const char *name) {
    for (int t = 0; t < hot_table_count; t++) {
        for (int64_t i = 0; i < hot_tables[t].count; i++) {
            if (strcmp(hot_tables[t].entries[i].name, name) == 0) {
                return &hot_tables[t].entries[i];
            }
        }
    }

    return NULL;
}

// What a patch asks for: a Sable function or global of the program's, or of
// its runtime's.
void *sable_hot_lookup(const char *name) {
    if (strncmp(name, "sable.", 6) != 0) {
        return sable_plugin_lookup(name);
    }

    const SableHotEntry *entry = hot_entry(name);
    if (entry == NULL) {
        static char message[512];
        snprintf(message, sizeof message, "a patch asked for '%s', which the running program does not have: restart it to see the change", name);
        sable_trap(message);
    }

    return entry->slot != 0 ? __atomic_load_n((void **)entry->address, __ATOMIC_ACQUIRE) : entry->address;
}

// Whether each word of 'its', parted by spaces, is one of 'mine'.
static bool hot_promised(const char *its, const char *mine) {
    while (*its != 0) {
        size_t length = strcspn(its, " ");
        bool found = false;
        for (const char *at = mine; *at != 0 && !found;) {
            size_t each = strcspn(at, " ");
            found = each == length && memcmp(at, its, length) == 0;
            at += each + (at[each] == ' ');
        }

        if (!found) {
            return false;
        }

        its += length + (its[length] == ' ');
    }

    return true;
}

static int64_t hot_apply(const char *path) {
    char *message = NULL;
    void *library = plugin_open(path, &message);
    if (library == NULL) {
        plugin_failed("%s%s%s", message != NULL ? message : "the system does not say why", "", "");
        free(message);
        return PLUGIN_NOT_LOADED;
    }

    void *manifest = NULL, *start = NULL, *functions = NULL, *count = NULL;
    if (!library_symbol(library, "sable_plugin_manifest", &manifest, &message) || manifest == NULL
        || !library_symbol(library, "sable_plugin_start", &start, &message) || start == NULL
        || !library_symbol(library, "sable_hot_functions", &functions, &message) || functions == NULL
        || !library_symbol(library, "sable_hot_function_count", &count, &message) || count == NULL) {
        free(message);
        library_close(library);
        plugin_failed("'%s' is not a patch of this program%s%s", path, "", "");
        return PLUGIN_NOT_A_PLUGIN;
    }

    if (strcmp(manifest, hot_manifest) != 0) {
        library_close(library);
        plugin_failed("'%s' changes more than bodies — a declaration, a type's layout, a signature — or was built by another compiler: restart the program to see it%s%s", path, "", "");
        return PLUGIN_INCOMPATIBLE;
    }

    const struct {
        const char *name;
        void *address;
        const char *promises;
    } *given = functions;
    // The program's code was checked against the bodies it was compiled with:
    // one that keeps or gives back more than they did is not safe for it to
    // call. A patch's own functions call one another, not through the slots,
    // so what an earlier patch said of one does not count.
    for (int64_t i = 0; i < *(const int64_t *)count; i++) {
        const SableHotEntry *entry = hot_entry(given[i].name);
        if (entry != NULL && entry->slot != 0 && !hot_promised(given[i].promises, entry->promises)) {
            plugin_failed("'%s' changes what '%s' may keep of its arguments, or refer into in its result, which its callers were checked against: restart the program to see it%s", path, given[i].name + strlen("sable."), "");
            library_close(library);
            return PLUGIN_INCOMPATIBLE;
        }
    }

    ((void (*)(void *(*)(const char *)))start)(sable_hot_lookup);
    int64_t replaced = 0;
    for (int64_t i = 0; i < *(const int64_t *)count; i++) {
        const SableHotEntry *entry = hot_entry(given[i].name);
        if (entry != NULL && entry->slot != 0) {
            __atomic_store_n((void **)entry->address, given[i].address, __ATOMIC_RELEASE);
            replaced++;
        }
    }

    return replaced;
}

// Applies the patch at a path: how many of the program's functions it gave
// new bodies, or one of the PLUGIN_ failures below 0, with why in
// sable_plugin_error. Called at a point the program chooses, where nothing
// it replaces is being given up halfway.
int64_t sable_hot_apply(const char *path) {
    if (hot_table_count == 0 || host_symbols == NULL) {
        plugin_failed("this program was not built for hot reload: 'sable build --hot' builds it so%s%s%s", "", "", "");
        return PLUGIN_NOT_A_HOST;
    }

    if (!images_begin()) {
        return PLUGIN_UNSUPPORTED;
    }

    int64_t replaced = hot_apply(path);
    images_end();
    return replaced;
}
