// The Sable runtime: sockets — what Sable.Net's types are written over.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Sockets -----------------------------------------------------------------

// A child's streams (process.c) are read, written and closed by the same
// calls: pipes, watched by the reactor as sockets are.
//
// Every socket is nonblocking and watched by the reactor (tasks.c's
// IoSource), named by the source's handle. A call that would block gives
// what says so — net_status 1 — and the library waits for the socket to
// be ready (Task.waitForIO, a suspension: the worker runs other tasks
// meanwhile) and calls again. A call that fails gives net_status 2, and
// net_error why: NET_ERROR_CLOSED for a handle that names nothing.
enum { NET_DONE = 0, NET_WOULD_BLOCK = 1, NET_FAILED = 2 };

static _Thread_local int64_t net_last_status;

// The address the last call that has one to give gave, and whether the
// datagram with it was cut short: taken before the task suspends.
static _Thread_local PlatformAddress net_last_address;
static _Thread_local bool net_last_truncated;
static _Thread_local uint8_t net_last_ecn;
static _Thread_local int64_t net_last_segment;

int64_t sable_net_status(void) {
    return net_last_status;
}

int64_t sable_net_error(void) {
    return net_last_failure.kind;
}

int64_t sable_net_error_code(void) {
    return net_last_failure.code;
}

// A part of the address: 0 its family, 1 and 2 its high and low halves, 3
// its scope, 4 its port; 5, whether the datagram was cut short; 6, its
// ECN codepoint; 7, the size of each datagram it is, if several came as one.
int64_t sable_net_address(int64_t part) {
    switch (part) {
        case 0: return net_last_address.family;
        case 1: return (int64_t)net_last_address.high;
        case 2: return (int64_t)net_last_address.low;
        case 3: return net_last_address.scope;
        case 4: return net_last_address.port;
        case 5: return net_last_truncated;
        case 6: return net_last_ecn;
        default: return net_last_segment;
    }
}

// A Unix domain socket's name; "" for one with none.
SableString *sable_net_path(void) {
    return make_text(net_last_address.path, (int64_t)net_last_address.path_length);
}

static int64_t net_result(int64_t result) {
    net_last_status = result >= 0 ? NET_DONE : result == IO_WOULD_BLOCK ? NET_WOULD_BLOCK : NET_FAILED;
    return result;
}

static void net_closed(void) {
    net_last_status = NET_FAILED;
    net_last_failure.kind = NET_ERROR_CLOSED;
    net_last_failure.code = 0;
}

// The address the parts make; false for a Unix domain socket's name too
// long for any system.
static bool net_make_address(PlatformAddress *address, int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, const SableString *path) {
    memset(address, 0, sizeof *address);
    address->family = (int)family;
    address->high = (uint64_t)high;
    address->low = (uint64_t)low;
    address->scope = (uint32_t)scope;
    address->port = (int)port;
    if (family == NET_UNIX) {
        if (path->length > (int64_t)sizeof address->path) {
            net_last_status = NET_FAILED;
            net_last_failure.kind = NET_ERROR_INVALID;
            net_last_failure.code = 0;
            return false;
        }

        memcpy(address->path, path->bytes, (size_t)path->length);
        address->path_length = (size_t)path->length;
    }

    return true;
}

// The socket watched from now on: its handle, or 0.
static int64_t net_open(PlatformSocket socket, uint8_t ready) {
    if (socket == IO_FAILED) {
        net_last_status = NET_FAILED;
        return 0;
    }

    int64_t handle = io_source_open(socket, SOURCE_SOCKET, ready);
    net_last_status = NET_DONE;
    if (handle == 0) {
        net_last_status = NET_FAILED;
        net_last_failure.code = reactor_refusal;
        net_last_failure.kind = reactor_refusal == 0 ? NET_ERROR_UNSUPPORTED : socket_error_kind(reactor_refusal);
    }

    return handle;
}

// A listener on the address (port 0: any free one): its handle, or 0.
// Listening never waits.
int64_t sable_net_listen(int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, const SableString *path, int64_t backlog, int64_t flags) {
    PlatformAddress address;
    if (!net_make_address(&address, family, high, low, scope, port, path)) {
        return 0;
    }

    return net_open(socket_listen(&address, (int)backlog, (int)flags), REACTOR_READABLE | REACTOR_WRITABLE);
}

// A connection taken from the listener: its handle, and its peer's address;
// or 0, with net_status saying whether it would block or failed.
int64_t sable_net_accept(int64_t handle) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    PlatformSocket socket = socket_accept(at, &net_last_address);
    if (socket == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    return net_result(socket) < 0 ? 0 : net_open(socket, REACTOR_READABLE | REACTOR_WRITABLE);
}

// A connection begun: its handle, writable once it is made; or 0 when it
// could not begin.
int64_t sable_net_connect(int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, const SableString *path) {
    PlatformAddress address;
    if (!net_make_address(&address, family, high, low, scope, port, path)) {
        return 0;
    }

    // Not writable until the connection is made: the reactor says when.
    return net_open(socket_connect(&address, NULL), REACTOR_READABLE);
}

// The same to an IP address from a local one of its family: of integers alone,
// as sable_net_write_descriptors is.
int64_t sable_net_connect_from(int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, int64_t from_high, int64_t from_low, int64_t from_scope, int64_t from_port) {
    PlatformAddress address, from;
    if (!net_make_address(&address, family, high, low, scope, port, NULL) || !net_make_address(&from, family, from_high, from_low, from_scope, from_port, NULL)) {
        return 0;
    }

    return net_open(socket_connect(&address, &from), REACTOR_READABLE);
}

// Whether the connection begun was made, once it is writable; net_status
// says whether it still may be.
bool sable_net_connected(int64_t handle) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return false;
    }

    int result = socket_connected(at);
    if (result == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(result) >= 0;
}

// A datagram socket bound to the address: its handle, or 0.
int64_t sable_net_datagram(int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, const SableString *path, int64_t flags) {
    PlatformAddress address;
    if (!net_make_address(&address, family, high, low, scope, port, path)) {
        return 0;
    }

    return net_open(socket_datagram(&address, (int)flags), REACTOR_READABLE | REACTOR_WRITABLE);
}

bool sable_net_connect_datagram(int64_t handle, int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, const SableString *path) {
    PlatformAddress address;
    if (!net_make_address(&address, family, high, low, scope, port, path)) {
        return false;
    }

    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, NULL);
    if (source == NULL) {
        net_closed();
        return false;
    }

    int result = socket_connect_datagram(at, &address);
    io_end(source);
    return net_result(result) >= 0;
}

// The bytes as an array; or NULL, for none.
static SableArray *net_bytes(const char *buffer, int64_t count, const SableMetadata *type) {
    if (count <= 0) {
        return NULL;
    }

    SableArray *bytes = array_alloc(type);
    bytes->count = bytes->capacity = count;
    bytes->elements = buffer_alloc(count);
    memcpy(bytes->elements, buffer, (size_t)count);
    return bytes;
}

// Up to 'most' bytes read: none at the end of what the other end sends; or
// none, with net_status saying whether it would block or failed.
SableArray *sable_net_read(int64_t handle, int64_t most, const SableMetadata *type) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return NULL;
    }

    if (most <= 0) {
        io_end(source);
        net_last_status = NET_DONE;
        return NULL;
    }

    char buffer[65536];
    if (most > (int64_t)sizeof buffer) {
        most = sizeof buffer;
    }

    int64_t got = source->kind == SOURCE_PIPE ? pipe_read(at, buffer, most) : socket_read(at, buffer, most);
    if (got == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    return net_bytes(buffer, net_result(got), type);
}

// Up to 'most' bytes read to 'into', how many: 0 at the end of what the
// other end sends; or 0, with net_status saying whether it would block or
// failed. The caller has made the bytes its own to write.
int64_t sable_net_read_into(int64_t handle, char *into, int64_t most) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    if (most <= 0) {
        io_end(source);
        net_last_status = NET_DONE;
        return 0;
    }

    int64_t got = source->kind == SOURCE_PIPE ? pipe_read(at, into, most) : socket_read(at, into, most);
    if (got == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    int64_t result = net_result(got);
    return result > 0 ? result : 0;
}

// Some of the bytes written, how many; or 0, with net_status saying
// whether it would block or failed. A slice reaches the runtime as its
// buffer, where it starts, and its count.
int64_t sable_net_write(int64_t handle, const SableArray *buffer, int64_t start, int64_t count) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    if (count == 0) {
        io_end(source);
        net_last_status = NET_DONE;
        return 0;
    }

    const void *bytes = slice_bytes(buffer, start);
    int64_t sent = source->kind == SOURCE_PIPE ? pipe_write(at, bytes, count) : socket_write(at, bytes, count);
    if (sent == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(sent) < 0 ? 0 : sent;
}

// Up to 'size' bytes that have come copied to the address 'into' and left to be
// read, how many: 0 at the end of what the other end sends; or 0, with
// net_status saying whether it would block or failed. Integers alone, as
// below.
int64_t sable_net_peek(int64_t handle, int64_t into, int64_t size) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    if (size <= 0) {
        io_end(source);
        net_last_status = NET_DONE;
        return 0;
    }

    int64_t got = socket_peek(at, (void *)(intptr_t)into, size);
    if (got == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    return net_result(got) < 0 ? 0 : got;
}

// Some of the bytes of 'count' parts written, one part after the other, how
// many: what sable_net_write does for one. 'parts' is the address of that many
// NetParts, none of them empty, 1 to NET_PARTS_MOST.
int64_t sable_net_write_parts(int64_t handle, int64_t parts, int64_t count) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    // No more at once than every system counts.
    NetPart now[NET_PARTS_MOST];
    int64_t left = INT32_MAX;
    int given = 0;
    while (given < count && given < NET_PARTS_MOST && left > 0) {
        now[given] = ((const NetPart *)(intptr_t)parts)[given];
        if (now[given].size > left) {
            now[given].size = left;
        }

        left -= now[given].size;
        given++;
    }

    int64_t sent = socket_write_parts(at, now, given);
    if (sent == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(sent) < 0 ? 0 : sent;
}

// Bytes and descriptors over a Unix domain socket (SCM_RIGHTS). What these
// take is integers alone, addresses among them, so that the library's
// '@builtin's of them need no entry in the compiler's table.
//
// Some of the bytes written, how many, the descriptors gone with the first
// of them; or 0, and no descriptor gone, with net_status saying whether it
// would block or failed. 'descriptors' is the address of as many C ints.
int64_t sable_net_write_descriptors(int64_t handle, int64_t bytes, int64_t size, int64_t descriptors, int64_t count) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    int64_t sent = socket_write_descriptors(at, (const void *)(intptr_t)bytes, size, (const int32_t *)(intptr_t)descriptors, count > INT32_MAX ? INT32_MAX : (int)count);
    if (sent == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(sent) < 0 ? 0 : sent;
}

// The descriptors that came with what this thread last read, for
// sable_net_take_descriptor to give out.
static _Thread_local int32_t net_descriptors[NET_DESCRIPTORS_ROOM];
static _Thread_local int net_descriptors_count, net_descriptors_taken;

// Up to 'size' bytes read to the address 'into', how many: 0 at the end of
// what the other end sends; or 0, with net_status saying whether it would
// block or failed. The descriptors that came with them are
// sable_net_take_descriptor's to give, every one of which the caller takes
// before it calls anything else: also where not all that were sent could be
// received, which is a failure, NET_ERROR_TOO_LONG. Of a datagram,
// sable_net_address and sable_net_path say whom it is from, as they do of
// sable_net_receive's.
int64_t sable_net_read_descriptors(int64_t handle, int64_t into, int64_t size) {
    net_descriptors_count = net_descriptors_taken = 0;
    memset(&net_last_address, 0, sizeof net_last_address);
    net_last_truncated = false;
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    if (size <= 0) {
        io_end(source);
        net_last_status = NET_DONE;
        return 0;
    }

    bool lost;
    int64_t got = socket_read_descriptors(at, (void *)(intptr_t)into, size, net_descriptors, NET_DESCRIPTORS_ROOM, &net_descriptors_count, &lost, &net_last_address, &net_last_truncated);
    if (got == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    if (got >= 0 && lost) {
        net_last_failure.kind = NET_ERROR_TOO_LONG;
        net_last_failure.code = 0;
        got = IO_FAILED;
    }

    return net_result(got) < 0 ? 0 : got;
}

// The next of the descriptors that came with what was last read, the
// caller's to close from now on; -1 once there is none.
int64_t sable_net_take_descriptor(void) {
    return net_descriptors_taken < net_descriptors_count ? net_descriptors[net_descriptors_taken++] : -1;
}

// The bytes at an address sent to the Unix socket at a path, whose bytes are
// at an address too, as the descriptor of a file of memory that holds them: how
// many; or 0, with net_status saying how it went.
int64_t sable_net_send_memory(int64_t handle, int64_t bytes, int64_t size, int64_t path, int64_t path_length) {
    PlatformAddress address;
    memset(&address, 0, sizeof address);
    address.family = NET_UNIX;
    if (path_length > (int64_t)sizeof address.path) {
        net_last_status = NET_FAILED;
        net_last_failure.kind = NET_ERROR_INVALID;
        net_last_failure.code = 0;
        return 0;
    }

    memcpy(address.path, (const void *)(intptr_t)path, (size_t)path_length);
    address.path_length = (size_t)path_length;
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    int64_t sent = socket_send_memory(at, (const void *)(intptr_t)bytes, size, &address);
    if (sent == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(sent) < 0 ? 0 : sent;
}

// A datagram sent: how many bytes; or 0, with net_status saying how it went.
int64_t sable_net_send(int64_t handle, const SableArray *buffer, int64_t start, int64_t count, int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, const SableString *path, int64_t segment) {
    PlatformAddress address;
    if (!net_make_address(&address, family, high, low, scope, port, path)) {
        return 0;
    }

    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    int64_t sent = socket_send_to(at, count == 0 ? (const void *)"" : slice_bytes(buffer, start), count, &address, source->ecn, segment > 0 && segment < count ? segment : 0);
    if (sent == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(sent) < 0 ? 0 : sent;
}

// A datagram received, no more of it than 'most', and whom it is from; or
// none, with net_status saying how it went.
SableArray *sable_net_receive(int64_t handle, int64_t most, const SableMetadata *type) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return NULL;
    }

    char buffer[65536];
    most = most < 0 ? 0 : most > (int64_t)sizeof buffer ? (int64_t)sizeof buffer : most;
    net_last_ecn = source->ecn;
    net_last_segment = source->coalesce;
    int64_t got = io_take_failure(source) ? IO_FAILED : socket_receive(at, buffer, most, &net_last_address, &net_last_truncated, &net_last_ecn, &net_last_segment);
    if (got == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    return net_bytes(buffer, net_result(got), type);
}

// A datagram received to 'into', no more of it than 'most' bytes, how
// many, and whom it is from, as sable_net_receive has it; or 0, with
// net_status saying how it went. The caller has made the bytes its own to
// write.
int64_t sable_net_receive_into(int64_t handle, char *into, int64_t most) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    net_last_ecn = source->ecn;
    net_last_segment = source->coalesce;
    int64_t got = io_take_failure(source) ? IO_FAILED : socket_receive(at, into, most < 0 ? 0 : most, &net_last_address, &net_last_truncated, &net_last_ecn, &net_last_segment);
    if (got == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    int64_t result = net_result(got);
    return result > 0 ? result : 0;
}

// The datagrams sent one by one, as a system with no sendmmsg sends them:
// how many went before one would block or failed; IO_WOULD_BLOCK or the
// failure if none did.
static int64_t socket_send_each(PlatformSocket socket, const char *bytes, const int64_t *sizes, int64_t count, const PlatformAddress *address, uint8_t ecn) {
    int64_t at = 0;
    for (int64_t i = 0; i < count; i++) {
        int64_t sent = socket_send_to(socket, bytes + at, sizes[i], address, ecn, 0);
        if (sent < 0) {
            return i > 0 ? i : sent;
        }

        at += sizes[i];
    }

    return count;
}

// The datagrams waiting received one by one, as a system with no recvmmsg
// receives them: how many came before one would block or failed.
static int64_t socket_receive_each(PlatformSocket socket, char *bytes, int64_t slot, int64_t most, NetReceived *received, bool *failed) {
    bool askEcn = received[0].ecn != 0;
    int64_t askSegment = received[0].segment;
    for (int64_t i = 0; i < most; i++) {
        received[i].ecn = askEcn ? 1 : 0;
        received[i].segment = askSegment;
        int64_t got = socket_receive(socket, bytes + i * slot, slot, &received[i].from, &received[i].truncated, &received[i].ecn, &received[i].segment);
        if (got < 0) {
            *failed = i > 0 && got != IO_WOULD_BLOCK;
            return i > 0 ? i : got;
        }

        received[i].count = got;
    }

    return most;
}

#if !defined(__linux__) || defined(__wasi__)
static int64_t socket_send_many(PlatformSocket socket, const char *bytes, const int64_t *sizes, int64_t count, const PlatformAddress *address, uint8_t ecn) {
    return socket_send_each(socket, bytes, sizes, count > NET_MANY_MOST ? NET_MANY_MOST : count, address, ecn);
}

static int64_t socket_receive_many(PlatformSocket socket, char *bytes, int64_t slot, int64_t most, NetReceived *received, bool *failed) {
    return socket_receive_each(socket, bytes, slot, most > NET_MANY_MOST ? NET_MANY_MOST : most, received, failed);
}
#endif

// Datagrams sent to the address, of 'sizes' bytes each, back to back in the
// bytes: how many went, in one call where the system can; or 0, with
// net_status saying how it went.
int64_t sable_net_send_many(int64_t handle, const SableArray *buffer, int64_t start, int64_t count, const SableArray *sizesBuffer, int64_t sizesStart, int64_t sizesCount, int64_t family, int64_t high, int64_t low, int64_t scope, int64_t port, const SableString *path) {
    const int64_t *sizes = sizesCount == 0 ? NULL : (const int64_t *)(void *)sizesBuffer->elements + sizesStart;
    int64_t total = 0;
    for (int64_t i = 0; i < sizesCount; i++) {
        if (sizes[i] < 0 || sizes[i] > count - total) {
            net_last_status = NET_FAILED;
            net_last_failure.kind = NET_ERROR_INVALID;
            net_last_failure.code = 0;
            return 0;
        }

        total += sizes[i];
    }

    if (sizesCount == 0) {
        net_last_status = NET_DONE;
        return 0;
    }

    PlatformAddress address;
    if (!net_make_address(&address, family, high, low, scope, port, path)) {
        return 0;
    }

    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    int64_t sent = socket_send_many(at, count == 0 ? "" : (const char *)slice_bytes(buffer, start), sizes, sizesCount, &address, source->ecn);
    if (sent == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(sent) < 0 ? 0 : sent;
}

// What sable_net_receive_many received, for sable_net_received to give out.
static _Thread_local NetReceived net_received[NET_MANY_MOST];
static _Thread_local int64_t net_received_count;

// Datagrams received into 'into', each into a slot of 'slot' bytes of the
// 'length' it has, as many as are waiting and fit, in one call where the
// system can: how many; or 0, with net_status saying how it went. Each one's
// count and source is sable_net_received's. The caller has made the bytes
// its own to write.
int64_t sable_net_receive_many(int64_t handle, char *into, int64_t length, int64_t slot) {
    net_received_count = 0;
    int64_t most = slot <= 0 ? 0 : length / slot;
    if (most <= 0) {
        net_last_status = NET_FAILED;
        net_last_failure.kind = NET_ERROR_INVALID;
        net_last_failure.code = 0;
        return 0;
    }

    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    net_received[0].ecn = source->ecn;
    net_received[0].segment = source->coalesce;
    bool failed = false;
    int64_t got = io_take_failure(source) ? IO_FAILED : socket_receive_many(at, into, slot, most, net_received, &failed);
    if (failed) {
        io_hold_failure(source, net_last_failure);
    }

    if (got == IO_WOULD_BLOCK) {
        io_would_block(source, 0, ticks);
    }

    io_end(source);
    int64_t result = net_result(got);
    net_received_count = result > 0 ? result : 0;
    return net_received_count;
}

// Of what sable_net_receive_many received, the one of the index made the
// last call's — its source net_address's, its truncation, codepoint and
// segment size net_address(5...7)'s — and its count; -1 for none.
int64_t sable_net_received(int64_t index) {
    if (index < 0 || index >= net_received_count) {
        return -1;
    }

    NetReceived *one = &net_received[index];
    net_last_address = one->from;
    net_last_truncated = one->truncated;
    net_last_ecn = one->ecn;
    net_last_segment = one->segment;
    return one->count;
}

// Its own address, or its peer's, kept for net_address.
bool sable_net_name(int64_t handle, bool peer) {
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, NULL);
    if (source == NULL) {
        net_closed();
        return false;
    }

    bool known = socket_name(at, peer, &net_last_address);
    io_end(source);
    net_last_status = known ? NET_DONE : NET_FAILED;
    return known;
}

bool sable_net_set_option(int64_t handle, int64_t option, int64_t value) {
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, NULL);
    if (source == NULL) {
        net_closed();
        return false;
    }

    bool done = socket_set_option(at, (int)option, value);
    if (done && option == NET_OPTION_ECN) {
        source->ecn = (uint8_t)(4 | value);
    }

    if (done && option == NET_OPTION_COALESCE) {
        source->coalesce = value != 0;
    }

    io_end(source);
    net_last_status = done ? NET_DONE : NET_FAILED;
    return done;
}

// The option's value, net_status saying whether it was known.
int64_t sable_net_option(int64_t handle, int64_t option) {
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, NULL);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    int64_t value = 0;
    bool done = socket_get_option(at, (int)option, &value);
    io_end(source);
    net_last_status = done ? NET_DONE : NET_FAILED;
    return value;
}

bool sable_net_membership(int64_t handle, bool join, int64_t family, int64_t high, int64_t low, int64_t index) {
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, NULL);
    if (source == NULL) {
        net_closed();
        return false;
    }

    PlatformAddress group;
    memset(&group, 0, sizeof group);
    group.family = (int)family;
    group.high = (uint64_t)high;
    group.low = (uint64_t)low;
    bool done = socket_membership(at, join, &group, (uint32_t)index);
    io_end(source);
    net_last_status = done ? NET_DONE : NET_FAILED;
    return done;
}

// The file's bytes from the offset, up to 'count', sent on the connection
// by the system (sendfile): how many; or 0, with net_status saying whether
// it would block or failed — NET_ERROR_UNSUPPORTED where the system cannot,
// and the library copies the bytes itself.
int64_t sable_net_send_file(int64_t handle, int64_t file, int64_t offset, int64_t count) {
    uint64_t ticks;
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 1, &ticks);
    if (source == NULL) {
        net_closed();
        return 0;
    }

    if (count <= 0) {
        io_end(source);
        net_last_status = NET_DONE;
        return 0;
    }

    if (source->kind != SOURCE_SOCKET) {
        io_end(source);
        net_last_status = NET_FAILED;
        net_last_failure.kind = NET_ERROR_UNSUPPORTED;
        net_last_failure.code = 0;
        return 0;
    }

    int64_t sent = socket_send_file(at, (PlatformFile)file, offset, count);
    if (sent == IO_WOULD_BLOCK) {
        io_would_block(source, 1, ticks);
    }

    io_end(source);
    return net_result(sent) < 0 ? 0 : sent;
}

// A socket the process was given open, as systemd's socket activation gives
// one, watched from now on: its handle; or 0, with net_error saying why
// (NET_ERROR_INVALID: not one of the kind, and left as it was). 'given' is
// the descriptor, and in the bits above its 32 the kind (NET_ADOPT_): 0, a
// TCP listener, is the descriptor alone. What a UDP socket was asked to tell
// of its datagrams, which its source keeps, the system is asked for.
int64_t sable_net_adopt(int64_t given) {
    int kind = (int)(given >> 32);
    int64_t handle = net_open(socket_adopt((int)(given & 0x7FFFFFFF), kind), REACTOR_READABLE | REACTOR_WRITABLE);
    PlatformSocket at;
    IoSource *source = handle != 0 && kind == NET_ADOPT_UDP ? io_begin(handle, &at, 0, NULL) : NULL;
    if (source != NULL) {
        // One the system cannot say is taken to be off.
        int64_t value;
        if (socket_get_option(at, NET_OPTION_ECN, &value) && value >= 0) {
            source->ecn = (uint8_t)(4 | value);
        }

        if (socket_get_option(at, NET_OPTION_COALESCE, &value)) {
            source->coalesce = value != 0;
        }

        io_end(source);
    }

    return handle;
}

// The socket's descriptor, the caller's to close, and its handle closed as by
// sable_net_close: nonblocking still, and closed on exec. Or -1, with
// net_error saying why: NET_ERROR_UNSUPPORTED, the socket left as it was,
// where sable_net_adopt takes none.
int64_t sable_net_give(int64_t handle) {
#if defined(_WIN32) || defined(__wasi__)
    (void)handle;
    net_last_status = NET_FAILED;
    net_last_failure.kind = NET_ERROR_UNSUPPORTED;
    net_last_failure.code = 0;
    return -1;
#else
    PlatformSocket given = io_source_end(handle, true);
    if (given < 0) {
        net_closed();
        return -1;
    }

    net_last_status = NET_DONE;
    return given;
#endif
}

// No more written: the other end reads to its end. Or no more read.
void sable_net_shutdown(int64_t handle, bool writing) {
    PlatformSocket at;
    IoSource *source = io_begin(handle, &at, 0, NULL);
    if (source != NULL) {
        if (source->kind == SOURCE_SOCKET) {
            socket_shutdown(at, writing);
        }

        io_end(source);
    }
}

void sable_net_close(int64_t handle) {
    io_source_close(handle);
}

// ---- Looking names up -----------------------------------------------------------

// The system's resolver waits, and cannot be told to stop: a lookup runs on
// a thread of its own, and one whose caller has gone — canceled, or out of
// time — is left to finish there, what it finds dropped. No more than so
// many run at once, and the others wait their turn.
enum { LOOKUPS_MOST = 32 };

typedef struct Lookup {
    struct Lookup *next;
    int64_t references; // the caller's, and the thread's
    int64_t event;      // told once it is done
    int family;
    bool done;          // under lookups_lock
    bool dropped;       // its caller has gone
    PlatformAddress *addresses;
    int count;          // or -1, and why
    NetFailure failure;
    bool reverse;       // the name of 'address' looked for, into 'name'
    PlatformAddress address;
    char *name;
    char host[];
} Lookup;

static SpinLock lookups_lock;
static Lookup *lookups_head, *lookups_tail;
static int lookups_running;

static void lookup_release(Lookup *lookup) {
    if (__atomic_sub_fetch(&lookup->references, 1, __ATOMIC_ACQ_REL) == 0) {
        free(lookup->addresses);
        free(lookup->name);
        free(lookup);
    }
}

static void lookup_main(void *argument) {
    (void)argument;
    for (;;) {
        spin_lock(&lookups_lock);
        Lookup *lookup = lookups_head;
        if (lookup == NULL) {
            lookups_running--;
            spin_unlock(&lookups_lock);
            return;
        }

        lookups_head = lookup->next;
        if (lookups_head == NULL) {
            lookups_tail = NULL;
        }

        bool dropped = lookup->dropped;
        spin_unlock(&lookups_lock);
        if (!dropped) {
            PlatformAddress *addresses = NULL;
            char *name = NULL;
            NetFailure failure = { NET_ERROR_OTHER, 0 };
            int count = 0;
            if (lookup->reverse) {
                count = host_name_of(&lookup->address, &name, &failure) < 0 ? -1 : 1;
            } else {
                count = host_resolve(lookup->host, lookup->family, &addresses, &failure);
            }

            spin_lock(&lookups_lock);
            lookup->addresses = addresses;
            lookup->name = name;
            lookup->count = count;
            lookup->failure = failure;
            lookup->done = true;
            spin_unlock(&lookups_lock);
            // Closed since, its event names nothing.
            io_event(lookup->event);
        }

        lookup_release(lookup);
    }
}

#if PLATFORM_THREADS
// No thread could be started: what waits is another's that runs, or, when
// none does, has failed.
static void lookups_without_thread(void) {
    spin_lock(&lookups_lock);
    Lookup *lookup = --lookups_running > 0 ? NULL : lookups_head;
    if (lookup != NULL) {
        lookups_head = lookups_tail = NULL;
    }

    for (Lookup *at = lookup; at != NULL; at = at->next) {
        at->count = -1;
        at->failure = (NetFailure) { NET_ERROR_TRY_LATER, 0 };
        at->done = true;
    }

    spin_unlock(&lookups_lock);
    while (lookup != NULL) {
        Lookup *next = lookup->next;
        io_event(lookup->event);
        lookup_release(lookup);
        lookup = next;
    }
}
#endif

// Tests alone: what the next lookup this thread begins comes to, the system
// asked nothing. How long that takes, and what it says, is not the machine's
// to provoke.
enum {
    LOOKUP_ASKED = 0,       // the system, as ever
    LOOKUP_NEVER_DONE = -1, // waited for until its caller has gone
    LOOKUP_FINDS_NONE = -2,
    LOOKUP_FINDS_ONE = -3,  // 192.0.2.1, twice, and an address of no family known here; no name
};                          // or it fails, of a NET_ERROR_ kind

static _Thread_local int64_t lookup_answer;

void sable_net_answer_lookup_for_tests(int64_t answer) {
    lookup_answer = answer;
}

static void lookup_answered(Lookup *lookup, int64_t answer) {
    if (answer == LOOKUP_NEVER_DONE) {
        return;
    }

    if (answer == LOOKUP_FINDS_ONE) {
        lookup->addresses = calloc(3, sizeof *lookup->addresses);
        if (lookup->addresses == NULL) {
            sable_trap("out of memory");
        }

        for (int i = 0; i < 2; i++) {
            lookup->addresses[i].family = 4;
            lookup->addresses[i].low = 0xC0000201;
        }

        lookup->count = 3;
    } else if (answer != LOOKUP_FINDS_NONE) {
        lookup->count = -1;
        lookup->failure = (NetFailure) { (int)answer, 0 };
    }

    lookup->done = true;
}

// The lookup queued, and a thread started for it if fewer than the most
// run: the lookup, to be ended once with net_resolve_end; or 0.
static int64_t lookup_start(Lookup *lookup) {
    lookup->references = 2;
    lookup->event = io_event_open(false);
    if (lookup->event == 0) {
        free(lookup);
        net_last_status = NET_FAILED;
        net_last_failure.kind = NET_ERROR_UNSUPPORTED;
        net_last_failure.code = 0;
        return 0;
    }

    int64_t answer = lookup_answer;
    if (answer != LOOKUP_ASKED) {
        lookup_answer = LOOKUP_ASKED;
        lookup->references = 1; // no thread's
        lookup_answered(lookup, answer);
        net_last_status = NET_DONE;
        return (int64_t)(intptr_t)lookup;
    }

    spin_lock(&lookups_lock);
    if (lookups_tail != NULL) {
        lookups_tail->next = lookup;
    } else {
        lookups_head = lookup;
    }

    lookups_tail = lookup;
    bool more = lookups_running < LOOKUPS_MOST;
    lookups_running += more ? 1 : 0;
    spin_unlock(&lookups_lock);
#if PLATFORM_THREADS
    if (more && !thread_start(lookup_main, NULL)) {
        lookups_without_thread();
    }
#else
    // One thread (WASI without threads): the lookup is made here, and waits,
    // as the blocking pool's work does.
    if (more) {
        lookup_main(NULL);
    }
#endif

    net_last_status = NET_DONE;
    return (int64_t)(intptr_t)lookup;
}

// The host's addresses looked for, of the family (0: any).
int64_t sable_net_resolve(const SableString *host, int64_t family) {
    Lookup *lookup = calloc(1, sizeof *lookup + (size_t)host->length + 1);
    if (lookup == NULL) {
        sable_trap("out of memory");
    }

    memcpy(lookup->host, host->bytes, (size_t)host->length);
    lookup->family = (int)family;
    return lookup_start(lookup);
}

// The name of an IP address looked for (reverse DNS): a lookup as
// net_resolve's, which finds one name or none. Integers alone, so that the
// library's '@builtin' of it needs no entry in the compiler's table.
int64_t sable_net_resolve_name(int64_t family, int64_t high, int64_t low, int64_t scope) {
    Lookup *lookup = calloc(1, sizeof *lookup + 1);
    if (lookup == NULL) {
        sable_trap("out of memory");
    }

    lookup->reverse = true;
    lookup->address.family = (int)family;
    lookup->address.high = (uint64_t)high;
    lookup->address.low = (uint64_t)low;
    lookup->address.scope = (uint32_t)scope;
    return lookup_start(lookup);
}

// The name a lookup of net_resolve_name found, as many of its bytes as fit
// written at 'address': how many it has, or 0 for none.
int64_t sable_net_resolved_name(int64_t handle, int64_t address, int64_t capacity) {
    Lookup *lookup = (Lookup *)(intptr_t)handle;
    spin_lock(&lookups_lock);
    const char *name = lookup->done ? lookup->name : NULL;
    spin_unlock(&lookups_lock);
    if (name == NULL) {
        return 0;
    }

    int64_t count = (int64_t)strlen(name);
    memcpy((void *)(intptr_t)address, name, (size_t)(count < capacity ? count : capacity));
    return count;
}

// What to wait for, for it to be done.
int64_t sable_net_resolve_event(int64_t handle) {
    return ((Lookup *)(intptr_t)handle)->event;
}

// How many addresses it found, with net_status as a socket's calls have it.
int64_t sable_net_resolved(int64_t handle) {
    Lookup *lookup = (Lookup *)(intptr_t)handle;
    spin_lock(&lookups_lock);
    bool done = lookup->done;
    spin_unlock(&lookups_lock);
    net_last_status = !done ? NET_WOULD_BLOCK : lookup->count < 0 ? NET_FAILED : NET_DONE;
    if (done && lookup->count < 0) {
        net_last_failure = lookup->failure;
    }

    return done && lookup->count > 0 ? lookup->count : 0;
}

// One of the addresses found, kept for net_address.
void sable_net_resolved_take(int64_t handle, int64_t index) {
    net_last_address = ((Lookup *)(intptr_t)handle)->addresses[index];
}

// The kind of a failure of the resolver's, for the tests: what it says is not
// the machine's to provoke.
int64_t sable_net_resolver_kind_for_tests(int64_t error, int64_t number) {
    return resolver_failure((int)error, (int)number).kind;
}

void sable_net_resolve_end(int64_t handle) {
    Lookup *lookup = (Lookup *)(intptr_t)handle;
    spin_lock(&lookups_lock);
    lookup->dropped = true;
    spin_unlock(&lookups_lock);
    io_source_close(lookup->event);
    lookup_release(lookup);
}

// ---- Interfaces -----------------------------------------------------------------

// The interfaces as they were when last asked for, by this thread.
static _Thread_local PlatformInterface *net_interfaces;
static _Thread_local int net_interface_count;

// How many rows there are, an interface's for each of its addresses; or -1.
// Until it is asked for again with false, which frees them.
int64_t sable_net_interfaces(bool list) {
    free(net_interfaces);
    net_interfaces = NULL;
    net_interface_count = 0;
    if (list) {
        net_interface_count = interfaces_list(&net_interfaces);
        net_last_status = net_interface_count < 0 ? NET_FAILED : NET_DONE;
    }

    return net_interface_count < 0 ? -1 : net_interface_count;
}

// Whether the row is one of those listed: a program may ask for any.
static bool net_interface_listed(int64_t row) {
    return row >= 0 && row < net_interface_count;
}

// Empty for a row that is not there.
SableString *sable_net_interface_name(int64_t row) {
    // Any bytes but a few on Linux, text or not.
    return make_ctext(net_interface_listed(row) ? net_interfaces[row].name : "");
}

// A part of the row: 0 the interface's index, 1 its flags, 2 its MTU, 3 its
// hardware address, 4 its address's prefix length; 5, its address is kept
// for net_address, and its family given. 0 for a row that is not there, and
// no address kept.
int64_t sable_net_interface(int64_t row, int64_t part) {
    if (!net_interface_listed(row)) {
        return 0;
    }

    const PlatformInterface *at = &net_interfaces[row];
    switch (part) {
        case 0: return at->index;
        case 1: return at->flags;
        case 2: return at->mtu;
        case 3: return at->hardware;
        case 4: return at->prefix;
        default: net_last_address = at->address; return at->address.family;
    }
}

int64_t sable_net_interface_index(const SableString *name) {
    char text[256];
    if (name->length == 0 || name->length >= (int64_t)sizeof text || memchr(name->bytes, '\0', (size_t)name->length) != NULL) {
        return 0;
    }

    memcpy(text, name->bytes, (size_t)name->length);
    text[name->length] = '\0';
    return interface_index(text);
}
