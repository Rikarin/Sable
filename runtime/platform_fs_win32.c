// The Sable runtime: the file system by path on Windows, and files watched
// as they change — what platform.h's "The file system" and "Watching" say
// each platform gives. Part of platform_win32.c, which includes it after
// its file handles.

#include <winioctl.h>

// The epoch of a FILETIME, 1601, from 1970's, in its hundreds of nanoseconds.
#define FILETIME_EPOCH 116444736000000000LL

static void time_of(FILETIME time, int64_t parts[2]) {
    int64_t ticks = (int64_t)(((uint64_t)time.dwHighDateTime << 32) | time.dwLowDateTime) - FILETIME_EPOCH;
    int64_t seconds = ticks / 10000000;
    int64_t left = ticks % 10000000;
    if (left < 0) {
        seconds--;
        left += 10000000;
    }

    parts[0] = seconds;
    parts[1] = left * 100;
}

// Whether the reparse point with the tag stands for something elsewhere: a
// symbolic link or a junction, and not a file the system keeps another way
// (a cloud's, a compressed one), which is the file it says it is.
static bool is_link_tag(DWORD tag) {
    return IsReparseTagNameSurrogate(tag);
}

static bool is_link(HANDLE handle, DWORD attributes) {
    FILE_ATTRIBUTE_TAG_INFO tag;
    return (attributes & FILE_ATTRIBUTE_REPARSE_POINT)
           && GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &tag, sizeof tag) && is_link_tag(tag.ReparseTag);
}

static bool is_socket(HANDLE handle, DWORD attributes) {
    FILE_ATTRIBUTE_TAG_INFO tag;
    return (attributes & FILE_ATTRIBUTE_REPARSE_POINT)
           && GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &tag, sizeof tag) && is_socket_tag(tag.ReparseTag);
}

// Which file it is: by the 128 bits the file system numbers its files with
// where it says them, as ReFS has no number of 64 for each, else by its
// index; and the volume, by as much of its serial number.
static void file_identity(HANDLE handle, const BY_HANDLE_FILE_INFORMATION *info, FileMetadata *metadata) {
    // FILE_ID_INFO and FileIdInfo, which headers for an older Windows lack.
    struct {
        uint64_t volume;
        uint64_t id[2];
    } whole;
    if (GetFileInformationByHandleEx(handle, (FILE_INFO_BY_HANDLE_CLASS)18, &whole, sizeof whole)) {
        metadata->inode = (int64_t)whole.id[0];
        metadata->inode_rest = (int64_t)whole.id[1];
        metadata->device = (int64_t)whole.volume;
    } else {
        metadata->inode = (int64_t)(((uint64_t)info->nFileIndexHigh << 32) | info->nFileIndexLow);
        metadata->inode_rest = 0;
        metadata->device = (int64_t)info->dwVolumeSerialNumber;
    }

    metadata->has_identity = 1;
}

static bool handle_metadata(HANDLE handle, FileMetadata *metadata, FileError *error) {
    BY_HANDLE_FILE_INFORMATION info;
    if (!GetFileInformationByHandle(handle, &info)) {
        file_failed(error);
        return false;
    }

    bool directory = (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
    metadata->kind = is_link(handle, info.dwFileAttributes) ? FILE_KIND_LINK : is_socket(handle, info.dwFileAttributes) ? FILE_KIND_SOCKET : directory ? FILE_KIND_DIRECTORY : FILE_KIND_FILE;
    metadata->size = directory ? 0 : (int64_t)(((uint64_t)info.nFileSizeHigh << 32) | info.nFileSizeLow);
    metadata->permissions = (info.dwFileAttributes & FILE_ATTRIBUTE_READONLY ? 0444 : 0666) | (directory ? 0111 : 0);
    time_of(info.ftLastWriteTime, metadata->modified);
    time_of(info.ftLastAccessTime, metadata->accessed);
    time_of(info.ftCreationTime, metadata->created);
    metadata->has_created = 1;
    metadata->attributes = (int64_t)info.dwFileAttributes;
    file_identity(handle, &info, metadata);
    metadata->links = (int64_t)info.nNumberOfLinks;
    metadata->uid = metadata->gid = metadata->has_owner = 0;
    // Of the handle there is, and so next to nothing beside opening it;
    // GetCompressedFileSize opens the file again, and says the length of one
    // that is neither compressed nor sparse.
    FILE_STANDARD_INFO standard;
    metadata->has_allocated = GetFileInformationByHandleEx(handle, FileStandardInfo, &standard, sizeof standard) != FALSE;
    metadata->allocated = metadata->has_allocated ? standard.AllocationSize.QuadPart : 0;
    return true;
}

static bool file_metadata(PlatformFile file, FileMetadata *metadata, FileError *error) {
    return handle_metadata(handle_of(file), metadata, error);
}

// Opened for what is asked, a directory too (backup semantics), and, when
// not followed, the link itself.
static HANDLE fs_open(const wchar_t *name, DWORD access, DWORD share, bool follow) {
    return CreateFileW(name, access, share, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | (follow ? 0 : FILE_FLAG_OPEN_REPARSE_POINT), NULL);
}

enum { SHARE_ALL = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE };

static bool fs_metadata(const char *name, bool follow, FileMetadata *metadata, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    HANDLE handle = fs_open(wide, FILE_READ_ATTRIBUTES, SHARE_ALL, follow);
    if (handle == INVALID_HANDLE_VALUE && follow && GetLastError() == ERROR_CANT_ACCESS_FILE) {
        // A socket cannot be gone through, and is what it is.
        handle = fs_open(wide, FILE_READ_ATTRIBUTES, SHARE_ALL, false);
        FILE_ATTRIBUTE_TAG_INFO tag;
        if (handle != INVALID_HANDLE_VALUE
            && !(GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &tag, sizeof tag) && is_socket_tag(tag.ReparseTag))) {
            CloseHandle(handle);
            handle = INVALID_HANDLE_VALUE;
            SetLastError(ERROR_CANT_ACCESS_FILE);
        }
    }

    free(wide);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
        return false;
    }

    bool found = handle_metadata(handle, metadata, error);
    CloseHandle(handle);
    return found;
}

static bool link_at(const wchar_t *name) {
    HANDLE handle = fs_open(name, FILE_READ_ATTRIBUTES, SHARE_ALL, false);
    if (handle == INVALID_HANDLE_VALUE) {
        return false;
    }

    bool link = is_link(handle, FILE_ATTRIBUTE_REPARSE_POINT);
    CloseHandle(handle);
    return link;
}

// What may be written sets or clears the read-only attribute.
static bool handle_set_permissions(HANDLE handle, int permissions) {
    FILE_BASIC_INFO info;
    if (!GetFileInformationByHandleEx(handle, FileBasicInfo, &info, sizeof info)) {
        return false;
    }

    DWORD attributes = info.FileAttributes & ~(DWORD)FILE_ATTRIBUTE_READONLY;
    // A directory's says nothing of what may be written in it.
    if (!(permissions & 0222) && !(attributes & FILE_ATTRIBUTE_DIRECTORY)) {
        attributes |= FILE_ATTRIBUTE_READONLY;
    }

    // Times of zero are left as they are.
    FILE_BASIC_INFO changed = { 0 };
    changed.FileAttributes = attributes == 0 ? FILE_ATTRIBUTE_NORMAL : attributes;
    return SetFileInformationByHandle(handle, FileBasicInfo, &changed, sizeof changed) != FALSE;
}

// (A time of 0, the first hundred nanoseconds of 1601, is to SetFileTime no
// time: it would leave the file's as it is.)
static bool handle_set_time(HANDLE handle, int which, int64_t seconds, int64_t nanoseconds) {
    if (seconds < -11644473600LL || seconds > 900000000000LL || (seconds == -11644473600LL && nanoseconds < 100)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return false;
    }

    uint64_t ticks = (uint64_t)(seconds * 10000000 + nanoseconds / 100 + FILETIME_EPOCH);
    FILETIME time = { (DWORD)(ticks & 0xFFFFFFFF), (DWORD)(ticks >> 32) };
    return SetFileTime(handle, which == FILE_TIME_CREATED ? &time : NULL, which == FILE_TIME_ACCESSED ? &time : NULL, which == FILE_TIME_MODIFIED ? &time : NULL) != FALSE;
}

static bool fs_set_permissions(const char *name, int permissions, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    HANDLE handle = fs_open(wide, FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES, SHARE_ALL, true);
    free(wide);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
        return false;
    }

    bool set = handle_set_permissions(handle, permissions);
    if (!set) {
        file_failed(error);
    }

    CloseHandle(handle);
    return set;
}

static bool fs_set_time(const char *name, int which, int64_t seconds, int64_t nanoseconds, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    HANDLE handle = fs_open(wide, FILE_WRITE_ATTRIBUTES, SHARE_ALL, true);
    free(wide);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
        return false;
    }

    bool set = handle_set_time(handle, which, seconds, nanoseconds);
    if (!set) {
        file_failed(error);
    }

    CloseHandle(handle);
    return set;
}

// Another handle of the open file that may change its attributes, as one
// opened only to read, or to append, may not. What others share of it does
// not matter to such a one.
static HANDLE file_for_attributes(PlatformFile file, FileError *error) {
    HANDLE handle = ReOpenFile(handle_of(file), FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES, SHARE_ALL, 0);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
    }

    return handle;
}

static bool file_set_permissions(PlatformFile file, int permissions, FileError *error) {
    HANDLE handle = file_for_attributes(file, error);
    if (handle == INVALID_HANDLE_VALUE) {
        return false;
    }

    bool set = handle_set_permissions(handle, permissions);
    if (!set) {
        file_failed(error);
    }

    CloseHandle(handle);
    return set;
}

static bool file_set_time(PlatformFile file, int which, int64_t seconds, int64_t nanoseconds, FileError *error) {
    HANDLE handle = file_for_attributes(file, error);
    if (handle == INVALID_HANDLE_VALUE) {
        return false;
    }

    bool set = handle_set_time(handle, which, seconds, nanoseconds);
    if (!set) {
        file_failed(error);
    }

    CloseHandle(handle);
    return set;
}

static bool file_set_group(PlatformFile file, int64_t group, FileError *error) {
    (void)file;
    (void)group;
    error->kind = FILE_ERROR_UNSUPPORTED;
    error->code = ERROR_NOT_SUPPORTED;
    return false;
}

static bool fs_set_attributes(const char *name, int64_t attributes, FileError *error) {
    // By a handle, as SetFileAttributesW marks a link and not what it leads to.
    wchar_t *wide = to_wide_path(name);
    HANDLE handle = fs_open(wide, FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES, SHARE_ALL, true);
    free(wide);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
        return false;
    }

    FILE_BASIC_INFO info;
    bool set = GetFileInformationByHandleEx(handle, FileBasicInfo, &info, sizeof info) != FALSE;
    if (set) {
        DWORD after = (info.FileAttributes & ~(DWORD)FILE_ATTRIBUTES_SETTABLE) | ((DWORD)attributes & FILE_ATTRIBUTES_SETTABLE);
        // Times of zero are left as they are.
        FILE_BASIC_INFO changed = { 0 };
        changed.FileAttributes = after == 0 ? FILE_ATTRIBUTE_NORMAL : after;
        set = after == info.FileAttributes || SetFileInformationByHandle(handle, FileBasicInfo, &changed, sizeof changed) != FALSE;
    }

    if (!set) {
        file_failed(error);
    }

    CloseHandle(handle);
    return set;
}

static bool fs_make_directory(const char *name, int permissions, FileError *error) {
    (void)permissions;
    wchar_t *wide = to_wide_path(name);
    bool made = CreateDirectoryW(wide, NULL) != FALSE;
    if (!made) {
        file_failed(error);
    }

    free(wide);
    return made;
}

// ---- Removing ----------------------------------------------------------------
//
// What is removed is opened, looked at and deleted by its handle, so that
// what is deleted is what was looked at: a link is deleted itself, and only
// a directory that is no reparse point is gone into. A directory is held
// open while what is in it is removed, and not shared to be deleted, so
// that neither it nor any directory above it can be renamed or swapped for
// a link meanwhile. What is in it is opened by its name in it, through its
// handle, which is as quick however deep it is.

// FileDispositionInfoEx and its flags, which older headers have not.
enum { DISPOSITION_EX = 21, DISPOSITION_FLAGS = 0x1 /* delete */ | 0x2 /* as POSIX does */ | 0x10 /* read-only too */ };

// The name gone at once where the system can, else as the last handle closes.
static bool delete_by_handle(HANDLE handle) {
    DWORD flags = DISPOSITION_FLAGS;
    if (SetFileInformationByHandle(handle, (FILE_INFO_BY_HANDLE_CLASS)DISPOSITION_EX, &flags, sizeof flags)) {
        return true;
    }

    DWORD code = GetLastError();
    if (code != ERROR_INVALID_PARAMETER && code != ERROR_NOT_SUPPORTED && code != ERROR_INVALID_FUNCTION) {
        SetLastError(code);
        return false;
    }

    FILE_DISPOSITION_INFO info = { TRUE };
    return SetFileInformationByHandle(handle, FileDispositionInfo, &info, sizeof info) != FALSE;
}

static bool is_missing(DWORD code) {
    // ERROR_DELETE_PENDING: deleted already, by a handle still to be closed.
    return code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND || code == ERROR_DELETE_PENDING;
}

static bool fs_remove(const char *name, bool directory, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    HANDLE handle = fs_open(wide, DELETE | FILE_READ_ATTRIBUTES, SHARE_ALL, false);
    free(wide);
    FILE_ATTRIBUTE_TAG_INFO info;
    if (handle == INVALID_HANDLE_VALUE || !GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &info, sizeof info)) {
        file_failed(error);
        if (handle != INVALID_HANDLE_VALUE) {
            CloseHandle(handle);
        }
        return false;
    }

    bool is_directory = (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY)
                        && !((info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) && is_link_tag(info.ReparseTag));
    bool removed = false;
    if (is_directory != directory) {
        error->kind = directory ? FILE_ERROR_NOT_DIRECTORY : FILE_ERROR_IS_DIRECTORY;
        error->code = ERROR_DIRECTORY;
    } else {
        removed = delete_by_handle(handle);
        if (!removed) {
            file_failed(error);
        }
    }

    CloseHandle(handle);
    return removed;
}

static wchar_t *path_inside(const wchar_t *directory, const wchar_t *name, size_t units) {
    size_t length = wcslen(directory);
    wchar_t *path = malloc((length + units + 2) * sizeof(wchar_t));
    if (path == NULL) {
        sable_trap("out of memory");
    }

    memcpy(path, directory, length * sizeof(wchar_t));
    if (length > 0 && directory[length - 1] != L'\\') {
        path[length++] = L'\\';
    }

    memcpy(path + length, name, units * sizeof(wchar_t));
    path[length + units] = L'\0';
    return path;
}

// NtCreateFile, which opens by a name in a directory that is open, as no
// function of kernel32.dll does, and what it takes (winternl.h's).
typedef struct NtText {
    USHORT bytes, room;
    wchar_t *text;
} NtText;

typedef struct NtObject {
    ULONG size;
    HANDLE directory;
    NtText *name;
    ULONG flags;
    void *security, *quality;
} NtObject;

typedef struct NtDone {
    union {
        LONG status;
        void *pointer;
    };
    ULONG_PTR information;
} NtDone;

typedef LONG(NTAPI *NtCreateFileCall)(HANDLE *, ACCESS_MASK, NtObject *, NtDone *, LARGE_INTEGER *, ULONG, ULONG, ULONG, ULONG, void *, ULONG);
typedef ULONG(NTAPI *NtErrorCall)(LONG);

// A directory gone into: its handle, and how much of 'names' there was as it
// was: what comes after are those of the directories in it still to be.
typedef struct TreeLevel {
    HANDLE handle;
    size_t names;
} TreeLevel;

// A tree as it is removed. What grows with its depth is here, and not on the
// stack, which is as small as its thread was given: a handle for each level,
// as a directory is held open while what is in it is removed, and the names.
typedef struct TreeWalk {
    NtCreateFileCall create;
    NtErrorCall error_of;
    TreeLevel *levels;
    size_t level_count, level_room;
    // Each name's units, and how many they are.
    wchar_t *names;
    size_t name_units, name_room;
    char *entries; // one directory's at a time
    int retries;
} TreeWalk;

enum { TREE_ENTRIES = 65536 };

static void *tree_room(void *items, size_t count, size_t *room, size_t size) {
    if (items != NULL && count <= *room) {
        return items;
    }

    *room = count < 64 ? 64 : count * 2;
    void *grown = realloc(items, *room * size);
    if (grown == NULL) {
        sable_trap("out of memory");
    }

    return grown;
}

static void tree_name_push(TreeWalk *walk, const wchar_t *name, size_t units) {
    walk->names = tree_room(walk->names, walk->name_units + units + 1, &walk->name_room, sizeof(wchar_t));
    memcpy(walk->names + walk->name_units, name, units * sizeof(wchar_t));
    walk->name_units += units;
    // A name has 255 units at most; one of a system that has longer fits too.
    walk->names[walk->name_units++] = (wchar_t)units;
}

// What the name is of in the directory, or, without one, what is at the path,
// itself where it is a link: as fs_open does.
static HANDLE tree_open_as(const TreeWalk *walk, HANDLE parent, const wchar_t *name, size_t units, DWORD access, DWORD share) {
    if (parent == NULL) {
        return fs_open(name, access, share, false);
    }

    NtText text = { (USHORT)(units * sizeof(wchar_t)), (USHORT)(units * sizeof(wchar_t)), (wchar_t *)name };
    NtObject object = { sizeof object, parent, &text, 0x40 /* whatever its case */, NULL, NULL };
    NtDone done;
    HANDLE handle;
    LONG status = walk->create(&handle, access | SYNCHRONIZE, &object, &done, NULL, 0, share, 1 /* FILE_OPEN */,
                               0x20 /* synchronous */ | 0x4000 /* for backup */ | 0x200000 /* the link itself */, NULL, 0);
    if (status >= 0) {
        return handle;
    }

    // STATUS_DELETE_PENDING, which is told as access denied.
    SetLastError(status == (LONG)0xC0000056 ? ERROR_DELETE_PENDING : walk->error_of(status));
    return INVALID_HANDLE_VALUE;
}

// The same, opened to be deleted, and whether it is a directory to go into:
// any reparse point is deleted itself. INVALID_HANDLE_VALUE with an error
// where it cannot be, and with the error's kind 0 where there is none.
static HANDLE tree_open(const TreeWalk *walk, HANDLE parent, const wchar_t *name, size_t units, bool *directory, FileError *error) {
    *error = (FileError){ 0 };
    HANDLE handle = tree_open_as(walk, parent, name, units, DELETE | FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE);
    DWORD code = handle == INVALID_HANDLE_VALUE ? GetLastError() : 0;
    if (code != 0 && !is_missing(code)) {
        // A file others have open and share to be deleted, or that may be
        // deleted but not read.
        handle = tree_open_as(walk, parent, name, units, DELETE | FILE_READ_ATTRIBUTES, SHARE_ALL);
        code = handle == INVALID_HANDLE_VALUE && is_missing(GetLastError()) ? GetLastError() : code;
    }

    if (handle == INVALID_HANDLE_VALUE) {
        if (parent == NULL || !is_missing(code)) {
            SetLastError(code);
            file_failed(error);
        }

        return handle;
    }

    FILE_ATTRIBUTE_TAG_INFO info;
    bool known = GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &info, sizeof info) != FALSE;
    *directory = known && (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) && !(info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT);
    // (A directory that could not be opened to be read is not gone into.)
    if (!known || (*directory && code != 0)) {
        SetLastError(known ? code : GetLastError());
        file_failed(error);
        CloseHandle(handle);
        return INVALID_HANDLE_VALUE;
    }

    return handle;
}

// What the name is of in the directory removed, or, a directory, its name kept
// to be gone into.
static bool tree_remove_entry(TreeWalk *walk, HANDLE parent, const wchar_t *name, size_t units, FileError *error) {
    bool directory;
    HANDLE handle = tree_open(walk, parent, name, units, &directory, error);
    if (handle == INVALID_HANDLE_VALUE) {
        return error->kind == 0;
    }

    bool removed = true;
    if (directory) {
        tree_name_push(walk, name, units);
    } else {
        removed = delete_by_handle(handle);
        if (!removed) {
            file_failed(error);
        }
    }

    CloseHandle(handle);
    return removed;
}

// All in the directory removed but the directories, whose names are kept.
static bool tree_list(TreeWalk *walk, HANDLE handle, FileError *error) {
    for (bool restart = true;; restart = false) {
        if (!GetFileInformationByHandleEx(handle, restart ? FileFullDirectoryRestartInfo : FileFullDirectoryInfo, walk->entries, TREE_ENTRIES)) {
            DWORD code = GetLastError();
            if (code == ERROR_NO_MORE_FILES || code == ERROR_FILE_NOT_FOUND) {
                return true;
            }

            file_failed(error);
            return false;
        }

        for (char *at = walk->entries;;) {
            FILE_FULL_DIR_INFO *entry = (FILE_FULL_DIR_INFO *)at;
            size_t units = entry->FileNameLength / sizeof(wchar_t);
            bool dots = (units == 1 && entry->FileName[0] == L'.') || (units == 2 && entry->FileName[0] == L'.' && entry->FileName[1] == L'.');
            if (!dots) {
                if ((entry->FileAttributes & FILE_ATTRIBUTE_DIRECTORY) && !(entry->FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
                    tree_name_push(walk, entry->FileName, units);
                } else if (!tree_remove_entry(walk, handle, entry->FileName, units, error)) {
                    return false;
                }
            }

            if (entry->NextEntryOffset == 0) {
                break;
            }

            at += entry->NextEntryOffset;
        }
    }
}

static bool tree_enter(TreeWalk *walk, HANDLE handle, FileError *error) {
    walk->levels = tree_room(walk->levels, walk->level_count + 1, &walk->level_room, sizeof *walk->levels);
    walk->levels[walk->level_count++] = (TreeLevel){ handle, walk->name_units };
    return tree_list(walk, handle, error);
}

// One thing done in the directory gone into last: the next in it gone into,
// or, with none left, itself removed.
static bool tree_step(TreeWalk *walk, FileError *error) {
    TreeLevel level = walk->levels[walk->level_count - 1];
    if (walk->name_units > level.names) {
        size_t units = walk->names[--walk->name_units];
        walk->name_units -= units;
        bool directory;
        HANDLE handle = tree_open(walk, level.handle, walk->names + walk->name_units, units, &directory, error);
        if (handle == INVALID_HANDLE_VALUE) {
            return error->kind == 0;
        }

        if (directory) {
            return tree_enter(walk, handle, error);
        }

        // Another thing by now.
        bool removed = delete_by_handle(handle);
        if (!removed) {
            file_failed(error);
        }

        CloseHandle(handle);
        return removed;
    }

    if (delete_by_handle(level.handle)) {
        CloseHandle(level.handle);
        walk->level_count--;
        return true;
    }

    // Written to as it was emptied: emptied again, though not for ever.
    if (GetLastError() == ERROR_DIR_NOT_EMPTY && walk->retries-- > 0) {
        return tree_list(walk, level.handle, error);
    }

    file_failed(error);
    return false;
}

// The directory the path names removed, and all in it. The path is a verbatim
// one (\\?\), taken as it is written.
static bool tree_remove(const wchar_t *path, FileError *error) {
    HMODULE library = GetModuleHandleW(L"ntdll.dll");
    TreeWalk walk = {
        .create = (NtCreateFileCall)(void *)GetProcAddress(library, "NtCreateFile"),
        .error_of = (NtErrorCall)(void *)GetProcAddress(library, "RtlNtStatusToDosError"),
        .retries = 256,
    };
    bool directory;
    HANDLE handle = tree_open(&walk, NULL, path, 0, &directory, error);
    if (handle == INVALID_HANDLE_VALUE) {
        return false;
    }

    if (!directory) {
        CloseHandle(handle);
        error->kind = FILE_ERROR_NOT_DIRECTORY;
        error->code = ERROR_DIRECTORY;
        return false;
    }

    walk.entries = malloc(TREE_ENTRIES);
    if (walk.entries == NULL) {
        sable_trap("out of memory");
    }

    bool removed = tree_enter(&walk, handle, error);
    while (removed && walk.level_count > 0) {
        removed = tree_step(&walk, error);
    }

    while (walk.level_count > 0) {
        CloseHandle(walk.levels[--walk.level_count].handle);
    }

    free(walk.entries);
    free(walk.levels);
    free(walk.names);
    return removed;
}

static DWORD opened_name_text(const void *handle, wchar_t *text, DWORD size) {
    return GetFinalPathNameByHandleW((HANDLE)handle, text, size, FILE_NAME_OPENED);
}

static bool fs_remove_tree(const char *name, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    size_t length = wcslen(wide);
    bool verbatim = length >= 4 && wcsncmp(wide, L"\\\\?\\", 4) == 0;
    while (length > 0 && (wide[length - 1] == L'\\' || (wide[length - 1] == L'/' && !verbatim))) {
        wide[--length] = L'\0';
    }

    // Nothing, a drive, '.' and '..' are refused, and what the system would
    // read as one of them: it drops the dots and spaces a name ends with.
    wchar_t last = length == 0 ? L'\0' : wide[length - 1];
    if (length == 0 || last == L':' || (!verbatim && (last == L'.' || last == L' ')) || (verbatim && last == L'.')) {
        free(wide);
        error->kind = FILE_ERROR_INVALID;
        error->code = ERROR_INVALID_PARAMETER;
        return false;
    }

    // The path as the system has it: every link above it resolved, and
    // taken as written from now on.
    HANDLE handle = fs_open(wide, FILE_READ_ATTRIBUTES, SHARE_ALL, false);
    free(wide);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
        return false;
    }

    wchar_t *path = text_of(opened_name_text, handle, 0);
    if (path == NULL) {
        file_failed(error);
        CloseHandle(handle);
        return false;
    }

    CloseHandle(handle);
    length = wcslen(path);
    bool removed = false;
    if (length < 8 || path[length - 1] == L'\\') {
        // A volume's root: the only path that ends so.
        error->kind = FILE_ERROR_INVALID;
        error->code = ERROR_INVALID_PARAMETER;
    } else {
        removed = tree_remove(path, error);
    }

    free(path);
    return removed;
}

// ---- Renaming, links and copying -----------------------------------------------

// In place of what is at the target even where it is open somewhere, as POSIX
// has it: whoever has it open keeps it. From Windows 10 on, on NTFS; elsewhere
// it fails, and nothing is done.
static bool rename_over(const wchar_t *source, const wchar_t *target) {
    HANDLE handle = CreateFileW(source, DELETE | SYNCHRONIZE, SHARE_ALL, NULL, OPEN_EXISTING,
                                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (handle == INVALID_HANDLE_VALUE) {
        return false;
    }

    size_t bytes = wcslen(target) * sizeof(wchar_t);
    size_t size = sizeof(FILE_RENAME_INFO) + bytes;
    FILE_RENAME_INFO *info = calloc(1, size);
    if (info == NULL) {
        sable_trap("out of memory");
    }

    // FILE_RENAME_FLAG_REPLACE_IF_EXISTS and FILE_RENAME_FLAG_POSIX_SEMANTICS,
    // where the older structure has only whether to replace.
    DWORD flags = 0x1 | 0x2;
    memcpy(info, &flags, sizeof flags);
    info->FileNameLength = (DWORD)bytes;
    memcpy(info->FileName, target, bytes);
    bool renamed = SetFileInformationByHandle(handle, (FILE_INFO_BY_HANDLE_CLASS)22 /* FileRenameInfoEx */, info, (DWORD)size) != FALSE;
    free(info);
    CloseHandle(handle);
    return renamed;
}

// FILE_KIND_DIRECTORY where a directory is at the path, FILE_KIND_FILE where
// anything else is, a link (to a directory too) as much as a file; -1 where
// nothing is found.
static int replaced_kind(const wchar_t *path) {
    HANDLE handle = fs_open(path, FILE_READ_ATTRIBUTES, SHARE_ALL, false);
    if (handle == INVALID_HANDLE_VALUE) {
        return -1;
    }

    FILE_ATTRIBUTE_TAG_INFO info;
    bool known = GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &info, sizeof info) != FALSE;
    CloseHandle(handle);
    if (!known) {
        return -1;
    }

    bool link = (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) && is_link_tag(info.ReparseTag);
    return (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) && !link ? FILE_KIND_DIRECTORY : FILE_KIND_FILE;
}

// The whole name of what is at the path, a link itself and not what it leads
// to unless 'follow', as the file system has it: two of them are compared as
// they are, case and all. NULL where it cannot be opened.
static wchar_t *settled_name(const wchar_t *path, bool follow) {
    HANDLE handle = fs_open(path, FILE_READ_ATTRIBUTES, SHARE_ALL, follow);
    if (handle == INVALID_HANDLE_VALUE) {
        return NULL;
    }

    DWORD size = GetFinalPathNameByHandleW(handle, NULL, 0, FILE_NAME_NORMALIZED);
    wchar_t *name = size == 0 ? NULL : calloc((size_t)size + 1, sizeof(wchar_t));
    DWORD length = name == NULL ? 0 : GetFinalPathNameByHandleW(handle, name, size + 1, FILE_NAME_NORMALIZED);
    CloseHandle(handle);
    if (length == 0 || length > size) {
        free(name);
        return NULL;
    }

    return name;
}

// Whether the new name would be within what is renamed, at any depth: where
// it is to be, which need not be told by its text alone, is in it or is it.
static bool renamed_into_itself(const wchar_t *source, const wchar_t *target) {
    wchar_t *parent = _wcsdup(target);
    if (parent == NULL) {
        sable_trap("out of memory");
    }

    size_t length = wcslen(parent);
    while (length > 0 && (parent[length - 1] == L'\\' || parent[length - 1] == L'/')) {
        length--;
    }

    while (length > 0 && parent[length - 1] != L'\\' && parent[length - 1] != L'/') {
        length--;
    }

    parent[length] = L'\0';
    wchar_t *above = settled_name(length == 0 ? L"." : parent, true);
    wchar_t *whole = settled_name(source, false);
    bool inside = false;
    if (above != NULL && whole != NULL) {
        length = wcslen(whole);
        inside = wcsncmp(above, whole, length) == 0 && (above[length] == L'\0' || above[length] == L'\\');
    }

    free(whole);
    free(above);
    free(parent);
    return inside;
}

static bool fs_rename(const char *from, const char *to, bool replace, FileError *error) {
    wchar_t *source = to_wide_path(from);
    wchar_t *target = to_wide_path(to);
    // The system puts a directory in a file's place, which POSIX refuses, and
    // says no more of the opposite than that access is denied.
    int there = replace ? replaced_kind(target) : -1;
    int moved = there < 0 ? -1 : replaced_kind(source);
    if (moved >= 0 && moved != there) {
        error->kind = there == FILE_KIND_DIRECTORY ? FILE_ERROR_IS_DIRECTORY : FILE_ERROR_NOT_DIRECTORY;
        error->code = ERROR_DIRECTORY;
        if (moved == FILE_KIND_DIRECTORY && renamed_into_itself(source, target)) {
            error->kind = FILE_ERROR_INVALID;
            error->code = ERROR_INVALID_PARAMETER;
        }

        free(source);
        free(target);
        return false;
    }

    bool renamed = (replace && rename_over(source, target)) || MoveFileExW(source, target, replace ? MOVEFILE_REPLACE_EXISTING : 0) != FALSE;
    if (!renamed) {
        file_failed(error);
        // Of a directory to be within itself it says that it is in use, or
        // that access is denied, but for a name right in it.
        if ((error->code == ERROR_ACCESS_DENIED || error->code == ERROR_SHARING_VIOLATION) && renamed_into_itself(source, target)) {
            error->kind = FILE_ERROR_INVALID;
            error->code = ERROR_INVALID_PARAMETER;
        }
    }

    free(source);
    free(target);
    return renamed;
}

// What FSCTL_GET_REPARSE_POINT gives of a symbolic link or a junction.
typedef struct LinkData {
    ULONG tag;
    USHORT length, reserved;
    USHORT substitute_offset, substitute_length, print_offset, print_length;
    union {
        struct {
            ULONG flags;
            wchar_t names[1];
        } symbolic;
        wchar_t junction[1];
    } of;
} LinkData;

typedef union LinkRoom {
    LinkData link;
    char space[MAXIMUM_REPARSE_DATA_BUFFER_SIZE];
} LinkRoom;

// What the link at the path itself says, how many bytes of it, and whether
// it is one to a directory.
static bool link_data(const wchar_t *name, LinkRoom *data, DWORD *got, bool *directory, FileError *error) {
    HANDLE handle = fs_open(name, FILE_READ_ATTRIBUTES, SHARE_ALL, false);
    if (handle == INVALID_HANDLE_VALUE) {
        file_failed(error);
        return false;
    }

    FILE_ATTRIBUTE_TAG_INFO info;
    bool read = DeviceIoControl(handle, FSCTL_GET_REPARSE_POINT, NULL, 0, data, sizeof *data, got, NULL)
                && GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &info, sizeof info);
    if (!read) {
        file_failed(error);
        // Not a link, as POSIX says EINVAL.
        if (error->code == ERROR_NOT_A_REPARSE_POINT) {
            error->kind = FILE_ERROR_INVALID;
        }
    }

    CloseHandle(handle);
    *directory = read && (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY);
    return read;
}

// A junction is an empty directory that is told what it says: which needs
// no privilege, as a symbolic link does.
static bool junction_make(const wchar_t *name, LinkRoom *data, DWORD size, FileError *error) {
    if (!CreateDirectoryW(name, NULL)) {
        file_failed(error);
        return false;
    }

    HANDLE handle = fs_open(name, GENERIC_WRITE, SHARE_ALL, false);
    DWORD ignored;
    bool made = handle != INVALID_HANDLE_VALUE && DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, data, size, NULL, 0, &ignored, NULL);
    if (!made) {
        file_failed(error);
    }

    if (handle != INVALID_HANDLE_VALUE) {
        CloseHandle(handle);
    }

    if (!made) {
        RemoveDirectoryW(name);
    }

    return made;
}

static char *fs_read_link(const char *name, FileError *error);
static bool fs_link(const char *target, const char *name, int kind, FileError *error);

static bool link_copy(const char *from, const char *name, FileError *error) {
    LinkRoom data;
    DWORD size = 0;
    bool directory = false;
    wchar_t *wide = to_wide_path(from);
    bool made = link_data(wide, &data, &size, &directory, error);
    free(wide);
    if (made && data.link.tag == IO_REPARSE_TAG_MOUNT_POINT) {
        wchar_t *link = to_wide_path(name);
        made = junction_make(link, &data, size, error);
        free(link);
    } else if (made) {
        char *said = fs_read_link(from, error);
        made = said != NULL && fs_link(said, name, directory ? FILE_LINK_DIRECTORY : FILE_LINK_FILE, error);
        free(said);
    }

    return made;
}

static bool fs_link(const char *target, const char *name, int kind, FileError *error) {
    if (kind == FILE_LINK_COPY) {
        return link_copy(target, name, error);
    }

    wchar_t *to = kind == FILE_LINK_HARD ? to_wide_path(target) : to_wide(target);
    wchar_t *link = to_wide_path(name);
    bool linked;
    if (kind == FILE_LINK_HARD) {
        linked = CreateHardLinkW(link, to, NULL) != FALSE;
    } else {
        // '/' is no separator in what a link says.
        for (wchar_t *at = to; *at != L'\0'; at++) {
            if (*at == L'/') {
                *at = L'\\';
            }
        }

        DWORD flags = (kind == FILE_LINK_DIRECTORY ? SYMBOLIC_LINK_FLAG_DIRECTORY : 0) | 0x2 /* unprivileged, in developer mode */;
        linked = CreateSymbolicLinkW(link, to, flags) != FALSE;
    }

    if (!linked) {
        file_failed(error);
    }

    free(to);
    free(link);
    return linked;
}

static char *fs_read_link(const char *name, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    LinkRoom data;
    DWORD got = 0;
    bool directory;
    bool read = link_data(wide, &data, &got, &directory, error);
    free(wide);
    if (!read) {
        return NULL;
    }

    const wchar_t *names;
    if (data.link.tag == IO_REPARSE_TAG_SYMLINK) {
        names = data.link.of.symbolic.names;
    } else if (data.link.tag == IO_REPARSE_TAG_MOUNT_POINT) {
        names = data.link.of.junction;
    } else {
        error->kind = FILE_ERROR_INVALID;
        error->code = ERROR_NOT_A_REPARSE_POINT;
        return NULL;
    }

    // As it is shown, or, with no such name, as the system keeps it.
    USHORT offset = data.link.print_length > 0 ? data.link.print_offset : data.link.substitute_offset;
    USHORT length = data.link.print_length > 0 ? data.link.print_length : data.link.substitute_length;
    size_t units = length / sizeof(wchar_t);
    wchar_t *target = malloc((units + 1) * sizeof(wchar_t));
    if (target == NULL) {
        sable_trap("out of memory");
    }

    memcpy(target, (const char *)names + offset, units * sizeof(wchar_t));
    target[units] = L'\0';
    // The system keeps an absolute target as its own '\??\C:\x', which is no
    // path to open or to show: 'C:\x', '\\server\share' and, of a volume with
    // no letter, '\\?\Volume{…}\'.
    wchar_t *shown = target;
    if (data.link.print_length == 0 && wcsncmp(target, L"\\??\\", 4) == 0) {
        if (_wcsnicmp(target + 4, L"UNC\\", 4) == 0) {
            shown = target + 6;
            shown[0] = L'\\';
        } else if (_wcsnicmp(target + 4, L"Volume{", 7) == 0) {
            shown[1] = L'\\';
        } else {
            shown = target + 4;
        }
    }

    char *result = from_wide(shown);
    free(target);
    return result;
}

// The whole file copied by the system, its attributes with it.
static bool file_copy(const char *from, const char *to, bool replace, FileError *error) {
    wchar_t *source = to_wide_path(from);
    wchar_t *target = to_wide_path(to);
    DWORD attributes = GetFileAttributesW(source);
    bool copied = false;
    if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY)) {
        error->kind = FILE_ERROR_IS_DIRECTORY;
        error->code = ERROR_DIRECTORY;
    } else {
        copied = CopyFileExW(source, target, NULL, NULL, NULL, replace ? 0 : COPY_FILE_FAIL_IF_EXISTS) != FALSE;
        if (!copied) {
            file_failed(error);
            // A file copied to itself is one it has open.
            HANDLE a = fs_open(source, FILE_READ_ATTRIBUTES, SHARE_ALL, true);
            HANDLE b = fs_open(target, FILE_READ_ATTRIBUTES, SHARE_ALL, true);
            FileMetadata one, other;
            FileError ignored;
            if (replace && a != INVALID_HANDLE_VALUE && b != INVALID_HANDLE_VALUE && handle_metadata(a, &one, &ignored)
                && handle_metadata(b, &other, &ignored) && one.device == other.device && one.inode == other.inode
                && one.inode_rest == other.inode_rest) {
                error->kind = FILE_ERROR_INVALID;
            }
            if (a != INVALID_HANDLE_VALUE) {
                CloseHandle(a);
            }
            if (b != INVALID_HANDLE_VALUE) {
                CloseHandle(b);
            }
        }
    }

    free(source);
    free(target);
    return copied;
}

// ---- Drives --------------------------------------------------------------------

static bool fs_space(const char *name, DriveSpace *space, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    // The root is some of the whole path, which a relative one says nothing
    // of: a volume may be mounted in a folder. (And a '\\' at its end.)
    size_t room = (size_t)GetFullPathNameW(wide, 0, NULL, NULL) + wcslen(wide) + 8;
    wchar_t *root = malloc(room * sizeof(wchar_t));
    if (root == NULL) {
        sable_trap("out of memory");
    }

    ULARGE_INTEGER available, total, free_bytes;
    // The volume of a path is found by its text alone: what is not there is
    // an error, as it is on POSIX.
    bool found = GetFileAttributesW(wide) != INVALID_FILE_ATTRIBUTES && GetVolumePathNameW(wide, root, (DWORD)room) && GetDiskFreeSpaceExW(root, &available, &total, &free_bytes);
    free(wide);
    if (!found) {
        file_failed(error);
        free(root);
        return false;
    }

    space->total = (int64_t)total.QuadPart;
    space->free = (int64_t)free_bytes.QuadPart;
    space->available = (int64_t)available.QuadPart;
    switch (GetDriveTypeW(root)) {
        case 2: space->kind = DRIVE_KIND_REMOVABLE; break; // DRIVE_REMOVABLE
        case 3: space->kind = DRIVE_KIND_FIXED; break; // DRIVE_FIXED
        case 4: space->kind = DRIVE_KIND_NETWORK; break; // DRIVE_REMOTE
        case 5: space->kind = DRIVE_KIND_OPTICAL; break; // DRIVE_CDROM
        case 6: space->kind = DRIVE_KIND_RAM; break; // DRIVE_RAMDISK
        default: space->kind = DRIVE_KIND_UNKNOWN; break;
    }

    wchar_t format[MAX_PATH + 1];
    if (!GetVolumeInformationW(root, NULL, 0, NULL, NULL, NULL, format, MAX_PATH + 1)) {
        format[0] = L'\0';
    }

    // The root as it was asked for, not as the system takes a long path.
    const wchar_t *shown = root;
    if (wcsncmp(root, L"\\\\?\\UNC\\", 8) == 0) {
        shown = root + 6;
        root[6] = L'\\';
    } else if (wcsncmp(root, L"\\\\?\\", 4) == 0 && root[4] != L'\0' && root[5] == L':') {
        shown = root + 4;
    }

    space->root = from_wide(shown);
    space->format = from_wide(format);
    free(root);
    return true;
}

static DWORD drives_text(const void *of, wchar_t *text, DWORD size) {
    (void)of;
    return GetLogicalDriveStringsW(size, text);
}

static char *fs_drives(size_t *length, FileError *error) {
    wchar_t *drives = text_of(drives_text, NULL, 0);
    if (drives == NULL) {
        file_failed(error);
        return NULL;
    }

    // "C:\", NUL, "D:\", NUL, NUL: each made UTF-8, its NUL kept.
    char *roots = NULL;
    *length = 0;
    for (wchar_t *drive = drives; *drive != L'\0'; drive += wcslen(drive) + 1) {
        char *root = from_wide(drive);
        size_t size = strlen(root) + 1;
        roots = realloc(roots, *length + size);
        if (roots == NULL) {
            sable_trap("out of memory");
        }

        memcpy(roots + *length, root, size);
        *length += size;
        free(root);
    }

    free(drives);
    if (roots == NULL) {
        roots = malloc(1);
        if (roots == NULL) {
            sable_trap("out of memory");
        }
    }

    return roots;
}

// ---- Directories, an entry at a time --------------------------------------------

typedef struct DirectoryReader {
    HANDLE find;
    WIN32_FIND_DATAW entry;
    bool first; // 'entry' is still to be given
    char name[MAX_PATH * 3]; // the last one's, no unit of which is more than three bytes
} DirectoryReader;

static bool change_directory(const char *name, FileError *error) {
    wchar_t *wide = to_wide(name);
    // (The system calls an empty one a name that can never be.)
    SetLastError(ERROR_PATH_NOT_FOUND);
    bool changed = *wide != L'\0' && SetCurrentDirectoryW(wide) != FALSE;
    if (!changed) {
        file_failed(error);
    }

    free(wide);
    return changed;
}

static void *directory_open(const char *name, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    DWORD attributes = GetFileAttributesW(wide);
    if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY)) {
        file_failed(error);
        if (attributes != INVALID_FILE_ATTRIBUTES) {
            error->kind = FILE_ERROR_NOT_DIRECTORY;
            error->code = ERROR_DIRECTORY;
        }
        free(wide);
        return NULL;
    }

    wchar_t *pattern = path_inside(wide, L"*", 1);
    free(wide);
    DirectoryReader *reader = malloc(sizeof *reader);
    if (reader == NULL) {
        sable_trap("out of memory");
    }

    reader->first = true;
    reader->find = FindFirstFileExW(pattern, FindExInfoBasic, &reader->entry, FindExSearchNameMatch, NULL, FIND_FIRST_EX_LARGE_FETCH);
    free(pattern);
    if (reader->find == INVALID_HANDLE_VALUE) {
        // An empty root has not even '.' and '..'.
        if (GetLastError() != ERROR_FILE_NOT_FOUND) {
            file_failed(error);
            free(reader);
            return NULL;
        }
        reader->first = false;
    }

    return reader;
}

static const char *directory_next(void *directory, int *kind, FileError *error) {
    DirectoryReader *reader = directory;
    for (;;) {
        if (reader->find == INVALID_HANDLE_VALUE) {
            return NULL;
        }

        if (!reader->first && !FindNextFileW(reader->find, &reader->entry)) {
            if (GetLastError() != ERROR_NO_MORE_FILES) {
                file_failed(error);
            }
            return NULL;
        }

        reader->first = false;
        const WIN32_FIND_DATAW *entry = &reader->entry;
        if (wcscmp(entry->cFileName, L".") == 0 || wcscmp(entry->cFileName, L"..") == 0) {
            continue;
        }

        bool link = (entry->dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) && is_link_tag(entry->dwReserved0);
        bool socket = (entry->dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) && is_socket_tag(entry->dwReserved0);
        *kind = link ? FILE_KIND_LINK : socket ? FILE_KIND_SOCKET : entry->dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY ? FILE_KIND_DIRECTORY : FILE_KIND_FILE;
        wide_to_wtf8((const uint16_t *)entry->cFileName, reader->name);
        return reader->name;
    }
}

static void directory_close(void *directory) {
    DirectoryReader *reader = directory;
    if (reader->find != INVALID_HANDLE_VALUE) {
        FindClose(reader->find);
    }

    free(reader);
}

// ---- Watching ----------------------------------------------------------------
//
// ReadDirectoryChangesW, overlapped, a directory's handle: the thread pool
// hears each time it completes, reports what it says, and asks again. A
// file is watched by the directory it is in, the rest of which is ignored.

typedef struct WatchState {
    void *watch;
    HANDLE directory;
    TP_IO *io;
    OVERLAPPED overlapped;
    wchar_t *path;  // the directory's, verbatim, as one in it may be too long
    // The one file in it watched, by its long name and its short one (8.3):
    // a change is told by the name it was made through. NULL for all.
    wchar_t *only[2];
    bool recursive;
    char *renamed; // the old name of a rename, until its new one is read
    volatile LONG closing;
    HANDLE finished; // set once nothing is asked, nor will be
    _Alignas(DWORD) char changes[65536]; // the most a network's takes
} WatchState;

static bool watch_ask(WatchState *state) {
    memset(&state->overlapped, 0, sizeof state->overlapped);
    StartThreadpoolIo(state->io);
    if (ReadDirectoryChangesW(state->directory, state->changes, sizeof state->changes, state->recursive,
                              FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE | FILE_NOTIFY_CHANGE_SIZE,
                              NULL, &state->overlapped, NULL)) {
        return true;
    }

    DWORD code = GetLastError();
    CancelThreadpoolIo(state->io);
    SetLastError(code);
    return false;
}

// An old name with no new one after it: renamed out of what is watched.
static void watch_renamed_out(WatchState *state) {
    if (state->renamed != NULL) {
        watch_report(state->watch, WATCH_REMOVED, state->renamed, strlen(state->renamed));
        free(state->renamed);
        state->renamed = NULL;
    }
}

static void watch_change(WatchState *state, const FILE_NOTIFY_INFORMATION *change) {
    size_t units = change->FileNameLength / sizeof(wchar_t);
    bool all = state->only[0] == NULL;
    bool wanted = all;
    for (int i = 0; !wanted && i < 2; i++) {
        wanted = wcslen(state->only[i]) == units && _wcsnicmp(state->only[i], change->FileName, units) == 0;
    }

    if (!wanted) {
        return;
    }

    if (all && (change->Action == FILE_ACTION_RENAMED_OLD_NAME || change->Action == FILE_ACTION_RENAMED_NEW_NAME)) {
        wchar_t *wide = malloc((units + 1) * sizeof(wchar_t));
        if (wide == NULL) {
            sable_trap("out of memory");
        }

        memcpy(wide, change->FileName, units * sizeof(wchar_t));
        wide[units] = L'\0';
        char *name = from_wide(wide);
        free(wide);
        if (change->Action == FILE_ACTION_RENAMED_OLD_NAME) {
            watch_renamed_out(state);
            state->renamed = name;
        } else if (state->renamed != NULL) {
            watch_report_renamed(state->watch, state->renamed, name);
            free(state->renamed);
            state->renamed = NULL;
            free(name);
        } else {
            watch_report(state->watch, WATCH_CREATED, name, strlen(name));
            free(name);
        }
        return;
    }

    watch_renamed_out(state);
    int kind = change->Action == FILE_ACTION_ADDED || change->Action == FILE_ACTION_RENAMED_NEW_NAME     ? WATCH_CREATED
             : change->Action == FILE_ACTION_REMOVED || change->Action == FILE_ACTION_RENAMED_OLD_NAME ? WATCH_REMOVED
                                                                                                       : WATCH_MODIFIED;
    if (kind == WATCH_MODIFIED) {
        // A directory is written as what is in it changes: its own say so.
        wchar_t *whole = path_inside(state->path, change->FileName, units);
        DWORD attributes = GetFileAttributesW(whole);
        free(whole);
        if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY)) {
            return;
        }
    }

    if (!all) {
        watch_report(state->watch, kind, "", 0);
        return;
    }

    wchar_t *wide = malloc((units + 1) * sizeof(wchar_t));
    if (wide == NULL) {
        sable_trap("out of memory");
    }

    memcpy(wide, change->FileName, units * sizeof(wchar_t));
    wide[units] = L'\0';
    char *name = from_wide(wide);
    free(wide);
    watch_report(state->watch, kind, name, strlen(name));
    free(name);
}

static void CALLBACK watch_changed(PTP_CALLBACK_INSTANCE instance, PVOID context, PVOID overlapped, ULONG result, ULONG_PTR bytes, PTP_IO io) {
    (void)instance;
    (void)overlapped;
    (void)io;
    WatchState *state = context;
    if (InterlockedCompareExchange(&state->closing, 0, 0) != 0) {
        SetEvent(state->finished);
        return;
    }

    if (result != NO_ERROR && result != ERROR_NOTIFY_ENUM_DIR) {
        // The directory is gone.
        watch_report(state->watch, WATCH_REMOVED, "", 0);
        SetEvent(state->finished);
        return;
    }

    if (result == ERROR_NOTIFY_ENUM_DIR || bytes == 0) {
        // More changed than it could hold.
        watch_report(state->watch, WATCH_RESCAN, "", 0);
    } else {
        for (char *at = state->changes;;) {
            const FILE_NOTIFY_INFORMATION *change = (const FILE_NOTIFY_INFORMATION *)at;
            watch_change(state, change);
            if (change->NextEntryOffset == 0) {
                break;
            }
            at += change->NextEntryOffset;
        }

        // The system gives a rename's two names together.
        watch_renamed_out(state);
    }

    if (!watch_ask(state)) {
        watch_report(state->watch, WATCH_REMOVED, "", 0);
        SetEvent(state->finished);
    }
}

static void watch_state_free(WatchState *state) {
    if (state->io != NULL) {
        CloseThreadpoolIo(state->io);
    }

    if (state->finished != NULL) {
        CloseHandle(state->finished);
    }

    CloseHandle(state->directory);
    free(state->path);
    free(state->only[0]);
    free(state->only[1]);
    free(state->renamed);
    free(state);
}

static DWORD long_path_text(const void *path, wchar_t *text, DWORD size) {
    return GetLongPathNameW(path, text, size);
}

static DWORD short_path_text(const void *path, wchar_t *text, DWORD size) {
    return GetShortPathNameW(path, text, size);
}

// The last name of the path, in memory the caller frees, as the system has it
// by 'text'; as it is where the system does not say.
static wchar_t *watch_name(const wchar_t *path, DWORD (*text)(const void *, wchar_t *, DWORD)) {
    wchar_t *whole = text_of(text, path, 0);
    const wchar_t *last = wcsrchr(whole != NULL ? whole : path, L'\\');
    wchar_t *name = last == NULL ? NULL : _wcsdup(last + 1);
    free(whole);
    if (name == NULL) {
        sable_trap("out of memory");
    }

    return name;
}

static void *watch_open(void *watch, const char *name, bool recursive, FileError *error) {
    wchar_t *wide = to_wide_path(name);
    wchar_t *whole = text_of(full_path_text, wide, 0);
    if (whole == NULL) {
        file_failed(error);
        free(wide);
        return NULL;
    }

    free(wide);
    wchar_t *path = verbatim_path(whole);
    free(whole);
    DWORD attributes = GetFileAttributesW(path);
    if (attributes == INVALID_FILE_ATTRIBUTES) {
        file_failed(error);
        free(path);
        return NULL;
    }

    WatchState *state = calloc(1, sizeof *state);
    if (state == NULL) {
        sable_trap("out of memory");
    }

    state->watch = watch;
    state->path = path;
    state->recursive = recursive;
    if (!(attributes & FILE_ATTRIBUTE_DIRECTORY)) {
        wchar_t *last = wcsrchr(path, L'\\');
        if (last != NULL) {
            state->only[0] = watch_name(path, long_path_text);
            state->only[1] = watch_name(path, short_path_text);
            // A drive's root keeps its separator: path_inside adds no second.
            last[1] = L'\0';
        }
        state->recursive = false;
    }

    state->directory = CreateFileW(path, FILE_LIST_DIRECTORY, SHARE_ALL, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, NULL);
    if (state->directory == INVALID_HANDLE_VALUE) {
        file_failed(error);
        free(state->path);
        free(state->only[0]);
        free(state->only[1]);
        free(state);
        return NULL;
    }

    state->io = CreateThreadpoolIo(state->directory, watch_changed, state, NULL);
    state->finished = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (state->io == NULL || state->finished == NULL || !watch_ask(state)) {
        file_failed(error);
        watch_state_free(state);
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
    InterlockedExchange(&state->closing, 1);
    // One being told of as this began may ask again after the first cancel.
    do {
        CancelIoEx(state->directory, NULL);
    } while (WaitForSingleObject(state->finished, 10) == WAIT_TIMEOUT);
    WaitForThreadpoolIoCallbacks(state->io, FALSE);
    watch_state_free(state);
}
