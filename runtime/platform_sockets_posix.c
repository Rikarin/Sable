// What both platforms with POSIX's sockets (platform_posix.c, and
// platform_wasi.c over wasi:sockets) do alike. Each has its socket_error_kind
// before.

static int socket_fail(void) {
    net_last_failure.code = errno;
    net_last_failure.kind = socket_error_kind(errno);
    return IO_FAILED;
}

static int socket_fail_as(int kind) {
    net_last_failure.code = 0;
    net_last_failure.kind = kind;
    return IO_FAILED;
}

static bool socket_blocks(void) {
    return errno == EAGAIN || errno == EWOULDBLOCK;
}

// A call in that direction failed: whether it would only have blocked. WASI's
// reactor is told then to say when it no longer does.
static int64_t socket_blocked(PlatformSocket socket, int direction) {
    if (!socket_blocks()) {
        return socket_fail();
    }

#if defined(__wasi__)
    socket_rearm(socket, direction);
#else
    (void)socket, (void)direction;
#endif
    return IO_WOULD_BLOCK;
}

// WASI has no SIGPIPE.
#if defined(MSG_NOSIGNAL) && !defined(__wasi__)
#define SOCKET_SEND_FLAGS MSG_NOSIGNAL
#else
#define SOCKET_SEND_FLAGS 0
#endif

// The address as the system takes it: its length, or 0 for one it cannot.
static socklen_t socket_address(const PlatformAddress *address, struct sockaddr_storage *to) {
    memset(to, 0, sizeof *to);
    if (address->family == NET_IPV4) {
        struct sockaddr_in *at = (struct sockaddr_in *)to;
        at->sin_family = AF_INET;
        at->sin_port = htons((uint16_t)address->port);
        at->sin_addr.s_addr = htonl((uint32_t)address->low);
        return sizeof *at;
    }

    if (address->family == NET_IPV6) {
        struct sockaddr_in6 *at = (struct sockaddr_in6 *)to;
        at->sin6_family = AF_INET6;
        at->sin6_port = htons((uint16_t)address->port);
        at->sin6_scope_id = address->scope;
        for (int i = 0; i < 8; i++) {
            at->sin6_addr.s6_addr[i] = (uint8_t)(address->high >> (56 - 8 * i));
            at->sin6_addr.s6_addr[8 + i] = (uint8_t)(address->low >> (56 - 8 * i));
        }

        return sizeof *at;
    }

#if defined(__wasi__)
    return 0;
#else
    struct sockaddr_un *at = (struct sockaddr_un *)to;
    at->sun_family = AF_UNIX;
    size_t length = address->path_length;
    bool abstract = length > 0 && address->path[0] == '\0';
#if !defined(__linux__)
    if (abstract) {
        return 0;
    }
#endif
    // A name ends at its first zero byte, but for an abstract one.
    if (length == 0 || length + (abstract ? 0 : 1) > sizeof at->sun_path || (!abstract && memchr(address->path, '\0', length) != NULL)) {
        return 0;
    }

    memcpy(at->sun_path, address->path, length);
    return (socklen_t)(offsetof(struct sockaddr_un, sun_path) + length + (abstract ? 0 : 1));
#endif
}

static void socket_address_from(const struct sockaddr_storage *from, socklen_t length, PlatformAddress *address) {
    memset(address, 0, sizeof *address);
    if (length >= (socklen_t)sizeof(struct sockaddr_in) && from->ss_family == AF_INET) {
        const struct sockaddr_in *at = (const struct sockaddr_in *)from;
        address->family = NET_IPV4;
        address->port = ntohs(at->sin_port);
        address->low = ntohl(at->sin_addr.s_addr);
    } else if (length >= (socklen_t)sizeof(struct sockaddr_in6) && from->ss_family == AF_INET6) {
        const struct sockaddr_in6 *at = (const struct sockaddr_in6 *)from;
        address->family = NET_IPV6;
        address->port = ntohs(at->sin6_port);
        address->scope = at->sin6_scope_id;
        for (int i = 0; i < 8; i++) {
            address->high = address->high << 8 | at->sin6_addr.s6_addr[i];
            address->low = address->low << 8 | at->sin6_addr.s6_addr[8 + i];
        }
    }
#if !defined(__wasi__)
    else if (length >= (socklen_t)offsetof(struct sockaddr_un, sun_path) && from->ss_family == AF_UNIX) {
        const struct sockaddr_un *at = (const struct sockaddr_un *)from;
        size_t most = (size_t)length - offsetof(struct sockaddr_un, sun_path);
        if (most > sizeof at->sun_path) {
            most = sizeof at->sun_path;
        }

        address->family = NET_UNIX;
        address->path_length = most > 0 && at->sun_path[0] == '\0' ? most : strnlen(at->sun_path, most);
#if !defined(__linux__)
        if (most > 0 && at->sun_path[0] == '\0') {
            address->path_length = 0;
        }
#endif
        memcpy(address->path, at->sun_path, address->path_length);
    }
#endif
}

static int socket_give_up(int fd) {
    int code = errno;
    close(fd);
    errno = code;
    return socket_fail();
}

static bool socket_set(int fd, int level, int name, int value) {
    return setsockopt(fd, level, name, &value, sizeof value) == 0;
}

static int64_t socket_read(PlatformSocket socket, void *bytes, int64_t size) {
#if defined(__APPLE__)
    // Descriptors that come with the bytes of a Unix domain socket are closed,
    // as the other systems' kernels do where a read has no room for them:
    // macOS's leaves them open, with no one to know of them.
    int none;
    bool lost;
    return socket_read_descriptors(socket, bytes, size, NULL, 0, &none, &lost, NULL, NULL);
#else
    for (;;) {
        ssize_t got = recv((int)socket, bytes, (size_t)size, 0);
        if (got >= 0) {
            return got;
        }

        if (errno != EINTR) {
            return socket_blocked(socket, REACTOR_READABLE);
        }
    }
#endif
}

static int64_t socket_write(PlatformSocket socket, const void *bytes, int64_t size) {
    for (;;) {
        ssize_t sent = send((int)socket, bytes, (size_t)size, SOCKET_SEND_FLAGS);
        if (sent >= 0) {
            return sent;
        }

        if (errno != EINTR) {
            return socket_blocked(socket, REACTOR_WRITABLE);
        }
    }
}

static bool socket_name(PlatformSocket socket, bool peer, PlatformAddress *address) {
    struct sockaddr_storage at;
    socklen_t length = sizeof at;
    memset(&at, 0, sizeof at);
    if ((peer ? getpeername : getsockname)((int)socket, (struct sockaddr *)&at, &length) != 0) {
        socket_fail();
        return false;
    }

    socket_address_from(&at, length, address);
    return true;
}

static void socket_shutdown(PlatformSocket socket, bool writing) {
    shutdown((int)socket, writing ? SHUT_WR : SHUT_RD);
}

static void socket_close(PlatformSocket socket) {
    close((int)socket);
}

// ---- Names -------------------------------------------------------------------

// WASI's engine may refuse to look one up ('wasmtime run
// -S allow-ip-name-lookup=y' allows it).
static NetFailure resolver_failure(int error, int number) {
    switch (error) {
        case EAI_NONAME:
#ifdef EAI_NODATA
#if EAI_NODATA != EAI_NONAME
        case EAI_NODATA:
#endif
#endif
        case EAI_FAMILY:
            return (NetFailure) { NET_ERROR_NOT_FOUND, error };
        case EAI_AGAIN:
            return (NetFailure) { NET_ERROR_TRY_LATER, error };
        case EAI_SYSTEM: {
            // Out of descriptors is no lookup that ran out of time.
            int kind = socket_error_kind(number);
            return (NetFailure) { kind == NET_ERROR_TRY_LATER ? NET_ERROR_OTHER : kind, number };
        }
        default:
            return (NetFailure) { NET_ERROR_RESOLVER, error };
    }
}

static int host_resolve(const char *host, int family, PlatformAddress **addresses, NetFailure *failure) {
    *addresses = NULL;
    struct addrinfo hints = { 0 };
    hints.ai_family = family == NET_IPV4 ? AF_INET : family == NET_IPV6 ? AF_INET6 : AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    struct addrinfo *found = NULL;
    int error = getaddrinfo(host, NULL, &hints, &found);
    if (error != 0) {
        *failure = resolver_failure(error, errno);
        return -1;
    }

    int count = 0;
    for (struct addrinfo *at = found; at != NULL; at = at->ai_next) {
        count++;
    }

    PlatformAddress *all = calloc((size_t)count + 1, sizeof *all);
    if (all == NULL) {
        sable_trap("out of memory");
    }

    int n = 0;
    for (struct addrinfo *at = found; at != NULL; at = at->ai_next) {
        struct sockaddr_storage address;
        memset(&address, 0, sizeof address);
        if (at->ai_addrlen <= sizeof address) {
            memcpy(&address, at->ai_addr, at->ai_addrlen);
            socket_address_from(&address, at->ai_addrlen, &all[n]);
            n += all[n].family == NET_IPV4 || all[n].family == NET_IPV6 ? 1 : 0;
        }
    }

    freeaddrinfo(found);
    *addresses = all;
    return n;
}
