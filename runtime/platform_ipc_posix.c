// The Sable runtime's pipes, local streams, shared memory, serial ports,
// ping and network statistics for POSIX systems: what platform.h says,
// under "Pipes, local streams, shared memory and serial ports" and "Ping,
// raw sockets, changes and statistics". Part of platform_posix.c, after
// platform_process_posix.c, whose pipes these are.

#include <semaphore.h>
#include <sys/file.h>
#include <termios.h>
#if defined(__linux__)
#include <linux/errqueue.h>
#include <linux/netlink.h>
#include <linux/rtnetlink.h>
#include <linux/serial.h>
#elif !SABLE_IOS
#include <net/route.h>
#include <netinet/ip.h>
#include <netinet/tcp_var.h>
#include <netinet/udp.h>
#include <netinet/udp_var.h>
#endif

// Why the last call failed, as net_last_failure has it: a name another
// has already, and the rest as a socket's.
static int ipc_fail_with(int code) {
    net_last_failure.code = code;
    net_last_failure.kind = code == EEXIST ? NET_ERROR_EXISTS : code == ENXIO || code == ENODEV ? NET_ERROR_NOT_FOUND : socket_error_kind(code);
    return IO_FAILED;
}

static int ipc_fail(void) {
    return ipc_fail_with(errno);
}

// ---- Pipes -----------------------------------------------------------------

static bool os_pipe(int children, intptr_t ends[2]) {
    int fds[2];
    pthread_mutex_lock(&spawn_lock);
    bool made = make_pipe(fds);
    int code = errno;
    pthread_mutex_unlock(&spawn_lock);
    if (!made) {
        ipc_fail_with(code);
        return false;
    }

    // A child's end blocks, as a program's streams do; this program's does not.
    for (int i = 0; i < 2; i++) {
        if ((children & (1 << i)) == 0 && !make_nonblocking(fds[i])) {
            ipc_fail();
            close(fds[0]);
            close(fds[1]);
            return false;
        }

        ends[i] = fds[i];
    }

    return true;
}

static void handle_close(PlatformHandle handle) {
    if (handle >= 0) {
        close((int)handle);
    }
}

static bool fifo_make(const char *path, int permissions) {
    if (mkfifo(path, (mode_t)permissions) != 0) {
        ipc_fail();
        return false;
    }

    return true;
}

static PlatformPipe fifo_open(const char *path, bool writes) {
    int fd;
    do {
        fd = open(path, (writes ? O_WRONLY : O_RDONLY) | O_NONBLOCK | O_CLOEXEC);
    } while (fd < 0 && errno == EINTR);
    if (fd < 0) {
        return errno == ENXIO ? IO_WOULD_BLOCK : ipc_fail();
    }

    struct stat info;
    if (fstat(fd, &info) != 0 || !S_ISFIFO(info.st_mode) || !make_nonblocking(fd)) {
        close(fd);
        return ipc_fail_with(EINVAL);
    }

    return fd;
}

// ---- Local streams -------------------------------------------------------------

// A directory of this user's: there, a directory, its own, and closed to
// everyone else.
static bool is_own_directory(const char *path) {
    struct stat info;
    return lstat(path, &info) == 0 && S_ISDIR(info.st_mode) && info.st_uid == getuid() && (info.st_mode & 077) == 0;
}

// By the user's number alone, not $XDG_RUNTIME_DIR, which a login session
// has and a cron job or a service of the same user has not: they would not
// find each other's.
static char *local_directory(bool any) {
    if (any) {
        return copy_text("/tmp");
    }

    char path[64];
    snprintf(path, sizeof path, "/tmp/sable-%lu", (unsigned long)getuid());
    if (mkdir(path, 0700) != 0 && errno != EEXIST) {
        ipc_fail();
        return NULL;
    }

    // Made by another user first, or opened to others: not used.
    if (!is_own_directory(path)) {
        ipc_fail_with(EACCES);
        return NULL;
    }

    return copy_text(path);
}

// The number of the group of the name, or IO_FAILED. The room for its record
// starts at 'room', of which the tests give a few bytes, or for 0 at what the
// system says is usual, and grows (account_find). Not static, for them
// (LocalStreamTests).
int64_t sable_ipc_group_id(const char *name, int64_t room) {
    long usual = room > 0 ? (long)room : sysconf(_SC_GETGR_R_SIZE_MAX);
    Account account;
    int code = account_find(true, name, -1, usual > 0 ? (size_t)usual : 4096, &account);
    free(account.name);
    return account.id >= 0 ? account.id : ipc_fail_with(code != 0 ? code : ENXIO);
}

static bool local_share(const char *path, const char *group) {
    int64_t id = sable_ipc_group_id(group, 0);
    if (id < 0) {
        return false;
    }

    // Another's group, of which this user is no member: EPERM.
    if (chown(path, (uid_t)-1, (gid_t)id) != 0 || chmod(path, 0660) != 0) {
        ipc_fail();
        return false;
    }

    return true;
}

// Local streams are Unix domain sockets here (Sable.Net's): no named pipes.
static PlatformPipe local_listen(const char *name, int flags, const char *group, bool first) {
    (void)name;
    (void)flags;
    (void)group;
    (void)first;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static PlatformHandle local_presence(const char *name, int flags, const char *group) {
    (void)name;
    (void)flags;
    (void)group;
    return -1;
}

static void local_absent(PlatformHandle presence) {
    (void)presence;
}

static int local_accept(PlatformPipe pipe) {
    (void)pipe;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static PlatformPipe local_writer(PlatformPipe pipe) {
    (void)pipe;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static PlatformPipe local_connect(const char *name, int flags) {
    (void)name;
    (void)flags;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static int64_t local_message_part(PlatformPipe pipe, bool *more) {
    (void)pipe;
    *more = false;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
}

static int64_t local_peer_process(PlatformPipe pipe, bool server) {
    (void)pipe;
    (void)server;
    return -1;
}

// ---- Shared memory and semaphores -----------------------------------------------

#if defined(__ANDROID__)
// Bionic has no POSIX shared memory by name (Android's is ashmem, handed
// from process to process, not found by a name): unsupported there.
static int shm_open(const char *name, int flags, mode_t mode) {
    (void)name;
    (void)flags;
    (void)mode;
    errno = EOPNOTSUPP;
    return -1;
}

static int shm_unlink(const char *name) {
    (void)name;
    errno = EOPNOTSUPP;
    return -1;
}
#endif

// The name as shm_open and sem_open take it: '/' and the name, whose length
// the library has checked (macOS takes 31 bytes at most).
static void ipc_object_name(const char *name, char path[64]) {
    snprintf(path, 64, "/%s", name);
}

// The memory's size set, and on Linux its pages had: what makes a file of
// /dev/shm longer reserves nothing, and a page the file system has no room for
// (a container's has 64 MB) is a SIGBUS when it is first written.
static bool shared_resize(int fd, int64_t size) {
    if (ftruncate(fd, (off_t)size) != 0) {
        return false;
    }

#if defined(__linux__) && !defined(__ANDROID__)
    int code;
    do {
        code = posix_fallocate(fd, 0, (off_t)size);
    } while (code == EINTR);
    // A kernel, or a sandbox's, that reserves none for a file of the kind
    // leaves it as it was before.
    if (code != 0 && code != EOPNOTSUPP && code != ENOSYS) {
        errno = code;
        return false;
    }
#endif
    return true;
}

static PlatformHandle shared_open(const char *name, int64_t size, bool create, int64_t *actual) {
    char path[64];
    ipc_object_name(name, path);
    int fd;
    do {
        fd = shm_open(path, O_RDWR | (create ? O_CREAT | O_EXCL : 0), 0600);
    } while (fd < 0 && errno == EINTR);
    if (fd < 0) {
        return ipc_fail();
    }

    fcntl(fd, F_SETFD, FD_CLOEXEC);
    struct stat info;
    // Made with no size it is left without: macOS lets one be sized once.
    bool sized = (!create || size == 0 || shared_resize(fd, size)) && fstat(fd, &info) == 0;
    // Its maker makes the name, and gives it its size after: one that has
    // none yet is looked at again for half a second. What is empty still is
    // what a maker that ended between the two left.
    for (int tries = 0; sized && !create && info.st_size == 0 && tries < 100; tries++) {
        sable_time_sleep(tries < 20 ? 100000 : 6000000);
        sized = fstat(fd, &info) == 0;
    }

    if (!sized) {
        int code = errno;
        close(fd);
        if (create) {
            shm_unlink(path);
        }

        return ipc_fail_with(code);
    }

    // Made, it is the size asked for, though macOS gives it whole pages.
    *actual = create ? size : (int64_t)info.st_size;
    return fd;
}

static bool shared_remove(const char *name) {
    char path[64];
    ipc_object_name(name, path);
    if (shm_unlink(path) != 0) {
        ipc_fail();
        return false;
    }

    return true;
}

static PlatformHandle semaphore_open(const char *name, int64_t count, bool create) {
    if (count < 0 || count > SEM_VALUE_MAX) {
        return ipc_fail_with(EINVAL);
    }

    char path[64];
    ipc_object_name(name, path);
    sem_t *semaphore = create ? sem_open(path, O_CREAT | O_EXCL, 0600, (unsigned)count) : sem_open(path, 0);
    if (semaphore == SEM_FAILED) {
        return ipc_fail();
    }

    return (PlatformHandle)semaphore;
}

static int semaphore_try(PlatformHandle semaphore) {
    for (;;) {
        if (sem_trywait((sem_t *)semaphore) == 0) {
            return 1;
        }

        if (errno == EAGAIN) {
            return 0;
        }

        if (errno != EINTR) {
            ipc_fail();
            return -1;
        }
    }
}

// All of them or none: what would be too many is refused before any is given
// back, where the system says how many there are (macOS does not), and else,
// or where another process gave some back meanwhile, those given are taken
// again.
static bool semaphore_release(PlatformHandle semaphore, int64_t count) {
    sem_t *given = (sem_t *)semaphore;
    int64_t there = 0;
#if !defined(__APPLE__)
    int value;
    if (sem_getvalue(given, &value) == 0 && value > 0) {
        there = value;
    }
#endif
    if (count > (int64_t)SEM_VALUE_MAX - there) {
        ipc_fail_with(EOVERFLOW);
        return false;
    }

    for (int64_t i = 0; i < count; i++) {
        if (sem_post(given) != 0) {
            int code = errno;
            while (i > 0) {
                if (sem_trywait(given) == 0) {
                    i--;
                } else if (errno != EINTR) {
                    break;
                }
            }

            ipc_fail_with(code);
            return false;
        }
    }

    return true;
}

static void semaphore_close(PlatformHandle semaphore) {
    sem_close((sem_t *)semaphore);
}

static bool semaphore_remove(const char *name) {
    char path[64];
    ipc_object_name(name, path);
    if (sem_unlink(path) != 0) {
        ipc_fail();
        return false;
    }

    return true;
}

// flock's lock is the open file's: another opening of it, in this process
// or another, waits for it; and it goes with the process.
static PlatformHandle lock_try(const char *path) {
    for (;;) {
        int fd;
        do {
            fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0600);
        } while (fd < 0 && errno == EINTR);
        if (fd < 0) {
            return ipc_fail();
        }

        int result;
        do {
            result = flock(fd, LOCK_EX | LOCK_NB);
        } while (result != 0 && errno == EINTR);
        if (result != 0) {
            int code = errno;
            close(fd);
            return code == EWOULDBLOCK ? IO_WOULD_BLOCK : ipc_fail_with(code);
        }

        // One removed between the two calls locks out no one: the file of
        // the name is another by now. (What clears /tmp removes a file not
        // touched for days, so this one is touched.)
        struct stat info;
        if (fstat(fd, &info) == 0 && info.st_nlink == 0) {
            close(fd);
            continue;
        }

        futimens(fd, NULL);
        return fd;
    }
}

// ---- Serial ports --------------------------------------------------------------

#if !defined(__linux__) && !defined(IOSSIOSPEED)
#define IOSSIOSPEED _IOW('T', 2, speed_t)
#endif

#if defined(__linux__)
// A rate as termios names it; 0 for one it has no name for.
static speed_t serial_speed(int64_t baud) {
    static const struct {
        int64_t baud;
        speed_t speed;
    } speeds[] = {
        { 50, B50 }, { 75, B75 }, { 110, B110 }, { 134, B134 }, { 150, B150 }, { 200, B200 }, { 300, B300 }, { 600, B600 },
        { 1200, B1200 }, { 1800, B1800 }, { 2400, B2400 }, { 4800, B4800 }, { 9600, B9600 }, { 19200, B19200 },
        { 38400, B38400 }, { 57600, B57600 }, { 115200, B115200 }, { 230400, B230400 },
#ifdef B460800
        { 460800, B460800 }, { 500000, B500000 }, { 576000, B576000 }, { 921600, B921600 }, { 1000000, B1000000 },
        { 1152000, B1152000 }, { 1500000, B1500000 }, { 2000000, B2000000 }, { 2500000, B2500000 }, { 3000000, B3000000 },
        { 3500000, B3500000 }, { 4000000, B4000000 },
#endif
    };
    for (size_t i = 0; i < sizeof speeds / sizeof *speeds; i++) {
        if (speeds[i].baud == baud) {
            return speeds[i].speed;
        }
    }

    return 0;
}

// Any rate, by the kernel's termios2 and BOTHER (asm/termbits.h, which
// cannot be included with termios.h): its layout, and so TCGETS2's and
// TCSETS2's numbers, are asm-generic's on these machines alone.
#if defined(__x86_64__) || defined(__i386__) || defined(__aarch64__) || defined(__arm__) || defined(__riscv) || defined(__loongarch__)
#define SERIAL_TERMIOS2 1
typedef struct SerialTermios2 {
    unsigned int c_iflag, c_oflag, c_cflag, c_lflag;
    unsigned char c_line;
    unsigned char c_cc[19];
    unsigned int c_ispeed, c_ospeed;
} SerialTermios2;

enum { SERIAL_CBAUD = 0010017, SERIAL_BOTHER = 0010000, SERIAL_CIBAUD = 002003600000 };

static bool serial_set_rate(int fd, uint32_t baud) {
    SerialTermios2 mode;
    if (ioctl(fd, _IOR('T', 0x2A, SerialTermios2), &mode) != 0) {
        return false;
    }

    // The input's rate is the output's: CIBAUD clear.
    mode.c_cflag &= ~(unsigned int)(SERIAL_CBAUD | SERIAL_CIBAUD);
    mode.c_cflag |= SERIAL_BOTHER;
    mode.c_ispeed = baud;
    mode.c_ospeed = baud;
    return ioctl(fd, _IOW('T', 0x2B, SerialTermios2), &mode) == 0;
}

// The rate the port has, or 0 where the system does not say.
static int64_t serial_rate(int fd) {
    SerialTermios2 mode;
    return ioctl(fd, _IOR('T', 0x2A, SerialTermios2), &mode) == 0 ? (int64_t)mode.c_ospeed : 0;
}
#else
#define SERIAL_TERMIOS2 0
static bool serial_set_rate(int fd, uint32_t baud) {
    (void)fd;
    (void)baud;
    errno = EINVAL;
    return false;
}

static int64_t serial_rate(int fd) {
    (void)fd;
    return 0;
}
#endif
#endif

// Whether the port took the settings asked for: tcsetattr succeeds where any
// of them could be made, and a driver leaves those it lacks as they were.
static bool serial_took(int fd, const struct termios *asked) {
    struct termios now;
    if (tcgetattr(fd, &now) != 0) {
        return false;
    }

    tcflag_t frame = CSIZE | PARENB | CSTOPB | CRTSCTS;
    if (asked->c_cflag & PARENB) {
        frame |= PARODD;
#ifdef CMSPAR
        frame |= CMSPAR;
#endif
    }

    if (((now.c_cflag ^ asked->c_cflag) & frame) != 0 || ((now.c_iflag ^ asked->c_iflag) & (IXON | IXOFF)) != 0) {
        errno = EINVAL;
        return false;
    }

    return true;
}

// Whether a rate is as good as the one asked for: a driver makes the nearest
// its clock divides to, and a frame is still read right 3 % off.
static bool serial_rate_near(int64_t rate, int64_t asked) {
    int64_t off = rate < asked ? asked - rate : rate - asked;
    return off * 100 <= asked * 3;
}

static bool serial_configure(PlatformPipe port, const SerialSettings *settings) {
    int fd = (int)port;
    struct termios mode;
    if (tcgetattr(fd, &mode) != 0) {
        ipc_fail();
        return false;
    }

    cfmakeraw(&mode);
    mode.c_cflag |= CLOCAL | CREAD;
    mode.c_cflag &= ~(tcflag_t)(CSIZE | PARENB | PARODD | CSTOPB | CRTSCTS);
#ifdef CMSPAR
    mode.c_cflag &= ~(tcflag_t)CMSPAR;
#endif
    mode.c_iflag &= ~(tcflag_t)(IXON | IXOFF | IXANY | INPCK);
    switch (settings->data_bits) {
        case 5: mode.c_cflag |= CS5; break;
        case 6: mode.c_cflag |= CS6; break;
        case 7: mode.c_cflag |= CS7; break;
        case 8: mode.c_cflag |= CS8; break;
        default: ipc_fail_with(EINVAL); return false;
    }

    switch (settings->parity) {
        case 0: break;
        case 1: mode.c_cflag |= PARENB | PARODD; mode.c_iflag |= INPCK; break;
        case 2: mode.c_cflag |= PARENB; mode.c_iflag |= INPCK; break;
#ifdef CMSPAR
        case 3: mode.c_cflag |= PARENB | PARODD | CMSPAR; break;
        case 4: mode.c_cflag |= PARENB | CMSPAR; break;
#endif
        default: ipc_fail_with(EINVAL); return false;
    }

    if (settings->stop_bits == 2) {
        mode.c_cflag |= CSTOPB;
    } else if (settings->stop_bits != 1) {
        ipc_fail_with(EINVAL);
        return false;
    }

    if (settings->flow == 1) {
        mode.c_cflag |= CRTSCTS;
    } else if (settings->flow == 2) {
        mode.c_iflag |= IXON | IXOFF;
    }

    // A read gives what has come as soon as there is a byte.
    mode.c_cc[VMIN] = 1;
    mode.c_cc[VTIME] = 0;
#if defined(__linux__)
    // A rate termios has no name for is set by termios2, after the rest.
    speed_t speed = serial_speed(settings->baud);
    if (speed == 0 && (settings->baud <= 0 || settings->baud > UINT32_MAX || !SERIAL_TERMIOS2)) {
        ipc_fail_with(EINVAL);
        return false;
    }

    cfsetispeed(&mode, speed == 0 ? B38400 : speed);
    cfsetospeed(&mode, speed == 0 ? B38400 : speed);
    if (tcsetattr(fd, TCSANOW, &mode) != 0 || (speed == 0 && !serial_set_rate(fd, (uint32_t)settings->baud))
        || !serial_took(fd, &mode)) {
        ipc_fail();
        return false;
    }

    int64_t rate = serial_rate(fd);
    if (rate != 0 ? !serial_rate_near(rate, settings->baud) : tcgetattr(fd, &mode) != 0 || cfgetospeed(&mode) != speed) {
        ipc_fail_with(EINVAL);
        return false;
    }
#else
    // macOS's speeds are the rates themselves; one its table lacks is set
    // by IOSSIOSPEED, after the rest.
    if (settings->baud <= 0 || settings->baud > UINT32_MAX) {
        ipc_fail_with(EINVAL);
        return false;
    }

    cfsetspeed(&mode, (speed_t)settings->baud);
    bool tabled = tcsetattr(fd, TCSANOW, &mode) == 0;
    if (!tabled) {
        speed_t speed = (speed_t)settings->baud;
        cfsetspeed(&mode, 9600);
        if (tcsetattr(fd, TCSANOW, &mode) != 0 || ioctl(fd, IOSSIOSPEED, &speed) != 0) {
            ipc_fail();
            return false;
        }
    }

    if (!serial_took(fd, &mode)) {
        ipc_fail();
        return false;
    }

    // One set by IOSSIOSPEED is not among what is read back.
    if (tabled && (tcgetattr(fd, &mode) != 0 || !serial_rate_near((int64_t)cfgetospeed(&mode), settings->baud))) {
        ipc_fail_with(EINVAL);
        return false;
    }
#endif
    return true;
}

static bool serial_open(const char *name, const SerialSettings *settings, PlatformPipe ends[2]) {
    int fd;
    do {
        fd = open(name, O_RDWR | O_NOCTTY | O_NONBLOCK | O_CLOEXEC);
    } while (fd < 0 && errno == EINTR);
    if (fd < 0) {
        ipc_fail();
        // Another program has it (TIOCEXCL, below): refused, as Windows says.
        if (errno == EBUSY) {
            net_last_failure.kind = NET_ERROR_PERMISSION;
        }

        return false;
    }

    if (!isatty(fd)) {
        close(fd);
        ipc_fail_with(ENOTTY);
        net_last_failure.kind = NET_ERROR_INVALID;
        return false;
    }

    // Opening it has raised DTR and RTS: down again first of all, where
    // they are to begin so. A device without them (a pseudo-terminal) has
    // none to lower.
    int down = (settings->lines & SERIAL_DTR ? 0 : TIOCM_DTR) | (settings->lines & SERIAL_RTS || settings->flow == 1 ? 0 : TIOCM_RTS);
    if (down != 0 && ioctl(fd, TIOCMBIC, &down) != 0 && errno != ENOTTY && errno != EINVAL) {
        int code = errno;
        close(fd);
        ipc_fail_with(code);
        return false;
    }

    if (!make_nonblocking(fd) || !serial_configure(fd, settings)) {
        NetFailure failure = net_last_failure;
        close(fd);
        net_last_failure = failure;
        return false;
    }

    // No other program opens it while this one has it: once it is set, as
    // Linux keeps the mark until no one has the terminal open (a
    // pseudo-terminal's other side keeps it open).
    ioctl(fd, TIOCEXCL);

    ends[0] = fd;
    ends[1] = PIPE_NONE;
    return true;
}

static int serial_lines(PlatformPipe port) {
    int bits = 0;
    if (ioctl((int)port, TIOCMGET, &bits) != 0) {
        ipc_fail();
        return -1;
    }

    return (bits & TIOCM_DTR ? SERIAL_DTR : 0) | (bits & TIOCM_RTS ? SERIAL_RTS : 0) | (bits & TIOCM_CTS ? SERIAL_CTS : 0)
           | (bits & TIOCM_DSR ? SERIAL_DSR : 0) | (bits & TIOCM_RI ? SERIAL_RING : 0) | (bits & TIOCM_CD ? SERIAL_CARRIER : 0);
}

static bool serial_set_line(PlatformPipe port, int line, bool on) {
    int bits = line == SERIAL_DTR ? TIOCM_DTR : line == SERIAL_RTS ? TIOCM_RTS : 0;
    if (bits == 0 || ioctl((int)port, on ? TIOCMBIS : TIOCMBIC, &bits) != 0) {
        bits == 0 ? ipc_fail_with(EINVAL) : ipc_fail();
        return false;
    }

    return true;
}

static bool serial_break(PlatformPipe port, bool on) {
    if (ioctl((int)port, on ? TIOCSBRK : TIOCCBRK) != 0) {
        ipc_fail();
        return false;
    }

    return true;
}

static bool serial_discard(PlatformPipe port, bool input, bool output) {
    if ((input || output) && tcflush((int)port, input && output ? TCIOFLUSH : input ? TCIFLUSH : TCOFLUSH) != 0) {
        ipc_fail();
        return false;
    }

    return true;
}

static PlatformHandle serial_copy(PlatformPipe port) {
    int copy = fcntl((int)port, F_DUPFD_CLOEXEC, 0);
    return copy < 0 ? (PlatformHandle)ipc_fail() : copy;
}

// tcdrain asks the driver whether its transmitter is empty (Linux's
// tx_empty), which TIOCOUTQ, the buffer's count, does not.
static bool serial_drain(PlatformHandle port) {
    int result;
    do {
        result = tcdrain((int)port);
    } while (result != 0 && errno == EINTR);
    if (result != 0) {
        ipc_fail();
        return false;
    }

    return true;
}

static int64_t serial_queued(PlatformPipe port, bool output, int64_t *cleared) {
    *cleared = 0;
    int count = 0;
    if (ioctl((int)port, output ? TIOCOUTQ : FIONREAD, &count) != 0) {
        ipc_fail();
        return -1;
    }

    return count;
}

#if defined(__APPLE__)
// IOKit and CoreFoundation are found at run time, as the library's other
// frameworks are, so that a program that never asks is not linked to them:
// what is called of them, and their constants' values.
typedef const void *SerialRef;

typedef struct SerialCalls {
    SerialRef (*matching)(const char *);
    int (*services)(unsigned int, SerialRef, unsigned int *);
    unsigned int (*next)(unsigned int);
    SerialRef (*property)(unsigned int, SerialRef, SerialRef, unsigned int);
    SerialRef (*search)(unsigned int, const char *, SerialRef, SerialRef, unsigned int);
    int (*let_go)(unsigned int);
    void (*release)(SerialRef);
    SerialRef (*string)(SerialRef, const char *, uint32_t);
    unsigned char (*text)(SerialRef, char *, long, uint32_t);
    unsigned char (*number)(SerialRef, long, void *);
    unsigned long (*type)(SerialRef);
    unsigned long (*string_type)(void);
    unsigned long (*number_type)(void);
} SerialCalls;

enum { SERIAL_UTF8 = 0x08000100, SERIAL_INT64 = 4, SERIAL_ABOVE = 1 | 2 };

static bool serial_calls(SerialCalls *calls) {
    void *cf = dlopen("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", RTLD_LAZY | RTLD_LOCAL);
    void *kit = dlopen("/System/Library/Frameworks/IOKit.framework/IOKit", RTLD_LAZY | RTLD_LOCAL);
    if (cf == NULL || kit == NULL) {
        return false;
    }

    struct { void **function; void *library; const char *name; } functions[] = {
        {(void **)&calls->matching, kit, "IOServiceMatching"},
        {(void **)&calls->services, kit, "IOServiceGetMatchingServices"},
        {(void **)&calls->next, kit, "IOIteratorNext"},
        {(void **)&calls->property, kit, "IORegistryEntryCreateCFProperty"},
        {(void **)&calls->search, kit, "IORegistryEntrySearchCFProperty"},
        {(void **)&calls->let_go, kit, "IOObjectRelease"},
        {(void **)&calls->release, cf, "CFRelease"},
        {(void **)&calls->string, cf, "CFStringCreateWithCString"},
        {(void **)&calls->text, cf, "CFStringGetCString"},
        {(void **)&calls->number, cf, "CFNumberGetValue"},
        {(void **)&calls->type, cf, "CFGetTypeID"},
        {(void **)&calls->string_type, cf, "CFStringGetTypeID"},
        {(void **)&calls->number_type, cf, "CFNumberGetTypeID"},
    };
    for (size_t i = 0; i < sizeof functions / sizeof functions[0]; i++) {
        *functions[i].function = dlsym(functions[i].library, functions[i].name);
        if (*functions[i].function == NULL) {
            return false;
        }
    }

    return true;
}

// A property of the port's ('above' false), or of the first above it that has
// it: text into 'text', or a number into '*number'. False for none.
static bool serial_property(const SerialCalls *calls, unsigned int port, const char *name, bool above, char *text, size_t room, int64_t *number) {
    SerialRef key = calls->string(NULL, name, SERIAL_UTF8);
    if (key == NULL) {
        return false;
    }

    SerialRef value = above ? calls->search(port, "IOService", key, NULL, SERIAL_ABOVE) : calls->property(port, key, NULL, 0);
    calls->release(key);
    if (value == NULL) {
        return false;
    }

    bool found = false;
    if (text != NULL && calls->type(value) == calls->string_type()) {
        found = calls->text(value, text, (long)room, SERIAL_UTF8) != 0;
    } else if (number != NULL && calls->type(value) == calls->number_type()) {
        found = calls->number(value, SERIAL_INT64, number) != 0;
    }

    calls->release(value);
    return found;
}

// Each port of a USB device, by both its names, "/dev/cu." and "/dev/tty.".
static char *serial_names(void) {
    SerialCalls calls;
    unsigned int ports = 0;
    // (The matching is given away.)
    if (!serial_calls(&calls) || calls.services(0, calls.matching("IOSerialBSDClient"), &ports) != 0) {
        return NULL;
    }

    Buffer names = { 0 };
    unsigned int port;
    while ((port = calls.next(ports)) != 0) {
        int64_t vendor = 0, product = 0;
        if (serial_property(&calls, port, "idVendor", true, NULL, 0, &vendor) && serial_property(&calls, port, "idProduct", true, NULL, 0, &product)) {
            static const char *const devices[] = { "IOCalloutDevice", "IODialinDevice" };
            static const char *const texts[] = { "USB Serial Number", "USB Vendor Name", "USB Product Name" };
            for (int i = 0; i < 2; i++) {
                char text[1024];
                if (!serial_property(&calls, port, devices[i], false, text, sizeof text, NULL)) {
                    continue;
                }

                buffer_add(&names, text, strlen(text));
                int length = snprintf(text, sizeof text, "\t%04x\t%04x", (unsigned)vendor & 0xFFFF, (unsigned)product & 0xFFFF);
                buffer_add(&names, text, (size_t)length);
                for (int j = 0; j < 3; j++) {
                    buffer_add(&names, "\t", 1);
                    if (serial_property(&calls, port, texts[j], true, text, sizeof text, NULL)) {
                        for (char *at = text; *at != '\0'; at++) {
                            if (*at == '\t' || *at == '\n') {
                                *at = ' ';
                            }
                        }

                        buffer_add(&names, text, strlen(text));
                    }
                }

                buffer_add(&names, "\n", 1);
            }
        }

        calls.let_go(port);
    }

    calls.let_go(ports);
    buffer_add(&names, "", 1);
    return names.bytes;
}
#else
static char *serial_names(void) {
    return NULL;
}
#endif

// A port's events: a descriptor of its own to the port, a pipe that ends a
// wait, and what was seen last, to tell what changed. Linux counts each
// change of a line, each break and each error (TIOCGICOUNT), so that none
// is missed between two looks; where it does not (macOS, a driver without
// counts) the lines are looked at (TIOCMGET), and a change that comes and
// goes between two looks, a break and an error are not seen. TIOCMIWAIT,
// which waits for a line to change, is not used: nothing but the change
// ends it, so a thread in it could not be stopped when the port's events
// are let go.
typedef struct SerialEvents {
    int port;
    int stop[2];
    bool counted;
    int lines;
#if defined(__linux__) && defined(TIOCGICOUNT)
    struct serial_icounter_struct counts;
#endif
} SerialEvents;

// How long a look waits before the next, in milliseconds.
enum { SERIAL_EVENTS_LOOK = 10 };

static void *serial_events_open(PlatformPipe port) {
    SerialEvents *events = calloc(1, sizeof *events);
    if (events == NULL) {
        sable_trap("out of memory");
    }

    events->port = fcntl((int)port, F_DUPFD_CLOEXEC, 0);
    if (events->port < 0 || !make_pipe(events->stop)) {
        ipc_fail();
        if (events->port >= 0) {
            close(events->port);
        }

        free(events);
        return NULL;
    }

#if defined(__linux__) && defined(TIOCGICOUNT)
    events->counted = ioctl(events->port, TIOCGICOUNT, &events->counts) == 0;
#endif
    if (!events->counted && ioctl(events->port, TIOCMGET, &events->lines) != 0) {
        // Neither counts nor lines: a pseudo-terminal. Nothing will happen.
        events->lines = -1;
    }

    return events;
}

static int64_t serial_events_wait(void *state) {
    SerialEvents *events = state;
    if (!events->counted && events->lines < 0) {
        return -1;
    }

    struct pollfd stop = { events->stop[0], POLLIN, 0 };
    int ready = poll(&stop, 1, SERIAL_EVENTS_LOOK);
    if (ready != 0) {
        return 0;
    }

#if defined(__linux__) && defined(TIOCGICOUNT)
    if (events->counted) {
        struct serial_icounter_struct now;
        if (ioctl(events->port, TIOCGICOUNT, &now) != 0) {
            return -1;
        }

        struct serial_icounter_struct *was = &events->counts;
        int64_t pins = (now.cts != was->cts ? SERIAL_PIN_CTS : 0) | (now.dsr != was->dsr ? SERIAL_PIN_DSR : 0)
                       | (now.dcd != was->dcd ? SERIAL_PIN_CARRIER : 0) | (now.rng != was->rng ? SERIAL_PIN_RING : 0)
                       | (now.brk != was->brk ? SERIAL_PIN_BREAK : 0);
        int64_t errors = (now.frame != was->frame ? SERIAL_ERROR_FRAME : 0) | (now.overrun != was->overrun ? SERIAL_ERROR_OVERRUN : 0)
                         | (now.parity != was->parity ? SERIAL_ERROR_PARITY : 0) | (now.buf_overrun != was->buf_overrun ? SERIAL_ERROR_RX_OVER : 0);
        *was = now;
        return pins | errors << SERIAL_ERRORS_SHIFT;
    }
#endif

    int lines = 0;
    if (ioctl(events->port, TIOCMGET, &lines) != 0) {
        return -1;
    }

    int changed = lines ^ events->lines;
    events->lines = lines;
    // The ring indicator rang when it goes off again, as Windows says it.
    return (changed & TIOCM_CTS ? SERIAL_PIN_CTS : 0) | (changed & TIOCM_DSR ? SERIAL_PIN_DSR : 0) | (changed & TIOCM_CD ? SERIAL_PIN_CARRIER : 0)
           | (changed & TIOCM_RI && !(lines & TIOCM_RI) ? SERIAL_PIN_RING : 0);
}

static void serial_events_stop(void *state) {
    SerialEvents *events = state;
    char byte = 0;
    ssize_t written;
    do {
        written = write(events->stop[1], &byte, 1);
    } while (written < 0 && errno == EINTR);
}

static void serial_events_close(void *state) {
    SerialEvents *events = state;
    close(events->port);
    close(events->stop[0]);
    close(events->stop[1]);
    free(events);
}

// ---- Ping and raw sockets ---------------------------------------------------------

static PlatformSocket socket_raw(int family, int protocol, bool raw) {
    int fd = socket(family == NET_IPV6 ? AF_INET6 : AF_INET, (raw ? SOCK_RAW : SOCK_DGRAM) | SOCKET_CLOEXEC, protocol);
    if (fd < 0) {
        return socket_fail();
    }

    if (!socket_prepare(fd)) {
        return socket_give_up(fd);
    }

#if defined(__linux__)
    // Errors that come back for what a ping socket sends (time exceeded,
    // unreachable) wait in its error queue, where socket_icmp_error looks.
    if (!raw) {
        int one = 1;
        setsockopt(fd, family == NET_IPV6 ? IPPROTO_IPV6 : IPPROTO_IP, family == NET_IPV6 ? IPV6_RECVERR : IP_RECVERR, &one, sizeof one);
    }
#endif
    return fd;
}

static int64_t socket_icmp_error(PlatformSocket socket, int *type, int *code, PlatformAddress *from, void *bytes, int64_t size) {
#if defined(__linux__)
    char control[512];
    struct sockaddr_storage address;
    struct iovec part = { .iov_base = bytes, .iov_len = (size_t)size };
    struct msghdr message = { 0 };
    message.msg_name = &address;
    message.msg_namelen = sizeof address;
    message.msg_iov = &part;
    message.msg_iovlen = 1;
    message.msg_control = control;
    message.msg_controllen = sizeof control;
    ssize_t got;
    do {
        got = recvmsg((int)socket, &message, MSG_ERRQUEUE | MSG_DONTWAIT);
    } while (got < 0 && errno == EINTR);
    if (got < 0) {
        return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
    }

    for (struct cmsghdr *at = CMSG_FIRSTHDR(&message); at != NULL; at = CMSG_NXTHDR(&message, at)) {
        if ((at->cmsg_level == SOL_IP && at->cmsg_type == IP_RECVERR) || (at->cmsg_level == SOL_IPV6 && at->cmsg_type == IPV6_RECVERR)) {
            struct sock_extended_err *error = (struct sock_extended_err *)CMSG_DATA(at);
            if (error->ee_origin != SO_EE_ORIGIN_ICMP && error->ee_origin != SO_EE_ORIGIN_ICMP6) {
                continue;
            }

            *type = error->ee_type;
            *code = error->ee_code;
            struct sockaddr *offender = SO_EE_OFFENDER(error);
            struct sockaddr_storage copy;
            memset(&copy, 0, sizeof copy);
            memcpy(&copy, offender, offender->sa_family == AF_INET6 ? sizeof(struct sockaddr_in6) : sizeof(struct sockaddr_in));
            socket_address_from(&copy, sizeof copy, from);
            return got;
        }
    }

    return IO_WOULD_BLOCK;
#else
    // Errors come to the socket as messages of their own.
    (void)socket;
    (void)type;
    (void)code;
    (void)from;
    (void)bytes;
    (void)size;
    return IO_WOULD_BLOCK;
#endif
}

static bool ping_echo(const PlatformAddress *to, int timeout, int hops, bool dont_fragment, const void *bytes, int64_t size, int64_t out[2], PlatformAddress *from) {
    (void)to;
    (void)timeout;
    (void)hops;
    (void)dont_fragment;
    (void)bytes;
    (void)size;
    (void)out;
    (void)from;
    socket_fail_as(NET_ERROR_UNSUPPORTED);
    return false;
}

// ---- Changes to the interfaces ----------------------------------------------------

static PlatformSocket changes_open(void) {
#if defined(__linux__)
    int fd = socket(AF_NETLINK, SOCK_RAW | SOCK_CLOEXEC, NETLINK_ROUTE);
    if (fd < 0) {
        return socket_fail();
    }

    struct sockaddr_nl at;
    memset(&at, 0, sizeof at);
    at.nl_family = AF_NETLINK;
    at.nl_groups = RTMGRP_LINK | RTMGRP_IPV4_IFADDR | RTMGRP_IPV6_IFADDR;
    if (bind(fd, (struct sockaddr *)&at, sizeof at) != 0) {
        return socket_give_up(fd);
    }
#else
    int fd = socket(PF_ROUTE, SOCK_RAW, AF_UNSPEC);
    if (fd < 0) {
        return socket_fail();
    }
#endif
    int flags = fcntl(fd, F_GETFL, 0);
    if (flags < 0 || fcntl(fd, F_SETFL, flags | O_NONBLOCK) != 0 || fcntl(fd, F_SETFD, FD_CLOEXEC) != 0) {
        return socket_give_up(fd);
    }

    return fd;
}

// What came is no matter: the interfaces are listed again.
static void changes_drain(PlatformSocket socket) {
    char buffer[8192];
    for (;;) {
        ssize_t got = recv((int)socket, buffer, sizeof buffer, 0);
        if (got < 0 && errno == EINTR) {
            continue;
        }

        // Linux's queue overflowed: what was lost is listed again too.
        if (got <= 0 && !(got < 0 && errno == ENOBUFS)) {
            return;
        }
    }
}

// ---- Connections and counters ------------------------------------------------------

// Sable.Net's TcpState: 1 closed, 2 listening, 3 SYN sent, 4 SYN received,
// 5 established, 6 FIN wait 1, 7 FIN wait 2, 8 close wait, 9 closing, 10
// last ACK, 11 time wait.
#if !SABLE_IOS
static int connections_add(PlatformConnection **rows, int *count, int *capacity) {
    if (*count == *capacity) {
        *capacity = *capacity == 0 ? 64 : *capacity * 2;
        PlatformConnection *grown = realloc(*rows, (size_t)*capacity * sizeof **rows);
        if (grown == NULL) {
            sable_trap("out of memory");
        }

        *rows = grown;
    }

    memset(&(*rows)[*count], 0, sizeof **rows);
    return (*count)++;
}
#endif

#if defined(__linux__)
// An address as /proc/net writes it: the words of it in hexadecimal, each
// as the machine holds it, and the port.
static bool proc_address(const char *text, bool six, PlatformAddress *address) {
    unsigned int words[4] = { 0 }, port = 0;
    unsigned char bytes[16];
    int n = six ? sscanf(text, "%8x%8x%8x%8x:%x", &words[0], &words[1], &words[2], &words[3], &port) : sscanf(text, "%8x:%x", &words[0], &port);
    if (n != (six ? 5 : 2)) {
        return false;
    }

    memcpy(bytes, words, six ? 16 : 4);
    address->family = six ? NET_IPV6 : NET_IPV4;
    address->port = (int)port;
    for (int i = 0; i < (six ? 8 : 4); i++) {
        address->low = address->low << 8 | bytes[(six ? 8 : 0) + i];
        if (six) {
            address->high = address->high << 8 | bytes[i];
        }
    }

    return true;
}

// A row's socket, by the inode /proc/net gives it, to be found among the
// processes' descriptors.
typedef struct ConnectionInode {
    unsigned long inode;
    int row;
} ConnectionInode;

static int connection_inode_order(const void *a, const void *b) {
    unsigned long x = ((const ConnectionInode *)a)->inode, y = ((const ConnectionInode *)b)->inode;
    return x < y ? -1 : x > y;
}

// Each row's process: one with a descriptor of its socket, found by
// /proc/<pid>/fd's links ("socket:[inode]"). Only the processes this one
// may look into are seen (its user's, or every one to root): the rest's
// rows stay -1.
static void connections_owners(PlatformConnection *rows, ConnectionInode *inodes, int count) {
    qsort(inodes, (size_t)count, sizeof *inodes, connection_inode_order);
    DIR *processes = opendir("/proc");
    if (processes == NULL) {
        return;
    }

    struct dirent *process;
    while ((process = readdir(processes)) != NULL) {
        char *end = NULL;
        long pid = strtol(process->d_name, &end, 10);
        if (pid <= 0 || *end != '\0') {
            continue;
        }

        char path[64];
        snprintf(path, sizeof path, "/proc/%ld/fd", pid);
        DIR *fds = opendir(path);
        if (fds == NULL) {
            continue;
        }

        struct dirent *fd;
        while ((fd = readdir(fds)) != NULL) {
            if (fd->d_name[0] == '.') {
                continue;
            }

            char link[96], target[64];
            snprintf(link, sizeof link, "/proc/%ld/fd/%s", pid, fd->d_name);
            ssize_t length = readlink(link, target, sizeof target - 1);
            if (length <= 8 || strncmp(target, "socket:[", 8) != 0) {
                continue;
            }

            target[length] = '\0';
            ConnectionInode key = { strtoul(target + 8, NULL, 10), 0 };
            ConnectionInode *found = bsearch(&key, inodes, (size_t)count, sizeof *inodes, connection_inode_order);
            // The first process found with it is said: a socket a child
            // inherited is as much its parent's.
            if (found != NULL && rows[found->row].process < 0) {
                rows[found->row].process = pid;
            }
        }

        closedir(fds);
    }

    closedir(processes);
}

static int connections_list(int protocol, PlatformConnection **rows) {
    static const int states[] = { 0, 5, 3, 4, 6, 7, 11, 1, 8, 10, 2, 9 };
    *rows = NULL;
    int count = 0, capacity = 0, known = 0;
    ConnectionInode *inodes = NULL;
    bool any = false;
    int failure = 0;
    for (int six = 0; six < 2; six++) {
        char path[32];
        snprintf(path, sizeof path, "/proc/net/%s%s", protocol == 6 ? "tcp" : "udp", six ? "6" : "");
        FILE *file = fopen(path, "rb");
        if (file == NULL) {
            // With no descriptor left, the family is not missing.
            if (proc_wanting(errno)) {
                int code = errno;
                free(inodes);
                return ipc_fail_with(code);
            }

            failure = failure != 0 ? failure : errno;
            continue;
        }

        any = true;
        // sl, local, remote, state, queues, timer, retransmits, uid,
        // timeout, inode.
        char line[512];
        bool first = true;
        while (fgets(line, sizeof line, file) != NULL) {
            char local[64], remote[64];
            unsigned int state = 0;
            unsigned long inode = 0;
            int parts = first ? 0 : sscanf(line, " %*d: %63s %63s %x %*s %*s %*s %*u %*d %lu", local, remote, &state, &inode);
            if (parts < 3) {
                first = false;
                continue;
            }

            int at = connections_add(rows, &count, &capacity);
            PlatformConnection *row = &(*rows)[at];
            row->process = -1;
            row->state = protocol == 6 && state < sizeof states / sizeof *states ? states[state] : 0;
            if (!proc_address(local, six, &row->local) || !proc_address(remote, six, &row->remote)) {
                count--;
                continue;
            }

            // A connection in TIME_WAIT has none: no process has it.
            if (parts == 4 && inode != 0) {
                if (known % 64 == 0) {
                    ConnectionInode *grown = realloc(inodes, (size_t)(known + 64) * sizeof *inodes);
                    if (grown == NULL) {
                        sable_trap("out of memory");
                    }

                    inodes = grown;
                }

                inodes[known].inode = inode;
                inodes[known].row = at;
                known++;
            }
        }

        fclose(file);
    }

    // One family may be missing; with neither, /proc is not to be read
    // (Android's apps, a sandbox), and nothing is known.
    if (!any) {
        return ipc_fail_with(failure);
    }

    // NetworkStatistics says the process of TCP's alone.
    if (known > 0 && protocol == 6) {
        connections_owners(*rows, inodes, known);
    }

    free(inodes);
    return count;
}

// UDP's counters of IPv6, which the kernel keeps apart in /proc/net/snmp6, a
// name and its value a line, added to IPv4's. (TCP's are of both already.)
// False where it could not be read for want of a descriptor.
static bool protocol_counters_six(int64_t counters[8]) {
    static const char *const wanted[] = { "Udp6InDatagrams", "Udp6OutDatagrams", "Udp6NoPorts", "Udp6InErrors" };
    FILE *file = fopen("/proc/net/snmp6", "r");
    if (file == NULL) {
        return !proc_wanting(errno);
    }

    char line[256], name[64];
    long long value;
    while (fgets(line, sizeof line, file) != NULL) {
        if (sscanf(line, "%63s %lld", name, &value) != 2) {
            continue;
        }

        for (int i = 0; i < 4; i++) {
            if (strcmp(wanted[i], name) == 0) {
                counters[i] = (counters[i] < 0 ? 0 : counters[i]) + value;
            }
        }
    }

    fclose(file);
    return true;
}

// The value under the name in /proc/net/snmp's lines of the protocol: a
// line of names, then one of values.
static bool protocol_counters(int protocol, int64_t counters[8]) {
    static const char *const tcp[] = { "ActiveOpens", "PassiveOpens", "AttemptFails", "CurrEstab", "InSegs", "OutSegs", "RetransSegs", "OutRsts" };
    static const char *const udp[] = { "InDatagrams", "OutDatagrams", "NoPorts", "InErrors", NULL, NULL, NULL, NULL };
    const char *const *wanted = protocol == 6 ? tcp : udp;
    const char *prefix = protocol == 6 ? "Tcp:" : "Udp:";
    FILE *file = fopen("/proc/net/snmp", "r");
    if (file == NULL) {
        ipc_fail();
        return false;
    }

    char names[2048], values[2048];
    bool found = false;
    while (!found && fgets(names, sizeof names, file) != NULL) {
        if (strncmp(names, prefix, 4) == 0 && fgets(values, sizeof values, file) != NULL) {
            found = true;
        }
    }

    fclose(file);
    for (int i = 0; i < 8; i++) {
        counters[i] = -1;
    }

    if (!found) {
        ipc_fail_with(ENOENT);
        return false;
    }

    char *name_state = NULL, *value_state = NULL;
    char *name = strtok_r(names + 4, " \n", &name_state);
    char *value = strtok_r(values + 4, " \n", &value_state);
    while (name != NULL && value != NULL) {
        for (int i = 0; i < 8; i++) {
            if (wanted[i] != NULL && strcmp(wanted[i], name) == 0) {
                counters[i] = strtoll(value, NULL, 10);
            }
        }

        name = strtok_r(NULL, " \n", &name_state);
        value = strtok_r(NULL, " \n", &value_state);
    }

    if (protocol != 6 && !protocol_counters_six(counters)) {
        ipc_fail();
        return false;
    }

    return true;
}
#elif SABLE_IOS
// An iOS app is shown neither the system's connections nor its counters.
static int connections_list(int protocol, PlatformConnection **rows) {
    (void)protocol;
    *rows = NULL;
    return ipc_fail_with(EOPNOTSUPP);
}

static bool protocol_counters(int protocol, int64_t counters[8]) {
    (void)protocol;
    for (int i = 0; i < 8; i++) {
        counters[i] = -1;
    }

    ipc_fail_with(EOPNOTSUPP);
    return false;
}
#else
// The system's own list (netstat's): records of kinds, each padded to 8
// bytes, an internet PCB's before its socket's and its TCP's. Their layout
// is the kernel's (xinpcb_n, xtcpcb_n in XNU's in_pcb.h and tcp_var.h),
// which the SDK does not publish. Without an entitlement it holds this
// process's sockets alone.
enum { XSO_INPCB = 0x10, XSO_TCPCB = 0x20 };

static void pcb_address(const unsigned char *at, bool six, int port, PlatformAddress *address) {
    address->family = six ? NET_IPV6 : NET_IPV4;
    address->port = port;
    for (int i = 0; i < 8; i++) {
        if (six) {
            address->high = address->high << 8 | at[i];
            address->low = address->low << 8 | at[8 + i];
        } else if (i < 4) {
            address->low = address->low << 8 | at[12 + i];
        }
    }
}

// The rows in the order of their addresses, to find a socket's by them. Of
// rows with the same ones (listeners that share a port), the first has how
// many of them have their process.
typedef struct ConnectionPlace {
    PlatformConnection *row;
    int taken;
} ConnectionPlace;

static int connection_address_order(const PlatformAddress *a, const PlatformAddress *b) {
    return a->port != b->port       ? (a->port < b->port ? -1 : 1)
           : a->low != b->low       ? (a->low < b->low ? -1 : 1)
           : a->high != b->high     ? (a->high < b->high ? -1 : 1)
           : a->family != b->family ? (a->family < b->family ? -1 : 1)
                                    : 0;
}

static int connection_order(const PlatformConnection *row, const PlatformAddress *local, const PlatformAddress *remote) {
    int order = connection_address_order(&row->local, local);
    return order != 0 ? order : connection_address_order(&row->remote, remote);
}

static int connection_place_order(const void *a, const void *b) {
    const PlatformConnection *x = ((const ConnectionPlace *)a)->row, *y = ((const ConnectionPlace *)b)->row;
    int order = connection_order(x, &y->local, &y->remote);
    return order != 0 ? order : x < y ? -1 : x > y;
}

static ConnectionPlace *connection_places(PlatformConnection *rows, int count) {
    ConnectionPlace *places = malloc((size_t)count * sizeof *places);
    if (places == NULL) {
        sable_trap("out of memory");
    }

    for (int i = 0; i < count; i++) {
        places[i] = (ConnectionPlace){ &rows[i], 0 };
    }

    qsort(places, (size_t)count, sizeof *places, connection_place_order);
    return places;
}

// The next row of the addresses that has no process yet, now taken; NULL
// where there is none.
static PlatformConnection *connection_take(ConnectionPlace *places, int count, const PlatformAddress *local, const PlatformAddress *remote) {
    int low = 0, high = count;
    while (low < high) {
        int middle = low + (high - low) / 2;
        if (connection_order(places[middle].row, local, remote) < 0) {
            low = middle + 1;
        } else {
            high = middle;
        }
    }

    if (low == count) {
        return NULL;
    }

    int next = low + places[low].taken;
    if (next >= count || connection_order(places[next].row, local, remote) != 0) {
        return NULL;
    }

    places[low].taken++;
    return places[next].row;
}

// The socket's addresses, if it is one of the protocol's.
static bool connection_socket(int pid, int fd, int protocol, PlatformAddress *local, PlatformAddress *remote) {
    struct socket_fdinfo info;
    if (proc_pidfdinfo(pid, fd, PROC_PIDFDSOCKETINFO, &info, (int)sizeof info) != (int)sizeof info
        || (info.psi.soi_family != AF_INET && info.psi.soi_family != AF_INET6) || info.psi.soi_protocol != protocol
        || (info.psi.soi_kind != SOCKINFO_IN && info.psi.soi_kind != SOCKINFO_TCP)) {
        return false;
    }

    const struct in_sockinfo *in = info.psi.soi_kind == SOCKINFO_TCP ? &info.psi.soi_proto.pri_tcp.tcpsi_ini : &info.psi.soi_proto.pri_in;
    bool six = (in->insi_vflag & INI_IPV6) != 0;
    memset(local, 0, sizeof *local);
    memset(remote, 0, sizeof *remote);
    pcb_address((const unsigned char *)&in->insi_laddr, six, ntohs((uint16_t)in->insi_lport), local);
    pcb_address((const unsigned char *)&in->insi_faddr, six, ntohs((uint16_t)in->insi_fport), remote);
    return true;
}

// Each row's process: one with a socket of the row's addresses, as libproc
// tells them (lsof's way). Only the processes this one may look into are
// seen (its user's, or every one to root), this process first, which is
// all there is to see where the list holds only its sockets.
static void connections_owners(int protocol, PlatformConnection *rows, int count) {
    int room = proc_listallpids(NULL, 0);
    if (room <= 0) {
        return;
    }

    room += 64;
    pid_t *pids = malloc((size_t)room * sizeof *pids);
    if (pids == NULL) {
        sable_trap("out of memory");
    }

    int listed = proc_listallpids(pids, room * (int)sizeof *pids);
    ConnectionPlace *places = connection_places(rows, count);
    pid_t self = getpid();
    int remaining = count;
    for (int i = -1; i < listed && remaining > 0; i++) {
        pid_t pid = i < 0 ? self : pids[i];
        if (i >= 0 && pid == self) {
            continue;
        }

        int size = proc_pidinfo(pid, PROC_PIDLISTFDS, 0, NULL, 0);
        if (size <= 0) {
            continue;
        }

        size += 32 * (int)sizeof(struct proc_fdinfo);
        struct proc_fdinfo *fds = malloc((size_t)size);
        if (fds == NULL) {
            sable_trap("out of memory");
        }

        size = proc_pidinfo(pid, PROC_PIDLISTFDS, 0, fds, size);
        for (int f = 0; f < size / (int)sizeof *fds && remaining > 0; f++) {
            PlatformAddress local, remote;
            if (fds[f].proc_fdtype != PROX_FDTYPE_SOCKET || !connection_socket(pid, fds[f].proc_fd, protocol, &local, &remote)) {
                continue;
            }

            PlatformConnection *row = connection_take(places, count, &local, &remote);
            if (row != NULL) {
                row->process = pid;
                remaining--;
            }
        }

        free(fds);
    }

    free(places);
    free(pids);
}

static int connections_list(int protocol, PlatformConnection **rows) {
    static const int states[] = { 1, 2, 3, 4, 5, 8, 6, 9, 10, 7, 11 };
    *rows = NULL;
    const char *name = protocol == 6 ? "net.inet.tcp.pcblist_n" : "net.inet.udp.pcblist_n";
    size_t length = 0;
    if (sysctlbyname(name, NULL, &length, NULL, 0) != 0) {
        return ipc_fail();
    }

    length += length / 4 + 4096;
    unsigned char *list = malloc(length);
    if (list == NULL) {
        sable_trap("out of memory");
    }

    if (sysctlbyname(name, list, &length, NULL, 0) != 0) {
        free(list);
        return ipc_fail();
    }

    int count = 0, capacity = 0, pending = -1;
    size_t at = length >= 4 ? ((*(uint32_t *)list + 7) & ~(size_t)7) : length;
    while (at + 24 <= length) {
        uint32_t record, kind;
        memcpy(&record, list + at, 4);
        memcpy(&kind, list + at + 4, 4);
        if (record <= 24 || at + record > length) {
            break;
        }

        // xinpcb_n: its 64-bit fields aligned to 4 bytes, the ports at 16,
        // inp_vflag at 44, the foreign address at 48 and the local at 64.
        if (kind == XSO_INPCB && record >= 80) {
            uint16_t ports[2];
            memcpy(ports, list + at + 16, 4);
            bool six = (list[at + 44] & 0x2) != 0; // INP_IPV6
            pending = connections_add(rows, &count, &capacity);
            PlatformConnection *row = &(*rows)[pending];
            row->process = -1;
            pcb_address(list + at + 64, six, ntohs(ports[1]), &row->local);
            pcb_address(list + at + 48, six, ntohs(ports[0]), &row->remote);
        // xtcpcb_n: t_state at 36.
        } else if (kind == XSO_TCPCB && pending >= 0 && record >= 40) {
            int32_t state;
            memcpy(&state, list + at + 36, 4);
            (*rows)[pending].state = state >= 0 && state < 11 ? states[state] : 0;
        }

        at += (record + 7) & ~(uint32_t)7;
    }

    free(list);
    // NetworkStatistics says the process of TCP's alone.
    if (count > 0 && protocol == 6) {
        connections_owners(protocol, *rows, count);
    }

    return count;
}

// The system's counters: TCP's may read as nothing at all, which macOS
// keeps from programs without an entitlement.
static bool protocol_counters(int protocol, int64_t counters[8]) {
    for (int i = 0; i < 8; i++) {
        counters[i] = -1;
    }

    if (protocol == 6) {
        struct tcpstat stats;
        size_t length = sizeof stats;
        if (sysctlbyname("net.inet.tcp.stats", &stats, &length, NULL, 0) != 0) {
            ipc_fail();
            return false;
        }

        counters[0] = stats.tcps_connattempt;
        counters[1] = stats.tcps_accepts;
        counters[2] = stats.tcps_conndrops;
        counters[4] = stats.tcps_rcvtotal;
        counters[5] = stats.tcps_sndtotal;
        counters[6] = stats.tcps_sndrexmitpack;
        // Resets have no count of their own: tcps_sndctrl is of every SYN,
        // FIN and RST.
        return true;
    }

    struct udpstat stats;
    size_t length = sizeof stats;
    if (sysctlbyname("net.inet.udp.stats", &stats, &length, NULL, 0) != 0) {
        ipc_fail();
        return false;
    }

    counters[0] = stats.udps_ipackets;
    counters[1] = stats.udps_opackets;
    counters[2] = stats.udps_noport;
    counters[3] = stats.udps_hdrops + stats.udps_badsum + stats.udps_badlen;
    return true;
}
#endif

// ---- The diagnostics endpoint ----------------------------------------------

// A Unix domain socket in the temporary directory, named for the process,
// that only its user may connect to: 'sable diag' finds it by the pid.
static intptr_t diagnostics_listen(int64_t pid, char *path, size_t size) {
    char *directory = temporary_directory();
    if (directory == NULL) {
        return -1;
    }

    int written = snprintf(path, size, "%s/sable-diagnostics-%lld.sock", directory, (long long)pid);
    free(directory);
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    if (written < 0 || (size_t)written >= size || (size_t)written >= sizeof address.sun_path) {
        return -1;
    }

    memcpy(address.sun_path, path, (size_t)written + 1);
    int listener = socket(AF_UNIX, SOCK_STREAM, 0);
    if (listener < 0) {
        return -1;
    }

    fcntl(listener, F_SETFD, FD_CLOEXEC);
    unlink(path);
    mode_t mask = umask(077);
    bool bound = bind(listener, (struct sockaddr *)&address, sizeof address) == 0;
    umask(mask);
    if (!bound || listen(listener, 4) != 0) {
        close(listener);
        return -1;
    }

    return listener;
}

static intptr_t diagnostics_accept(intptr_t listener) {
    int connection;
    do {
        connection = accept((int)listener, NULL, NULL);
    } while (connection < 0 && (errno == EINTR || errno == ECONNABORTED));
    if (connection < 0) {
        return errno == EBADF || errno == EINVAL || errno == ENOTSOCK || errno == EOPNOTSUPP ? DIAGNOSTICS_BROKEN : -1;
    }

    fcntl(connection, F_SETFD, FD_CLOEXEC);
    // The connection itself does not wait: 'send' may wait for room whatever
    // MSG_DONTWAIT asks, and one client that reads nothing would hold the
    // endpoint for good (diagnostics_write). What waits is 'poll', for a time.
    int flags = fcntl(connection, F_GETFL, 0);
    if (flags < 0 || fcntl(connection, F_SETFL, flags | O_NONBLOCK) != 0) {
        close(connection);
        return -1;
    }

#ifdef SO_NOSIGPIPE
    int on = 1;
    setsockopt(connection, SOL_SOCKET, SO_NOSIGPIPE, &on, sizeof on);
#endif
    return connection;
}

// Until the connection can be read from, or written to, for so long at most:
// whether it can, or has failed, which the call after says.
static bool diagnostics_ready(intptr_t connection, short events, int milliseconds) {
    int64_t until = sable_time_monotonic() + (int64_t)milliseconds * 1000000;
    for (;;) {
        struct pollfd ready = { (int)connection, events, 0 };
        int64_t left = until - sable_time_monotonic();
        int found = poll(&ready, 1, left <= 0 ? 0 : (int)((left + 999999) / 1000000));
        if (found >= 0 || errno != EINTR) {
            return found > 0;
        }
    }
}

static int64_t diagnostics_read(intptr_t connection, char *bytes, size_t size, int milliseconds) {
    if (!diagnostics_ready(connection, POLLIN, milliseconds)) {
        return -1;
    }

    ssize_t got;
    do {
        got = recv((int)connection, bytes, size, 0);
    } while (got < 0 && errno == EINTR);
    return got;
}

static bool diagnostics_write(intptr_t connection, const char *bytes, size_t size, int milliseconds) {
    int flags = 0;
#ifdef MSG_NOSIGNAL
    flags |= MSG_NOSIGNAL;
#endif
    int64_t until = sable_time_monotonic() + (int64_t)milliseconds * 1000000;
    while (size > 0) {
        // Counted from the last byte taken, not from each look: where 'poll'
        // says that there is room and 'send' that there is none, as two buffers
        // are asked, the looks alone would never end.
        int64_t left = until - sable_time_monotonic();
        if (left <= 0 || !diagnostics_ready(connection, POLLOUT, (int)((left + 999999) / 1000000))) {
            return false;
        }

        ssize_t sent = send((int)connection, bytes, size, flags);
        if (sent < 0 && errno == EINTR) {
            continue;
        }

        if (sent < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
            poll(NULL, 0, 1);
            continue;
        }

        if (sent <= 0) {
            return false;
        }

        bytes += sent;
        size -= (size_t)sent;
        until = sable_time_monotonic() + (int64_t)milliseconds * 1000000;
    }

    return true;
}

static void diagnostics_hang_up(intptr_t connection) {
    close((int)connection);
}

static void diagnostics_unlisten(const char *path) {
    unlink(path);
}
