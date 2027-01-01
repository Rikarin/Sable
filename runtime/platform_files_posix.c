// The Sable runtime: file handles on POSIX and WASI — descriptors, with
// what platform.h's "File handles" says each platform gives. Part of
// platform_posix.c and platform_wasi.c, which include it.

#include <fcntl.h>

#if defined(__APPLE__)
#include <copyfile.h>
#include <sys/clonefile.h>
#include <sys/sysctl.h>
#endif
#if !defined(__wasi__)
#include <grp.h>
#include <pwd.h>
#include <sys/file.h>
#include <sys/utsname.h>
#endif

extern char **environ;

// What errno says went wrong, as IoError's kinds.
static int file_error_of(int code) {
    switch (code) {
        case ENOENT:
        case ENOTDIR:
            return FILE_ERROR_NOT_FOUND;
        case EACCES:
        case EPERM:
            return FILE_ERROR_PERMISSION;
        case EEXIST:
            return FILE_ERROR_EXISTS;
        case EISDIR:
            return FILE_ERROR_IS_DIRECTORY;
        case EINTR:
            return FILE_ERROR_INTERRUPTED;
        case EINVAL:
        case EBADF:
        case ENAMETOOLONG:
            return FILE_ERROR_INVALID;
        case ENOTEMPTY:
            return FILE_ERROR_NOT_EMPTY;
        case EXDEV:
            return FILE_ERROR_CROSSES;
        case ENOSYS:
        case ENOTSUP:
#if EOPNOTSUPP != ENOTSUP
        // One number on Linux, two on Apple's systems.
        case EOPNOTSUPP:
#endif
            return FILE_ERROR_UNSUPPORTED;
        default:
            return FILE_ERROR_OTHER;
    }
}

static void file_failed(FileError *error) {
    error->kind = file_error_of(errno);
    error->code = errno;
}

static PlatformFile file_open(const char *name, int flags, int permissions, FileError *error) {
    bool writes = (flags & (FILE_WRITE | FILE_APPEND)) != 0;
    int mode = (flags & FILE_READ) && writes ? O_RDWR : writes ? O_WRONLY : O_RDONLY;
    if (flags & FILE_APPEND) {
        mode |= O_APPEND;
    }
    if (flags & FILE_CREATE_NEW) {
        mode |= O_CREAT | O_EXCL;
    } else if (flags & FILE_CREATE) {
        mode |= O_CREAT;
    }
    if (flags & FILE_TRUNCATE) {
        mode |= O_TRUNC;
    }
#ifdef O_CLOEXEC
    mode |= O_CLOEXEC;
#endif
    if (flags & FILE_NO_LINK) {
        mode |= O_NOFOLLOW;
    }
    if (flags & FILE_THROUGH) {
        mode |= O_SYNC;
    }

    int fd;
    do {
        fd = open(name, mode, (mode_t)permissions);
    } while (fd < 0 && errno == EINTR);
    if (fd < 0) {
        file_failed(error);
        struct stat link;
        if (error->code == ELOOP && (flags & FILE_NO_LINK) && lstat(name, &link) == 0 && S_ISLNK(link.st_mode)) {
            error->kind = FILE_ERROR_INVALID;
        }

        return -1;
    }

    // POSIX opens a directory for reading: it is not a file to read.
    struct stat info;
    if (!(flags & FILE_DIRECTORY) && fstat(fd, &info) == 0 && S_ISDIR(info.st_mode)) {
        close(fd);
        error->kind = FILE_ERROR_IS_DIRECTORY;
        error->code = EISDIR;
        return -1;
    }

    return fd;
}

// The most read or written by one call, as on Windows: macOS refuses
// (EINVAL) a count of more than INT_MAX. Callers go on from a part.
enum { FILE_CHUNK = 0x40000000 };

static int64_t file_read(PlatformFile file, void *into, int64_t most, int64_t offset, FileError *error) {
    if (most > FILE_CHUNK) {
        most = FILE_CHUNK;
    }

    ssize_t got;
    do {
        got = offset < 0 ? read((int)file, into, (size_t)most) : pread((int)file, into, (size_t)most, (off_t)offset);
    } while (got < 0 && errno == EINTR);
    if (got < 0) {
        file_failed(error);
    }

    return got;
}

static int64_t file_write(PlatformFile file, const void *from, int64_t count, int64_t offset, FileError *error) {
    if (count > FILE_CHUNK) {
        count = FILE_CHUNK;
    }

    ssize_t put;
    do {
        put = offset < 0 ? write((int)file, from, (size_t)count) : pwrite((int)file, from, (size_t)count, (off_t)offset);
    } while (put < 0 && errno == EINTR);
    if (put < 0) {
        file_failed(error);
    }

    return put;
}

static int64_t file_seek(PlatformFile file, int64_t offset, int whence, FileError *error) {
    off_t at = lseek((int)file, (off_t)offset, whence == 0 ? SEEK_SET : whence == 1 ? SEEK_CUR : SEEK_END);
    if (at < 0) {
        file_failed(error);
    }

    return at;
}

static bool file_sync(PlatformFile file, FileError *error) {
#if defined(__APPLE__)
    // fsync leaves what it writes in the drive's own cache there. A file
    // system that has no F_FULLFSYNC refuses it, and is asked for fsync.
    int full;
    do {
        full = fcntl((int)file, F_FULLFSYNC);
    } while (full != 0 && errno == EINTR);
    if (full == 0) {
        return true;
    }
#endif

    if (fsync((int)file) != 0) {
        file_failed(error);
        return false;
    }

    return true;
}

static bool file_set_length(PlatformFile file, int64_t length, FileError *error) {
    if (ftruncate((int)file, (off_t)length) != 0) {
        file_failed(error);
        return false;
    }

    return true;
}

// Apple's kernels have had OFD locks since xnu 8020 (macOS 12, iOS 15),
// which its SDKs declare from macOS 14's and iOS 17's on: older SDKs are
// given the numbers, so that the locks are the handle's whatever the SDK,
// on every system Sable builds for (macOS 13 and iOS 17 at the least).
#if defined(__APPLE__) && !defined(F_OFD_SETLK)
#define F_OFD_SETLK 90
#define F_OFD_SETLKW 91
#endif

// OFD locks where the system has them (Linux, macOS, iOS): the open file
// description's, as LockFileEx's are the handle's. Elsewhere flock's for
// the whole file and fcntl's, the process's, for a range.
static int file_lock(PlatformFile file, int64_t start, int64_t length, int how, FileError *error) {
#if defined(__wasi__)
    (void)file;
    (void)start;
    (void)length;
    (void)how;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return -1;
#else
    bool wait = (how & FILE_LOCK_WAIT) != 0;
    int kind = how & ~FILE_LOCK_WAIT;
    int result;
#if defined(F_OFD_SETLK)
    bool whole = false;
#else
    bool whole = start == 0 && length == 0;
#endif
    if (whole) {
        int operation = kind == FILE_LOCK_NONE ? LOCK_UN : kind == FILE_LOCK_SHARED ? LOCK_SH : LOCK_EX;
        do {
            result = flock((int)file, operation | (wait ? 0 : LOCK_NB));
        } while (result != 0 && errno == EINTR);
    } else {
        struct flock range;
        memset(&range, 0, sizeof range);
        range.l_type = kind == FILE_LOCK_NONE ? F_UNLCK : kind == FILE_LOCK_SHARED ? F_RDLCK : F_WRLCK;
        range.l_whence = SEEK_SET;
        range.l_start = (off_t)start;
        range.l_len = (off_t)length;
#if defined(F_OFD_SETLK)
        int command = wait ? F_OFD_SETLKW : F_OFD_SETLK;
#else
        int command = wait ? F_SETLKW : F_SETLK;
#endif
        do {
            result = fcntl((int)file, command, &range);
        } while (result != 0 && errno == EINTR);
    }

    if (result == 0) {
        return 1;
    }

    if (errno == EWOULDBLOCK || errno == EAGAIN || errno == EACCES) {
        return 0;
    }

    file_failed(error);
    return -1;
#endif
}

static bool file_close(PlatformFile file, FileError *error) {
    if (close((int)file) != 0 && errno != EINTR) {
        file_failed(error);
        return false;
    }

    return true;
}

static bool descriptor_close(int descriptor, FileError *error) {
    return file_close(descriptor, error);
}

// Not for a program run later.
static int descriptor_duplicate(int descriptor, FileError *error) {
#ifdef __wasi__
    (void)descriptor;
    errno = ENOTSUP;
    int made = -1;
#else
    int made = fcntl(descriptor, F_DUPFD_CLOEXEC, 0);
#endif
    if (made < 0) {
        file_failed(error);
    }

    return made;
}

static PlatformFile file_standard(int which) {
    return which;
}

static int64_t input_read(void *into, int64_t most, FileError *error) {
    while (true) {
        int64_t got = file_read(file_standard(0), into, most, -1, error);
#if !defined(__wasi__)
        // Another program that has the same terminal or pipe may have made
        // it nonblocking: nothing has come yet, and it is waited for.
        if (got < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
            struct pollfd input = { (int)file_standard(0), POLLIN, 0 };
            poll(&input, 1, -1);
            error->kind = FILE_ERROR_NONE;
            error->code = 0;
            continue;
        }
#endif

        return got;
    }
}

// What was there is kept as a descriptor of its own, one more than it, so
// that 0 is never one.
static void stream_failed(int code, FileError *error) {
    errno = code;
    file_failed(error);
}

static bool stream_unheard(int code) {
    struct stat output;
    return code == EPIPE || code == ECONNRESET || (code == 0 && fstat(1, &output) == 0 && (S_ISFIFO(output.st_mode) || S_ISSOCK(output.st_mode)));
}

static int64_t stream_redirect(int which, PlatformFile file, FileError *error) {
#ifdef __wasi__
    (void)which, (void)file;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return 0;
#else
    int saved = fcntl(which, F_DUPFD_CLOEXEC, 0);
    if (saved < 0) {
        file_failed(error);
        return 0;
    }

    int made;
    do {
        made = dup2((int)file, which);
    } while (made < 0 && errno == EINTR);
    if (made < 0) {
        file_failed(error);
        close(saved);
        return 0;
    }

    return (int64_t)saved + 1;
#endif
}

static bool stream_restore(int which, int64_t saved, FileError *error) {
#ifdef __wasi__
    (void)which, (void)saved;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return false;
#else
    int made;
    do {
        made = dup2((int)saved - 1, which);
    } while (made < 0 && errno == EINTR);
    if (made < 0) {
        file_failed(error);
    }

    close((int)saved - 1);
    return made >= 0;
#endif
}

static void stream_forget(int64_t saved) {
    close((int)saved - 1);
}

static char *file_canonical(const char *name, FileError *error) {
#if defined(__wasi__)
    // WASI has no links to resolve past what the host hands it: the path
    // as given, if something is there.
    struct stat status;
    if (stat(name, &status) != 0) {
        file_failed(error);
        return NULL;
    }
    size_t length = strlen(name);
    char *copy = malloc(length + 1);
    if (copy == NULL) {
        error->kind = FILE_ERROR_OTHER;
        error->code = ENOMEM;
        return NULL;
    }
    memcpy(copy, name, length + 1);
    return copy;
#else
    char *resolved = realpath(name, NULL);
    if (resolved == NULL) {
        file_failed(error);
    }
    return resolved;
#endif
}

// ---- Mapped files ----------------------------------------------------------

#if defined(__wasi__)

// WASI has no mmap: mapping fails, and MappedFile says so.
static void *file_map(PlatformFile file, int64_t offset, int64_t length, int mode, FileError *error) {
    (void)file;
    (void)offset;
    (void)length;
    (void)mode;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ENOTSUP;
    return NULL;
}

static void file_unmap(void *base, int64_t length) {
    (void)base;
    (void)length;
}

static int64_t file_map_granularity(void) {
    return page_size();
}

static bool file_map_flush(void *base, int64_t at, int64_t length, FileError *error) {
    (void)base;
    (void)at;
    (void)length;
    (void)error;
    return true;
}

static void file_map_advise(void *base, int64_t length, int advice) {
    (void)base;
    (void)length;
    (void)advice;
}

#else

static void *file_map(PlatformFile file, int64_t offset, int64_t length, int mode, FileError *error) {
    int protection = mode == FILE_MAP_READ_ONLY ? PROT_READ : PROT_READ | PROT_WRITE;
    int sharing = mode == FILE_MAP_READ_WRITE || mode == FILE_MAP_SHARED ? MAP_SHARED : MAP_PRIVATE;
    void *mapped = mmap(NULL, (size_t)length, protection, sharing, (int)file, (off_t)offset);
    if (mapped == MAP_FAILED) {
        file_failed(error);
        return NULL;
    }

    return mapped;
}

static void file_unmap(void *base, int64_t length) {
    munmap(base, (size_t)length);
}

static int64_t file_map_granularity(void) {
    return page_size();
}

static bool file_map_flush(void *base, int64_t at, int64_t length, FileError *error) {
    // msync starts at a page: the one 'at' is in.
    uintptr_t page = (uintptr_t)sysconf(_SC_PAGESIZE);
    uintptr_t from = ((uintptr_t)base + (uintptr_t)at) & ~(page - 1);
    uintptr_t to = (uintptr_t)base + (uintptr_t)(at + length);
    if (to > from && msync((void *)from, to - from, MS_SYNC) != 0) {
        file_failed(error);
        return false;
    }

    return true;
}

static void file_map_advise(void *base, int64_t length, int advice) {
    int how = advice == FILE_ADVISE_SEQUENTIAL ? MADV_SEQUENTIAL
        : advice == FILE_ADVISE_RANDOM         ? MADV_RANDOM
        : advice == FILE_ADVISE_WILL_NEED      ? MADV_WILLNEED
        : advice == FILE_ADVISE_DONT_NEED      ? MADV_DONTNEED
                                               : MADV_NORMAL;
    // Advice only: a system that will not take it changes nothing.
    (void)madvise(base, (size_t)length, how);
}

#endif

// ---- The environment, written ------------------------------------------------

static bool set_environment_variable(const char *name, const char *value) {
    return (value == NULL ? unsetenv(name) : setenv(name, value, 1)) == 0;
}

static char **environment_entries(size_t *count) {
    size_t n = 0;
    while (environ != NULL && environ[n] != NULL) {
        n++;
    }

    char **entries = malloc((n > 0 ? n : 1) * sizeof(char *));
    if (entries == NULL) {
        sable_trap("out of memory");
    }

    for (size_t i = 0; i < n; i++) {
        entries[i] = copy_text(environ[i]);
    }

    *count = n;
    return entries;
}

// ---- The system ----------------------------------------------------------

static char *host_name(void) {
#if defined(__wasi__)
    return NULL;
#else
    char name[256];
    if (gethostname(name, sizeof name) != 0) {
        return NULL;
    }

    name[sizeof name - 1] = '\0';
    return copy_text(name);
#endif
}

#if !defined(__wasi__)
// What the system's database of users, or that of groups, has of one of them.
typedef struct Account {
    // Its name, in memory the caller frees; NULL where the database has none.
    char *name;
    // A user's alone: the home, which the caller frees too, and the group.
    char *home;
    gid_t group;
    int64_t id;
} Account;

// The user, or the group ('of_group'), of the name, or where that is NULL of
// the number: 0, its name NULL where there is no such one, or the error the
// database failed with. By the calls ending in _r, as what the others give
// is overwritten by another thread's; they ask what the system's NSS names
// (LDAP, SSSD, systemd), where it has one, and not the files alone. A
// group's record names every member, which of a directory service's are
// hundreds, so the room for it grows from 'room' while there is too little.
#define ACCOUNT_ROOM_MOST ((size_t)1 << 20)

static int account_find(bool of_group, const char *name, int64_t id, size_t room, Account *account) {
    *account = (Account){ NULL, NULL, 0, -1 };
    // A number the system's own type has not is no one's, not that of the
    // one its lowest bits name.
    if (name == NULL && (id < 0 || id != (int64_t)(uid_t)id || id != (int64_t)(gid_t)id)) {
        return 0;
    }

    for (size_t size = room;; size *= 2) {
        char *text = malloc(size);
        if (text == NULL) {
            sable_trap("out of memory");
        }

        struct passwd user, *user_found = NULL;
        struct group group, *group_found = NULL;
        int code;
        do {
            code = of_group ? (name != NULL ? getgrnam_r(name, &group, text, size, &group_found) : getgrgid_r((gid_t)id, &group, text, size, &group_found))
                            : (name != NULL ? getpwnam_r(name, &user, text, size, &user_found) : getpwuid_r((uid_t)id, &user, text, size, &user_found));
        } while (code == EINTR);
        if (code == 0 && group_found != NULL) {
            account->name = copy_text(group_found->gr_name);
            account->id = (int64_t)group_found->gr_gid;
        } else if (code == 0 && user_found != NULL) {
            account->name = copy_text(user_found->pw_name);
            account->home = user_found->pw_dir == NULL ? NULL : copy_text(user_found->pw_dir);
            account->group = user_found->pw_gid;
            account->id = (int64_t)user_found->pw_uid;
        }

        free(text);
        if (code != ERANGE || size >= ACCOUNT_ROOM_MOST) {
            // No such one: 0 by POSIX, but any of these too, by the module
            // that was asked (getpwnam(3)).
            return code == ENOENT || code == ESRCH || code == EBADF || code == EPERM ? 0 : code;
        }
    }
}

// The user of the number, whose name is NULL where the database has none or
// failed: for what makes do without.
static Account user_account(uid_t user) {
    Account account;
    account_find(false, NULL, (int64_t)user, 1024, &account);
    return account;
}
#endif

// Where the database failed, as FileError has it: by the system's code alone,
// as no kind of a file's error says it.
static bool account_failed(int code, FileError *error) {
    if (code != 0) {
        error->kind = FILE_ERROR_OTHER;
        error->code = code;
    }

    return code != 0;
}

static bool account_name(bool of_group, int64_t id, char **name, FileError *error) {
#if defined(__wasi__)
    (void)of_group, (void)id;
    *name = NULL;
    return !account_failed(0, error);
#else
    Account account;
    int code = account_find(of_group, NULL, id, 1024, &account);
    free(account.home);
    *name = account.name;
    return !account_failed(code, error);
#endif
}

static bool account_id(bool of_group, const char *name, int64_t *id, FileError *error) {
#if defined(__wasi__)
    (void)of_group, (void)name;
    *id = -1;
    return !account_failed(0, error);
#else
    Account account;
    int code = account_find(of_group, name, -1, 1024, &account);
    free(account.home);
    free(account.name);
    *id = account.id;
    return !account_failed(code, error);
#endif
}

static char *user_name(void) {
#if !defined(__wasi__)
    Account account = user_account(geteuid());
    free(account.home);
    if (account.name != NULL) {
        return account.name;
    }
#endif
    char *user = environment_variable("USER");
#if SABLE_IOS
    // An app's sandbox has no user database, nor USER: every iOS app runs
    // as the one user, mobile.
    if (user == NULL || user[0] == '\0') {
        free(user);
        return copy_text("mobile");
    }
#endif
    return user;
}

static char *home_directory(void) {
    char *home = environment_variable("HOME");
#if !defined(__wasi__)
    if (home == NULL || home[0] == '\0') {
        free(home);
        Account account = user_account(geteuid());
        free(account.name);
        home = account.home;
    }
#endif
    return home;
}

static char *temporary_directory(void) {
    char *directory = environment_variable("TMPDIR");
    if (directory == NULL || directory[0] == '\0') {
        free(directory);
        return copy_text("/tmp");
    }

    // macOS's ends in '/': the directory, without it.
    size_t length = strlen(directory);
    if (length > 1 && directory[length - 1] == '/') {
        directory[length - 1] = '\0';
    }

    return directory;
}

static char *os_version(void) {
#if defined(__APPLE__)
    char version[64];
    size_t size = sizeof version;
    if (sysctlbyname("kern.osproductversion", version, &size, NULL, 0) == 0) {
        return copy_text(version);
    }
    return NULL;
#elif defined(__wasi__)
    return NULL;
#else
    struct utsname name;
    return uname(&name) == 0 ? copy_text(name.release) : NULL;
#endif
}

// CoreFoundation is found at run time, so that a program that never asks is
// not linked with it.
static char *user_locale(void) {
    char *found = NULL;
#if defined(__APPLE__)
    void *cf = dlopen("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", RTLD_LAZY | RTLD_LOCAL);
    if (cf == NULL) {
        return NULL;
    }
    const void *(*copy_current)(void) = (const void *(*)(void))dlsym(cf, "CFLocaleCopyCurrent");
    const void *(*identifier)(const void *) = (const void *(*)(const void *))dlsym(cf, "CFLocaleGetIdentifier");
    unsigned char (*get_text)(const void *, char *, long, uint32_t) =
        (unsigned char (*)(const void *, char *, long, uint32_t))dlsym(cf, "CFStringGetCString");
    void (*release)(const void *) = (void (*)(const void *))dlsym(cf, "CFRelease");
    if (copy_current != NULL && identifier != NULL && get_text != NULL && release != NULL) {
        const void *locale = copy_current();
        if (locale != NULL) {
            char text[256];
            if (get_text(identifier(locale), text, sizeof text, 0x08000100)) { // UTF-8
                found = copy_text(text);
            }
            release(locale);
        }
    }
    dlclose(cf);
#endif
    return found;
}

static char *system_time_zone(void) {
    return NULL;
}

static char *system_time_zone_id(void) {
    return NULL;
}

static char *user_region(void) {
    return NULL;
}

static char *known_folder(int64_t which) {
    (void)which;
    return NULL;
}

static char *error_text(int64_t code) {
    if (code <= 0) {
        return NULL;
    }

    // GNU's strerror_r gives the text, POSIX's a number, the text in the
    // buffer.
    char buffer[256] = "";
    __typeof__(strerror_r((int)code, buffer, sizeof buffer)) given = strerror_r((int)code, buffer, sizeof buffer);
    const char *text = _Generic(given, char *: (const char *)(intptr_t)given, default: buffer);
    // Of a code it does not know: glibc's, macOS' and bionic's words, and musl's.
    if (text == NULL || *text == '\0' || strncmp(text, "Unknown error", 13) == 0 || strcmp(text, "No error information") == 0) {
        return NULL;
    }

    return copy_text(text);
}

static int64_t page_size(void) {
#if defined(__wasi__)
    return 65536;
#else
    long size = sysconf(_SC_PAGESIZE);
    return size > 0 ? size : 4096;
#endif
}

static int64_t physical_memory(void) {
#if defined(__APPLE__)
    uint64_t bytes = 0;
    size_t size = sizeof bytes;
    return sysctlbyname("hw.memsize", &bytes, &size, NULL, 0) == 0 ? (int64_t)bytes : 0;
#elif defined(__wasi__)
    return 0;
#else
    long pages = sysconf(_SC_PHYS_PAGES);
    long size = sysconf(_SC_PAGESIZE);
    return pages > 0 && size > 0 ? (int64_t)pages * size : 0;
#endif
}
