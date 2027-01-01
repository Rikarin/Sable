// The Sable runtime: the file system by path on POSIX and WASI — what
// platform.h's "The file system" says each platform gives. Part of
// platform_posix.c and platform_wasi.c, which include it after
// platform_files_posix.c.

#if defined(__linux__)
#include <sys/syscall.h>
#include <sys/sysmacros.h>
#endif
#if defined(__APPLE__)
#include <sys/attr.h>
#include <sys/mount.h>
#elif !defined(__wasi__)
#include <sys/statvfs.h>
#endif

#ifndef O_CLOEXEC
#define O_CLOEXEC 0
#endif

static int file_kind_of(mode_t mode) {
    return S_ISREG(mode)  ? FILE_KIND_FILE
         : S_ISDIR(mode)  ? FILE_KIND_DIRECTORY
         : S_ISLNK(mode)  ? FILE_KIND_LINK
         : S_ISFIFO(mode) ? FILE_KIND_FIFO
         : S_ISSOCK(mode) ? FILE_KIND_SOCKET
         : S_ISCHR(mode)  ? FILE_KIND_CHARACTER
         : S_ISBLK(mode)  ? FILE_KIND_BLOCK
                          : FILE_KIND_OTHER;
}

static void metadata_of(const struct stat *info, FileMetadata *metadata) {
    metadata->size = info->st_size;
    metadata->kind = file_kind_of(info->st_mode);
    metadata->permissions = info->st_mode & 07777;
    metadata->has_created = 0;
    metadata->created[0] = metadata->created[1] = 0;
    metadata->attributes = 0;
    metadata->inode = (int64_t)info->st_ino;
    metadata->device = (int64_t)info->st_dev;
    metadata->links = (int64_t)info->st_nlink;
    metadata->has_identity = 1;
    metadata->inode_rest = 0;
#if defined(__wasi__)
    // No user owns a file WASI shows.
    metadata->uid = metadata->gid = metadata->has_owner = 0;
    // Nor does it say what a file takes on the disk.
    metadata->allocated = metadata->has_allocated = 0;
#else
    metadata->uid = (int64_t)info->st_uid;
    metadata->gid = (int64_t)info->st_gid;
    metadata->has_owner = 1;
    // In 512 bytes, whatever the file system's own blocks are.
    metadata->allocated = (int64_t)info->st_blocks * 512;
    metadata->has_allocated = 1;
#endif
#if defined(__APPLE__)
    metadata->attributes = (info->st_flags & UF_HIDDEN) ? FILE_ATTRIBUTES_HIDDEN : 0;
    metadata->modified[0] = info->st_mtimespec.tv_sec;
    metadata->modified[1] = info->st_mtimespec.tv_nsec;
    metadata->accessed[0] = info->st_atimespec.tv_sec;
    metadata->accessed[1] = info->st_atimespec.tv_nsec;
    metadata->created[0] = info->st_birthtimespec.tv_sec;
    metadata->created[1] = info->st_birthtimespec.tv_nsec;
    metadata->has_created = 1;
#else
    metadata->modified[0] = info->st_mtim.tv_sec;
    metadata->modified[1] = info->st_mtim.tv_nsec;
    metadata->accessed[0] = info->st_atim.tv_sec;
    metadata->accessed[1] = info->st_atim.tv_nsec;
#endif
}

#if defined(__linux__) && defined(STATX_BTIME) && defined(SYS_statx)
#define SABLE_STATX 1

// All of it in one call: when it was made is what Linux's stat does not say
// and statx does, on a file system that keeps it. Less than zero where the
// kernel, or what a sandbox lets through, has no statx.
static int statx_metadata(int fd, const char *name, int flags, FileMetadata *metadata) {
    struct statx info;
    if (syscall(SYS_statx, fd, name, flags, STATX_BASIC_STATS | STATX_BTIME, &info) != 0) {
        return errno == ENOSYS || errno == EPERM ? -1 : 0;
    }

    metadata->size = (int64_t)info.stx_size;
    metadata->kind = file_kind_of(info.stx_mode);
    metadata->permissions = info.stx_mode & 07777;
    metadata->modified[0] = info.stx_mtime.tv_sec;
    metadata->modified[1] = info.stx_mtime.tv_nsec;
    metadata->accessed[0] = info.stx_atime.tv_sec;
    metadata->accessed[1] = info.stx_atime.tv_nsec;
    metadata->has_created = (info.stx_mask & STATX_BTIME) != 0;
    metadata->created[0] = metadata->has_created ? info.stx_btime.tv_sec : 0;
    metadata->created[1] = metadata->has_created ? info.stx_btime.tv_nsec : 0;
    metadata->attributes = 0;
    metadata->inode = (int64_t)info.stx_ino;
    metadata->device = (int64_t)makedev(info.stx_dev_major, info.stx_dev_minor);
    metadata->links = (int64_t)info.stx_nlink;
    metadata->has_identity = 1;
    metadata->inode_rest = 0;
    metadata->uid = (int64_t)info.stx_uid;
    metadata->gid = (int64_t)info.stx_gid;
    metadata->has_owner = 1;
    metadata->has_allocated = (info.stx_mask & STATX_BLOCKS) != 0;
    metadata->allocated = metadata->has_allocated ? (int64_t)info.stx_blocks * 512 : 0;
    return 1;
}
#endif

static bool file_metadata(PlatformFile file, FileMetadata *metadata, FileError *error) {
#if defined(SABLE_STATX)
    int known = statx_metadata((int)file, "", AT_EMPTY_PATH, metadata);
    if (known >= 0) {
        if (known == 0) {
            file_failed(error);
        }

        return known > 0;
    }
#endif

    struct stat info;
    if (fstat((int)file, &info) != 0) {
        file_failed(error);
        return false;
    }

    metadata_of(&info, metadata);
    return true;
}

static bool fs_metadata(const char *name, bool follow, FileMetadata *metadata, FileError *error) {
#if defined(SABLE_STATX)
    int known = statx_metadata(AT_FDCWD, name, follow ? 0 : AT_SYMLINK_NOFOLLOW, metadata);
    if (known >= 0) {
        if (known == 0) {
            file_failed(error);
        }

        return known > 0;
    }
#endif

    struct stat info;
    if ((follow ? stat(name, &info) : lstat(name, &info)) != 0) {
        file_failed(error);
        return false;
    }

    metadata_of(&info, metadata);
    return true;
}

static bool fs_set_permissions(const char *name, int permissions, FileError *error) {
#if defined(__wasi__)
    (void)name;
    (void)permissions;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return false;
#else
    if (chmod(name, (mode_t)(permissions & 07777)) != 0) {
        file_failed(error);
        return false;
    }

    return true;
#endif
}

static bool fs_set_time(const char *name, int which, int64_t seconds, int64_t nanoseconds, FileError *error) {
    if (which == FILE_TIME_CREATED) {
#if defined(__APPLE__)
        // setattrlist's ATTR_CMN_CRTIME: the time as a timespec alone.
        struct attrlist list = { 0 };
        list.bitmapcount = ATTR_BIT_MAP_COUNT;
        list.commonattr = ATTR_CMN_CRTIME;
        struct timespec made = { (time_t)seconds, (long)nanoseconds };
        if (setattrlist(name, &list, &made, sizeof made, 0) != 0) {
            file_failed(error);
            return false;
        }

        return true;
#else
        // Linux keeps when a file was made, and lets no call set it.
        (void)name, (void)seconds, (void)nanoseconds;
        error->kind = FILE_ERROR_UNSUPPORTED;
        error->code = ENOTSUP;
        return false;
#endif
    }

    struct timespec times[2] = { { 0, UTIME_OMIT }, { 0, UTIME_OMIT } };
    struct timespec *set = &times[which == FILE_TIME_ACCESSED ? 0 : 1];
    set->tv_sec = (time_t)seconds;
    set->tv_nsec = (long)nanoseconds;
    if (utimensat(AT_FDCWD, name, times, 0) != 0) {
        file_failed(error);
        return false;
    }

    return true;
}

static bool file_set_permissions(PlatformFile file, int permissions, FileError *error) {
#if defined(__wasi__)
    (void)file;
    (void)permissions;
    errno = ENOTSUP;
#else
    if (fchmod((int)file, (mode_t)(permissions & 07777)) == 0) {
        return true;
    }
#endif

    file_failed(error);
    return false;
}

static bool file_set_time(PlatformFile file, int which, int64_t seconds, int64_t nanoseconds, FileError *error) {
    struct timespec times[2] = { { 0, UTIME_OMIT }, { 0, UTIME_OMIT } };
    struct timespec *set = &times[which == FILE_TIME_ACCESSED ? 0 : 1];
    set->tv_sec = (time_t)seconds;
    set->tv_nsec = (long)nanoseconds;
    if (futimens((int)file, times) != 0) {
        file_failed(error);
        return false;
    }

    return true;
}

static bool file_set_group(PlatformFile file, int64_t group, FileError *error) {
#if defined(__wasi__)
    (void)file;
    (void)group;
    errno = ENOTSUP;
#else
    if (fchown((int)file, (uid_t)-1, (gid_t)group) == 0) {
        return true;
    }
#endif

    file_failed(error);
    return false;
}

static bool fs_set_attributes(const char *name, int64_t attributes, FileError *error) {
#if defined(__wasi__)
    (void)name, (void)attributes;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return false;
#else
    struct stat info;
    if (stat(name, &info) != 0) {
        file_failed(error);
        return false;
    }

    // Read-only is no one's writing; taken away, the owner may write.
    mode_t mode = info.st_mode & 07777;
    bool read_only = (attributes & FILE_ATTRIBUTES_READ_ONLY) != 0;
    mode_t wanted = read_only ? (mode & ~(mode_t)0222) : (mode & 0222) == 0 ? (mode | 0200) : mode;
    if (wanted != mode && chmod(name, wanted) != 0) {
        file_failed(error);
        return false;
    }
#if defined(__APPLE__)
    bool hidden = (attributes & FILE_ATTRIBUTES_HIDDEN) != 0;
    if (hidden != ((info.st_flags & UF_HIDDEN) != 0) && chflags(name, hidden ? (info.st_flags | UF_HIDDEN) : (info.st_flags & ~(uint32_t)UF_HIDDEN)) != 0) {
        file_failed(error);
        return false;
    }
#endif
    return true;
#endif
}

static bool fs_make_directory(const char *name, int permissions, FileError *error) {
    if (mkdir(name, (mode_t)permissions) != 0) {
        file_failed(error);
        return false;
    }

    return true;
}

static bool fs_remove(const char *name, bool directory, FileError *error) {
    if ((directory ? rmdir(name) : unlink(name)) == 0) {
        return true;
    }

    file_failed(error);
    struct stat info;
    if (lstat(name, &info) == 0) {
        if (directory && error->code == ENOTDIR && !S_ISDIR(info.st_mode)) {
            error->kind = FILE_ERROR_NOT_DIRECTORY;
        } else if (!directory && S_ISDIR(info.st_mode)) {
            // POSIX has unlink say EPERM of a directory.
            error->kind = FILE_ERROR_IS_DIRECTORY;
        }
    }

    return false;
}

// ---- Removing a tree ---------------------------------------------------------
//
// What is removed is found by descriptors, never by a path looked up again:
// a directory is opened by its name in its parent's descriptor and only if
// it is a directory (O_NOFOLLOW), and its entries are unlinked in its own
// descriptor. Another program that swaps a directory for a link meanwhile
// has the link unlinked, and nothing beyond it touched. Few descriptors are
// held whatever the depth: the way back up is "..", opened and checked to
// be the directory come from, which a tree moved meanwhile does not pass.

#if defined(__wasi__)

// A WASI descriptor has no "..".
static bool fs_remove_tree(const char *name, FileError *error) {
    (void)name;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return false;
}

#else

typedef struct TreeLevel {
    dev_t device;
    ino_t node;
    char *name; // in the level above; the first's is the tree's own
} TreeLevel;

typedef struct Tree {
    TreeLevel *levels;
    size_t depth, capacity;
    int retries; // left, for a directory written to as it is emptied
} Tree;

enum { TREE_DIRECTORY = O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK };

static void tree_push(Tree *tree, const struct stat *info, const char *name) {
    if (tree->depth == tree->capacity) {
        tree->capacity = tree->capacity == 0 ? 16 : tree->capacity * 2;
        tree->levels = realloc(tree->levels, tree->capacity * sizeof(TreeLevel));
        if (tree->levels == NULL) {
            sable_trap("out of memory");
        }
    }

    char *copy = strdup(name);
    if (copy == NULL) {
        sable_trap("out of memory");
    }

    tree->levels[tree->depth++] = (TreeLevel){ info->st_dev, info->st_ino, copy };
}

static void tree_pop(Tree *tree) {
    free(tree->levels[--tree->depth].name);
}

// One that may not be read or searched cannot be emptied, but is removed all
// the same where there is nothing in it: that is its parent's to allow
// (#6328). It is removed as it is found, as rmdir does it, which follows no
// link and removes none that holds anything. Otherwise errno stays as it is.
static bool tree_remove_closed(int parent, const char *name) {
    int code = errno;
    if (code == EACCES && unlinkat(parent, name, AT_REMOVEDIR) == 0) {
        return true;
    }

    errno = code;
    return false;
}

// Unlinks what the directory holds, up to the first directory in it, whose
// name is given in 'into' (the caller frees it); NULL when there is none.
static bool tree_scan(int fd, char **into, FileError *error) {
    *into = NULL;
    int stream = openat(fd, ".", TREE_DIRECTORY);
    DIR *entries = stream < 0 ? NULL : fdopendir(stream);
    if (entries == NULL) {
        file_failed(error);
        if (stream >= 0) {
            close(stream);
        }
        return false;
    }

    bool done = true;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(entries);
        if (entry == NULL) {
            if (errno != 0) {
                file_failed(error);
                done = false;
            }
            break;
        }

        if (strcmp(entry->d_name, ".") == 0 || strcmp(entry->d_name, "..") == 0) {
            continue;
        }

        bool directory = entry->d_type == DT_DIR;
        struct stat info;
        if (entry->d_type == DT_UNKNOWN) {
            if (fstatat(fd, entry->d_name, &info, AT_SYMLINK_NOFOLLOW) != 0) {
                if (errno == ENOENT) {
                    continue;
                }
                file_failed(error);
                done = false;
                break;
            }
            directory = S_ISDIR(info.st_mode);
        }

        if (!directory) {
            if (unlinkat(fd, entry->d_name, 0) == 0 || errno == ENOENT) {
                continue;
            }

            // Another program may have put a directory in its place.
            int code = errno;
            if (fstatat(fd, entry->d_name, &info, AT_SYMLINK_NOFOLLOW) != 0 || !S_ISDIR(info.st_mode)) {
                errno = code;
                file_failed(error);
                done = false;
                break;
            }
        }

        *into = strdup(entry->d_name);
        if (*into == NULL) {
            sable_trap("out of memory");
        }
        break;
    }

    closedir(entries);
    return done;
}

// The tree's directory, open as 'fd' (which it closes), emptied.
static bool tree_empty(Tree *tree, int fd, FileError *error) {
    for (;;) {
        char *into;
        if (!tree_scan(fd, &into, error)) {
            break;
        }

        struct stat info;
        if (into != NULL) {
            int child = openat(fd, into, TREE_DIRECTORY);
            if (child < 0) {
                // Gone, or no longer a directory: looked at again.
                bool changed = tree_remove_closed(fd, into) || ((errno == ENOENT || errno == ENOTDIR || errno == ELOOP) && tree->retries-- > 0);
                if (!changed) {
                    file_failed(error);
                }
                free(into);
                if (changed) {
                    continue;
                }
                break;
            }

            // By a name in it, as all it holds is: one that may be read and
            // not searched is found here, where its parent is still open.
            if (fstatat(child, ".", &info, 0) != 0) {
                bool gone = tree_remove_closed(fd, into);
                if (!gone) {
                    file_failed(error);
                }
                free(into);
                close(child);
                if (gone) {
                    continue;
                }
                break;
            }

            tree_push(tree, &info, into);
            free(into);
            close(fd);
            fd = child;
            continue;
        }

        if (tree->depth == 1) {
            close(fd);
            return true;
        }

        // Empty: back up, if up is still where it was, and it is removed there.
        int parent = openat(fd, "..", TREE_DIRECTORY);
        if (parent < 0 || fstat(parent, &info) != 0) {
            file_failed(error);
            if (parent >= 0) {
                close(parent);
            }
            break;
        }

        close(fd);
        fd = parent;
        const TreeLevel *above = &tree->levels[tree->depth - 2];
        if (info.st_dev != above->device || info.st_ino != above->node) {
            // Moved to somewhere else while it was emptied.
            error->kind = FILE_ERROR_OTHER;
            error->code = ESTALE;
            break;
        }

        if (unlinkat(fd, tree->levels[tree->depth - 1].name, AT_REMOVEDIR) != 0 && errno != ENOENT) {
            // Written to as it was emptied, or something else put in its
            // place: looked at again, though not for ever.
            bool changed = (errno == ENOTEMPTY || errno == EEXIST || errno == ENOTDIR) && tree->retries-- > 0;
            if (!changed) {
                file_failed(error);
                break;
            }
        }

        tree_pop(tree);
    }

    close(fd);
    return false;
}

static bool fs_remove_tree(const char *name, FileError *error) {
    size_t length = strlen(name);
    while (length > 1 && name[length - 1] == '/') {
        length--;
    }

    size_t start = length;
    while (start > 0 && name[start - 1] != '/') {
        start--;
    }

    // Nothing, the root, '.' and '..' are refused: a name is wanted.
    const char *last = name + start;
    size_t last_length = length - start;
    if (last_length == 0 || (last_length == 1 && last[0] == '.') || (last_length == 2 && last[0] == '.' && last[1] == '.')) {
        error->kind = FILE_ERROR_INVALID;
        error->code = EINVAL;
        return false;
    }

    char *parent = start == 0 ? strdup(".") : strndup(name, start);
    char *base = strndup(last, last_length);
    if (parent == NULL || base == NULL) {
        sable_trap("out of memory");
    }

#if defined(O_PATH)
    int above = open(parent, O_PATH | O_DIRECTORY | O_CLOEXEC);
#elif defined(O_SEARCH)
    int above = open(parent, O_SEARCH | O_DIRECTORY | O_CLOEXEC);
#else
    int above = open(parent, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
#endif
    free(parent);
    if (above < 0) {
        file_failed(error);
        free(base);
        return false;
    }

    bool removed = false;
    struct stat info, root, now;
    int fd = openat(above, base, TREE_DIRECTORY);
    if (fd < 0 || fstatat(fd, ".", &info, 0) != 0) {
        removed = tree_remove_closed(above, base);
        file_failed(error);
        if (!removed && fd < 0 && fstatat(above, base, &now, AT_SYMLINK_NOFOLLOW) == 0 && !S_ISDIR(now.st_mode)) {
            error->kind = FILE_ERROR_NOT_DIRECTORY;
        }
        if (fd >= 0) {
            close(fd);
        }
    } else if (stat("/", &root) == 0 && root.st_dev == info.st_dev && root.st_ino == info.st_ino) {
        // The root under another name.
        close(fd);
        error->kind = FILE_ERROR_INVALID;
        error->code = EINVAL;
    } else {
        Tree tree = { .retries = 256 };
        tree_push(&tree, &info, base);
        for (;;) {
            if (!tree_empty(&tree, fd, error)) {
                break;
            }

            if (unlinkat(above, base, AT_REMOVEDIR) == 0 || errno == ENOENT) {
                removed = true;
                break;
            }

            // Written to since it was emptied: emptied again, if it is
            // still the same directory.
            bool again = (errno == ENOTEMPTY || errno == EEXIST) && tree.retries-- > 0;
            if (!again) {
                file_failed(error);
                break;
            }

            fd = openat(above, base, TREE_DIRECTORY);
            if (fd < 0 || fstat(fd, &now) != 0 || now.st_dev != info.st_dev || now.st_ino != info.st_ino) {
                errno = ESTALE;
                file_failed(error);
                if (fd >= 0) {
                    close(fd);
                }
                break;
            }
        }

        while (tree.depth > 0) {
            tree_pop(&tree);
        }
        free(tree.levels);
    }

    close(above);
    free(base);
    return removed;
}

#endif

// ---- Renaming and links ------------------------------------------------------

// Why a directory is not renamed without replacing where the system, or the
// file system, has no such call: something is there, it would be in itself,
// or, for neither, that there is no such call.
static int rename_refusal(const char *from, const char *to) {
    struct stat there;
    if (lstat(to, &there) == 0) {
        return EEXIST;
    }

    bool inside = false;
#if !defined(__wasi__)
    // Where the new name is to be, which need not be told by its text alone.
    char *parent = strdup(to);
    if (parent == NULL) {
        sable_trap("out of memory");
    }

    size_t length = strlen(parent);
    while (length > 0 && parent[length - 1] == '/') {
        length--;
    }

    while (length > 0 && parent[length - 1] != '/') {
        length--;
    }

    parent[length] = '\0';
    char *above = realpath(length == 0 ? "." : parent, NULL);
    char *whole = realpath(from, NULL);
    if (above != NULL && whole != NULL) {
        length = strlen(whole);
        inside = strncmp(above, whole, length) == 0 && (above[length] == '\0' || above[length] == '/');
    }

    free(whole);
    free(above);
    free(parent);
#else
    (void)from;
#endif
    return inside ? EINVAL : ENOTSUP;
}

static bool fs_rename(const char *from, const char *to, bool replace, FileError *error) {
    int result;
    if (replace) {
        result = rename(from, to);
    } else {
#if defined(__APPLE__)
        result = renamex_np(from, to, RENAME_EXCL);
#elif defined(__linux__) && defined(SYS_renameat2)
        result = (int)syscall(SYS_renameat2, AT_FDCWD, from, AT_FDCWD, to, 1u /* RENAME_NOREPLACE */);
#else
        result = -1;
        errno = ENOSYS;
#endif
        if (result != 0 && (errno == ENOSYS || errno == EINVAL || errno == ENOTSUP)) {
            // A system or file system that has no such call: a link, which
            // replaces nothing, and the old name then taken away. A
            // directory, which has no second name, is not renamed so.
            struct stat moved;
            if (lstat(from, &moved) == 0 && S_ISDIR(moved.st_mode)) {
                errno = rename_refusal(from, to);
            } else {
                result = link(from, to);
            }

            if (result == 0 && unlink(from) != 0) {
                int code = errno;
                unlink(to);
                errno = code;
                result = -1;
            }
        }
    }

    if (result != 0) {
        file_failed(error);
        // Of a directory and what is no directory it says what it says of a
        // path through a file, which is not found: told apart here.
        struct stat moved;
        struct stat there;
        if (error->code == ENOTDIR && lstat(from, &moved) == 0 && S_ISDIR(moved.st_mode) && lstat(to, &there) == 0 && !S_ISDIR(there.st_mode)) {
            error->kind = FILE_ERROR_NOT_DIRECTORY;
        }
        return false;
    }

    return true;
}

static char *fs_read_link(const char *name, FileError *error);

static bool fs_link(const char *target, const char *name, int kind, FileError *error) {
    if (kind == FILE_LINK_COPY) {
        char *said = fs_read_link(target, error);
        bool copied = said != NULL && fs_link(said, name, FILE_LINK_FILE, error);
        free(said);
        return copied;
    }

    // A hard link to a symbolic one is to the link itself, on every system.
    int result = kind == FILE_LINK_HARD ? linkat(AT_FDCWD, target, AT_FDCWD, name, 0) : symlink(target, name);
    if (result != 0) {
        file_failed(error);
        return false;
    }

    return true;
}

static char *fs_read_link(const char *name, FileError *error) {
    for (size_t capacity = 256;; capacity *= 2) {
        char *text = malloc(capacity);
        if (text == NULL) {
            sable_trap("out of memory");
        }

        ssize_t length = readlink(name, text, capacity);
        if (length < 0) {
            file_failed(error);
            free(text);
            return NULL;
        }

        if ((size_t)length < capacity) {
            text[length] = '\0';
            return text;
        }

        free(text);
    }
}

// ---- Copying -----------------------------------------------------------------

#if !defined(__APPLE__)

// What is left of a copy the system's own call did not do: read and
// written a megabyte at a time.
static bool copy_by_reading(int from, int to, FileError *error) {
    enum { CHUNK = 1 << 20 };
    char *buffer = malloc(CHUNK);
    if (buffer == NULL) {
        error->kind = FILE_ERROR_OTHER;
        error->code = ENOMEM;
        return false;
    }

    bool copied = true;
    for (;;) {
        int64_t got = file_read(from, buffer, CHUNK, -1, error);
        if (got <= 0) {
            copied = got == 0;
            break;
        }

        for (int64_t done = 0; done < got;) {
            int64_t put = file_write(to, buffer + done, got - done, -1, error);
            if (put <= 0) {
                copied = false;
                break;
            }

            done += put;
        }

        if (!copied) {
            break;
        }
    }

    free(buffer);
    return copied;
}

#endif

// The bytes of one open file written to another, at the system's fastest.
// 'length' is what the source had when it was opened.
static bool copy_bytes(int source, int target, int64_t length, FileError *error) {
    (void)length;
#if defined(__APPLE__)
    if (fcopyfile(source, target, NULL, COPYFILE_DATA) == 0) {
        return true;
    }

    file_failed(error);
    return false;
#elif defined(__linux__) && !defined(__ANDROID__)
    // (Bionic has copy_file_range only from API 34: Android reads and writes.)
    for (int64_t copied = 0;;) {
        ssize_t moved = copy_file_range(source, NULL, target, NULL, (size_t)1 << 30, 0);
        if (moved > 0) {
            // All it had: it is not asked for more only to be told so.
            copied += moved;
            if (copied == length) {
                return true;
            }

            continue;
        }

        // A file of /proc says it has no length, and gives nothing here
        // that reading does not.
        if (moved == 0) {
            return copied > 0 || copy_by_reading(source, target, error);
        }

        if (errno == EINTR) {
            continue;
        }

        // Across file systems, or a kernel without it: the bytes read and
        // written from where it got to.
        if (errno == EXDEV || errno == ENOSYS || errno == EOPNOTSUPP || errno == EINVAL || errno == EPERM) {
            return copy_by_reading(source, target, error);
        }

        file_failed(error);
        return false;
    }
#else
    return copy_by_reading(source, target, error);
#endif
}

// A clone where the file system makes one (APFS here; copy_file_range does
// on Linux), else the bytes. A file there is written over where it is, and
// gets the permissions: whatever else has it open, or links to it, sees it.
static bool file_copy(const char *from, const char *to, bool replace, FileError *error) {
    // Not waiting for a FIFO's writer: it is no file to copy.
    int source = open(from, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
    struct stat info, there;
    if (source < 0 || fstat(source, &info) != 0) {
        file_failed(error);
        if (source >= 0) {
            close(source);
        }
        return false;
    }

    if (!S_ISREG(info.st_mode)) {
        close(source);
        error->kind = S_ISDIR(info.st_mode) ? FILE_ERROR_IS_DIRECTORY : FILE_ERROR_INVALID;
        error->code = S_ISDIR(info.st_mode) ? EISDIR : EINVAL;
        return false;
    }

#if defined(__APPLE__)
    if (fclonefileat(source, AT_FDCWD, to, 0) == 0) {
        close(source);
        return true;
    }
#endif

    mode_t mode = info.st_mode & 0777;
    // Writable while it is written, whatever it is to be.
    int target = open(to, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, mode | 0200);
    bool made = target >= 0;
    if (!made && replace && errno == EEXIST) {
        // (Made still where a link there leads to nothing.)
        target = open(to, O_WRONLY | O_CREAT | O_CLOEXEC, mode | 0200);
    }

    if (target < 0 || fstat(target, &there) != 0) {
        file_failed(error);
        if (target >= 0) {
            close(target);
        } else if (replace && stat(to, &there) == 0 && there.st_dev == info.st_dev && there.st_ino == info.st_ino) {
            // The file itself, read-only: what is wrong is not that.
            error->kind = FILE_ERROR_INVALID;
            error->code = EINVAL;
        }

        close(source);
        return false;
    }

    bool same = there.st_dev == info.st_dev && there.st_ino == info.st_ino;
    bool narrowed = true;
#if !defined(__wasi__)
    // Until it is whole, who may read either file alone may not read what is
    // in this one: not what it held, nor, where the copy fails, what it was
    // given of the source (#6318).
    mode_t both = (there.st_mode & mode) | 0200;
    if (!same && S_ISREG(there.st_mode) && both != (there.st_mode & 07777)) {
        narrowed = fchmod(target, both) == 0;
    }
#endif

    // Emptied to be written, the file itself would be lost.
    bool copied = false;
    if (same) {
        error->kind = FILE_ERROR_INVALID;
        error->code = EINVAL;
    } else if (!narrowed) {
        file_failed(error);
    } else if (S_ISREG(there.st_mode) && there.st_size != 0 && ftruncate(target, 0) != 0) {
        file_failed(error);
    } else {
        copied = copy_bytes(source, target, info.st_size, error);
#if !defined(__wasi__)
        if (copied && S_ISREG(there.st_mode) && fchmod(target, mode) != 0) {
            file_failed(error);
            copied = false;
        }
#endif
        // As a clone has it, and CopyFileEx; a file system that keeps no
        // time to set is no failure.
        if (copied && S_ISREG(there.st_mode)) {
#if defined(__APPLE__)
            struct timespec times[2] = { { 0, UTIME_OMIT }, info.st_mtimespec };
#else
            struct timespec times[2] = { { 0, UTIME_OMIT }, info.st_mtim };
#endif
            (void)futimens(target, times);
        }
    }

    close(source);
    if (close(target) != 0 && copied) {
        file_failed(error);
        copied = false;
    }

    // Nothing was there before: no part of a copy is left.
    if (!copied && made) {
        unlink(to);
    }

    return copied;
}

// ---- Directories, an entry at a time --------------------------------------------

// What errno says of a path that should have been a directory's: another
// kind than that nothing is there, where something else is.
static void directory_failed(const char *name, FileError *error) {
    file_failed(error);
    struct stat info;
    if (error->code == ENOTDIR && stat(name, &info) == 0) {
        error->kind = FILE_ERROR_NOT_DIRECTORY;
    }
}

static bool change_directory(const char *name, FileError *error) {
    if (chdir(name) != 0) {
        directory_failed(name, error);
        return false;
    }

    return true;
}

static void *directory_open(const char *name, FileError *error) {
    DIR *entries = opendir(name);
    if (entries == NULL) {
        directory_failed(name, error);
    }

    return entries;
}

static char *directory_next(void *directory, int *kind, FileError *error) {
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(directory);
        if (entry == NULL) {
            if (errno != 0) {
                file_failed(error);
            }
            return NULL;
        }

        if (strcmp(entry->d_name, ".") == 0 || strcmp(entry->d_name, "..") == 0) {
            continue;
        }

        switch (entry->d_type) {
            case DT_REG: *kind = FILE_KIND_FILE; break;
            case DT_DIR: *kind = FILE_KIND_DIRECTORY; break;
            case DT_LNK: *kind = FILE_KIND_LINK; break;
            case DT_CHR: *kind = FILE_KIND_CHARACTER; break;
            case DT_BLK: *kind = FILE_KIND_BLOCK; break;
#if !defined(__wasi__)
            case DT_FIFO: *kind = FILE_KIND_FIFO; break;
            case DT_SOCK: *kind = FILE_KIND_SOCKET; break;
#endif
            default: *kind = -1; break;
        }

        char *name = strdup(entry->d_name);
        if (name == NULL) {
            sable_trap("out of memory");
        }
        return name;
    }
}

static void directory_close(void *directory) {
    closedir(directory);
}

// ---- Drives --------------------------------------------------------------------

#if defined(__wasi__)
static bool fs_space(const char *name, DriveSpace *space, FileError *error) {
    (void)name, (void)space;
    error->kind = FILE_ERROR_UNSUPPORTED;
    return false;
}

static char *fs_drives(size_t *length, FileError *error) {
    (void)length;
    error->kind = FILE_ERROR_UNSUPPORTED;
    return NULL;
}
#else
// The root added to those of 'fs_drives', each ended by a NUL, unless it
// is there already (a mount over another at one point).
static void drives_add(char **roots, size_t *length, size_t *room, const char *root) {
    size_t size = strlen(root) + 1;
    for (size_t at = 0; at < *length; at += strlen(*roots + at) + 1) {
        if (strcmp(*roots + at, root) == 0) {
            return;
        }
    }

    if (*length + size > *room) {
        *room = (*length + size) * 2;
        *roots = realloc(*roots, *room);
        if (*roots == NULL) {
            sable_trap("out of memory");
        }
    }

    memcpy(*roots + *length, root, size);
    *length += size;
}

static char *fs_copy(const char *text) {
    char *copy = strdup(text);
    if (copy == NULL) {
        sable_trap("out of memory");
    }
    return copy;
}

#if defined(__linux__)
// Whether the format is one the kernel says is on no device ("nodev" in
// /proc/filesystems): one it makes of itself, where it is no network's and
// none of those that say so and are on a disk all the same, by way of other
// file systems or of devices they look for themselves. What a program makes
// (FUSE) may be on one.
static bool format_has_no_device(const char *format) {
    static const char *const on_disk[] = { "overlay", "aufs", "btrfs", "zfs", "bcachefs", "ubifs", "jffs2", "ecryptfs", "fuse" };
    for (size_t i = 0; i < sizeof on_disk / sizeof on_disk[0]; i++) {
        if (strcmp(format, on_disk[i]) == 0) {
            return false;
        }
    }

    FILE *formats = fopen("/proc/filesystems", "rb");
    if (formats == NULL) {
        return false;
    }

    bool found = false;
    char *line = NULL;
    size_t room = 0;
    while (!found && getline(&line, &room, formats) > 0) {
        line[strcspn(line, "\n")] = '\0';
        found = strncmp(line, "nodev\t", 6) == 0 && strcmp(line + 6, format) == 0;
    }

    free(line);
    fclose(formats);
    return found;
}
#endif

// A drive's kind, by what its format says, as the system says it no other
// way: a network's (or one not on this machine), a disc's, memory's (the
// system's own, proc and the like, too); any other a fixed disk's.
static int64_t drive_kind_of(const char *format, bool local) {
    // (A virtual machine's share of its host's files is another machine's.)
    static const char *const network[] = { "nfs", "nfs4", "cifs", "smb3", "smbfs", "afpfs", "webdav", "ncpfs", "ceph", "glusterfs", "lustre",
                                           "9p", "virtiofs", "vboxsf", "afs", "davfs", "fuse.sshfs", "fuse.davfs2", "fuse.rclone", "fuse.s3fs", "fuse.glusterfs",
                                           "fuse.vmhgfs-fuse" };
    static const char *const optical[] = { "iso9660", "udf", "cd9660" };
    static const char *const memory[] = { "tmpfs", "ramfs", "devtmpfs", "devfs", "proc", "sysfs", "devpts", "cgroup", "cgroup2", "securityfs", "debugfs",
                                          "tracefs", "configfs", "fusectl", "mqueue", "hugetlbfs", "bpf", "pstore", "efivarfs", "selinuxfs", "binfmt_misc",
                                          "autofs", "nsfs", "fuse.lxcfs" };
    for (size_t i = 0; i < sizeof network / sizeof network[0]; i++) {
        if (strcmp(format, network[i]) == 0) {
            return DRIVE_KIND_NETWORK;
        }
    }
    for (size_t i = 0; i < sizeof optical / sizeof optical[0]; i++) {
        if (strcmp(format, optical[i]) == 0) {
            return DRIVE_KIND_OPTICAL;
        }
    }
    for (size_t i = 0; i < sizeof memory / sizeof memory[0]; i++) {
        if (strcmp(format, memory[i]) == 0) {
            return DRIVE_KIND_RAM;
        }
    }
    if (!local) {
        return DRIVE_KIND_NETWORK;
    }
#if defined(__linux__)
    if (format_has_no_device(format)) {
        return DRIVE_KIND_RAM;
    }
#endif
    return *format == '\0' ? DRIVE_KIND_UNKNOWN : DRIVE_KIND_FIXED;
}

#if defined(__APPLE__)
static bool fs_space(const char *name, DriveSpace *space, FileError *error) {
    struct statfs info;
    if (statfs(name, &info) != 0) {
        file_failed(error);
        return false;
    }

    space->total = (int64_t)info.f_blocks * (int64_t)info.f_bsize;
    space->free = (int64_t)info.f_bfree * (int64_t)info.f_bsize;
    space->available = (int64_t)info.f_bavail * (int64_t)info.f_bsize;
    space->kind = drive_kind_of(info.f_fstypename, (info.f_flags & MNT_LOCAL) != 0);
    space->root = fs_copy(info.f_mntonname);
    space->format = fs_copy(info.f_fstypename);
    return true;
}

static char *fs_drives(size_t *length, FileError *error) {
    // Into memory of its own: getmntinfo's is the C library's, one for all
    // threads. Asked again with more where a drive came meanwhile.
    struct statfs *mounts = NULL;
    int count = getfsstat(NULL, 0, MNT_NOWAIT);
    for (int space = 0; count > space;) {
        space = count + 8;
        free(mounts);
        mounts = malloc((size_t)space * sizeof *mounts);
        if (mounts == NULL) {
            sable_trap("out of memory");
        }

        count = getfsstat(mounts, (int)((size_t)space * sizeof *mounts), MNT_NOWAIT);
        // As many as there was room for: there may be more.
        if (count == space) {
            count = space + 1;
        }
    }

    if (count <= 0) {
        file_failed(error);
        free(mounts);
        return NULL;
    }

    char *roots = NULL;
    size_t room = 0;
    *length = 0;
    for (int i = 0; i < count; i++) {
        drives_add(&roots, length, &room, mounts[i].f_mntonname);
    }

    free(mounts);
    return roots;
}
#else
// A field of a line of /proc/self/mounts, its octal escapes (a space is
// "\040") made the bytes they stand for, in place: the next field.
static char *mount_field(char *field) {
    char *end = field;
    while (*end != '\0' && *end != ' ' && *end != '\n') {
        end++;
    }
    char *next = *end == '\0' ? end : end + 1;
    *end = '\0';
    char *to = field;
    for (char *from = field; *from != '\0'; from++) {
        if (from[0] == '\\' && from[1] >= '0' && from[1] <= '3' && from[2] >= '0' && from[2] <= '7' && from[3] >= '0' && from[3] <= '7') {
            *to++ = (char)((from[1] - '0') * 64 + (from[2] - '0') * 8 + (from[3] - '0'));
            from += 3;
        } else {
            *to++ = *from;
        }
    }
    *to = '\0';
    return next;
}

// Whether the mount point holds the path: is it, or a directory of it.
static bool mount_holds(const char *point, const char *path) {
    size_t length = strlen(point);
    if (strncmp(point, path, length) != 0) {
        return false;
    }
    return length == 1 || path[length] == '\0' || path[length] == '/';
}

static bool fs_space(const char *name, DriveSpace *space, FileError *error) {
    struct statvfs info;
    if (statvfs(name, &info) != 0) {
        file_failed(error);
        return false;
    }

    space->total = (int64_t)info.f_blocks * (int64_t)info.f_frsize;
    space->free = (int64_t)info.f_bfree * (int64_t)info.f_frsize;
    space->available = (int64_t)info.f_bavail * (int64_t)info.f_frsize;

    // The mount the path is on: the last of those whose point holds it
    // most closely, as a later mount there hides an earlier one. Where
    // there is no /proc, its root and format are not known.
    FileError ignored = { 0, 0 };
    char *path = file_canonical(name, &ignored);
    char *root = NULL;
    char *format = NULL;
    FILE *mounts = path == NULL ? NULL : fopen("/proc/self/mounts", "rb");
    if (mounts != NULL) {
        char *line = NULL;
        size_t room = 0;
        size_t best = 0;
        while (getline(&line, &room, mounts) > 0) {
            char *point = mount_field(line);
            char *type = mount_field(point);
            mount_field(type);
            size_t length = strlen(point);
            if (mount_holds(point, path) && (root == NULL || length >= best)) {
                free(root);
                free(format);
                root = fs_copy(point);
                format = fs_copy(type);
                best = length;
            }
        }
        free(line);
        fclose(mounts);
    }

    free(path);
    space->root = root != NULL ? root : fs_copy("");
    space->format = format != NULL ? format : fs_copy("");
    space->kind = drive_kind_of(space->format, true);
    return true;
}

static char *fs_drives(size_t *length, FileError *error) {
    FILE *mounts = fopen("/proc/self/mounts", "rb");
    if (mounts == NULL) {
        file_failed(error);
        return NULL;
    }

    char *roots = NULL;
    size_t room = 0;
    *length = 0;
    char *line = NULL;
    size_t size = 0;
    while (getline(&line, &size, mounts) > 0) {
        char *point = mount_field(line);
        mount_field(point);
        drives_add(&roots, length, &room, point);
    }

    free(line);
    fclose(mounts);
    if (roots == NULL) {
        drives_add(&roots, length, &room, "/");
    }

    return roots;
}
#endif
#endif
