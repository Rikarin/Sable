// The Sable runtime's pipes, named pipes, shared memory, serial ports, ping
// and network statistics for Windows: what platform.h says, under "Pipes,
// local streams, shared memory and serial ports" and "Ping, raw sockets,
// changes and statistics". Part of platform_win32.c, after
// platform_process_win32.c, whose pipes (WinPipe) these are.

// Only what windows.h (lean) and iphlpapi.h bring, and icmpapi.h: aclapi.h
// and sddl.h would bring rpcndr.h, whose macros (small, hyper) are words the
// runtime's other parts use, the runtime being one translation unit.
#include <icmpapi.h>
#undef small
#undef hyper

static int ipc_error_kind(DWORD code) {
    switch (code) {
        case ERROR_FILE_NOT_FOUND: case ERROR_PATH_NOT_FOUND: case ERROR_BAD_NETPATH: case ERROR_NONE_MAPPED: return NET_ERROR_NOT_FOUND;
        case ERROR_ACCESS_DENIED: case ERROR_SHARING_VIOLATION: case ERROR_PRIVILEGE_NOT_HELD: return NET_ERROR_PERMISSION;
        case ERROR_ALREADY_EXISTS: case ERROR_FILE_EXISTS: return NET_ERROR_EXISTS;
        case ERROR_INVALID_PARAMETER: case ERROR_INVALID_NAME: case ERROR_BAD_PATHNAME: case ERROR_FILENAME_EXCED_RANGE: return NET_ERROR_INVALID;
        case ERROR_BROKEN_PIPE: case ERROR_NO_DATA: case ERROR_PIPE_NOT_CONNECTED: case ERROR_HANDLE_EOF: return NET_ERROR_DISCONNECTED;
        // A serial port's adapter pulled out.
        case ERROR_DEVICE_NOT_CONNECTED: case ERROR_DEVICE_REMOVED: case ERROR_NO_SUCH_DEVICE: return NET_ERROR_DISCONNECTED;
        case ERROR_NOT_SUPPORTED: case ERROR_CALL_NOT_IMPLEMENTED: return NET_ERROR_UNSUPPORTED;
        case ERROR_NOT_ENOUGH_MEMORY: case ERROR_OUTOFMEMORY: case ERROR_NO_SYSTEM_RESOURCES: return NET_ERROR_TRY_LATER;
        default: return NET_ERROR_OTHER;
    }
}

static int ipc_fail_with(DWORD code) {
    net_last_failure.code = (int64_t)code;
    net_last_failure.kind = ipc_error_kind(code);
    return IO_FAILED;
}

static int ipc_fail(void) {
    return ipc_fail_with(GetLastError());
}

// The prefix and the name, as Windows takes it: in memory the caller frees.
static wchar_t *ipc_wide_name(const wchar_t *prefix, const char *name) {
    wchar_t *wide = to_wide(name);
    size_t before = wcslen(prefix), length = wcslen(wide);
    wchar_t *whole = malloc((before + length + 1) * sizeof(wchar_t));
    if (whole == NULL) {
        sable_trap("out of memory");
    }

    memcpy(whole, prefix, before * sizeof(wchar_t));
    memcpy(whole + before, wide, (length + 1) * sizeof(wchar_t));
    free(wide);
    return whole;
}

// ---- Pipes -----------------------------------------------------------------

// A pipe is a named pipe with a name of its own, as a child's stream is
// (open_pipe): an end this program reads or writes is overlapped, and a
// child's is not. Two ends for children are an anonymous pipe.
static bool os_pipe(int children, intptr_t ends[2]) {
    if (children == 3) {
        HANDLE reader, writer;
        if (!CreatePipe(&reader, &writer, NULL, 0)) {
            ipc_fail();
            return false;
        }

        ends[0] = (intptr_t)reader;
        ends[1] = (intptr_t)writer;
        return true;
    }

    static LONG count;
    unsigned char random[8];
    if (!random_bytes(random, sizeof random)) {
        memset(random, 0, sizeof random);
    }

    unsigned long long part;
    memcpy(&part, random, sizeof part);
    wchar_t name[96];
    swprintf(name, sizeof name / sizeof *name, L"\\\\.\\pipe\\sable-os-%lu-%ld-%016llx", GetCurrentProcessId(), InterlockedIncrement(&count), part);
    bool own_reader = (children & 1) == 0, own_writer = (children & 2) == 0;
    HANDLE reader = CreateNamedPipeW(name, PIPE_ACCESS_INBOUND | FILE_FLAG_FIRST_PIPE_INSTANCE | (own_reader ? FILE_FLAG_OVERLAPPED : 0),
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, WIN_PIPE_BUFFER, WIN_PIPE_BUFFER, 0, NULL);
    if (reader == INVALID_HANDLE_VALUE) {
        ipc_fail();
        return false;
    }

    HANDLE writer = CreateFileW(name, GENERIC_WRITE | FILE_READ_ATTRIBUTES, 0, NULL, OPEN_EXISTING, own_writer ? FILE_FLAG_OVERLAPPED : FILE_ATTRIBUTE_NORMAL, NULL);
    if (writer == INVALID_HANDLE_VALUE) {
        ipc_fail();
        CloseHandle(reader);
        return false;
    }

    ends[0] = own_reader ? (intptr_t)pipe_make(reader, true) : (intptr_t)reader;
    ends[1] = own_writer ? (intptr_t)pipe_make(writer, false) : (intptr_t)writer;
    return true;
}

static void handle_close(PlatformHandle handle) {
    if (handle != 0 && handle != -1) {
        CloseHandle((HANDLE)handle);
    }
}

// Windows has no FIFOs: its named pipes are LocalListener's.
static bool fifo_make(const char *path, int permissions) {
    (void)path;
    (void)permissions;
    socket_fail_as(NET_ERROR_UNSUPPORTED);
    return false;
}

static PlatformPipe fifo_open(const char *path, bool writes) {
    (void)path;
    (void)writes;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

typedef BOOL(WINAPI *UserProfileDirectoryCall)(HANDLE, LPWSTR, LPDWORD);

// A directory of this program's in the user's own (AppData\Local\Sable of the
// profile), for locks. The profile is the one the system has for the user:
// %TMP% is each process's own, and SHGetKnownFolderPath too goes by
// %USERPROFILE%.
static char *local_directory(bool any) {
    (void)any;
    // Loaded when it is needed, as known_folder's are, and kept.
    HMODULE library = LoadLibraryExW(L"userenv.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    UserProfileDirectoryCall ask = library == NULL ? NULL : (UserProfileDirectoryCall)(void *)GetProcAddress(library, "GetUserProfileDirectoryW");
    HANDLE token;
    if (ask == NULL || !OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) {
        ipc_fail();
        return NULL;
    }

    static const wchar_t *const parts[] = { L"\\AppData", L"\\Local", L"\\Sable" };
    wchar_t path[MAX_PATH + 32];
    DWORD length = MAX_PATH;
    BOOL found = ask(token, path, &length);
    DWORD code = GetLastError();
    CloseHandle(token);
    if (!found) {
        ipc_fail_with(code);
        return NULL;
    }

    for (int i = 0; i < 3; i++) {
        wcscat(path, parts[i]);
        if (!CreateDirectoryW(path, NULL) && GetLastError() != ERROR_ALREADY_EXISTS) {
            ipc_fail();
            return NULL;
        }
    }

    return from_wide(path);
}

// ---- Named pipes ---------------------------------------------------------------

// This process's user, as a SID in memory the caller frees; NULL failing.
static PSID current_user(void) {
    HANDLE token;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) {
        return NULL;
    }

    DWORD size = 0;
    GetTokenInformation(token, TokenUser, NULL, 0, &size);
    TOKEN_USER *user = size == 0 ? NULL : malloc(size);
    PSID sid = NULL;
    if (user != NULL && GetTokenInformation(token, TokenUser, user, size, &size)) {
        DWORD length = GetLengthSid(user->User.Sid);
        sid = malloc(length);
        if (sid != NULL && !CopySid(length, sid, user->User.Sid)) {
            free(sid);
            sid = NULL;
        }
    }

    free(user);
    CloseHandle(token);
    return sid;
}

// The group of the name, as a SID in memory the caller frees; NULL, failing
// (ERROR_NONE_MAPPED for a name that is no one's).
static PSID group_sid(const char *name) {
    wchar_t *wide = to_wide(name);
    DWORD size = 0, domain_size = 0;
    SID_NAME_USE use;
    LookupAccountNameW(NULL, wide, NULL, &size, NULL, &domain_size, &use);
    DWORD code = GetLastError();
    if (size == 0) {
        free(wide);
        ipc_fail_with(code == ERROR_SUCCESS || code == ERROR_INSUFFICIENT_BUFFER ? ERROR_NONE_MAPPED : code);
        return NULL;
    }

    PSID sid = malloc(size);
    wchar_t *domain = malloc((size_t)(domain_size + 1) * sizeof *domain);
    if (sid == NULL || domain == NULL) {
        sable_trap("out of memory");
    }

    if (!LookupAccountNameW(NULL, wide, sid, &size, domain, &domain_size, &use)) {
        ipc_fail();
        free(sid);
        sid = NULL;
    }

    free(domain);
    free(wide);
    return sid;
}

// Every user who signed in (Authenticated Users: not Guest, nor who gave no
// name), as a SID in memory the caller frees; NULL failing.
static PSID signed_in_users(void) {
    DWORD size = SECURITY_MAX_SID_SIZE;
    PSID sid = malloc(size);
    if (sid == NULL) {
        sable_trap("out of memory");
    }

    if (!CreateWellKnownSid(WinAuthenticatedUserSid, NULL, sid, &size)) {
        ipc_fail();
        free(sid);
        return NULL;
    }

    return sid;
}

// What a client does with a pipe: reads and writes it. Not GENERIC_WRITE,
// whose FILE_APPEND_DATA is on a pipe FILE_CREATE_PIPE_INSTANCE, the right
// to make another instance of it and answer the clients meant for its server.
#define LOCAL_CLIENT_ACCESS ((FILE_GENERIC_READ | FILE_GENERIC_WRITE) & ~(DWORD)FILE_CREATE_PIPE_INSTANCE)

// Who may open the pipe: this user alone (a DACL of one ACE, its SID's), or
// this user and a group's members, or any user who signed in (another ACE,
// of 'access'). The system's default, which lets every user read
// and none write, is none of these. The descriptor and its ACL are one block,
// which the caller frees; NULL failing.
static PSECURITY_DESCRIPTOR local_security(int flags, const char *group, DWORD access) {
    PSID sid = current_user();
    if (sid == NULL) {
        ipc_fail();
        return NULL;
    }

    PSID members = NULL;
    if ((flags & LOCAL_CURRENT_USER) == 0) {
        members = flags & LOCAL_GROUP ? group_sid(group) : signed_in_users();
        if (members == NULL) {
            free(sid);
            return NULL;
        }
    }

    DWORD ace = (DWORD)(sizeof(ACCESS_ALLOWED_ACE) - sizeof(DWORD));
    DWORD acl_size = (DWORD)sizeof(ACL) + ace + GetLengthSid(sid) + (members == NULL ? 0 : ace + GetLengthSid(members));
    size_t at = (SECURITY_DESCRIPTOR_MIN_LENGTH + 7) & ~(size_t)7;
    char *block = malloc(at + acl_size);
    if (block == NULL) {
        sable_trap("out of memory");
    }

    PSECURITY_DESCRIPTOR descriptor = block;
    PACL acl = (PACL)(block + at);
    bool made = InitializeSecurityDescriptor(descriptor, SECURITY_DESCRIPTOR_REVISION) && InitializeAcl(acl, acl_size, ACL_REVISION)
                && AddAccessAllowedAce(acl, ACL_REVISION, GENERIC_ALL, sid)
                && (members == NULL || AddAccessAllowedAce(acl, ACL_REVISION, access, members))
                && SetSecurityDescriptorDacl(descriptor, TRUE, acl, FALSE);
    if (!made) {
        ipc_fail();
    }

    free(sid);
    free(members);
    if (!made) {
        free(block);
        return NULL;
    }

    return descriptor;
}

// Opening a socket's file to a group is POSIX's: here a pipe's DACL is.
static bool local_share(const char *path, const char *group) {
    (void)path;
    (void)group;
    socket_fail_as(NET_ERROR_UNSUPPORTED);
    return false;
}

static PlatformPipe local_listen(const char *name, int flags, const char *group, bool first) {
    wchar_t *path = ipc_wide_name(L"\\\\.\\pipe\\", name);
    PSECURITY_DESCRIPTOR descriptor = local_security(flags, group, LOCAL_CLIENT_ACCESS);
    if (descriptor == NULL) {
        free(path);
        return IO_FAILED;
    }

    SECURITY_ATTRIBUTES security = { sizeof security, descriptor, FALSE };
    DWORD mode = flags & LOCAL_MESSAGES ? PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE : PIPE_TYPE_BYTE | PIPE_READMODE_BYTE;
    HANDLE pipe = CreateNamedPipeW(path, PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | (first ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0),
        mode | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, PIPE_UNLIMITED_INSTANCES, WIN_PIPE_BUFFER, WIN_PIPE_BUFFER, 0,
        &security);
    DWORD code = GetLastError();
    free(path);
    free(descriptor);

    if (pipe == INVALID_HANDLE_VALUE) {
        // The first instance of a name another has already.
        ipc_fail_with(code);
        if (first && code == ERROR_ACCESS_DENIED) {
            net_last_failure.kind = NET_ERROR_IN_USE;
        }

        return IO_FAILED;
    }

    WinPipe *made = pipe_make(pipe, true);
    made->messages = (flags & LOCAL_MESSAGES) != 0;
    return (PlatformPipe)made;
}

// The presence is an event, set once the server listens no more. Global, as
// a pipe's name is, where the one of every other kind is this session's; in
// lower case, as an event's name is told apart by case and a pipe's is not.
static wchar_t *local_presence_name(const char *name) {
    wchar_t *whole = ipc_wide_name(L"Global\\sable.local.", name);
    for (wchar_t *at = whole + wcslen(L"Global\\sable.local."); *at != L'\0'; at++) {
        if (*at >= L'A' && *at <= L'Z') {
            *at += L'a' - L'A';
        }
    }

    return whole;
}

static PlatformHandle local_presence(const char *name, int flags, const char *group) {
    PSECURITY_DESCRIPTOR descriptor = local_security(flags, group, SYNCHRONIZE);
    if (descriptor == NULL) {
        return -1;
    }

    SECURITY_ATTRIBUTES security = { sizeof security, descriptor, FALSE };
    wchar_t *whole = local_presence_name(name);
    HANDLE presence = CreateEventW(&security, TRUE, FALSE, whole);
    free(whole);
    free(descriptor);
    if (presence == NULL) {
        return -1;
    }

    // One a closed connection of the last server holds still.
    ResetEvent(presence);
    return (PlatformHandle)presence;
}

static void local_absent(PlatformHandle presence) {
    SetEvent((HANDLE)presence);
}

// Whether the server of the name has said that it listens no more.
static bool local_is_absent(const char *name) {
    wchar_t *whole = local_presence_name(name);
    HANDLE presence = OpenEventW(SYNCHRONIZE, FALSE, whole);
    free(whole);
    if (presence == NULL) {
        return false;
    }

    bool absent = WaitForSingleObject(presence, 0) == WAIT_OBJECT_0;
    CloseHandle(presence);
    return absent;
}

static int local_accept(PlatformPipe which) {
    WinPipe *pipe = (WinPipe *)which;
    int result = IO_FAILED;
    AcquireSRWLockExclusive(&pipe->lock);
    if (pipe->handle == NULL) {
        socket_fail_as(NET_ERROR_CLOSED);
    } else if (!pipe->pending) {
        pipe_operation(pipe);
        DWORD code = ConnectNamedPipe(pipe->handle, &pipe->operation) ? ERROR_PIPE_CONNECTED : GetLastError();
        if (code == ERROR_IO_PENDING) {
            pipe->pending = true;
        } else if (code == ERROR_PIPE_CONNECTED || code == ERROR_NO_DATA) {
            // Connected before it was asked; or connected and gone again,
            // which a read finds.
            result = 0;
        } else {
            ipc_fail_with(code);
        }
    }

    if (pipe->handle != NULL && pipe->pending) {
        DWORD ignored = 0;
        if (GetOverlappedResult(pipe->handle, &pipe->operation, &ignored, FALSE)) {
            pipe->pending = false;
            result = 0;
        } else if (GetLastError() == ERROR_IO_INCOMPLETE) {
            result = IO_WOULD_BLOCK;
        } else {
            pipe->pending = false;
            ipc_fail();
        }
    }

    ReleaseSRWLockExclusive(&pipe->lock);
    return result;
}

static PlatformPipe local_writer(PlatformPipe which) {
    WinPipe *pipe = (WinPipe *)which;
    HANDLE copy = NULL;
    AcquireSRWLockExclusive(&pipe->lock);
    bool made = pipe->handle != NULL && DuplicateHandle(GetCurrentProcess(), pipe->handle, GetCurrentProcess(), &copy, 0, FALSE, DUPLICATE_SAME_ACCESS);
    ReleaseSRWLockExclusive(&pipe->lock);
    if (!made) {
        return ipc_fail();
    }

    WinPipe *writer = pipe_make(copy, false);
    writer->messages = pipe->messages;
    return (PlatformPipe)writer;
}

static int64_t local_message_part(PlatformPipe which, bool *more) {
    WinPipe *pipe = (WinPipe *)which;
    AcquireSRWLockExclusive(&pipe->lock);
    int64_t result = pipe_fill(pipe, true);
    *more = result == 1 && pipe->more;
    result = result == 1 ? (int64_t)(pipe->length - pipe->used) : result == 0 ? LOCAL_MESSAGE_END : result;
    ReleaseSRWLockExclusive(&pipe->lock);
    return result;
}

// Whether the pipe's owner is this user: a server another user made under
// the name is not connected to.
static bool owned_by_current_user(HANDLE pipe) {
    DWORD size = 0;
    GetKernelObjectSecurity(pipe, OWNER_SECURITY_INFORMATION, NULL, 0, &size);
    PSECURITY_DESCRIPTOR descriptor = size == 0 ? NULL : malloc(size);
    PSID owner = NULL;
    BOOL defaulted = FALSE;
    bool known = descriptor != NULL && GetKernelObjectSecurity(pipe, OWNER_SECURITY_INFORMATION, descriptor, size, &size)
                 && GetSecurityDescriptorOwner(descriptor, &owner, &defaulted);
    PSID user = known ? current_user() : NULL;
    bool same = user != NULL && owner != NULL && EqualSid(owner, user);
    free(user);
    free(descriptor);
    return same;
}

static PlatformPipe local_connect(const char *name, int flags) {
    wchar_t *path = ipc_wide_name(L"\\\\.\\pipe\\", name);
    HANDLE pipe = CreateFileW(path, LOCAL_CLIENT_ACCESS, 0, NULL, OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, NULL);
    DWORD code = GetLastError();
    free(path);
    if (pipe == INVALID_HANDLE_VALUE) {
        if (code == ERROR_PIPE_BUSY) {
            return local_is_absent(name) ? ipc_fail_with(ERROR_FILE_NOT_FOUND) : IO_WOULD_BLOCK;
        }

        return ipc_fail_with(code);
    }

    DWORD mode = PIPE_READMODE_MESSAGE;
    bool refused = (flags & LOCAL_CURRENT_USER) && !owned_by_current_user(pipe);
    if (refused || ((flags & LOCAL_MESSAGES) && !SetNamedPipeHandleState(pipe, &mode, NULL, NULL))) {
        code = refused ? ERROR_ACCESS_DENIED : GetLastError();
        CloseHandle(pipe);
        return ipc_fail_with(code);
    }

    WinPipe *made = pipe_make(pipe, true);
    made->messages = (flags & LOCAL_MESSAGES) != 0;
    return (PlatformPipe)made;
}

static int64_t local_peer_process(PlatformPipe which, bool server) {
    WinPipe *pipe = (WinPipe *)which;
    ULONG process = 0;
    AcquireSRWLockExclusive(&pipe->lock);
    BOOL known = pipe->handle != NULL
                 && (server ? GetNamedPipeClientProcessId(pipe->handle, &process) : GetNamedPipeServerProcessId(pipe->handle, &process));
    ReleaseSRWLockExclusive(&pipe->lock);
    return known ? (int64_t)process : -1;
}

// ---- Shared memory, semaphores and locks ---------------------------------------------

// A mapping of the paging file, named in the session's space. It lives while
// a handle or a view of it does: removing it is letting it go.
static PlatformHandle shared_open(const char *name, int64_t size, bool create, int64_t *actual) {
    wchar_t *path = ipc_wide_name(L"Local\\sable.shm.", name);
    HANDLE mapping;
    if (create) {
        mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, (DWORD)((uint64_t)size >> 32), (DWORD)((uint64_t)size & 0xFFFFFFFF), path);
        if (mapping != NULL && GetLastError() == ERROR_ALREADY_EXISTS) {
            CloseHandle(mapping);
            free(path);
            return ipc_fail_with(ERROR_ALREADY_EXISTS);
        }

        *actual = size;
    } else {
        mapping = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, path);
        // Its size is its view's, whole pages.
        void *view = mapping == NULL ? NULL : MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0);
        MEMORY_BASIC_INFORMATION region;
        *actual = view != NULL && VirtualQuery(view, &region, sizeof region) != 0 ? (int64_t)region.RegionSize : 0;
        if (view != NULL) {
            UnmapViewOfFile(view);
        }
    }

    DWORD code = GetLastError();
    free(path);
    if (mapping == NULL) {
        return ipc_fail_with(code);
    }

    return (PlatformHandle)mapping;
}

static bool shared_remove(const char *name) {
    (void)name;
    return true;
}

static PlatformHandle semaphore_open(const char *name, int64_t count, bool create) {
    if (count < 0 || count > MAXLONG) {
        return ipc_fail_with(ERROR_INVALID_PARAMETER);
    }

    wchar_t *path = ipc_wide_name(L"Local\\sable.sem.", name);
    HANDLE semaphore = create ? CreateSemaphoreW(NULL, (LONG)count, MAXLONG, path) : OpenSemaphoreW(SYNCHRONIZE | SEMAPHORE_MODIFY_STATE, FALSE, path);
    DWORD code = GetLastError();
    free(path);
    if (semaphore != NULL && create && code == ERROR_ALREADY_EXISTS) {
        CloseHandle(semaphore);
        return ipc_fail_with(code);
    }

    return semaphore == NULL ? ipc_fail_with(code) : (PlatformHandle)semaphore;
}

static int semaphore_try(PlatformHandle semaphore) {
    DWORD result = WaitForSingleObject((HANDLE)semaphore, 0);
    if (result == WAIT_OBJECT_0) {
        return 1;
    }

    if (result == WAIT_TIMEOUT) {
        return 0;
    }

    ipc_fail();
    return -1;
}

static bool semaphore_release(PlatformHandle semaphore, int64_t count) {
    if (count < 0 || count > MAXLONG || !ReleaseSemaphore((HANDLE)semaphore, (LONG)count, NULL)) {
        count < 0 || count > MAXLONG ? ipc_fail_with(ERROR_INVALID_PARAMETER) : ipc_fail();
        return false;
    }

    return true;
}

static void semaphore_close(PlatformHandle semaphore) {
    CloseHandle((HANDLE)semaphore);
}

static bool semaphore_remove(const char *name) {
    (void)name;
    return true;
}

// A file opened to be shared with no one: held until it is closed, or the
// process ends, and then gone. The one handle there can be is the last, so
// the file is removed as it closes, and the next to lock makes it again; a
// lock never leaves a file in the temporary directory (#935). One opened
// while the last holder's closing removes it is denied for that moment: it
// is tried again, once, after it, and is another's still if it is being
// removed then too, by whoever held it between (#1888).
static HANDLE lock_open(const wchar_t *path, DWORD *code, bool *removing) {
    typedef LONG(NTAPI * LastStatusCall)(void);
    LastStatusCall last_status = (LastStatusCall)(void *)GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlGetLastNtStatus");
    HANDLE file = CreateFileW(path, GENERIC_READ | GENERIC_WRITE | DELETE, 0, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_DELETE_ON_CLOSE, NULL);
    // Windows' code is the same for a directory that may not be written; the
    // kernel's, which it was made from, is STATUS_DELETE_PENDING, or
    // STATUS_FILE_DELETED where the removal was done as this opened it.
    LONG status = last_status == NULL ? 0 : last_status();
    *code = GetLastError();
    *removing = file == INVALID_HANDLE_VALUE && *code == ERROR_ACCESS_DENIED && (status == (LONG)0xC0000056 || status == (LONG)0xC0000123);
    return file;
}

static PlatformHandle lock_try(const char *path) {
    wchar_t *wide = to_wide_path(path);
    DWORD code;
    bool removing;
    HANDLE file = lock_open(wide, &code, &removing);
    if (removing) {
        Sleep(1);
        file = lock_open(wide, &code, &removing);
    }

    // Windows Server says it in other ways too, now and then: what may not be
    // written is denied each time, and a removal is over by then.
    for (int tries = 0; tries < 10 && file == INVALID_HANDLE_VALUE && !removing && code == ERROR_ACCESS_DENIED; tries++) {
        Sleep(1);
        file = lock_open(wide, &code, &removing);
    }

    free(wide);
    if (file == INVALID_HANDLE_VALUE) {
        return removing || code == ERROR_SHARING_VIOLATION ? IO_WOULD_BLOCK : ipc_fail_with(code);
    }

    return (PlatformHandle)file;
}

// ---- Serial ports ----------------------------------------------------------------

// IOCTL_SERIAL_GET_DTRRTS of ntddser.h, which the lean windows.h leaves
// out: CTL_CODE(FILE_DEVICE_SERIAL_PORT, 30, METHOD_BUFFERED,
// FILE_ANY_ACCESS). What it gives: SERIAL_DTR_STATE 1, SERIAL_RTS_STATE 2.
#define SERIAL_GET_DTRRTS 0x001B0078u

// DTR and RTS as the driver has them (this end's: GetCommModemStatus says
// the other's lines alone), or -1 where it will not say.
static int serial_own_lines(HANDLE handle) {
    OVERLAPPED operation;
    memset(&operation, 0, sizeof operation);
    operation.hEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (operation.hEvent == NULL) {
        return -1;
    }

    ULONG state = 0;
    DWORD got = 0;
    BOOL done = DeviceIoControl(handle, SERIAL_GET_DTRRTS, NULL, 0, &state, (DWORD)sizeof state, &got, &operation);
    if (!done && GetLastError() == ERROR_IO_PENDING) {
        done = GetOverlappedResult(handle, &operation, &got, TRUE);
    }

    CloseHandle(operation.hEvent);
    if (!done || got < sizeof state) {
        return -1;
    }

    return (state & 1 ? SERIAL_DTR : 0) | (state & 2 ? SERIAL_RTS : 0);
}

// How the DCB is to hold the two lines this end drives, and which are up
// after: as the settings begin them, or as they are now ('own': as the
// driver has them; 'last': as this program last set them, RTS among them
// while the driver drove it, under RTS/CTS). SetCommState moves both to what
// the DCB says, which is never what SetDataTerminalReady did, so each is
// said each time.
static int serial_hold_lines(DCB *control, const SerialSettings *settings, int own, int last) {
    int lines = settings->lines;
    if (lines < 0) {
        bool driven = control->fRtsControl == RTS_CONTROL_HANDSHAKE || control->fRtsControl == RTS_CONTROL_TOGGLE;
        lines = driven ? (own & SERIAL_DTR) | (last & SERIAL_RTS) : own;
    }

    control->fDtrControl = lines & SERIAL_DTR ? DTR_CONTROL_ENABLE : DTR_CONTROL_DISABLE;
    control->fRtsControl = settings->flow == 1 ? RTS_CONTROL_HANDSHAKE : lines & SERIAL_RTS ? RTS_CONTROL_ENABLE : RTS_CONTROL_DISABLE;
    return lines & (SERIAL_DTR | SERIAL_RTS);
}

// For Sable.IO.Ports' tests, where no machine has a port: the DCB's DTR
// control, and its RTS control times four, after a port with these controls
// before is configured so.
int64_t sable_ipc_serial_lines_for_tests(int64_t rts_control, int64_t own, int64_t last, int64_t flow, int64_t lines) {
    DCB control;
    memset(&control, 0, sizeof control);
    control.fRtsControl = (DWORD)rts_control & 3;
    SerialSettings settings = { 9600, 8, 0, 1, (int)flow, (int)lines };
    serial_hold_lines(&control, &settings, (int)own, (int)last);
    return (int64_t)control.fDtrControl | (int64_t)control.fRtsControl << 2;
}

static bool serial_configure(PlatformPipe port, const SerialSettings *settings) {
    HANDLE handle = ((WinPipe *)port)->handle;
    DCB control;
    memset(&control, 0, sizeof control);
    control.DCBlength = sizeof control;
    if (settings->baud <= 0 || settings->baud > UINT32_MAX || settings->data_bits < 5 || settings->data_bits > 8 || settings->parity < 0
        || settings->parity > 4 || settings->stop_bits < 1 || settings->stop_bits > 3) {
        ipc_fail_with(ERROR_INVALID_PARAMETER);
        return false;
    }

    if (handle == NULL || !GetCommState(handle, &control)) {
        handle == NULL ? socket_fail_as(NET_ERROR_CLOSED) : ipc_fail();
        return false;
    }

    control.BaudRate = (DWORD)settings->baud;
    control.ByteSize = (BYTE)settings->data_bits;
    // NOPARITY, ODDPARITY, EVENPARITY, MARKPARITY, SPACEPARITY: the library's order.
    control.Parity = (BYTE)settings->parity;
    control.StopBits = settings->stop_bits == 2 ? TWOSTOPBITS : settings->stop_bits == 3 ? ONE5STOPBITS : ONESTOPBIT;
    control.fBinary = TRUE;
    control.fParity = settings->parity != 0;
    control.fOutxCtsFlow = settings->flow == 1;
    control.fOutxDsrFlow = FALSE;
    control.fDsrSensitivity = FALSE;
    int last = ((WinPipe *)port)->lines;
    int own = settings->lines < 0 ? serial_own_lines(handle) : 0;
    int lines = serial_hold_lines(&control, settings, own < 0 ? last : own, last);
    control.fOutX = control.fInX = settings->flow == 2;
    control.XonChar = 0x11;
    control.XoffChar = 0x13;
    control.XonLim = 2048;
    control.XoffLim = 512;
    control.fAbortOnError = FALSE;
    control.fNull = FALSE;
    control.fErrorChar = FALSE;

    // A read returns as soon as a byte has come, and waits as long as it
    // must for one: whatever is there at once, or the first to come.
    COMMTIMEOUTS timeouts = { MAXDWORD, MAXDWORD, MAXDWORD - 1, 0, 0 };
    if (!SetCommState(handle, &control) || !SetCommTimeouts(handle, &timeouts)) {
        ipc_fail();
        return false;
    }

    ((WinPipe *)port)->lines = lines;
    return true;
}

static bool serial_open(const char *name, const SerialSettings *settings, PlatformPipe ends[2]) {
    wchar_t *path = strncmp(name, "\\\\", 2) == 0 ? to_wide(name) : ipc_wide_name(L"\\\\.\\", name);
    HANDLE port = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
    DWORD code = GetLastError();
    free(path);
    if (port == INVALID_HANDLE_VALUE) {
        ipc_fail_with(code);
        return false;
    }

    WinPipe *reader = pipe_make(port, true);
    HANDLE copy = NULL;
    if (!serial_configure((PlatformPipe)reader, settings)
        || !DuplicateHandle(GetCurrentProcess(), port, GetCurrentProcess(), &copy, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        NetFailure failure = net_last_failure;
        if (copy == NULL && failure.kind == NET_ERROR_OTHER && failure.code == 0) {
            ipc_fail();
            failure = net_last_failure;
        }

        pipe_close((PlatformPipe)reader);
        net_last_failure = failure;
        return false;
    }

    ends[0] = (PlatformPipe)reader;
    ends[1] = (PlatformPipe)pipe_make(copy, false);
    return true;
}

static HANDLE serial_handle(PlatformPipe port) {
    HANDLE handle = ((WinPipe *)port)->handle;
    if (handle == NULL) {
        socket_fail_as(NET_ERROR_CLOSED);
    }

    return handle;
}

static int serial_lines(PlatformPipe port) {
    HANDLE handle = serial_handle(port);
    DWORD status = 0;
    if (handle == NULL || !GetCommModemStatus(handle, &status)) {
        handle == NULL ? 0 : ipc_fail();
        return -1;
    }

    // A driver that does not say them: as this program last set them.
    int own = serial_own_lines(handle);
    if (own < 0) {
        own = ((WinPipe *)port)->lines;
    }

    return own | (status & MS_CTS_ON ? SERIAL_CTS : 0) | (status & MS_DSR_ON ? SERIAL_DSR : 0) | (status & MS_RING_ON ? SERIAL_RING : 0)
           | (status & MS_RLSD_ON ? SERIAL_CARRIER : 0);
}

static bool serial_set_line(PlatformPipe port, int line, bool on) {
    HANDLE handle = serial_handle(port);
    DWORD function = line == SERIAL_DTR ? (on ? SETDTR : CLRDTR) : line == SERIAL_RTS ? (on ? SETRTS : CLRRTS) : 0;
    if (handle == NULL || function == 0 || !EscapeCommFunction(handle, function)) {
        handle == NULL ? 0 : function == 0 ? ipc_fail_with(ERROR_INVALID_PARAMETER) : ipc_fail();
        return false;
    }

    WinPipe *pipe = (WinPipe *)port;
    pipe->lines = on ? pipe->lines | line : pipe->lines & ~line;
    return true;
}

static bool serial_break(PlatformPipe port, bool on) {
    HANDLE handle = serial_handle(port);
    if (handle == NULL || !(on ? SetCommBreak(handle) : ClearCommBreak(handle))) {
        handle == NULL ? 0 : ipc_fail();
        return false;
    }

    return true;
}

static bool serial_discard(PlatformPipe port, bool input, bool output) {
    HANDLE handle = serial_handle(port);
    DWORD flags = (input ? PURGE_RXCLEAR : 0) | (output ? PURGE_TXCLEAR : 0);
    if (handle == NULL || (flags != 0 && !PurgeComm(handle, flags))) {
        handle == NULL ? 0 : ipc_fail();
        return false;
    }

    if (input) {
        WinPipe *pipe = (WinPipe *)port;
        AcquireSRWLockExclusive(&pipe->lock);
        if (!pipe->pending) {
            pipe->used = pipe->length;
        }

        ReleaseSRWLockExclusive(&pipe->lock);
    }

    return true;
}

static PlatformHandle serial_copy(PlatformPipe port) {
    HANDLE handle = serial_handle(port), copy = NULL;
    if (handle == NULL) {
        return -1;
    }

    if (!DuplicateHandle(GetCurrentProcess(), handle, GetCurrentProcess(), &copy, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        return ipc_fail();
    }

    return (PlatformHandle)copy;
}

static bool serial_drain(PlatformHandle port) {
    if (!FlushFileBuffers((HANDLE)port)) {
        ipc_fail();
        return false;
    }

    return true;
}

// What waits to be read is the driver's and what the pipe has read already.
// ClearCommError, which says it, clears the port's errors too: those are
// handed back, for the port's events to be told of what their own
// ClearCommError will not see.
static int64_t serial_queued(PlatformPipe port, bool output, int64_t *cleared) {
    HANDLE handle = serial_handle(port);
    DWORD errors = 0;
    COMSTAT status;
    *cleared = 0;
    if (handle == NULL || !ClearCommError(handle, &errors, &status)) {
        handle == NULL ? 0 : ipc_fail();
        return -1;
    }

    *cleared = errors & (CE_RXOVER | CE_OVERRUN | CE_RXPARITY | CE_FRAME | CE_TXFULL);

    if (output) {
        return status.cbOutQue;
    }

    WinPipe *pipe = (WinPipe *)port;
    AcquireSRWLockExclusive(&pipe->lock);
    int64_t buffered = pipe->pending ? 0 : (int64_t)(pipe->length - pipe->used);
    ReleaseSRWLockExclusive(&pipe->lock);
    return status.cbInQue + buffered;
}

// A port's events: WaitCommEvent on a handle of its own to the port, begun
// and waited for with the event that ends a wait; the errors an EV_ERR or
// a break says of, ClearCommError's.
typedef struct SerialEvents {
    HANDLE port;
    HANDLE stop;
    OVERLAPPED operation;
} SerialEvents;

static void *serial_events_open(PlatformPipe port) {
    HANDLE handle = serial_handle(port);
    if (handle == NULL) {
        return NULL;
    }

    SerialEvents *events = calloc(1, sizeof *events);
    if (events == NULL) {
        sable_trap("out of memory");
    }

    // The mask is the port's, as any handle to it has it: what a wait wakes for.
    if (!DuplicateHandle(GetCurrentProcess(), handle, GetCurrentProcess(), &events->port, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        ipc_fail();
        free(events);
        return NULL;
    }

    events->stop = CreateEventW(NULL, TRUE, FALSE, NULL);
    events->operation.hEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (events->stop == NULL || events->operation.hEvent == NULL
        || !SetCommMask(events->port, EV_CTS | EV_DSR | EV_RLSD | EV_RING | EV_BREAK | EV_ERR)) {
        ipc_fail();
        CloseHandle(events->port);
        if (events->stop != NULL) {
            CloseHandle(events->stop);
        }

        if (events->operation.hEvent != NULL) {
            CloseHandle(events->operation.hEvent);
        }

        free(events);
        return NULL;
    }

    return events;
}

static int64_t serial_events_wait(void *state) {
    SerialEvents *events = state;
    DWORD mask = 0;
    DWORD got = 0;
    ResetEvent(events->operation.hEvent);
    if (!WaitCommEvent(events->port, &mask, &events->operation)) {
        if (GetLastError() != ERROR_IO_PENDING) {
            return -1;
        }

        HANDLE both[2] = { events->operation.hEvent, events->stop };
        DWORD woke = WaitForMultipleObjects(2, both, FALSE, INFINITE);
        if (woke != WAIT_OBJECT_0) {
            CancelIoEx(events->port, &events->operation);
            GetOverlappedResult(events->port, &events->operation, &got, TRUE);
            return 0;
        }

        if (!GetOverlappedResult(events->port, &events->operation, &got, FALSE)) {
            return -1;
        }
    }

    int64_t pins = mask & (EV_CTS | EV_DSR | EV_RLSD | EV_RING | EV_BREAK);
    int64_t errors = 0;
    if (mask & (EV_ERR | EV_BREAK)) {
        DWORD flags = 0;
        if (ClearCommError(events->port, &flags, NULL)) {
            errors = flags & (CE_RXOVER | CE_OVERRUN | CE_RXPARITY | CE_FRAME | CE_TXFULL);
        }
    }

    return pins | errors << SERIAL_ERRORS_SHIFT;
}

static void serial_events_stop(void *state) {
    SetEvent(((SerialEvents *)state)->stop);
}

static void serial_events_close(void *state) {
    SerialEvents *events = state;
    CloseHandle(events->port);
    CloseHandle(events->stop);
    CloseHandle(events->operation.hEvent);
    free(events);
}

// The ports' names, as the system's registry has them: COM1, COM3.
// What is called to ask which device a port is, of libraries no program
// links, and what they take.
typedef struct SerialDevice {
    DWORD size;
    GUID class;
    DWORD instance;
    ULONG_PTR reserved;
} SerialDevice;

typedef struct SerialKey {
    GUID format;
    ULONG id;
} SerialKey;

typedef struct SerialCalls {
    HANDLE(WINAPI *devices)(const GUID *, const wchar_t *, HWND, DWORD);
    BOOL(WINAPI *device)(HANDLE, DWORD, SerialDevice *);
    HKEY(WINAPI *key)(HANDLE, SerialDevice *, DWORD, DWORD, DWORD, REGSAM);
    BOOL(WINAPI *property)(HANDLE, SerialDevice *, DWORD, DWORD *, BYTE *, DWORD, DWORD *);
    BOOL(WINAPI *close)(HANDLE);
    DWORD(WINAPI *parent)(DWORD *, DWORD, ULONG);
    DWORD(WINAPI *id)(DWORD, wchar_t *, ULONG, ULONG);
    DWORD(WINAPI *node_property)(DWORD, const SerialKey *, ULONG *, BYTE *, ULONG *, ULONG);
} SerialCalls;

// The libraries are kept once found, as the system's others are.
static bool serial_calls(SerialCalls *calls) {
    HMODULE setup = LoadLibraryExW(L"setupapi.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    HMODULE nodes = LoadLibraryExW(L"cfgmgr32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (setup == NULL || nodes == NULL) {
        return false;
    }

    *(FARPROC *)&calls->devices = GetProcAddress(setup, "SetupDiGetClassDevsW");
    *(FARPROC *)&calls->device = GetProcAddress(setup, "SetupDiEnumDeviceInfo");
    *(FARPROC *)&calls->key = GetProcAddress(setup, "SetupDiOpenDevRegKey");
    *(FARPROC *)&calls->property = GetProcAddress(setup, "SetupDiGetDeviceRegistryPropertyW");
    *(FARPROC *)&calls->close = GetProcAddress(setup, "SetupDiDestroyDeviceInfoList");
    *(FARPROC *)&calls->parent = GetProcAddress(nodes, "CM_Get_Parent");
    *(FARPROC *)&calls->id = GetProcAddress(nodes, "CM_Get_Device_IDW");
    *(FARPROC *)&calls->node_property = GetProcAddress(nodes, "CM_Get_DevNode_PropertyW");
    return calls->devices != NULL && calls->device != NULL && calls->key != NULL && calls->property != NULL && calls->close != NULL
           && calls->parent != NULL && calls->id != NULL && calls->node_property != NULL;
}

// A field of a port's line, with the '\t' before it; what would end it a space.
static void serial_field(Buffer *line, const wchar_t *wide) {
    char *text = from_wide(wide);
    for (char *at = text; *at != '\0'; at++) {
        if (*at == '\t' || *at == '\n') {
            *at = ' ';
        }
    }

    buffer_add(line, "\t", 1);
    buffer_add(line, text, strlen(text));
    free(text);
}

// The USB device a port is, as its line has it: it itself, "USB\VID_2341&PID_
// 0043\7583", or for one of several interfaces ("&MI_00") or of a driver's own
// bus (FTDIBUS) the first above it that is. Not a Bluetooth port, whose radio
// that would be.
static void serial_usb(const SerialCalls *calls, HANDLE devices, SerialDevice *device, Buffer *line) {
    wchar_t id[256];
    DWORD node = device->instance;
    for (int up = 0;; up++) {
        if (up == 8 || calls->id(node, id, sizeof id / sizeof *id, 0) != 0 || wcsncmp(id, L"BTH", 3) == 0) {
            return;
        }

        if (wcsncmp(id, L"USB\\VID_", 8) == 0 && wcsstr(id, L"&MI_") == NULL) {
            break;
        }

        if (calls->parent(&node, node, 0) != 0) {
            return;
        }
    }

    const wchar_t *product = wcsstr(id, L"&PID_"), *serial = wcsrchr(id, L'\\');
    if (product == NULL || serial < product) {
        return;
    }

    wchar_t number[5] = { 0 };
    wcsncpy(number, id + 8, 4);
    serial_field(line, number);
    wcsncpy(number, product + 5, 4);
    serial_field(line, number);
    // A device with no serial number has one Windows makes, with an '&' in it.
    serial_field(line, wcschr(serial, L'&') == NULL ? serial + 1 : L"");

    // The maker as the driver says it, where it says one: "(Standard port types)"
    // is none.
    wchar_t text[256] = { 0 };
    enum { SERIAL_MANUFACTURER = 0xB };
    if (!calls->property(devices, device, SERIAL_MANUFACTURER, NULL, (BYTE *)text, sizeof text - sizeof *text, NULL) || text[0] == L'(') {
        text[0] = L'\0';
    }

    serial_field(line, text);
    // What the device says it is (DEVPKEY_Device_BusReportedDeviceDesc).
    static const SerialKey reported = { { 0x540b947e, 0x8b40, 0x45bc, { 0xa8, 0xa2, 0x6a, 0x0b, 0x89, 0x4c, 0xbd, 0xa2 } }, 4 };
    memset(text, 0, sizeof text);
    ULONG size = sizeof text - sizeof *text, type = 0;
    enum { SERIAL_TEXT = 0x12 };
    if (calls->node_property(node, &reported, &type, (BYTE *)text, &size, 0) != 0 || type != SERIAL_TEXT) {
        text[0] = L'\0';
    }

    serial_field(line, text);
}

// The rest of the line of the port of that name, where it is a USB device's.
static void serial_device(const SerialCalls *calls, const wchar_t *port, Buffer *line) {
    // Ports, and modems.
    static const GUID classes[] = { { 0x4D36E978, 0xE325, 0x11CE, { 0xBF, 0xC1, 0x08, 0x00, 0x2B, 0xE1, 0x03, 0x18 } },
                                    { 0x4D36E96D, 0xE325, 0x11CE, { 0xBF, 0xC1, 0x08, 0x00, 0x2B, 0xE1, 0x03, 0x18 } } };
    enum { SERIAL_PRESENT = 2, SERIAL_GLOBAL = 1, SERIAL_HARDWARE = 1 };
    bool found = false;
    for (int i = 0; i < 2 && !found; i++) {
        HANDLE devices = calls->devices(&classes[i], NULL, NULL, SERIAL_PRESENT);
        if (devices == INVALID_HANDLE_VALUE) {
            continue;
        }

        SerialDevice device = { .size = sizeof device };
        for (DWORD at = 0; !found && calls->device(devices, at, &device); at++) {
            HKEY key = calls->key(devices, &device, SERIAL_GLOBAL, 0, SERIAL_HARDWARE, KEY_QUERY_VALUE);
            if (key == INVALID_HANDLE_VALUE) {
                continue;
            }

            wchar_t name[64] = { 0 };
            DWORD size = sizeof name - sizeof *name, type = 0;
            found = RegQueryValueExW(key, L"PortName", NULL, &type, (BYTE *)name, &size) == ERROR_SUCCESS && type == REG_SZ && _wcsicmp(name, port) == 0;
            RegCloseKey(key);
            if (found) {
                serial_usb(calls, devices, &device, line);
            }
        }

        calls->close(devices);
    }
}

static char *serial_names(void) {
    Buffer names = { 0 };
    SerialCalls calls;
    bool devices = serial_calls(&calls);
    HKEY key;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"HARDWARE\\DEVICEMAP\\SERIALCOMM", 0, KEY_READ, &key) == ERROR_SUCCESS) {
        for (DWORD index = 0;; index++) {
            wchar_t value[256], data[256];
            DWORD value_length = sizeof value / sizeof *value, data_size = sizeof data - sizeof *data, type = 0;
            LONG result = RegEnumValueW(key, index, value, &value_length, NULL, &type, (BYTE *)data, &data_size);
            // The end, or an error that the next one would give again, as of a
            // key deleted meanwhile.
            if (result != ERROR_SUCCESS && result != ERROR_MORE_DATA) {
                break;
            }

            // One too long to be a port's, or no text.
            if (result != ERROR_SUCCESS || type != REG_SZ) {
                continue;
            }

            data[data_size / sizeof *data] = L'\0';
            char *name = from_wide(data);
            buffer_add(&names, name, strlen(name));
            if (devices) {
                serial_device(&calls, data, &names);
            }

            buffer_add(&names, "\n", 1);
            free(name);
        }

        RegCloseKey(key);
    }

    buffer_add(&names, "", 1);
    return names.bytes;
}

// ---- Ping and raw sockets ---------------------------------------------------------

// Windows has no socket of ICMP datagrams: Ping uses IcmpSendEcho2.
static PlatformSocket socket_raw(int family, int protocol, bool raw) {
    if (!raw) {
        return socket_fail_as(NET_ERROR_UNSUPPORTED);
    }

    if (!sockets_start()) {
        return socket_fail();
    }

    SOCKET handle = WSASocketW(family == NET_IPV6 ? AF_INET6 : AF_INET, SOCK_RAW, protocol, NULL, 0, WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT);
    if (handle == INVALID_SOCKET) {
        return socket_fail();
    }

    if (!socket_prepare(handle)) {
        return socket_give_up(handle);
    }

    return (PlatformSocket)handle;
}

static int64_t socket_icmp_error(PlatformSocket socket, int *type, int *code, PlatformAddress *from, void *bytes, int64_t size) {
    (void)socket;
    (void)type;
    (void)code;
    (void)from;
    (void)bytes;
    (void)size;
    return IO_WOULD_BLOCK;
}

static bool ping_echo(const PlatformAddress *to, int timeout, int hops, bool dont_fragment, const void *bytes, int64_t size, int64_t out[2], PlatformAddress *from) {
    if (size < 0 || size > 65500) {
        socket_fail_as(NET_ERROR_INVALID);
        return false;
    }

    bool six = to->family == NET_IPV6;
    HANDLE service = six ? Icmp6CreateFile() : IcmpCreateFile();
    if (service == INVALID_HANDLE_VALUE) {
        ipc_fail();
        return false;
    }

    IP_OPTION_INFORMATION options;
    memset(&options, 0, sizeof options);
    options.Ttl = (UCHAR)(hops <= 0 ? 128 : hops > 255 ? 255 : hops);
    options.Flags = dont_fragment ? IP_FLAG_DF : 0;
    DWORD room = (DWORD)(sizeof(ICMPV6_ECHO_REPLY) + sizeof(ICMP_ECHO_REPLY) + size + 8 + 64);
    void *reply = calloc(1, room);
    if (reply == NULL) {
        sable_trap("out of memory");
    }

    DWORD count;
    if (six) {
        struct sockaddr_in6 source, target;
        memset(&source, 0, sizeof source);
        source.sin6_family = AF_INET6;
        struct sockaddr_storage storage;
        socket_address(to, &storage);
        memcpy(&target, &storage, sizeof target);
        count = Icmp6SendEcho2(service, NULL, NULL, NULL, &source, &target, (LPVOID)bytes, (WORD)size, &options, reply, room, (DWORD)timeout);
    } else {
        IPAddr target = htonl((u_long)to->low);
        count = IcmpSendEcho2(service, NULL, NULL, NULL, target, (LPVOID)bytes, (WORD)size, &options, reply, room, (DWORD)timeout);
    }

    DWORD code = count == 0 ? GetLastError() : NO_ERROR;
    bool sent = true;
    memset(from, 0, sizeof *from);
    if (count == 0 && (code < IP_STATUS_BASE || code > IP_PENDING)) {
        // No echo's status, but why the system sent none.
        (void)ipc_fail_with(code);
        if (code == ERROR_NETWORK_UNREACHABLE || code == ERROR_HOST_UNREACHABLE) {
            net_last_failure.kind = NET_ERROR_UNREACHABLE;
        }

        sent = false;
    } else if (count == 0) {
        // No reply: why is the error, IP_REQ_TIMED_OUT and the like.
        out[0] = (int64_t)code;
        out[1] = 0;
    } else if (six) {
        Icmp6ParseReplies(reply, room);
        const ICMPV6_ECHO_REPLY *answer = reply;
        out[0] = answer->Status;
        out[1] = answer->RoundTripTime;
        from->family = NET_IPV6;
        from->scope = answer->Address.sin6_scope_id;
        for (int i = 0; i < 4; i++) {
            uint16_t high = ntohs(answer->Address.sin6_addr[i]), low = ntohs(answer->Address.sin6_addr[4 + i]);
            from->high = from->high << 16 | high;
            from->low = from->low << 16 | low;
        }
    } else {
        const ICMP_ECHO_REPLY *answer = reply;
        out[0] = answer->Status;
        out[1] = answer->RoundTripTime;
        from->family = NET_IPV4;
        from->low = ntohl(answer->Address);
    }

    free(reply);
    IcmpCloseHandle(service);
    return sent;
}

// ---- Changes to the interfaces ----------------------------------------------------

typedef struct ChangeNotices {
    int64_t event;
    HANDLE interfaces, addresses;
} ChangeNotices;

static VOID WINAPI interface_changed(PVOID context, PMIB_IPINTERFACE_ROW row, MIB_NOTIFICATION_TYPE kind) {
    (void)row;
    (void)kind;
    io_event(((ChangeNotices *)context)->event);
}

static VOID WINAPI address_changed(PVOID context, PMIB_UNICASTIPADDRESS_ROW row, MIB_NOTIFICATION_TYPE kind) {
    (void)row;
    (void)kind;
    io_event(((ChangeNotices *)context)->event);
}

static void *changes_watch(int64_t event) {
    ChangeNotices *notices = calloc(1, sizeof *notices);
    if (notices == NULL) {
        sable_trap("out of memory");
    }

    notices->event = event;
    DWORD code = NotifyIpInterfaceChange(AF_UNSPEC, interface_changed, notices, FALSE, &notices->interfaces);
    if (code == NO_ERROR) {
        code = NotifyUnicastIpAddressChange(AF_UNSPEC, address_changed, notices, FALSE, &notices->addresses);
        if (code != NO_ERROR) {
            CancelMibChangeNotify2(notices->interfaces);
        }
    }

    if (code != NO_ERROR) {
        free(notices);
        ipc_fail_with(code);
        return NULL;
    }

    return notices;
}

// Returns once no callback runs: the event is not told after.
static void changes_unwatch(void *watch) {
    ChangeNotices *notices = watch;
    CancelMibChangeNotify2(notices->addresses);
    CancelMibChangeNotify2(notices->interfaces);
    free(notices);
}

// ---- Connections and counters ------------------------------------------------------

static void ipc_address_from(int family, const void *address, DWORD scope, DWORD port, PlatformAddress *to) {
    memset(to, 0, sizeof *to);
    const unsigned char *bytes = address;
    to->family = family;
    to->port = ntohs((u_short)port);
    to->scope = family == NET_IPV6 ? scope : 0;
    for (int i = 0; i < (family == NET_IPV6 ? 8 : 4); i++) {
        if (family == NET_IPV6) {
            to->high = to->high << 8 | bytes[i];
            to->low = to->low << 8 | bytes[8 + i];
        } else {
            to->low = to->low << 8 | bytes[i];
        }
    }
}

// The table the system gives, of the family: in memory the caller frees; or
// NULL, and why in 'result'.
static void *connection_table(int protocol, ULONG family, DWORD *result) {
    DWORD size = 0;
    void *table = NULL;
    *result = ERROR_INSUFFICIENT_BUFFER;
    for (int tries = 0; tries < 16 && *result == ERROR_INSUFFICIENT_BUFFER; tries++) {
        free(table);
        // With room for what comes between one call and the next.
        size += size / 4;
        table = size == 0 ? NULL : malloc(size);
        if (table == NULL && size != 0) {
            sable_trap("out of memory");
        }

        *result = protocol == 6 ? GetExtendedTcpTable(table, &size, FALSE, family, TCP_TABLE_OWNER_PID_ALL, 0)
                               : GetExtendedUdpTable(table, &size, FALSE, family, UDP_TABLE_OWNER_PID, 0);
    }

    if (*result != NO_ERROR) {
        free(table);
        return NULL;
    }

    return table;
}

static int connections_list(int protocol, PlatformConnection **rows) {
    *rows = NULL;
    int count = 0, capacity = 0;
    for (int six = 0; six < 2; six++) {
        DWORD result;
        void *table = connection_table(protocol, six ? AF_INET6 : AF_INET, &result);
        if (table == NULL) {
            // A family the system does not have has no connections.
            if (result == ERROR_NOT_SUPPORTED) {
                continue;
            }

            free(*rows);
            *rows = NULL;
            return ipc_fail_with(result);
        }

        DWORD entries = *(DWORD *)table;
        for (DWORD i = 0; i < entries; i++) {
            if (count == capacity) {
                capacity = capacity == 0 ? 64 : capacity * 2;
                PlatformConnection *grown = realloc(*rows, (size_t)capacity * sizeof **rows);
                if (grown == NULL) {
                    sable_trap("out of memory");
                }

                *rows = grown;
            }

            PlatformConnection *row = &(*rows)[count++];
            memset(row, 0, sizeof *row);
            if (protocol == 6 && six) {
                const MIB_TCP6ROW_OWNER_PID *at = &((const MIB_TCP6TABLE_OWNER_PID *)table)->table[i];
                ipc_address_from(NET_IPV6, at->ucLocalAddr, at->dwLocalScopeId, at->dwLocalPort, &row->local);
                ipc_address_from(NET_IPV6, at->ucRemoteAddr, at->dwRemoteScopeId, at->dwRemotePort, &row->remote);
                row->state = (int)at->dwState;
                row->process = at->dwOwningPid;
            } else if (protocol == 6) {
                const MIB_TCPROW_OWNER_PID *at = &((const MIB_TCPTABLE_OWNER_PID *)table)->table[i];
                ipc_address_from(NET_IPV4, &at->dwLocalAddr, 0, at->dwLocalPort, &row->local);
                ipc_address_from(NET_IPV4, &at->dwRemoteAddr, 0, at->dwRemotePort, &row->remote);
                row->state = (int)at->dwState;
                row->process = at->dwOwningPid;
            } else if (six) {
                const MIB_UDP6ROW_OWNER_PID *at = &((const MIB_UDP6TABLE_OWNER_PID *)table)->table[i];
                ipc_address_from(NET_IPV6, at->ucLocalAddr, at->dwLocalScopeId, at->dwLocalPort, &row->local);
                row->remote.family = NET_IPV6;
                row->process = at->dwOwningPid;
            } else {
                const MIB_UDPROW_OWNER_PID *at = &((const MIB_UDPTABLE_OWNER_PID *)table)->table[i];
                ipc_address_from(NET_IPV4, &at->dwLocalAddr, 0, at->dwLocalPort, &row->local);
                row->remote.family = NET_IPV4;
                row->process = at->dwOwningPid;
            }
        }

        free(table);
    }

    return count;
}

// IPv4's and IPv6's, added.
static bool protocol_counters(int protocol, int64_t counters[8]) {
    for (int i = 0; i < 8; i++) {
        counters[i] = protocol == 6 || i < 4 ? 0 : -1;
    }

    // A segment and a datagram are counted in 64 bits, the rest in 32.
    bool any = false;
    DWORD failure = ERROR_NOT_SUPPORTED;
    for (int six = 0; six < 2; six++) {
        ULONG family = six ? AF_INET6 : AF_INET;
        DWORD result;
        if (protocol == 6) {
            MIB_TCPSTATS2 stats;
            result = GetTcpStatisticsEx2(&stats, family);
            if (result == NO_ERROR) {
                counters[0] += stats.dwActiveOpens;
                counters[1] += stats.dwPassiveOpens;
                counters[2] += stats.dwAttemptFails;
                counters[3] += stats.dwCurrEstab;
                counters[4] += (int64_t)stats.dw64InSegs;
                counters[5] += (int64_t)stats.dw64OutSegs;
                counters[6] += stats.dwRetransSegs;
                counters[7] += stats.dwOutRsts;
            }
        } else {
            MIB_UDPSTATS2 stats;
            result = GetUdpStatisticsEx2(&stats, family);
            if (result == NO_ERROR) {
                counters[0] += (int64_t)stats.dw64InDatagrams;
                counters[1] += (int64_t)stats.dw64OutDatagrams;
                counters[2] += stats.dwNoPorts;
                counters[3] += stats.dwInErrors;
            }
        }

        // A family the system does not have counts nothing.
        any = any || result == NO_ERROR;
        failure = result == NO_ERROR || result == ERROR_NOT_SUPPORTED ? failure : result;
    }

    // Half of them would say less than there is.
    if (!any || failure != ERROR_NOT_SUPPORTED) {
        ipc_fail_with(failure);
        return false;
    }

    return true;
}

// ---- The diagnostics endpoint ----------------------------------------------

static HANDLE diagnostics_done; // the event of the one call on the endpoint at a time

// A named pipe, named for the process, local clients only: 'sable diag'
// finds it by the pid. One instance, which each connection uses in turn, and
// this user's alone, as the POSIX one is: by the system's default another
// user may open it to read, and hold it. It has no buffer for what is written
// to it, so that a write is done once the client has read it all.
static intptr_t diagnostics_listen(int64_t pid, char *path, size_t size) {
    int written = snprintf(path, size, "\\\\.\\pipe\\sable-diagnostics-%lld", (long long)pid);
    if (written < 0 || (size_t)written >= size) {
        return -1;
    }

    PSECURITY_DESCRIPTOR descriptor = local_security(LOCAL_CURRENT_USER, NULL, LOCAL_CLIENT_ACCESS);
    if (descriptor == NULL) {
        return -1;
    }

    SECURITY_ATTRIBUTES security = { sizeof security, descriptor, FALSE };
    HANDLE pipe = CreateNamedPipeA(path, PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE | FILE_FLAG_OVERLAPPED,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 0, 4096, 0, &security);
    free(descriptor);
    if (pipe == INVALID_HANDLE_VALUE) {
        return -1;
    }

    diagnostics_done = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (diagnostics_done == NULL) {
        CloseHandle(pipe);
        return -1;
    }

    return (intptr_t)pipe;
}

// Whether a call on the pipe that was begun is done, 'begun' what it returned
// and GetLastError why not: waited for so long, then canceled.
static bool diagnostics_finish(HANDLE pipe, OVERLAPPED *call, BOOL begun, DWORD *bytes, DWORD milliseconds) {
    if (!begun && GetLastError() != ERROR_IO_PENDING) {
        return false;
    }

    if (WaitForSingleObject(call->hEvent, milliseconds) != WAIT_OBJECT_0) {
        CancelIoEx(pipe, call);
    }

    return GetOverlappedResult(pipe, call, bytes, TRUE);
}

static intptr_t diagnostics_accept(intptr_t listener) {
    HANDLE pipe = (HANDLE)listener;
    for (;;) {
        OVERLAPPED call = { .hEvent = diagnostics_done };
        DWORD none = 0;
        if (diagnostics_finish(pipe, &call, ConnectNamedPipe(pipe, &call), &none, INFINITE)) {
            break;
        }

        DWORD error = GetLastError();
        if (error == ERROR_PIPE_CONNECTED) {
            break;
        }

        // The client has come and gone since the last wait (ERROR_NO_DATA),
        // and no other is let in until the instance is let go of.
        if (error != ERROR_NO_DATA || !DisconnectNamedPipe(pipe)) {
            return error == ERROR_INVALID_HANDLE ? DIAGNOSTICS_BROKEN : -1;
        }
    }

    return listener;
}

static int64_t diagnostics_read(intptr_t connection, char *bytes, size_t size, int milliseconds) {
    OVERLAPPED call = { .hEvent = diagnostics_done };
    DWORD got = 0;
    BOOL begun = ReadFile((HANDLE)connection, bytes, (DWORD)size, NULL, &call);
    if (!diagnostics_finish((HANDLE)connection, &call, begun, &got, (DWORD)milliseconds)) {
        return GetLastError() == ERROR_BROKEN_PIPE ? 0 : -1;
    }

    return got;
}

static bool diagnostics_write(intptr_t connection, const char *bytes, size_t size, int milliseconds) {
    while (size > 0) {
        OVERLAPPED call = { .hEvent = diagnostics_done };
        DWORD sent = 0;
        BOOL begun = WriteFile((HANDLE)connection, bytes, size > 65536 ? 65536 : (DWORD)size, NULL, &call);
        if (!diagnostics_finish((HANDLE)connection, &call, begun, &sent, (DWORD)milliseconds) || sent == 0) {
            return false;
        }

        bytes += sent;
        size -= sent;
    }

    return true;
}

// The instance is ready for the next. The client has read all that was written.
static void diagnostics_hang_up(intptr_t connection) {
    DisconnectNamedPipe((HANDLE)connection);
}

static void diagnostics_unlisten(const char *path) {
    (void)path;
}
