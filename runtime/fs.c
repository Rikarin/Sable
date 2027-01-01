// The Sable runtime: the file system by path, as Sable.IO's File, Directory and Temp see it.
// Part of sable_runtime.c, which includes every part in order (see there).

// Over the platform's calls (platform.h, "The file system"); a call that
// fails says why as a file handle's does ('sable_file_error').

// A new array of so many bytes, more than none, to be written.
static SableArray *new_bytes(size_t length, const SableMetadata *type) {
    SableArray *array = array_alloc(type);
    array->elements = buffer_alloc((int64_t)length);
    array->capacity = (int64_t)length;
    array->count = (int64_t)length;
    return array;
}

// The bytes as a new array; none for none.
static SableArray *bytes_array(const char *bytes, size_t length, const SableMetadata *type) {
    if (length == 0) {
        return NULL;
    }

    SableArray *array = new_bytes(length, type);
    memcpy(array->elements, bytes, length);
    return array;
}

// What is at the path, as FileMetadata's integers; none on failure.
SableArray *sable_fs_metadata(const SableString *path, bool follow, const SableMetadata *type) {
    char *name = c_string(path);
    FileMetadata metadata;
    bool found = fs_metadata(name, follow, &metadata, file_error_cleared());
    free(name);
    return found ? metadata_array(&metadata, type) : NULL;
}

bool sable_fs_set_permissions(const SableString *path, int64_t permissions) {
    char *name = c_string(path);
    bool set = fs_set_permissions(name, (int)permissions, file_error_cleared());
    free(name);
    return set;
}

bool sable_fs_set_time(const SableString *path, int64_t which, int64_t seconds, int64_t nanoseconds) {
    char *name = c_string(path);
    bool set = fs_set_time(name, (int)which, seconds, nanoseconds, file_error_cleared());
    free(name);
    return set;
}

bool sable_fs_make_directory(const SableString *path, int64_t permissions) {
    char *name = c_string(path);
    bool made = fs_make_directory(name, (int)permissions, file_error_cleared());
    free(name);
    return made;
}

bool sable_fs_remove(const SableString *path, bool directory) {
    char *name = c_string(path);
    bool removed = fs_remove(name, directory, file_error_cleared());
    free(name);
    return removed;
}

bool sable_fs_remove_tree(const SableString *path) {
    FileError *error = file_error_cleared();
    // A path cut at a NUL would be another's.
    if (memchr(path->bytes, '\0', (size_t)path->length) != NULL) {
        error->kind = FILE_ERROR_INVALID;
        return false;
    }

    char *name = c_string(path);
    bool removed = fs_remove_tree(name, error);
    free(name);
    return removed;
}

bool sable_fs_rename(const SableString *from, const SableString *to, bool replace) {
    char *source = c_string(from);
    char *target = c_string(to);
    bool renamed = fs_rename(source, target, replace, file_error_cleared());
    free(source);
    free(target);
    return renamed;
}

bool sable_fs_link(const SableString *target, const SableString *path, int64_t kind) {
    char *to = c_string(target);
    char *name = c_string(path);
    bool linked = fs_link(to, name, (int)kind, file_error_cleared());
    free(to);
    free(name);
    return linked;
}

// The bytes of where a symbolic link leads; none on failure.
SableArray *sable_fs_read_link(const SableString *path, const SableMetadata *type) {
    char *name = c_string(path);
    char *target = fs_read_link(name, file_error_cleared());
    free(name);
    if (target == NULL) {
        return NULL;
    }

    SableArray *bytes = bytes_array(target, strlen(target), type);
    free(target);
    return bytes;
}

// The path of 'length' bytes at the address 'path', as the platform's calls
// take it, which the caller frees; NULL, invalid, for an empty one or one
// with a NUL, which would be cut short to another's. The library passes
// addresses as integers, as a '@builtin' of the runtime takes them.
static char *fs_name_at(int64_t path, int64_t length, FileError *error) {
    const char *bytes = (const char *)(intptr_t)path;
    if (length <= 0 || memchr(bytes, '\0', (size_t)length) != NULL) {
        error->kind = FILE_ERROR_INVALID;
        return NULL;
    }

    char *name = malloc((size_t)length + 1);
    if (name == NULL) {
        sable_trap("out of memory");
    }

    memcpy(name, bytes, (size_t)length);
    name[length] = '\0';
    return name;
}

// The attributes of what is at the path set (platform.h's fs_set_attributes).
bool sable_fs_set_attributes(int64_t path, int64_t length, int64_t attributes) {
    FileError *error = file_error_cleared();
    char *name = fs_name_at(path, length, error);
    bool set = name != NULL && fs_set_attributes(name, attributes, error);
    free(name);
    return set;
}

// The file system the path ('length' bytes at 'path') is on: its four
// integers (platform.h's DriveSpace: in all, free, available, the drive's
// kind) put at 'numbers', and its root and format, each ended by a NUL, in
// as many of the 'capacity' bytes at 'text' as they fit. How many bytes
// those two take, which may be more than fit; -1 on failure.
int64_t sable_fs_space(int64_t path, int64_t length, int64_t numbers, int64_t text, int64_t capacity) {
    FileError *error = file_error_cleared();
    char *name = fs_name_at(path, length, error);
    if (name == NULL) {
        return -1;
    }

    DriveSpace space = { 0, 0, 0, DRIVE_KIND_UNKNOWN, NULL, NULL };
    bool found = fs_space(name, &space, error);
    free(name);
    if (!found) {
        return -1;
    }

    int64_t *into = (int64_t *)(intptr_t)numbers;
    into[0] = space.total;
    into[1] = space.free;
    into[2] = space.available;
    into[3] = space.kind;
    size_t root = strlen(space.root);
    size_t format = strlen(space.format);
    int64_t needed = (int64_t)(root + format + 2);
    if (needed <= capacity) {
        char *to = (char *)(intptr_t)text;
        memcpy(to, space.root, root + 1);
        memcpy(to + root + 1, space.format, format + 1);
    }

    free(space.root);
    free(space.format);
    return needed;
}

// Every drive's root (platform.h's fs_drives), each ended by a NUL, in as
// many of the 'capacity' bytes at 'text' as they fit: how many bytes they
// take, which may be more; -1 on failure.
int64_t sable_fs_drives(int64_t text, int64_t capacity) {
    size_t length = 0;
    char *roots = fs_drives(&length, file_error_cleared());
    if (roots == NULL) {
        return -1;
    }

    if ((int64_t)length <= capacity) {
        memcpy((char *)(intptr_t)text, roots, length);
    }

    free(roots);
    return (int64_t)length;
}

// A directory open to read its entries: a handle, or 0.
int64_t sable_fs_open_directory(const SableString *path) {
    char *name = c_string(path);
    void *directory = directory_open(name, file_error_cleared());
    free(name);
    return (int64_t)(intptr_t)directory;
}

// The next entry: a byte for its kind (255 where the directory does not
// say), then its name's; none at the end, or on failure.
SableArray *sable_fs_next_entry(int64_t handle, const SableMetadata *type) {
    int kind = -1;
    const char *name = directory_next((void *)(intptr_t)handle, &kind, file_error_cleared());
    if (name == NULL) {
        return NULL;
    }

    size_t length = strlen(name);
    SableArray *entry = new_bytes(length + 1, type);
    char *bytes = (char *)entry->elements;
    bytes[0] = (char)kind;
    memcpy(bytes + 1, name, length);
    return entry;
}

void sable_fs_close_directory(int64_t handle) {
    directory_close((void *)(intptr_t)handle);
}
