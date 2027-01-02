// The Sable runtime's platform layer for POSIX systems — macOS, iOS, Linux
// and Android:
// what platform.h says each platform gives the rest.

#include <dirent.h>
#include <dlfcn.h>
#if defined(__ANDROID__)
#include <android/api-level.h>
#else
#include <execinfo.h>
#endif
#include <unwind.h>
#include <fcntl.h>
#include <ifaddrs.h>
#if defined(__APPLE__)
#include <malloc/malloc.h>
#else
#include <malloc.h>
#endif
#include <net/if.h>
#include <netdb.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <spawn.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#if !SABLE_IOS
#include <sys/random.h>
#endif
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>

#if defined(__linux__)
#include <sys/sendfile.h>
#include <link.h>
#include <linux/futex.h>
#include <linux/membarrier.h>
#include <linux/perf_event.h>
#include <netpacket/packet.h>
#include <sys/auxv.h>
#include <sys/epoll.h>
#include <sys/eventfd.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#else
#if !SABLE_IOS
#include <libproc.h>
#endif
#include <mach-o/dyld.h>
#include <mach-o/loader.h>
#include <mach/mach.h>
#include <pthread/qos.h>
#include <net/if_dl.h>
#include <sys/event.h>
#include <sys/sysctl.h>
#endif

extern char **environ;

// A destructor: run as the program exits, after main returns or exit is called.
#define SABLE_AT_EXIT(name) __attribute__((destructor)) static void name(void)

#if defined(__ANDROID__)
// Whether the device is of this API level or later. An app is ended (SIGSYS),
// and not told ENOSYS, for a system call the filter of its Android does not
// let through, so one that came later is asked for only where this says it is
// there. The filter lets through what that Android's own C library calls, less
// what changes who a process is, and a list beside it
// (SECCOMP_WHITELIST_COMMON.TXT of bionic). Of the calls the runtime makes by
// number, those of every level it is built for are futex, gettid, tgkill,
// perf_event_open, memfd_create and renameat2. A device that does not say
// its level has none of the others.
static bool android_has_level(int level) {
    static int known;
    int device = __atomic_load_n(&known, __ATOMIC_RELAXED);
    if (device == 0) {
        device = android_get_device_api_level();
        __atomic_store_n(&known, device, __ATOMIC_RELAXED);
    }

    return device >= level;
}
#endif

// ---- Traps -------------------------------------------------------------------

#if defined(__ANDROID__)
// Bionic has backtrace only from API 33: the unwinder's walk instead, which
// is what it is built on there.
typedef struct UnwindWalk {
    void **frames;
    int capacity, count;
} UnwindWalk;

static _Unwind_Reason_Code unwind_frame(struct _Unwind_Context *context, void *argument) {
    UnwindWalk *walk = argument;
    uintptr_t at = _Unwind_GetIP(context);
    if (at == 0) {
        return _URC_END_OF_STACK;
    }

    walk->frames[walk->count++] = (void *)at;
    return walk->count < walk->capacity ? _URC_NO_REASON : _URC_END_OF_STACK;
}

__attribute__((noinline)) static int backtrace(void **frames, int capacity) {
    UnwindWalk walk = { frames, capacity, 0 };
    if (capacity > 0) {
        _Unwind_Backtrace(unwind_frame, &walk);
    }

    return walk.count;
}
#endif

// The return addresses of the calls that led here, this function's caller's
// first.
__attribute__((noinline)) static int capture_frames(void **frames, int capacity) {
    void *all[BACKTRACE_DEPTH + 1];
    int count = backtrace(all, capacity + 1 < BACKTRACE_DEPTH + 1 ? capacity + 1 : BACKTRACE_DEPTH + 1);
    // The first is this function.
    for (int i = 1; i < count; i++) {
        frames[i - 1] = all[i];
    }

    return count > 0 ? count - 1 : 0;
}

#if defined(__linux__)
static bool program_symbol(const void *at, const char **symbol, const void **start, const void **image);
#endif

#if defined(__APPLE__)
// The start of the function of the Mach-O image 'header' that holds 'at',
// from its LC_FUNCTION_STARTS: every function's start, as ULEB128 deltas
// from the start of __TEXT, ascending, ending at a 0. NULL where the image
// has none, or 'at' is before its first function. (The unwind tables
// cannot say: the linker folds adjacent functions with the same unwind
// encoding into one entry, which starts at the first of them.)
static const void *function_start_in(const struct mach_header_64 *header, const char *at) {
    // Not an image of the shared cache (MH_DYLIB_IN_CACHE), whose
    // __LINKEDIT is the cache's: a system library's symbols are taken as
    // the unwind tables say.
    if (header == NULL || header->magic != MH_MAGIC_64 || (header->flags & 0x80000000u) != 0) {
        return NULL;
    }

    const struct segment_command_64 *text = NULL, *linkedit = NULL;
    const struct linkedit_data_command *starts = NULL;
    const uint8_t *command = (const uint8_t *)(header + 1);
    for (uint32_t i = 0; i < header->ncmds; i++) {
        const struct load_command *load = (const struct load_command *)command;
        if (load->cmd == LC_SEGMENT_64) {
            const struct segment_command_64 *segment = (const struct segment_command_64 *)load;
            if (strncmp(segment->segname, "__TEXT", 16) == 0) {
                text = segment;
            } else if (strncmp(segment->segname, "__LINKEDIT", 16) == 0) {
                linkedit = segment;
            }
        } else if (load->cmd == LC_FUNCTION_STARTS) {
            starts = (const struct linkedit_data_command *)load;
        }

        command += load->cmdsize;
    }

    if (text == NULL || linkedit == NULL || starts == NULL || starts->datasize == 0
        || starts->dataoff < linkedit->fileoff || starts->dataoff + starts->datasize > linkedit->fileoff + linkedit->filesize) {
        return NULL;
    }

    uintptr_t slide = (uintptr_t)header - (uintptr_t)text->vmaddr;
    const uint8_t *data = (const uint8_t *)(uintptr_t)(linkedit->vmaddr + slide + (starts->dataoff - linkedit->fileoff));
    const uint8_t *end = data + starts->datasize;
    uint64_t address = text->vmaddr, wanted = (uint64_t)((uintptr_t)at - slide), found = 0;
    while (data < end) {
        uint64_t delta = 0;
        unsigned shift = 0;
        while (data < end && shift < 64) {
            uint8_t byte = *data++;
            delta |= (uint64_t)(byte & 0x7f) << shift;
            shift += 7;
            if ((byte & 0x80) == 0) {
                break;
            }
        }

        if (delta == 0) {
            break;
        }

        address += delta;
        if (address > wanted) {
            break;
        }

        found = address;
    }

    return found == 0 ? NULL : (const void *)(uintptr_t)(found + slide);
}
#endif

// Whether the symbol dladdr gave is the function the address is in. It
// gives the nearest symbol before the address, which for a function with
// none of its own (an internal one, not exported, or its symbol stripped)
// is another function's (#766). The symbol's size says, where the system
// gives it (glibc's dladdr1); on Apple's systems, the image's list of
// function starts (function_start_in); otherwise the unwind tables'
// function holding the address must start at the symbol. Where none can
// tell, it is not taken.
static bool symbol_holds(const char *at, const Dl_info *info) {
    if (info->dli_sname == NULL || info->dli_saddr == NULL) {
        return false;
    }

#if defined(__APPLE__)
    const void *start = function_start_in((const struct mach_header_64 *)info->dli_fbase, at);
    if (start != NULL) {
        return start == info->dli_saddr;
    }
#endif

#if defined(__GLIBC__)
    Dl_info again;
    const ElfW(Sym) *entry = NULL;
    if (dladdr1(at, &again, (void **)&entry, RTLD_DL_SYMENT) != 0 && entry != NULL && entry->st_size > 0 && again.dli_saddr == info->dli_saddr) {
        return (uintptr_t)at - (uintptr_t)info->dli_saddr < (uintptr_t)entry->st_size;
    }
#endif

    return _Unwind_FindEnclosingFunction((void *)at) == info->dli_saddr;
}

// A frame as 'sable.Module.function at file:line:column' where the line
// table places it (a debug build's), 'sable.Module.function + offset' where
// only the symbol is known, and otherwise the file of the image it is in
// and its offset there ('program + 0x1a2b'), which a symbolizer turns into
// a function, or its address. A symbol is taken only where it is the
// function's (symbol_holds). The return address is looked up one byte
// back: after a call that never returns, it is past the end of the caller,
// inside whatever comes next; one byte back is in the call, whose line is
// the one that made it.
static void name_frame(void *frame, char *text, size_t size) {
    name_frame_placed(frame, text, size, NULL);
}

static void name_frame_placed(void *frame, char *text, size_t size, FramePlace *parts) {
    if (parts != NULL) {
        memset(parts, 0, sizeof *parts);
    }

    const char *at = (const char *)frame - 1;
    Dl_info info;
    char place[300];
    const char *symbol = NULL;
    const void *start = NULL, *image = NULL;
    const char *file = NULL;
    if (dladdr(at, &info) != 0) {
        image = info.dli_fbase;
        file = info.dli_fname;
        if (symbol_holds(at, &info)) {
            symbol = info.dli_sname;
            start = info.dli_saddr;
        }
    }

#if defined(__linux__)
    // dladdr sees only the dynamic symbol table, which a program not linked
    // -rdynamic gives none of its own functions (NativeBuild's link flags).
    if (symbol == NULL) {
        program_symbol(at, &symbol, &start, &image);
    }
#endif

    // An image a session loaded keeps its functions to itself; the session
    // knows them (session.c).
    if (symbol == NULL) {
        session_symbol(at, &symbol, &start);
    }

    // A program whose local symbols are stripped (#300) has none of its own
    // functions': dladdr's nearest left before it is not taken
    // (symbol_holds). The debug information names the function.
    const char *function = NULL;
    const void *function_start = NULL;
    if ((symbol == NULL || strncmp(symbol, "sable", 5) != 0) && frame_function(at, image, &function, &function_start)
        && (symbol == NULL || start == NULL || (const char *)start < (const char *)function_start)) {
        symbol = function;
        start = function_start;
    }

    char name[300];
    symbol = symbol_demangle(symbol, name, sizeof name);
    if (symbol != NULL) {
        if (parts != NULL) {
            snprintf(parts->function, sizeof parts->function, "%s", symbol);
            parts->offset = at + 1 - (const char *)start;
        }

        if (frame_place(at, image, place, sizeof place, parts)) {
            snprintf(text, size, "%s at %s", symbol, place);
        } else {
            snprintf(text, size, "%s + %ld", symbol, (long)(at + 1 - (const char *)start));
        }
    } else if (file != NULL && file[0] != '\0' && image != NULL) {
        const char *base = strrchr(file, '/');
        snprintf(text, size, "%s + 0x%lx", base != NULL ? base + 1 : file, (unsigned long)((const char *)frame - (const char *)image));
    } else {
        snprintf(text, size, "%p", frame);
    }
}

// The whole of a file, mapped read-only for as long as the program runs;
// NULL when it cannot be.
static const uint8_t *map_whole_file(const char *path, size_t *size) {
    int file = open(path, O_RDONLY | O_CLOEXEC);
    if (file < 0) {
        return NULL;
    }

    struct stat status;
    void *mapped = MAP_FAILED;
    if (fstat(file, &status) == 0 && status.st_size > 0) {
        mapped = mmap(NULL, (size_t)status.st_size, PROT_READ, MAP_PRIVATE, file, 0);
    }

    close(file);
    if (mapped == MAP_FAILED) {
        return NULL;
    }

    *size = (size_t)status.st_size;
    return mapped;
}

// A section of a mapped file, if it lies inside it.
static bool section_in(const uint8_t *file, size_t file_size, uint64_t offset, uint64_t size, const uint8_t **section, size_t *section_size) {
    if (offset > file_size || size > file_size - offset) {
        return false;
    }

    *section = file + offset;
    *section_size = (size_t)size;
    return true;
}

#if defined(__APPLE__)

// The program's own UUID, which its .dSYM was written with: LC_UUID in the
// load commands that follow its header in memory.
static const uint8_t *image_uuid(const struct mach_header_64 *header) {
    const uint8_t *command = (const uint8_t *)(header + 1);
    for (uint32_t i = 0; i < header->ncmds; i++) {
        const struct load_command *load = (const struct load_command *)command;
        if (load->cmd == LC_UUID) {
            return ((const struct uuid_command *)load)->uuid;
        }

        command += load->cmdsize;
    }

    return NULL;
}

// The line table of a debug build on macOS: in the .dSYM clang leaves
// beside the program (dsymutil's), 'program.dSYM/Contents/Resources/DWARF/
// program', a Mach-O file whose __DWARF segment holds it. Only one of this
// very build — its UUID the program's — is read.
static bool line_sections(LineSections *sections) {
    const struct mach_header_64 *image = (const struct mach_header_64 *)_dyld_get_image_header(0);
    const uint8_t *uuid = image != NULL && image->magic == MH_MAGIC_64 ? image_uuid(image) : NULL;
    char path[PATH_MAX], real[PATH_MAX], dsym[PATH_MAX + 64];
    uint32_t length = sizeof path;
    if (uuid == NULL || _NSGetExecutablePath(path, &length) != 0 || realpath(path, real) == NULL) {
        return false;
    }

    const char *name = strrchr(real, '/');
    snprintf(dsym, sizeof dsym, "%s.dSYM/Contents/Resources/DWARF/%s", real, name != NULL ? name + 1 : real);
    size_t size = 0;
    const uint8_t *file = map_whole_file(dsym, &size);
    if (file == NULL) {
        return false;
    }

    const struct mach_header_64 *header = (const struct mach_header_64 *)file;
    if (size < sizeof *header || header->magic != MH_MAGIC_64 || header->sizeofcmds > size - sizeof *header) {
        return false;
    }

    bool same = false;
    const uint8_t *command = file + sizeof *header;
    const uint8_t *commands_end = command + header->sizeofcmds;
    for (uint32_t i = 0; i < header->ncmds && command + sizeof(struct load_command) <= commands_end; i++) {
        const struct load_command *load = (const struct load_command *)command;
        if (load->cmdsize < sizeof *load || load->cmdsize > (size_t)(commands_end - command)) {
            return false;
        }

        if (load->cmd == LC_UUID && load->cmdsize >= sizeof(struct uuid_command)) {
            same = memcmp(((const struct uuid_command *)load)->uuid, uuid, 16) == 0;
        } else if (load->cmd == LC_SEGMENT_64 && load->cmdsize >= sizeof(struct segment_command_64)) {
            const struct segment_command_64 *segment = (const struct segment_command_64 *)load;
            const struct section_64 *section = (const struct section_64 *)(segment + 1);
            if (strncmp(segment->segname, "__DWARF", 16) == 0
                && segment->nsects <= (load->cmdsize - sizeof *segment) / sizeof *section) {
                for (uint32_t s = 0; s < segment->nsects; s++) {
                    if (strncmp(section[s].sectname, "__debug_line", 16) == 0) {
                        section_in(file, size, section[s].offset, section[s].size, &sections->line, &sections->line_size);
                    } else if (strncmp(section[s].sectname, "__debug_line_str", 16) == 0) {
                        section_in(file, size, section[s].offset, section[s].size, &sections->line_str, &sections->line_str_size);
                    } else if (strncmp(section[s].sectname, "__debug_str", 16) == 0) {
                        section_in(file, size, section[s].offset, section[s].size, &sections->str, &sections->str_size);
                    } else if (strncmp(section[s].sectname, "__debug_info", 16) == 0) {
                        section_in(file, size, section[s].offset, section[s].size, &sections->info, &sections->info_size);
                    } else if (strncmp(section[s].sectname, "__debug_abbrev", 16) == 0) {
                        section_in(file, size, section[s].offset, section[s].size, &sections->abbrev, &sections->abbrev_size);
                    } else if (strncmp(section[s].sectname, "__debug_str_offs", 16) == 0) {
                        section_in(file, size, section[s].offset, section[s].size, &sections->str_offsets, &sections->str_offsets_size);
                    } else if (strncmp(section[s].sectname, "__debug_addr", 16) == 0) {
                        section_in(file, size, section[s].offset, section[s].size, &sections->addr, &sections->addr_size);
                    }
                }
            }
        }

        command += load->cmdsize;
    }

    sections->slide = _dyld_get_image_vmaddr_slide(0);
    sections->image = image;
    return same && sections->line != NULL;
}

#else

// Where the program itself is loaded: the first object dl_iterate_phdr
// gives, its load bias, and the start of its lowest segment, which is
// what dladdr says an address of it is in.
static int find_program_image(struct dl_phdr_info *info, size_t size, void *data) {
    (void)size;
    LineSections *sections = data;
    uintptr_t lowest = UINTPTR_MAX;
    for (int i = 0; i < info->dlpi_phnum; i++) {
        if (info->dlpi_phdr[i].p_type == PT_LOAD && info->dlpi_phdr[i].p_vaddr < lowest) {
            lowest = info->dlpi_phdr[i].p_vaddr;
        }
    }

    // A segment is mapped from the start of its page.
    lowest = lowest == UINTPTR_MAX ? 0 : lowest & ~(uintptr_t)4095;
    sections->slide = (intptr_t)info->dlpi_addr;
    sections->image = (const void *)(info->dlpi_addr + lowest);
    return 1;
}

// The line table of a debug build on Linux: in the program's own ELF
// file, its .debug_line section. A section compressed (-gz) is not read.
static bool line_sections(LineSections *sections) {
    size_t size = 0;
    const uint8_t *file = map_whole_file("/proc/self/exe", &size);
    if (file == NULL) {
        return false;
    }

    const Elf64_Ehdr *header = (const Elf64_Ehdr *)file;
    if (size < sizeof *header || memcmp(header->e_ident, ELFMAG, SELFMAG) != 0 || header->e_ident[EI_CLASS] != ELFCLASS64
        || header->e_shentsize != sizeof(Elf64_Shdr) || header->e_shoff > size
        || (uint64_t)header->e_shnum * sizeof(Elf64_Shdr) > size - header->e_shoff || header->e_shstrndx >= header->e_shnum) {
        return false;
    }

    const Elf64_Shdr *table = (const Elf64_Shdr *)(file + header->e_shoff);
    const uint8_t *names;
    size_t names_size;
    if (!section_in(file, size, table[header->e_shstrndx].sh_offset, table[header->e_shstrndx].sh_size, &names, &names_size)) {
        return false;
    }

    for (int i = 0; i < header->e_shnum; i++) {
        const char *name = line_string_at(names, names_size, table[i].sh_name);
        if (name == NULL || (table[i].sh_flags & SHF_COMPRESSED) != 0 || table[i].sh_type == SHT_NOBITS) {
            continue;
        }

        if (strcmp(name, ".debug_line") == 0) {
            section_in(file, size, table[i].sh_offset, table[i].sh_size, &sections->line, &sections->line_size);
        } else if (strcmp(name, ".debug_line_str") == 0) {
            section_in(file, size, table[i].sh_offset, table[i].sh_size, &sections->line_str, &sections->line_str_size);
        } else if (strcmp(name, ".debug_str") == 0) {
            section_in(file, size, table[i].sh_offset, table[i].sh_size, &sections->str, &sections->str_size);
        } else if (strcmp(name, ".debug_info") == 0) {
            section_in(file, size, table[i].sh_offset, table[i].sh_size, &sections->info, &sections->info_size);
        } else if (strcmp(name, ".debug_abbrev") == 0) {
            section_in(file, size, table[i].sh_offset, table[i].sh_size, &sections->abbrev, &sections->abbrev_size);
        } else if (strcmp(name, ".debug_str_offsets") == 0) {
            section_in(file, size, table[i].sh_offset, table[i].sh_size, &sections->str_offsets, &sections->str_offsets_size);
        } else if (strcmp(name, ".debug_addr") == 0) {
            section_in(file, size, table[i].sh_offset, table[i].sh_size, &sections->addr, &sections->addr_size);
        }
    }

    dl_iterate_phdr(find_program_image, sections);
    return sections->line != NULL && sections->image != NULL;
}

// The program's own symbol table, .symtab in its ELF file: every function
// of it, where the dynamic one dladdr reads has only what the program
// exports. Found once, by whichever thread first asks, as the line table
// is: 0 not yet looked for, 1 being looked for, 2 found, 3 there is none (a
// program stripped of its symbols).
static int symbols_state;
static struct {
    const Elf64_Sym *symbols;
    size_t count;
    const uint8_t *names;
    size_t names_size;
    LineSections image; // the program's load bias and start, as find_program_image gives them
    uintptr_t end;      // the end of its highest segment, in memory
} program_symbols;

static int find_program_end(struct dl_phdr_info *info, size_t size, void *data) {
    (void)size;
    uintptr_t highest = 0;
    for (int i = 0; i < info->dlpi_phnum; i++) {
        if (info->dlpi_phdr[i].p_type == PT_LOAD && info->dlpi_phdr[i].p_vaddr + info->dlpi_phdr[i].p_memsz > highest) {
            highest = info->dlpi_phdr[i].p_vaddr + info->dlpi_phdr[i].p_memsz;
        }
    }

    *(uintptr_t *)data = info->dlpi_addr + highest;
    return 1;
}

static bool find_program_symbols(void) {
    size_t size = 0;
    const uint8_t *file = map_whole_file("/proc/self/exe", &size);
    if (file == NULL) {
        return false;
    }

    const Elf64_Ehdr *header = (const Elf64_Ehdr *)file;
    if (size < sizeof *header || memcmp(header->e_ident, ELFMAG, SELFMAG) != 0 || header->e_ident[EI_CLASS] != ELFCLASS64
        || header->e_shentsize != sizeof(Elf64_Shdr) || header->e_shoff > size
        || (uint64_t)header->e_shnum * sizeof(Elf64_Shdr) > size - header->e_shoff) {
        return false;
    }

    const Elf64_Shdr *table = (const Elf64_Shdr *)(file + header->e_shoff);
    for (int i = 0; i < header->e_shnum; i++) {
        if (table[i].sh_type != SHT_SYMTAB || table[i].sh_entsize != sizeof(Elf64_Sym) || table[i].sh_link >= header->e_shnum) {
            continue;
        }

        const uint8_t *symbols;
        size_t symbols_size;
        const Elf64_Shdr *names = &table[table[i].sh_link];
        if (!section_in(file, size, table[i].sh_offset, table[i].sh_size, &symbols, &symbols_size)
            || !section_in(file, size, names->sh_offset, names->sh_size, &program_symbols.names, &program_symbols.names_size)) {
            return false;
        }

        program_symbols.symbols = (const Elf64_Sym *)symbols;
        program_symbols.count = symbols_size / sizeof(Elf64_Sym);
        dl_iterate_phdr(find_program_image, &program_symbols.image);
        dl_iterate_phdr(find_program_end, &program_symbols.end);
        return program_symbols.image.image != NULL;
    }

    return false;
}

// The function of the program itself that 'at' is in, from its .symtab:
// its name and start, and where the program starts, as dladdr would give
// them; false where the address is not the program's, or it has no
// symbol table.
static bool program_symbol(const void *at, const char **symbol, const void **start, const void **image) {
    int state = __atomic_load_n(&symbols_state, __ATOMIC_ACQUIRE);
    if (state == 0) {
        int expected = 0;
        if (__atomic_compare_exchange_n(&symbols_state, &expected, 1, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            state = find_program_symbols() ? 2 : 3;
            __atomic_store_n(&symbols_state, state, __ATOMIC_RELEASE);
        }
    }

    while ((state = __atomic_load_n(&symbols_state, __ATOMIC_ACQUIRE)) == 1) {
        thread_yield();
    }

    if (state != 2 || (uintptr_t)at < (uintptr_t)program_symbols.image.image || (uintptr_t)at >= program_symbols.end) {
        return false;
    }

    uint64_t address = (uint64_t)((uintptr_t)at - (uintptr_t)program_symbols.image.slide);
    for (size_t i = 0; i < program_symbols.count; i++) {
        const Elf64_Sym *entry = &program_symbols.symbols[i];
        if (ELF64_ST_TYPE(entry->st_info) != STT_FUNC || entry->st_shndx == SHN_UNDEF || address < entry->st_value
            || address - entry->st_value >= entry->st_size) {
            continue;
        }

        const char *name = line_string_at(program_symbols.names, program_symbols.names_size, entry->st_name);
        if (name == NULL || name[0] == '\0') {
            continue;
        }

        *symbol = name;
        *start = (const void *)(uintptr_t)(entry->st_value + (uint64_t)program_symbols.image.slide);
        *image = program_symbols.image.image;
        return true;
    }

    return false;
}

#endif

// Whether the program expects to trap (expect_trap): its trap is then no
// crash to tell the system of.
static bool trap_expected;

_Noreturn static void stop_at_once(int status) {
    _exit(status);
}

#if defined(__APPLE__)
// What ReportCrash reads of each image in the process that crashed, and shows
// as its "asi" (Application Specific Information): the layout is the system's
// (CrashReporterClient.h), which Swift's and Rust's runtimes fill in too.
static struct {
    uint64_t version, message, signature, backtrace, message2, thread, dialog_mode, abort_cause;
} crash_annotations __attribute__((used, section("__DATA,__crash_info"))) = { .version = 5 };
#endif

// Called from a signal's handler too: no memory is made, no lock taken.
static void trap_note(const char *message, size_t length, const char *site) {
#if defined(__APPLE__)
    static char told[4096];
    size_t at = 0;
    const char *parts[] = { "fatal error: ", message, site == NULL ? "" : "\n  at ", site == NULL ? "" : site };
    for (int i = 0; i < 4; i++) {
        size_t count = i == 1 ? length : strlen(parts[i]);
        for (size_t j = 0; j < count && at < sizeof told - 1; j++) {
            told[at++] = parts[i][j] == '\0' ? ' ' : parts[i][j];
        }
    }

    told[at] = '\0';
    __atomic_store_n(&crash_annotations.message, (uint64_t)(uintptr_t)told, __ATOMIC_RELEASE);
#else
    (void)message, (void)length, (void)site;
#endif
}

// abort() has the system hear of the crash: macOS's ReportCrash writes a
// report, and shows a dialog where the process has a window; Linux's
// systemd-coredump or apport keeps a core. A trap the program expects ends
// it with the same status, 134, and nothing told. stderr is unbuffered.
_Noreturn static void stop_trapped(void) {
    if (__atomic_load_n(&trap_expected, __ATOMIC_ACQUIRE)) {
        _exit(134);
    }

    abort();
}

// What the process ends in from now on, a trap or any other signal, is not
// told to the system's crash reporter: on macOS no exception port hears of
// it, on Linux nothing may dump its core.
static void expect_trap(void) {
    __atomic_store_n(&trap_expected, true, __ATOMIC_RELEASE);
#if defined(__APPLE__)
    exception_mask_t crashes = EXC_MASK_CRASH;
#if defined(EXC_MASK_CORPSE_NOTIFY)
    crashes |= EXC_MASK_CORPSE_NOTIFY;
#endif
    task_set_exception_ports(mach_task_self(), crashes, MACH_PORT_NULL, EXCEPTION_DEFAULT, THREAD_STATE_NONE);
#else
    prctl(PR_SET_DUMPABLE, 0, 0, 0, 0);
#endif
}

// ---- The debugger --------------------------------------------------------

// Whether a debugger is tracing the process now (Debugger.isAttached): on
// macOS the kernel's P_TRACED flag for it, on Linux the TracerPid its
// /proc/self/status gives. Asked each time, as one may attach or leave.
bool sable_debugger_attached(void) {
#if defined(__APPLE__)
    int name[4] = { CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid() };
    struct kinfo_proc info;
    memset(&info, 0, sizeof info);
    size_t size = sizeof info;
    if (sysctl(name, 4, &info, &size, NULL, 0) != 0) {
        return false;
    }

    return (info.kp_proc.p_flag & P_TRACED) != 0;
#else
    FILE *status = fopen("/proc/self/status", "re");
    if (status == NULL) {
        return false;
    }

    char line[256];
    long tracer = 0;
    while (fgets(line, sizeof line, status) != NULL) {
        if (strncmp(line, "TracerPid:", 10) == 0) {
            tracer = strtol(line + 10, NULL, 10);
            break;
        }
    }

    fclose(status);
    return tracer != 0;
#endif
}

// ---- Every thread's frames ---------------------------------------------------

// Through a pipe: the system reads what is written to one, and says EFAULT of
// memory that is not there, where this thread would be stopped. No more at a
// time than any pipe holds.
static bool copy_if_mapped(void *to, const void *from, size_t size) {
    int ends[2];
    if (pipe(ends) != 0) {
        return false;
    }

    fcntl(ends[0], F_SETFD, FD_CLOEXEC);
    fcntl(ends[1], F_SETFD, FD_CLOEXEC);
    size_t copied = 0;
    while (copied < size) {
        size_t part = size - copied < 512 ? size - copied : 512;
        ssize_t written;
        do {
            written = write(ends[1], (const char *)from + copied, part);
        } while (written < 0 && errno == EINTR);
        if (written <= 0) {
            break;
        }

        ssize_t got;
        do {
            got = read(ends[0], (char *)to + copied, (size_t)written);
        } while (got < 0 && errno == EINTR);
        if (got != written) {
            break;
        }

        copied += (size_t)got;
    }

    close(ends[0]);
    close(ends[1]);
    return copied == size;
}

// Each thread is sent SIGURG, which says what it is in and goes on: a signal
// that does nothing by default, and which a program does not use (Go asks
// its threads to stop by it). One at a time, each given a while to answer.
static void *told_frames[BACKTRACE_DEPTH + 2];
static void *told_at; // where it was: a function with no frame of its own is in no walk of them
#if defined(__APPLE__) && defined(__aarch64__)
static void *told_link; // what the link register held, which the walk begins with
#endif
static int told_count;
// The thread asked, by the system's name for it, which takes the question by
// one exchange as it answers: a signal that reaches its thread once another
// is asked finds nothing for it. Else 0, none asked, or one of these.
static uintptr_t told_state;
#define TOLD_ANSWERING (UINTPTR_MAX - 1)
#define TOLD_ANSWERED UINTPTR_MAX
// How long a thread is waited for, in nanoseconds, before it is let be.
#define TELL_LIMIT 200000000

// The wait between two looks at what a thread answers, 'began' when the first
// was: most answer in a few microseconds, which others are let run in
// meanwhile; one that has not by then may not be running, and is looked at
// less and less often, a millisecond apart at the most. False once its time
// is over.
static bool tell_wait(int64_t began) {
    int64_t waited = sable_time_monotonic() - began;
    if (waited >= TELL_LIMIT) {
        return false;
    }

    if (waited < 100000) {
        thread_yield();
    } else {
        sable_time_sleep(waited / 2 < 1000000 ? waited / 2 : 1000000);
    }

    return true;
}

static uintptr_t own_thread(void) {
#if defined(__APPLE__)
    return (uintptr_t)pthread_self();
#else
    return (uintptr_t)syscall(SYS_gettid);
#endif
}

static void tell_frames(int number, siginfo_t *info, void *pointer) {
    (void)number;
    (void)info;
    const ucontext_t *context = pointer;
    int error = errno;
    uintptr_t asked = own_thread();
    if (__atomic_compare_exchange_n(&told_state, &asked, TOLD_ANSWERING, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        told_count = backtrace(told_frames, BACKTRACE_DEPTH + 2);
#if defined(__APPLE__) && defined(__aarch64__)
        told_at = (void *)__darwin_arm_thread_state64_get_pc(context->uc_mcontext->__ss);
        told_link = (void *)__darwin_arm_thread_state64_get_lr(context->uc_mcontext->__ss);
#elif defined(__APPLE__) && defined(__x86_64__)
        told_at = (void *)context->uc_mcontext->__ss.__rip;
#elif defined(__linux__) && defined(__aarch64__)
        told_at = (void *)context->uc_mcontext.pc;
#elif defined(__linux__) && defined(__x86_64__)
        told_at = (void *)context->uc_mcontext.gregs[REG_RIP];
#else
        (void)context;
        told_at = NULL;
#endif
        __atomic_store_n(&told_state, TOLD_ANSWERED, __ATOMIC_RELEASE);
    }

    errno = error;
}

#if defined(__APPLE__) && defined(__aarch64__)
// Whether both are in one function, neither being the start of the next.
static bool in_one_function(const void *a, const void *b) {
    Dl_info of_a, of_b;
    if (dladdr(a, &of_a) == 0 || dladdr(b, &of_b) == 0 || of_a.dli_fbase != of_b.dli_fbase) {
        return false;
    }

    const void *start = function_start_in((const struct mach_header_64 *)of_a.dli_fbase, a);
    if (start == NULL) {
        start = _Unwind_FindEnclosingFunction((void *)a);
        return start != NULL && start == _Unwind_FindEnclosingFunction((void *)b);
    }

    return start == function_start_in((const struct mach_header_64 *)of_b.dli_fbase, b);
}
#endif

// The thread is the one asked from now on, to be sent the signal; false while
// one that was let be is still at its answer, which has the only place for one.
static bool ask_thread(uintptr_t thread) {
    int64_t began = sable_time_monotonic();
    while (__atomic_load_n(&told_state, __ATOMIC_ACQUIRE) == TOLD_ANSWERING) {
        if (!tell_wait(began)) {
            return false;
        }
    }

    __atomic_store_n(&told_state, thread, __ATOMIC_RELEASE);
    return true;
}

// None is asked, unless one is at its answer: ask_thread waits for that one.
static void ask_no_thread(void) {
    uintptr_t left = __atomic_load_n(&told_state, __ATOMIC_ACQUIRE);
    while (left != TOLD_ANSWERING && !__atomic_compare_exchange_n(&told_state, &left, 0, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
    }
}

// What the thread asked answers, told on: where it was in place of the
// handler's own frame and the one the system calls a handler by, unless it
// follows those by itself. (A frame is an address after a call: name_frame
// looks a byte back.)
static void tell_thread(void (*told)(void **frames, int count, bool waits, uintptr_t thread), bool waits, uintptr_t thread) {
    int64_t began = sable_time_monotonic();
    do {
        if (__atomic_load_n(&told_state, __ATOMIC_ACQUIRE) == TOLD_ANSWERED) {
            void **frames = told_frames + 2;
            int count = told_count > 2 ? told_count - 2 : 0;
            if (told_at != NULL && (count == 0 || *frames != told_at)) {
                frames--;
                count = count < BACKTRACE_DEPTH ? count + 1 : count;
            }

#if defined(__APPLE__) && defined(__aarch64__)
            // The return address, less one, is in the call it is after.
            bool within = count > 1 && frames[1] == told_link && (count == 2 || frames[2] != told_link)
                && in_one_function(told_at, (const char *)told_link - 1);
            count = without_link(frames, count, told_link, within);
#endif
            if (told_at != NULL) {
                *frames = (char *)told_at + 1;
            }

            if (count > 0) {
                told(frames, count, waits, thread);
            }

            break;
        }
    } while (tell_wait(began));

    ask_no_thread();
}

// The threads that serve a tool, by the system's name for each (its id on
// Linux, the pthread_t on macOS): the endpoint's, and what a trace starts.
static uintptr_t tool_threads[4];

static void serves_tool(bool serves) {
    uintptr_t own = own_thread();
    for (size_t i = 0; i < sizeof tool_threads / sizeof tool_threads[0]; i++) {
        uintptr_t before = serves ? 0 : own;
        if (__atomic_compare_exchange_n(&tool_threads[i], &before, serves ? own : 0, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            return;
        }
    }
}

static bool is_tool_thread(uintptr_t thread) {
    for (size_t i = 0; i < sizeof tool_threads / sizeof tool_threads[0]; i++) {
        if (__atomic_load_n(&tool_threads[i], __ATOMIC_ACQUIRE) == thread) {
            return true;
        }
    }

    return false;
}

#if !defined(__APPLE__)
// Whether a thread is blocked in the system, asked before it is sent the
// signal that wakes it: its state in /proc, after its name, which may hold
// any character, a ')' too.
static bool thread_waits(const char *id) {
    char path[64], text[256];
    snprintf(path, sizeof path, "/proc/self/task/%.20s/stat", id);
    int file = open(path, O_RDONLY | O_CLOEXEC);
    if (file < 0) {
        return false;
    }

    ssize_t count = read(file, text, sizeof text - 1);
    close(file);
    text[count > 0 ? count : 0] = '\0';
    const char *end = strrchr(text, ')');
    return end != NULL && end[1] == ' ' && (end[2] == 'S' || end[2] == 'D');
}
#endif

// One caller at a time, as there is one place for an answer: a trace's thread
// and the one that answers "threads" may both be here.
static void each_thread_frames(void (*told)(void **frames, int count, bool waits, uintptr_t thread)) {
    static pthread_mutex_t asking = PTHREAD_MUTEX_INITIALIZER;
    struct sigaction action, before;
    memset(&action, 0, sizeof action);
    action.sa_sigaction = tell_frames;
    action.sa_flags = SA_RESTART | SA_SIGINFO;
    sigemptyset(&action.sa_mask);
    // What backtrace loads as it is first called is not for a handler to.
    void *first[1];
    (void)backtrace(first, 1);
    if (sigaction(SIGURG, &action, &before) != 0) {
        return;
    }

    pthread_mutex_lock(&asking);
    // False once one is stuck at its answer: the rest are not waited for too.
    bool asking_on = true;
#if defined(__APPLE__)
    thread_act_array_t threads;
    mach_msg_type_number_t count = 0;
    if (task_threads(mach_task_self(), &threads, &count) == KERN_SUCCESS) {
        for (mach_msg_type_number_t i = 0; i < count; i++) {
            pthread_t thread = pthread_from_mach_thread_np(threads[i]);
            if (thread != NULL && !pthread_equal(thread, pthread_self())) {
                // Asked before the signal, which wakes it.
                thread_basic_info_data_t state;
                mach_msg_type_number_t size = THREAD_BASIC_INFO_COUNT;
                bool waits = is_tool_thread((uintptr_t)thread)
                    || (thread_info(threads[i], THREAD_BASIC_INFO, (thread_info_t)&state, &size) == KERN_SUCCESS
                        && (state.run_state == TH_STATE_WAITING || state.run_state == TH_STATE_UNINTERRUPTIBLE));
                asking_on = asking_on && ask_thread((uintptr_t)thread);
                if (asking_on && pthread_kill(thread, SIGURG) == 0) {
                    tell_thread(told, waits, (uintptr_t)thread);
                }
            }

            mach_port_deallocate(mach_task_self(), threads[i]);
        }

        vm_deallocate(mach_task_self(), (vm_address_t)threads, count * sizeof *threads);
    }
#else
    DIR *threads = opendir("/proc/self/task");
    if (threads != NULL) {
        long own = syscall(SYS_gettid);
        struct dirent *entry;
        while ((entry = readdir(threads)) != NULL) {
            long id = strtol(entry->d_name, NULL, 10);
            if (id > 0 && id != own) {
                bool waits = is_tool_thread((uintptr_t)id) || thread_waits(entry->d_name);
                asking_on = asking_on && ask_thread((uintptr_t)id);
                if (asking_on && syscall(SYS_tgkill, (long)getpid(), id, (long)SIGURG) == 0) {
                    tell_thread(told, waits, (uintptr_t)id);
                }
            }
        }

        closedir(threads);
    }
#endif

    // Not put back: one that answers late is not to find another handler.
    ask_no_thread();
    pthread_mutex_unlock(&asking);
}

// ---- Stack overflow ------------------------------------------------------

// Recursion that runs off the end of a thread's stack touches the guard page
// below it, and the system sends SIGSEGV (SIGBUS on some). A handler can
// only run on a stack that is still there, so each thread is given a small
// one of its own (sigaltstack). The handler tells an overflow from any other
// bad access by where it was: at the low end of the thread's stack, which
// each thread notes as it starts.
static _Thread_local char *stack_low;

enum { SIGNAL_STACK = 64 * 1024, GUARD_SLACK = 64 * 1024, FRAME_SLACK = 1 << 20 };

// The lowest address of the calling thread's stack.
static char *thread_stack_low(void) {
#if defined(__APPLE__)
    pthread_t self = pthread_self();
    return (char *)pthread_get_stackaddr_np(self) - pthread_get_stacksize_np(self);
#else
    pthread_attr_t attributes;
    void *low = NULL;
    size_t size = 0;
    if (pthread_getattr_np(pthread_self(), &attributes) == 0) {
        pthread_attr_getstack(&attributes, &low, &size);
        pthread_attr_destroy(&attributes);
    }

    return low;
#endif
}

// What was there for SIGSEGV and SIGBUS before the runtime. A library is
// loaded into a program that may use them itself: .NET and Java make an
// exception of a null access by them, Go a panic, a crash reporter its report.
static struct sigaction fault_before[2];

static inline struct sigaction *before_for(int signal_number) {
    return &fault_before[signal_number == SIGBUS];
}

static inline bool is_handler(const struct sigaction *action) {
    return (action->sa_flags & SA_SIGINFO) != 0 || (action->sa_handler != SIG_DFL && action->sa_handler != SIG_IGN);
}

static void on_fault(int signal_number, siginfo_t *info, void *context) {
    char *address = info->si_addr;
    // Sent, by kill or raise, and no fault of an instruction's.
#if defined(__linux__)
    bool sent = info->si_code <= 0;
#elif defined(__APPLE__)
    // macOS does not surely say: the code of one that was sent may be a
    // fault's. Its address is then none of the stack's.
    bool sent = false;
#else
    bool sent = info->si_code == SI_USER || info->si_code == SI_QUEUE || info->si_code == 0;
#endif

    // Just below the stack — a frame larger than the guard page reaches
    // further — or in its last few pages.
    if (!sent && stack_low != NULL && address >= stack_low - FRAME_SLACK && address < stack_low + GUARD_SLACK) {
        // What the program printed before is its output, as before any trap.
        fflush(stdout);
        terminal_restore();
        static const char message[] = "fatal error: stack overflow: calls nested too deeply\n";
        ssize_t written = write(STDERR_FILENO, message, sizeof message - 1);
        (void)written;
        static const char said[] = "stack overflow: calls nested too deeply";
        trap_note(said, sizeof said - 1, NULL);
        signal(SIGABRT, SIG_DFL);
        stop_trapped();
    }

    // Not an overflow: the handler from before the runtime has it, which may
    // change the context and go on, or not come back at all.
    struct sigaction before = *before_for(signal_number);
    if (is_handler(&before)) {
        if (before.sa_flags & SA_RESETHAND) {
            memset(before_for(signal_number), 0, sizeof before);
        }

        if (before.sa_flags & SA_SIGINFO) {
            before.sa_sigaction(signal_number, info, context);
        } else {
            before.sa_handler(signal_number);
        }

        return;
    }

    // None: what the signal does without a handler, as the faulting
    // instruction runs again.
    terminal_restore();
    signal(signal_number, SIG_DFL);
    // One that was sent comes again as this returns, by itself. So does a
    // fault on macOS, which it may be: before its instruction runs again, and
    // so at the same place.
#if defined(__APPLE__)
    sent = true;
#endif
    if (sent) {
        raise(signal_number);
    }
}

// The main thread's stack for the handler, for as long as the program runs.
static _Alignas(16) char main_signal_stack[SIGNAL_STACK];

// Gives the calling thread — the main one, or a worker of the pool as it
// starts — a stack for the handler, unless it has one already, whose owner
// counts on it. False if it was not given this one.
static bool give_signal_stack(char *memory) {
    stack_t alternate = { 0 };
    if (memory == NULL || (sigaltstack(NULL, &alternate) == 0 && (alternate.ss_flags & SS_DISABLE) == 0)) {
        return false;
    }

    memset(&alternate, 0, sizeof alternate);
    alternate.ss_sp = memory;
    alternate.ss_size = SIGNAL_STACK;
    return sigaltstack(&alternate, NULL) == 0;
}

static const void *image_of(const void *at) {
    Dl_info info;
    return dladdr(at, &info) != 0 ? info.dli_fbase : NULL;
}

// Whether the runtime is in a shared library, not in the program itself.
static bool in_shared_library(void) {
#if defined(__APPLE__)
    const void *program = _dyld_get_image_header(0);
#else
    const void *program = (const void *)getauxval(AT_PHDR);
#endif
    const void *own = image_of((const void *)(uintptr_t)on_fault);
    program = program == NULL ? NULL : image_of(program);
    return own != NULL && program != NULL && own != program;
}

// The runtime's handler put before the one that is there, with what that one
// asked of the system for itself.
static void watch_fault(int signal_number) {
    struct sigaction action = { 0 }, *before = before_for(signal_number);
    sigemptyset(&action.sa_mask);
    if (sigaction(signal_number, NULL, before) == 0 && is_handler(before)) {
        action.sa_mask = before->sa_mask;
        action.sa_flags = before->sa_flags & (SA_NODEFER | SA_RESTART);
    }

    action.sa_sigaction = on_fault;
    action.sa_flags |= SA_SIGINFO | SA_ONSTACK;
    sigaction(signal_number, &action, NULL);
}

// A library that has the runtime in it stays loaded once opened, though its
// program closes it (#4269): the handlers here, those a program put over them
// and calls in turn, the pool's threads and each thread's end run its code
// until the process ends. The reference taken here is never given back.
static void stay_loaded(void) {
    Dl_info info;
    if (in_shared_library() && dladdr((const void *)(uintptr_t)on_fault, &info) != 0 && info.dli_fname != NULL) {
        dlopen(info.dli_fname, RTLD_NOW | RTLD_NOLOAD | RTLD_NODELETE);
    }
}

static void placement_note(void);

static void platform_start(void) {
    placement_note();
    stay_loaded();
    watch_fault(SIGSEGV);
    watch_fault(SIGBUS);
    // A thread that loads a library is its program's: where that handles
    // faults, an overflow of the thread's stack is one for it too (Java
    // throws a StackOverflowError).
    if (!is_handler(&fault_before[0]) || !in_shared_library()) {
        stack_low = thread_stack_low();
    }

    give_signal_stack(main_signal_stack);
}

// ---- Memory ----------------------------------------------------------------

// The system's mapping is aligned to a page, not to a slab: a slab more is
// mapped, and what lies outside the aligned ones within it unmapped.
static void *map_slabs(size_t size, int *count) {
    size_t room = size * (size_t)*count;
    char *mapped = mmap(NULL, room + size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (mapped == MAP_FAILED) {
        return NULL;
    }

    uintptr_t start = ((uintptr_t)mapped + size - 1) & ~(uintptr_t)(size - 1);
    size_t before = start - (uintptr_t)mapped;
    if (before > 0) {
        munmap(mapped, before);
    }

    if (size - before > 0) {
        munmap((char *)start + room, size - before);
    }

    return (void *)start;
}

static void unmap_slab(void *slab, size_t size) {
    munmap(slab, size);
}

static inline void *alloc_aligned(size_t alignment, size_t size) {
    void *block = NULL;
    return posix_memalign(&block, alignment, size) == 0 ? block : NULL;
}

static inline void free_aligned(void *block) {
    free(block);
}

static inline size_t block_size(void *block) {
#if defined(__APPLE__)
    return malloc_size(block);
#else
    return malloc_usable_size(block);
#endif
}

// The most this program's memory has held. On Linux, getrusage's ru_maxrss
// is the wrong measure: it survives execve, and exec sets it from the memory
// the process had before — after a fork that is the parent's resident set,
// and after a vfork (what .NET's Process.Start and posix_spawn use) the
// parent's memory itself. A program started by a test host of 270 MB says
// it peaked at 270 MB, whatever it used. VmHWM in /proc/self/status is the
// high-water mark of this program's own memory, which exec made new.
static int64_t peak_memory(void) {
#if defined(__linux__)
    FILE *status = fopen("/proc/self/status", "re");
    if (status != NULL) {
        char line[256];
        long long kib = -1;
        while (fgets(line, sizeof line, status) != NULL) {
            if (sscanf(line, "VmHWM: %lld kB", &kib) == 1) {
                break;
            }
        }

        fclose(status);
        if (kib >= 0) {
            return (int64_t)kib * 1024;
        }
    }
#endif

    struct rusage usage;
    if (getrusage(RUSAGE_SELF, &usage) != 0) {
        return 0;
    }

#ifdef __APPLE__
    return (int64_t)usage.ru_maxrss; // bytes
#else
    return (int64_t)usage.ru_maxrss * 1024; // kilobytes
#endif
}

// The memory the process holds now: its resident set. Linux says so in
// /proc/self/statm (in pages, the second number), macOS in its task's basic
// information; elsewhere 0.
static int64_t resident_memory(void) {
#if defined(__linux__)
    FILE *statm = fopen("/proc/self/statm", "re");
    if (statm != NULL) {
        long long size = 0, resident = -1;
        int read = fscanf(statm, "%lld %lld", &size, &resident);
        fclose(statm);
        if (read == 2 && resident >= 0) {
            return (int64_t)resident * (int64_t)sysconf(_SC_PAGESIZE);
        }
    }

    return 0;
#elif defined(__APPLE__)
    mach_task_basic_info_data_t info;
    mach_msg_type_number_t count = MACH_TASK_BASIC_INFO_COUNT;
    if (task_info(mach_task_self(), MACH_TASK_BASIC_INFO, (task_info_t)&info, &count) != KERN_SUCCESS) {
        return 0;
    }

    return (int64_t)info.resident_size;
#else
    return 0;
#endif
}

// The children's is in microseconds, as getrusage has it; the process's own
// from its clock, which is finer.
static int64_t processor_time(bool children) {
    if (!children) {
        struct timespec now;
        return clock_gettime(CLOCK_PROCESS_CPUTIME_ID, &now) == 0 ? (int64_t)now.tv_sec * 1000000000 + now.tv_nsec : -1;
    }

    struct rusage usage;
    if (getrusage(RUSAGE_CHILDREN, &usage) != 0) {
        return -1;
    }

    return ((int64_t)usage.ru_utime.tv_sec + usage.ru_stime.tv_sec) * 1000000000
        + ((int64_t)usage.ru_utime.tv_usec + usage.ru_stime.tv_usec) * 1000;
}

#if defined(__linux__)
// A counter of each thread the process has, and of every thread one of them
// starts from then on (inherit): none where the system gives none.
typedef struct ThreadCounters {
    int *files;
    int count;
    bool asked;
} ThreadCounters;

static void count_threads(ThreadCounters *counters, uint64_t what) {
    counters->asked = true;
    // All the threads first: one started by a thread that is counted
    // already is counted with it.
    long *ids = NULL;
    int found = 0, capacity = 0;
    DIR *threads = opendir("/proc/self/task");
    struct dirent *entry;
    while (threads != NULL && (entry = readdir(threads)) != NULL) {
        long id = strtol(entry->d_name, NULL, 10);
        if (id <= 0) {
            continue;
        }

        if (found == capacity) {
            capacity = capacity == 0 ? 64 : capacity * 2;
            long *grown = realloc(ids, (size_t)capacity * sizeof *grown);
            if (grown == NULL) {
                break;
            }

            ids = grown;
        }

        ids[found++] = id;
    }

    if (threads != NULL) {
        closedir(threads);
    }

    long own = 0;
    long *asked = found > 0 ? ids : &own;
    found = found > 0 ? found : 1;
    counters->files = malloc((size_t)found * sizeof *counters->files);
    struct perf_event_attr attributes;
    memset(&attributes, 0, sizeof attributes);
    attributes.type = PERF_TYPE_HARDWARE;
    attributes.size = sizeof attributes;
    attributes.config = what;
    attributes.exclude_kernel = 1;
    attributes.exclude_hv = 1;
    attributes.inherit = 1;
    for (int i = 0; counters->files != NULL && i < found; i++) {
        int file = (int)syscall(SYS_perf_event_open, &attributes, asked[i], -1, -1, PERF_FLAG_FD_CLOEXEC);
        if (file >= 0) {
            counters->files[counters->count++] = file;
        } else if (errno != ESRCH) { // not one that has ended
            // A part of the threads would be taken for all of them.
            while (counters->count > 0) {
                close(counters->files[--counters->count]);
            }

            break;
        }
    }

    free(ids);
}
#endif

// macOS counts for every process, and says so to the process itself. Linux
// counts what is asked for, from then on, with perf_event_open: user mode
// only, which perf_event_paranoid allows up to 2 (a container, or a virtual
// machine whose host does not pass the counters on, has none).
static int64_t hardware_counter(bool cycles) {
#if defined(__APPLE__) && !SABLE_IOS
    struct rusage_info_v4 usage;
    if (proc_pid_rusage(getpid(), RUSAGE_INFO_V4, (rusage_info_t *)&usage) != 0) {
        return -1;
    }

    int64_t count = (int64_t)(cycles ? usage.ri_cycles : usage.ri_instructions);
    return count > 0 ? count : -1;
#elif defined(__linux__)
    static ThreadCounters all[2];
    ThreadCounters *counters = &all[cycles];
    if (!counters->asked) {
        count_threads(counters, cycles ? PERF_COUNT_HW_CPU_CYCLES : PERF_COUNT_HW_INSTRUCTIONS);
    }

    int64_t total = counters->count > 0 ? 0 : -1;
    for (int i = 0; i < counters->count; i++) {
        uint64_t count;
        if (read(counters->files[i], &count, sizeof count) != sizeof count) {
            return -1;
        }

        total += (int64_t)count;
    }

    return total;
#else
    (void)cycles;
    return -1;
#endif
}

// ---- Time (Sable.Time's floor) ------------------------------------------

// macOS has CLOCK_MONOTONIC in whole microseconds, and CLOCK_MONOTONIC_RAW,
// which counts through a sleep as it does, as fine as the processor's counter.
int64_t sable_time_monotonic(void) {
#if defined(__APPLE__)
    return (int64_t)clock_gettime_nsec_np(CLOCK_MONOTONIC_RAW);
#else
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
#endif
}

// macOS counts CLOCK_MONOTONIC_RAW through a sleep, and CLOCK_UPTIME_RAW not;
// Linux's CLOCK_MONOTONIC already stops while the machine is suspended (its
// CLOCK_BOOTTIME is the one that does not).
int64_t sable_time_suspending(void) {
#if defined(__APPLE__)
    return (int64_t)clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
#else
    return sable_time_monotonic();
#endif
}

int64_t sable_time_wall_clock(void) {
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
}

// At least as long as asked: nanosleep resumes after a signal.
void sable_time_sleep(int64_t nanoseconds) {
    if (nanoseconds <= 0) {
        return;
    }

    struct timespec wait = { (time_t)(nanoseconds / 1000000000), (long)(nanoseconds % 1000000000) };
    while (nanosleep(&wait, &wait) != 0 && errno == EINTR) {
    }
}

// ---- Threads ---------------------------------------------------------------

static void mutex_init(PlatformMutex *mutex) {
    pthread_mutex_init(mutex, NULL);
}

static void mutex_lock(PlatformMutex *mutex) {
    pthread_mutex_lock(mutex);
}

static void mutex_unlock(PlatformMutex *mutex) {
    pthread_mutex_unlock(mutex);
}

static bool mutex_try_lock(PlatformMutex *mutex) {
    return pthread_mutex_trylock(mutex) == 0;
}

// What it looks like now, without taking its cache line from the thread that
// holds it; true where the system's mutex does not say.
static bool mutex_looks_free(PlatformMutex *mutex) {
#if defined(__GLIBC__)
    return __atomic_load_n(&mutex->__data.__lock, __ATOMIC_RELAXED) == 0;
#else
    (void)mutex;
    return true;
#endif
}

// A timed wait counts on the monotonic clock: macOS waits for a relative
// time, and elsewhere the condition is made to use that clock.
static void condition_init(PlatformCondition *condition) {
#if defined(__APPLE__)
    pthread_cond_init(condition, NULL);
#else
    pthread_condattr_t attributes;
    pthread_condattr_init(&attributes);
    pthread_condattr_setclock(&attributes, CLOCK_MONOTONIC);
    pthread_cond_init(condition, &attributes);
    pthread_condattr_destroy(&attributes);
#endif
}

static void condition_wait(PlatformCondition *condition, PlatformMutex *mutex, int64_t until) {
    if (until < 0) {
        pthread_cond_wait(condition, mutex);
        return;
    }

#if defined(__APPLE__)
    int64_t left = until - sable_time_monotonic();
    if (left <= 0) {
        return;
    }

    if (left > 86400000000000) {
        left = 86400000000000; // a day at most: the caller waits again
    }

    struct timespec wait = { (time_t)(left / 1000000000), (long)(left % 1000000000) };
    pthread_cond_timedwait_relative_np(condition, mutex, &wait);
#else
    struct timespec deadline = { (time_t)(until / 1000000000), (long)(until % 1000000000) };
    pthread_cond_timedwait(condition, mutex, &deadline);
#endif
}

static void condition_signal(PlatformCondition *condition) {
    pthread_cond_signal(condition);
}

static void condition_broadcast(PlatformCondition *condition) {
    pthread_cond_broadcast(condition);
}

// What macOS's kernel keeps of them by their address goes too (#1249).
static void mutex_destroy(PlatformMutex *mutex) {
    pthread_mutex_destroy(mutex);
}

static void condition_destroy(PlatformCondition *condition) {
    pthread_cond_destroy(condition);
}

// Whether the calling thread was given processors, or a priority, of its own.
// On Linux a thread it starts would have them too.
typedef struct Placed {
    bool bound, ranked;
} Placed;

static _Thread_local Placed placed_here;

// The calling thread, just started by one so placed, is where the program
// started, and as urgent: as on every other system.
static void placement_undo(Placed starter);

typedef struct ThreadStart {
    void (*run)(void *argument);
    void *argument;
    Placed starter;
} ThreadStart;

static void *thread_main(void *pointer) {
    ThreadStart start = *(ThreadStart *)pointer;
    free(pointer);
    placement_undo(start.starter);
    // A stack for the overflow handler, for as long as the thread runs.
    char *memory = malloc(SIGNAL_STACK);
    stack_low = thread_stack_low();
    bool given = give_signal_stack(memory);
    start.run(start.argument);
    if (given) {
        stack_t none = { .ss_flags = SS_DISABLE, .ss_size = SIGNAL_STACK };
        sigaltstack(&none, NULL);
    }

    free(memory);
    return NULL;
}

static _Thread_local int thread_start_failure;

static int thread_start_error(char **text) {
    *text = copy_text(strerror(thread_start_failure));
    return thread_start_failure;
}

static bool thread_start_sized(void (*run)(void *argument), void *argument, size_t stack) {
    ThreadStart *start = malloc(sizeof *start);
    if (start == NULL) {
        thread_start_failure = ENOMEM;
        return false;
    }

    start->run = run;
    start->argument = argument;
    start->starter = placed_here;
    pthread_attr_t attributes;
    pthread_attr_init(&attributes);
    // Whole pages, and room for a handler's frames and the runtime's own.
    enum { LEAST = 256 * 1024 };
    size_t page = (size_t)sysconf(_SC_PAGESIZE);
    stack = stack < LEAST ? LEAST : stack;
    stack = stack > SIZE_MAX - page ? SIZE_MAX / page * page : (stack + page - 1) / page * page;
    pthread_attr_setdetachstate(&attributes, PTHREAD_CREATE_DETACHED);
    pthread_t thread;
    thread_start_failure = pthread_attr_setstacksize(&attributes, stack);
    if (thread_start_failure == 0) {
        thread_start_failure = pthread_create(&thread, &attributes, thread_main, start);
    }

    pthread_attr_destroy(&attributes);
    if (thread_start_failure != 0) {
        free(start);
    }

    return thread_start_failure == 0;
}

// As large as the main thread's usually is: a task's calls run here.
static bool thread_start(void (*run)(void *argument), void *argument) {
    return thread_start_sized(run, argument, THREAD_STACK);
}

#if defined(__APPLE__)
static void placement_note(void) { }

static void placement_undo(Placed starter) {
    (void)starter;
}

static void thread_set_name(const char *name) {
    // A longer one is refused whole.
    char some[64];
    size_t length = text_fitting(name, sizeof some - 1);
    memcpy(some, name, length);
    some[length] = '\0';
    pthread_setname_np(some);
}

// A quality-of-service class: what the scheduler places a thread by, on
// performance cores or efficiency ones, as well as how soon it runs.
// Background runs on efficiency cores alone, and is slowed for I/O too.
static bool thread_set_priority(int priority) {
    static const qos_class_t classes[] = { QOS_CLASS_BACKGROUND, QOS_CLASS_UTILITY, QOS_CLASS_DEFAULT, QOS_CLASS_USER_INITIATED, QOS_CLASS_USER_INTERACTIVE };
    return pthread_set_qos_class_self_np(classes[priority + 2], 0) == 0;
}

static int thread_priority(void) {
    switch (qos_class_self()) {
    case QOS_CLASS_BACKGROUND:
        return -2;
    case QOS_CLASS_UTILITY:
        return -1;
    case QOS_CLASS_USER_INITIATED:
        return 1;
    case QOS_CLASS_USER_INTERACTIVE:
        return 2;
    default:
        return 0;
    }
}

// No binding to processors: the system places a thread by its class alone.
// (Affinity tags, THREAD_AFFINITY_POLICY, only group threads, and Apple's
// own processors ignore them.)
static bool thread_set_affinity(const int32_t *processors, int32_t count) {
    (void)processors;
    (void)count;
    return false;
}

static bool thread_affinity_possible(const int32_t *processors, int32_t count) {
    long there = sysconf(_SC_NPROCESSORS_CONF);
    for (int32_t i = 0; i < count; i++) {
        if (processors[i] >= there) {
            return false;
        }
    }

    return true;
}

static int32_t thread_affinity(int32_t **processors) {
    *processors = NULL;
    return 0;
}

static int64_t sysctl_number(const char *name) {
    int64_t value = 0;
    size_t size = sizeof value;
    if (sysctlbyname(name, &value, &size, NULL, 0) != 0) {
        return 0;
    }

    // Some are 32 bits, given in the first four bytes.
    return size == sizeof(int32_t) ? (int64_t) * (int32_t *)&value : value;
}

static int64_t perflevel_number(int level, const char *name) {
    char full[64];
    snprintf(full, sizeof full, "hw.perflevel%d.%s", level, name);
    return sysctl_number(full);
}

// The caches of 'cores' cores of 'smt' processors each from 'first' on:
// level 1's of each core, and level 2's of each 'per_l2' processors.
static void apple_caches(Topology *topology, int32_t first, int32_t cores, int32_t smt, int64_t l1d, int64_t l1i, int64_t l2, int32_t per_l2, int64_t line) {
    int32_t logical = cores * smt;
    int32_t *ids = malloc(sizeof(int32_t) * (size_t)(logical > 0 ? logical : 1));
    if (ids == NULL) {
        return;
    }

    for (int32_t core = 0; core < cores; core++) {
        for (int32_t i = 0; i < smt; i++) {
            ids[i] = first + core * smt + i;
        }

        topology_add_cache(topology, 1, CACHE_DATA, l1d, line, ids, smt);
        topology_add_cache(topology, 1, CACHE_INSTRUCTION, l1i, line, ids, smt);
    }

    per_l2 = per_l2 > 0 ? per_l2 : logical;
    for (int32_t start = 0; l2 > 0 && start < logical; start += per_l2) {
        int32_t count = start + per_l2 <= logical ? per_l2 : logical - start;
        for (int32_t i = 0; i < count; i++) {
            ids[i] = first + start + i;
        }

        topology_add_cache(topology, 2, CACHE_UNIFIED, l2, line, ids, count);
    }

    free(ids);
}

// hw.perflevelN for each kind of core, 0 the fastest. The system does not say
// which processor numbers are of which level: they are taken as Apple's
// systems number them, the slowest cores first, and a core's processors
// (SMT, on Intel's) one after another. One package and one node: there is
// no NUMA on a Mac.
static bool topology_read(Topology *topology) {
    int64_t levels = sysctl_number("hw.nperflevels");
    int64_t line = sysctl_number("hw.cachelinesize");
    int32_t next = 0;
    if (levels <= 0) {
        // Before macOS 12, or an Intel Mac: one kind of core, and what each
        // level of cache is shared by in hw.cacheconfig.
        int64_t physical = sysctl_number("hw.physicalcpu"), logical = sysctl_number("hw.logicalcpu");
        if (physical <= 0 || logical < physical) {
            return false;
        }

        int32_t smt = (int32_t)(logical / physical);
        for (int32_t i = 0; i < (int32_t)logical; i++) {
            topology_add(topology, i, i / smt, 0, 0, 0);
        }

        uint64_t shared[4] = { 0 };
        size_t size = sizeof shared;
        if (sysctlbyname("hw.cacheconfig", shared, &size, NULL, 0) != 0) {
            memset(shared, 0, sizeof shared);
        }

        int64_t per_l2 = shared[2] > 0 ? (int64_t)shared[2] : smt;
        apple_caches(topology, 0, (int32_t)physical, smt, sysctl_number("hw.l1dcachesize"), sysctl_number("hw.l1icachesize"), sysctl_number("hw.l2cachesize"), (int32_t)per_l2, line);
        next = (int32_t)logical;
    }

    for (int level = (int)levels - 1; level >= 0; level--) {
        int64_t physical = perflevel_number(level, "physicalcpu"), logical = perflevel_number(level, "logicalcpu");
        if (physical <= 0 || logical < physical) {
            continue;
        }

        int32_t smt = (int32_t)(logical / physical);
        int32_t first = next;
        for (int32_t i = 0; i < (int32_t)logical; i++, next++) {
            topology_add(topology, next, first + i / smt, 0, 0, (int32_t)(levels - 1 - level));
        }

        apple_caches(topology, first, (int32_t)physical, smt, perflevel_number(level, "l1dcachesize"), perflevel_number(level, "l1icachesize"),
            perflevel_number(level, "l2cachesize"), (int32_t)perflevel_number(level, "cpusperl2"), line);
    }

    // An Intel Mac's level 3, every core's; Apple's processors report none.
    int64_t l3 = sysctl_number("hw.l3cachesize");
    int32_t *all = next > 0 ? malloc(sizeof(int32_t) * (size_t)next) : NULL;
    if (l3 > 0 && all != NULL) {
        for (int32_t i = 0; i < next; i++) {
            all[i] = i;
        }

        topology_add_cache(topology, 3, CACHE_UNIFIED, l3, line, all, next);
    }

    free(all);
    return next > 0;
}

static int processor_count(void) {
    long count = sysconf(_SC_NPROCESSORS_ONLN);
    return count > 0 ? (int)count : 1;
}
#else
static void thread_set_name(const char *name) {
    // Fifteen bytes, and a NUL: fewer where that would split a character.
    char some[16];
    size_t length = text_fitting(name, sizeof some - 1);
    memcpy(some, name, length);
    some[length] = '\0';
    pthread_setname_np(pthread_self(), some);
}

// Each thread's nice value is its own on Linux; to be nicer is always allowed,
// to be less so only with CAP_SYS_NICE or a high enough RLIMIT_NICE. The
// lowest is SCHED_IDLE as well, which runs only where nothing else would;
// the others SCHED_OTHER, which a thread may go back to while its limit
// allows the nice value. The real-time policies are not used: they need
// privilege, and can keep the system itself from running.
static bool thread_set_priority(int priority) {
    placed_here.ranked = true;
    static const int nice[] = { 19, 10, 0, -5, -10 };
    struct sched_param parameters = { .sched_priority = 0 };
    int policy = sched_getscheduler(0);
    int wanted = priority == -2 ? SCHED_IDLE : SCHED_OTHER;
    if (policy != wanted && (policy == SCHED_IDLE || policy == SCHED_OTHER || policy == SCHED_BATCH)
        && sched_setscheduler(0, wanted, &parameters) != 0) {
        return false;
    }

    return setpriority(PRIO_PROCESS, (id_t)syscall(SYS_gettid), nice[priority + 2]) == 0;
}

static int thread_priority(void) {
    if (sched_getscheduler(0) == SCHED_IDLE) {
        return -2;
    }

    errno = 0;
    int nice = getpriority(PRIO_PROCESS, (id_t)syscall(SYS_gettid));
    if (nice == -1 && errno != 0) {
        return 0;
    }

    return nice >= 15 ? -2 : nice >= 5 ? -1 : nice > -3 ? 0 : nice > -8 ? 1 : 2;
}

// A set of processors big enough for the largest number, allocated.
static cpu_set_t *cpu_set_of(const int32_t *processors, int32_t count, size_t *size) {
    int32_t most = 0;
    for (int32_t i = 0; i < count; i++) {
        most = processors[i] > most ? processors[i] : most;
    }

    cpu_set_t *set = CPU_ALLOC((size_t)most + 1);
    if (set == NULL) {
        return NULL;
    }

    *size = CPU_ALLOC_SIZE((size_t)most + 1);
    CPU_ZERO_S(*size, set);
    for (int32_t i = 0; i < count; i++) {
        CPU_SET_S((size_t)processors[i], *size, set);
    }

    return set;
}

static bool thread_set_affinity(const int32_t *processors, int32_t count) {
    size_t size = 0;
    cpu_set_t *set = count > 0 ? cpu_set_of(processors, count, &size) : NULL;
    if (set == NULL) {
        return false;
    }

    bool bound = sched_setaffinity(0, size, set) == 0;
    placed_here.bound |= bound;
    CPU_FREE(set);
    return bound;
}

// What the process was given to run on, its policy and its nice value, as
// the runtime started: before any of the program's code gave its thread
// others.
static struct {
    cpu_set_t *processors; // NULL where the system does not say
    size_t size;
    int count;
    int policy, nice;
} process_placement;

// The calling thread bound to them, and put back as it was: the system takes
// a set that has any processor the thread may be given.
static bool thread_affinity_possible(const int32_t *processors, int32_t count) {
    size_t size = 0;
    cpu_set_t *set = cpu_set_of(processors, count, &size);
    cpu_set_t *before = process_placement.size > 0 ? malloc(process_placement.size) : NULL;
    bool possible = false;
    if (set != NULL && before != NULL && sched_getaffinity(0, process_placement.size, before) == 0 && sched_setaffinity(0, size, set) == 0) {
        possible = true;
        sched_setaffinity(0, process_placement.size, before);
    }

    free(before);
    if (set != NULL) {
        CPU_FREE(set);
    }

    return possible;
}

static void placement_note(void) {
    process_placement.policy = sched_getscheduler(0);
    process_placement.nice = getpriority(PRIO_PROCESS, (id_t)syscall(SYS_gettid));
    // As large as the kernel's own sets are, which it refuses less than.
    for (int size = 1024; size <= 1 << 20; size *= 2) {
        cpu_set_t *set = CPU_ALLOC((size_t)size);
        if (set == NULL) {
            return;
        }

        size_t bytes = CPU_ALLOC_SIZE((size_t)size);
        if (sched_getaffinity(0, bytes, set) == 0) {
            process_placement.processors = set;
            process_placement.size = bytes;
            process_placement.count = CPU_COUNT_S(bytes, set);
            return;
        }

        CPU_FREE(set);
    }
}

// Where the thread may not be as quick again as the process was (without
// CAP_SYS_NICE), it stays as its starter is.
static void placement_undo(Placed starter) {
    if (starter.bound && process_placement.processors != NULL) {
        sched_setaffinity(0, process_placement.size, process_placement.processors);
    }

    if (starter.ranked) {
        struct sched_param parameters = { .sched_priority = 0 };
        if (sched_getscheduler(0) == SCHED_IDLE && process_placement.policy != SCHED_IDLE) {
            sched_setscheduler(0, process_placement.policy == SCHED_BATCH ? SCHED_BATCH : SCHED_OTHER, &parameters);
        }

        setpriority(PRIO_PROCESS, (id_t)syscall(SYS_gettid), process_placement.nice);
    }
}

static int32_t thread_affinity(int32_t **processors) {
    *processors = NULL;
    for (int size = 1024; size <= 1 << 20; size *= 2) {
        cpu_set_t *set = CPU_ALLOC((size_t)size);
        if (set == NULL) {
            return 0;
        }

        size_t bytes = CPU_ALLOC_SIZE((size_t)size);
        if (sched_getaffinity(0, bytes, set) != 0) {
            CPU_FREE(set);
            if (errno == EINVAL) {
                continue;
            }

            return 0;
        }

        int32_t count = (int32_t)CPU_COUNT_S(bytes, set), found = 0;
        *processors = malloc(sizeof(int32_t) * (size_t)(count > 0 ? count : 1));
        for (int i = 0; *processors != NULL && i < size && found < count; i++) {
            if (CPU_ISSET_S((size_t)i, bytes, set)) {
                (*processors)[found++] = i;
            }
        }

        CPU_FREE(set);
        return *processors != NULL ? found : 0;
    }

    return 0;
}

// The numbers a list in sysfs has, "0-3,8,10-11": how many, in memory the
// caller frees; 0 where it cannot be read.
static int32_t sysfs_list(const char *path, int32_t **numbers) {
    *numbers = NULL;
    FILE *file = fopen(path, "re");
    if (file == NULL) {
        return 0;
    }

    char text[8192];
    char *read = fgets(text, sizeof text, file);
    fclose(file);
    if (read == NULL) {
        return 0;
    }

    int32_t count = 0, capacity = 0;
    for (char *at = text; *at != '\0' && *at != '\n';) {
        char *end;
        long first = strtol(at, &end, 10), last = first;
        if (end == at || first < 0) {
            break;
        }

        if (*end == '-') {
            at = end + 1;
            last = strtol(at, &end, 10);
            if (end == at || last < first) {
                break;
            }
        }

        for (long n = first; n <= last && n < 1 << 20; n++) {
            if (count == capacity) {
                capacity = capacity > 0 ? capacity * 2 : 16;
                int32_t *more = realloc(*numbers, sizeof(int32_t) * (size_t)capacity);
                if (more == NULL) {
                    free(*numbers);
                    *numbers = NULL;
                    return 0;
                }

                *numbers = more;
            }

            (*numbers)[count++] = (int32_t)n;
        }

        at = *end == ',' ? end + 1 : end;
    }

    return count;
}

// A number a file in sysfs holds, with K, M or G after it multiplied; or
// 'otherwise'.
static int64_t sysfs_number(const char *path, int64_t otherwise) {
    FILE *file = fopen(path, "re");
    if (file == NULL) {
        return otherwise;
    }

    char text[64];
    char *read = fgets(text, sizeof text, file);
    fclose(file);
    char *end;
    long long number = read != NULL ? strtoll(text, &end, 10) : 0;
    if (read == NULL || end == text) {
        return otherwise;
    }

    return number * (*end == 'K' ? 1024 : *end == 'M' ? 1024 * 1024 : *end == 'G' ? 1024 * 1024 * 1024 : 1);
}

static bool sysfs_has(const int32_t *numbers, int32_t count, int32_t number) {
    for (int32_t i = 0; i < count; i++) {
        if (numbers[i] == number) {
            return true;
        }
    }

    return false;
}

// A core's number: the first of its processors, as the kernel lists them. Its
// core_id may be another core's too, as a machine whose cores are in clusters
// may number each cluster's from 0 (#2017): it is used only where there is no
// list, and then out of the way of the processors' numbers.
static int64_t sysfs_core(const char *sys, int32_t id) {
    // The second is the first's name before Linux 5.
    static const char *const lists[] = { "core_cpus_list", "thread_siblings_list" };
    char path[4096];
    for (int i = 0; i < 2; i++) {
        snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/topology/%s", sys, id, lists[i]);
        int32_t *siblings;
        int32_t count = sysfs_list(path, &siblings);
        int32_t first = count > 0 ? siblings[0] : -1;
        free(siblings);
        if (first >= 0) {
            return first;
        }
    }

    snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/topology/core_id", sys, id);
    int64_t core = sysfs_number(path, -1);
    return core >= 0 ? (int64_t)1 << 31 | core : id;
}

// /sys/devices/system/cpu: each online processor's core and package, and its
// caches; /sys/devices/system/node, which nodes there are and which each is in,
// all in node 0 where it has no list of them. A hybrid Intel
// processor lists its kinds of core in /sys/devices/cpu_core and cpu_atom;
// an ARM one gives each processor's capacity, 1024 the fastest's. 'sys' is
// /sys, or a tree made to be read in its place.
static bool sysfs_topology(Topology *topology, const char *sys) {
    char path[4096];
    int32_t *online;
    snprintf(path, sizeof path, "%s/devices/system/cpu/online", sys);
    int32_t count = sysfs_list(path, &online);
    if (count == 0) {
        return false;
    }

    int32_t *nodes = calloc((size_t)count, sizeof(int32_t));
    int32_t *fast, *slow;
    snprintf(path, sizeof path, "%s/devices/cpu_core/cpus", sys);
    int32_t fast_count = sysfs_list(path, &fast);
    snprintf(path, sizeof path, "%s/devices/cpu_atom/cpus", sys);
    int32_t slow_count = sysfs_list(path, &slow);
    int32_t *listed;
    snprintf(path, sizeof path, "%s/devices/system/node/online", sys);
    int32_t node_count = sysfs_list(path, &listed);
    for (int32_t n = 0; nodes != NULL && n < node_count; n++) {
        snprintf(path, sizeof path, "%s/devices/system/node/node%d/cpulist", sys, listed[n]);
        int32_t *in;
        int32_t in_count = sysfs_list(path, &in);
        for (int32_t i = 0; i < count; i++) {
            if (sysfs_has(in, in_count, online[i])) {
                nodes[i] = listed[n];
            }
        }

        free(in);
    }

    free(listed);
    for (int32_t i = 0; i < count; i++) {
        int32_t id = online[i];
        int64_t core = sysfs_core(sys, id);
        snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/topology/physical_package_id", sys, id);
        int64_t package = sysfs_number(path, 0);
        snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/cpu_capacity", sys, id);
        int64_t capacity = sysfs_number(path, -1);
        int32_t efficiency = fast_count > 0 && slow_count > 0 ? (sysfs_has(fast, fast_count, id) ? 1 : 0)
            : capacity >= 0 ? (int32_t)capacity : 0;
        topology_add(topology, id, core, package < 0 ? 0 : package, nodes != NULL ? nodes[i] : 0, efficiency);
    }

    for (int32_t i = 0; i < count; i++) {
        for (int index = 0; index < 32; index++) {
            int id = online[i];
            snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/cache/index%d/level", sys, id, index);
            int64_t level = sysfs_number(path, -1);
            if (level < 0) {
                break;
            }

            snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/cache/index%d/type", sys, id, index);
            FILE *file = fopen(path, "re");
            char type[32] = "";
            if (file != NULL) {
                if (fgets(type, sizeof type, file) == NULL) {
                    type[0] = '\0';
                }

                fclose(file);
            }

            int32_t kind = strncmp(type, "Data", 4) == 0 ? CACHE_DATA : strncmp(type, "Instruction", 11) == 0 ? CACHE_INSTRUCTION : CACHE_UNIFIED;
            snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/cache/index%d/size", sys, id, index);
            int64_t size = sysfs_number(path, 0);
            snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/cache/index%d/coherency_line_size", sys, id, index);
            int64_t line = sysfs_number(path, 0);
            snprintf(path, sizeof path, "%s/devices/system/cpu/cpu%d/cache/index%d/shared_cpu_list", sys, id, index);
            int32_t *shared;
            int32_t shared_count = sysfs_list(path, &shared);
            if (shared_count == 0) {
                free(shared);
                shared = malloc(sizeof(int32_t));
                if (shared != NULL) {
                    shared[0] = id;
                    shared_count = 1;
                }
            }

            topology_add_cache(topology, (int32_t)level, kind, size, line, shared, shared_count);
            free(shared);
        }
    }

    free(nodes);
    free(fast);
    free(slow);
    free(online);
    return true;
}

// SABLE_SYSFS names a tree to read in place of /sys, for tests.
static bool topology_read(Topology *topology) {
    const char *sys = getenv("SABLE_SYSFS");
    return sysfs_topology(topology, sys != NULL && *sys != '\0' ? sys : "/sys");
}

// The processors a control group's quota comes to, rounded up: what the file
// holds, "quota period" or, in version 1, the quota, with its period in
// another. 0: no limit.
static long quota_of(const char *directory, bool second) {
    char path[4096 + 64], text[64];
    long long quota = -1, period = 0;
    snprintf(path, sizeof path, "%s/%s", directory, second ? "cpu.max" : "cpu.cfs_quota_us");
    FILE *file = fopen(path, "re");
    if (file == NULL) {
        return 0;
    }

    char *read = fgets(text, sizeof text, file);
    fclose(file);
    if (read == NULL) {
        return 0;
    }

    if (second) {
        if (sscanf(text, "%lld %lld", &quota, &period) != 2) {
            return 0;
        }
    } else {
        quota = atoll(text);
        snprintf(path, sizeof path, "%s/cpu.cfs_period_us", directory);
        file = fopen(path, "re");
        if (file != NULL) {
            if (fgets(text, sizeof text, file) != NULL) {
                period = atoll(text);
            }

            fclose(file);
        }
    }

    return quota > 0 && period > 0 ? (long)((quota + period - 1) / period) : 0;
}

// The least of the limits on the program's control group and those it is in;
// 0: none.
static long group_limit(void) {
    FILE *groups = fopen("/proc/self/cgroup", "re");
    if (groups == NULL) {
        return 0;
    }

    long least = 0;
    char line[4096];
    while (fgets(line, sizeof line, groups) != NULL) {
        // "number:controllers:path", and "0::path" in version 2.
        line[strcspn(line, "\n")] = '\0';
        char *controllers = strchr(line, ':');
        char *path = controllers != NULL ? strchr(controllers + 1, ':') : NULL;
        if (path == NULL) {
            continue;
        }

        *path++ = '\0';
        controllers++;
        bool second = controllers[0] == '\0';
        bool cpu = false;
        char *rest = NULL;
        for (char *each = strtok_r(controllers, ",", &rest); each != NULL; each = strtok_r(NULL, ",", &rest)) {
            cpu |= strcmp(each, "cpu") == 0;
        }

        if (!second && !cpu) {
            continue;
        }

        char directory[4096 + 32];
        const char *root = second ? "/sys/fs/cgroup" : "/sys/fs/cgroup/cpu";
        for (;;) {
            snprintf(directory, sizeof directory, "%s%s", root, strcmp(path, "/") == 0 ? "" : path);
            long limit = quota_of(directory, second);
            if (limit > 0 && (least == 0 || limit < least)) {
                least = limit;
            }

            char *up = strrchr(path, '/');
            if (up == NULL || path[0] == '\0') {
                break;
            }

            *up = '\0';
        }
    }

    fclose(groups);
    return least;
}

static int processor_count(void) {
    static int known;
    int count = __atomic_load_n(&known, __ATOMIC_RELAXED);
    if (count > 0) {
        return count;
    }

    long most = process_placement.count > 0 ? process_placement.count : sysconf(_SC_NPROCESSORS_ONLN);
    long limit = group_limit();
    if (limit > 0 && limit < most) {
        most = limit;
    }

    count = most > 0 ? (int)most : 1;
    __atomic_store_n(&known, count, __ATOMIC_RELAXED);
    return count;
}
#endif

static void thread_yield(void) {
    sched_yield();
}

#if defined(__linux__)
// The futexes of this process alone (PRIVATE), which the kernel finds by
// address. The wait fails where the word has changed (EAGAIN) or a signal
// came (EINTR): either way the caller looks again.
static void word_wait(int32_t *word, int32_t expected, int64_t nanoseconds) {
    int saved = errno;
    struct timespec most = { (time_t)(nanoseconds / 1000000000), (long)(nanoseconds % 1000000000) };
    syscall(SYS_futex, word, FUTEX_WAIT_PRIVATE, expected, nanoseconds < 0 ? NULL : &most, NULL, 0);
    errno = saved;
}

static void word_wake(int32_t *word) {
    int saved = errno;
    syscall(SYS_futex, word, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0);
    errno = saved;
}

// Linux 4.14's, for a process that has said it will use it: said the first
// time it is refused.
static bool process_barrier(void) {
#if defined(__ANDROID__)
    if (!android_has_level(29)) {
        return false;
    }
#endif
    int saved = errno;
    bool done = syscall(SYS_membarrier, MEMBARRIER_CMD_PRIVATE_EXPEDITED, 0, 0) == 0
        || (syscall(SYS_membarrier, MEMBARRIER_CMD_REGISTER_PRIVATE_EXPEDITED, 0, 0) == 0
            && syscall(SYS_membarrier, MEMBARRIER_CMD_PRIVATE_EXPEDITED, 0, 0) == 0);
    errno = saved;
    return done;
}
#endif

static void foreign_thread_end(void *pointer); // foreign.c

#if defined(__APPLE__)
// Run while the thread's own variables are still there, which a pthread key's
// destructor may come after.
void _tlv_atexit(void (*run)(void *value), void *value);

static void platform_at_thread_exit(void *value) {
    _tlv_atexit(foreign_thread_end, value);
}
#else
static pthread_key_t foreign_key;

static void foreign_key_make(void) {
    if (pthread_key_create(&foreign_key, foreign_thread_end) != 0) {
        sable_trap("no thread key is left");
    }
}

static void platform_at_thread_exit(void *value) {
    static pthread_once_t once = PTHREAD_ONCE_INIT;
    pthread_once(&once, foreign_key_make);
    pthread_setspecific(foreign_key, value);
}
#endif

// ---- Libraries ---------------------------------------------------------------

static char *dynamic_error(void) {
    const char *message = dlerror();
    return copy_text(message != NULL ? message : "the system does not say why");
}

static void *library_open(const char *path, int flags, char **message) {
    int mode = RTLD_NOW | ((flags & LIBRARY_GLOBAL) != 0 ? RTLD_GLOBAL : RTLD_LOCAL);
    if ((flags & LIBRARY_STAYS) != 0) {
        mode |= RTLD_NODELETE;
    }

    void *library = dlopen(path, mode);
    if (library == NULL) {
        *message = dynamic_error();
    }

    return library;
}

// A symbol may be at NULL: only dlerror says whether it is there.
static bool library_symbol(void *library, const char *name, void **address, char **message) {
    dlerror();
    *address = dlsym(library, name);
    const char *why = *address == NULL ? dlerror() : NULL;
    if (why != NULL) {
        *message = copy_text(why);
    }

    return why == NULL;
}

static void library_close(void *library) {
    dlclose(library);
}

#if defined(__APPLE__)
// The image holding the address: its Mach-O header, from dladdr, and its
// segments' extent, slid as the image was loaded.
static bool library_bounds(void *library, const void *inside, uintptr_t *low, uintptr_t *high) {
    (void)library;
    Dl_info info;
    if (dladdr(inside, &info) == 0 || info.dli_fbase == NULL) {
        return false;
    }

    const struct mach_header_64 *header = info.dli_fbase;
    const struct load_command *command = (const struct load_command *)(header + 1);
    uintptr_t text = 0, end = 0;
    bool found = false;
    for (uint32_t i = 0; i < header->ncmds; i++) {
        if (command->cmd == LC_SEGMENT_64) {
            const struct segment_command_64 *segment = (const struct segment_command_64 *)command;
            if (strcmp(segment->segname, "__TEXT") == 0) {
                text = (uintptr_t)segment->vmaddr;
                found = true;
            }

            if (strcmp(segment->segname, "__PAGEZERO") != 0 && segment->vmaddr + segment->vmsize > end) {
                end = (uintptr_t)(segment->vmaddr + segment->vmsize);
            }
        }

        command = (const struct load_command *)((const char *)command + command->cmdsize);
    }

    if (!found) {
        return false;
    }

    uintptr_t slide = (uintptr_t)header - text;
    *low = (uintptr_t)header;
    *high = end + slide;
    return true;
}
#else
typedef struct {
    uintptr_t address, low, high;
    bool found;
} LibraryBounds;

// The loaded object whose segments hold the address: from its first loaded segment to past its last.
static int library_bounds_of(struct dl_phdr_info *info, size_t size, void *data) {
    (void)size;
    LibraryBounds *bounds = data;
    uintptr_t low = UINTPTR_MAX, high = 0;
    for (int i = 0; i < info->dlpi_phnum; i++) {
        if (info->dlpi_phdr[i].p_type == PT_LOAD) {
            uintptr_t start = (uintptr_t)(info->dlpi_addr + info->dlpi_phdr[i].p_vaddr);
            uintptr_t end = start + (uintptr_t)info->dlpi_phdr[i].p_memsz;
            low = start < low ? start : low;
            high = end > high ? end : high;
        }
    }

    if (bounds->address >= low && bounds->address < high) {
        bounds->low = low;
        bounds->high = high;
        bounds->found = true;
        return 1;
    }

    return 0;
}

static bool library_bounds(void *library, const void *inside, uintptr_t *low, uintptr_t *high) {
    (void)library;
    LibraryBounds bounds = { (uintptr_t)inside, 0, 0, false };
    dl_iterate_phdr(library_bounds_of, &bounds);
    *low = bounds.low;
    *high = bounds.high;
    return bounds.found;
}
#endif

// ---- The I/O reactor -------------------------------------------------------

// kqueue where there is one (macOS, the BSDs), epoll on Linux. Sockets are
// watched edge-triggered for both directions (EV_CLEAR, EPOLLET), and a
// wake is a user event (EVFILT_USER) or an eventfd.
static int reactor_fd = -1;

#if defined(__linux__)
static int reactor_waker = -1;

static bool reactor_open(void) {
    reactor_fd = epoll_create1(EPOLL_CLOEXEC);
    reactor_waker = reactor_fd < 0 ? -1 : eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
    struct epoll_event event = { .events = EPOLLIN | EPOLLET, .data.ptr = NULL };
    if (reactor_waker >= 0 && epoll_ctl(reactor_fd, EPOLL_CTL_ADD, reactor_waker, &event) == 0) {
        return true;
    }

    // Asked for again by the next that needs it.
    reactor_refusal = errno;
    if (reactor_waker >= 0) {
        close(reactor_waker);
    }

    if (reactor_fd >= 0) {
        close(reactor_fd);
    }

    return false;
}

static bool reactor_add(PlatformSocket socket, void *key) {
    struct epoll_event event = { .events = EPOLLIN | EPOLLOUT | EPOLLRDHUP | EPOLLET, .data.ptr = key };
    if (epoll_ctl(reactor_fd, EPOLL_CTL_ADD, (int)socket, &event) == 0) {
        return true;
    }

    // EPERM is of a descriptor that has no readiness, a file's.
    reactor_refusal = errno == EPERM ? 0 : errno;
    return false;
}

static void reactor_remove(PlatformSocket socket) {
    epoll_ctl(reactor_fd, EPOLL_CTL_DEL, (int)socket, NULL);
}

static int reactor_wait(ReactorEvent *events, int capacity, int64_t until) {
    struct epoll_event ready[64];
    if (capacity > 64) {
        capacity = 64;
    }

    int timeout = -1;
    if (until >= 0) {
        int64_t left = until - sable_time_monotonic();
        // Milliseconds, rounded up: never woken before the deadline.
        timeout = left <= 0 ? 0 : left / 1000000 >= INT32_MAX ? INT32_MAX : (int)((left + 999999) / 1000000);
    }

    int count = epoll_wait(reactor_fd, ready, capacity, timeout);
    int n = 0;
    for (int i = 0; i < count; i++) {
        if (ready[i].data.ptr == NULL) {
            uint64_t ignored;
            ssize_t got = read(reactor_waker, &ignored, sizeof ignored);
            (void)got;
            continue;
        }

        uint32_t what = ready[i].events;
        events[n].key = ready[i].data.ptr;
        // A hang-up or an error is readiness too: the call made next says what it is.
        events[n].events = (what & (EPOLLIN | EPOLLRDHUP | EPOLLHUP | EPOLLERR) ? REACTOR_READABLE : 0)
                           | (what & (EPOLLOUT | EPOLLHUP | EPOLLERR) ? REACTOR_WRITABLE : 0);
        n++;
    }

    return n;
}

static void reactor_wake(void) {
    uint64_t one = 1;
    ssize_t written = write(reactor_waker, &one, sizeof one);
    (void)written;
}
#else
static bool reactor_open(void) {
    reactor_fd = kqueue();
    if (reactor_fd < 0) {
        reactor_refusal = errno;
        return false;
    }

    fcntl(reactor_fd, F_SETFD, FD_CLOEXEC);
    struct kevent wake;
    EV_SET(&wake, 0, EVFILT_USER, EV_ADD | EV_CLEAR, 0, 0, NULL);
    if (kevent(reactor_fd, &wake, 1, NULL, 0, NULL) == 0) {
        return true;
    }

    // Asked for again by the next that needs it.
    reactor_refusal = errno;
    close(reactor_fd);
    return false;
}

static bool reactor_add(PlatformSocket socket, void *key) {
    struct kevent changes[2];
    EV_SET(&changes[0], (uintptr_t)socket, EVFILT_READ, EV_ADD | EV_CLEAR, 0, 0, key);
    EV_SET(&changes[1], (uintptr_t)socket, EVFILT_WRITE, EV_ADD | EV_CLEAR, 0, 0, key);
    if (kevent(reactor_fd, changes, 2, NULL, 0, NULL) == 0) {
        return true;
    }

    // EINVAL is of a descriptor of a kind that no filter knows.
    reactor_refusal = errno == EINVAL ? 0 : errno;
    return false;
}

static void reactor_remove(PlatformSocket socket) {
    struct kevent changes[2];
    EV_SET(&changes[0], (uintptr_t)socket, EVFILT_READ, EV_DELETE, 0, 0, NULL);
    EV_SET(&changes[1], (uintptr_t)socket, EVFILT_WRITE, EV_DELETE, 0, 0, NULL);
    kevent(reactor_fd, changes, 2, NULL, 0, NULL);
}

static int reactor_wait(ReactorEvent *events, int capacity, int64_t until) {
    struct kevent ready[64];
    if (capacity > 64) {
        capacity = 64;
    }

    struct timespec timeout, *wait = NULL;
    if (until >= 0) {
        int64_t left = until - sable_time_monotonic();
        if (left < 0) {
            left = 0;
        } else if (left > 86400000000000) {
            left = 86400000000000; // a day at most: the caller waits again
        }

        timeout.tv_sec = (time_t)(left / 1000000000);
        timeout.tv_nsec = (long)(left % 1000000000);
        wait = &timeout;
    }

    int count = kevent(reactor_fd, NULL, 0, ready, capacity, wait);
    int n = 0;
    for (int i = 0; i < count; i++) {
        if (ready[i].filter == EVFILT_USER) {
            continue;
        }

        // The two directions of one socket come as two events: one each.
        events[n].key = ready[i].udata;
        events[n].events = ready[i].filter == EVFILT_READ ? REACTOR_READABLE : REACTOR_WRITABLE;
        n++;
    }

    return n;
}

static void reactor_wake(void) {
    struct kevent wake;
    EV_SET(&wake, 0, EVFILT_USER, 0, NOTE_TRIGGER, 0, NULL);
    kevent(reactor_fd, &wake, 1, NULL, 0, NULL);
}
#endif

static void reactor_arm(PlatformSocket socket, void *key, int events) {
    (void)socket;
    (void)key;
    (void)events;
}

// ---- Sockets -----------------------------------------------------------------

// What the system said of the last call that failed, as the library tells
// failures apart.
static int socket_error_kind(int code) {
    switch (code) {
        case ECONNRESET: case EPIPE: case ENOTCONN: case ECONNABORTED: case ESHUTDOWN: return NET_ERROR_DISCONNECTED;
        case ECONNREFUSED: return NET_ERROR_REFUSED;
        case ETIMEDOUT: return NET_ERROR_TIMED_OUT;
        case ENETUNREACH: case EHOSTUNREACH: case ENETDOWN: case EHOSTDOWN: return NET_ERROR_UNREACHABLE;
        case EADDRINUSE: return NET_ERROR_IN_USE;
        case EADDRNOTAVAIL: return NET_ERROR_UNREACHABLE;
        case EACCES: case EPERM: return NET_ERROR_PERMISSION;
        case EMFILE: case ENFILE: case ENOBUFS: case ENOMEM: return NET_ERROR_TRY_LATER;
        case EINVAL: case ENAMETOOLONG: case EDESTADDRREQ: case EISCONN: case EDOM: return NET_ERROR_INVALID;
        case EMSGSIZE: return NET_ERROR_TOO_LONG;
        case ENOENT: case ENOTDIR: return NET_ERROR_NOT_FOUND;
        case EOPNOTSUPP: case ENOPROTOOPT: case EAFNOSUPPORT: case EPROTONOSUPPORT: case EPROTOTYPE: return NET_ERROR_UNSUPPORTED;
        default: return NET_ERROR_OTHER;
    }
}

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

// Nonblocking, closed on exec, and never a SIGPIPE: a write to a closed
// connection fails instead.
static bool socket_prepare(int fd) {
    int flags = fcntl(fd, F_GETFL, 0);
    if (flags < 0 || fcntl(fd, F_SETFL, flags | O_NONBLOCK) < 0 || fcntl(fd, F_SETFD, FD_CLOEXEC) < 0) {
        return false;
    }

#ifdef SO_NOSIGPIPE
    int one = 1;
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof one);
#endif
    return true;
}

static int64_t socket_send_file(PlatformSocket socket, PlatformFile file, int64_t offset, int64_t count) {
#if defined(__linux__)
    // sendfile has no MSG_NOSIGNAL: SIGPIPE is blocked on the thread for
    // the call, and one it raised taken, as pipe_write does.
    sigset_t broken, before, pending;
    sigemptyset(&broken);
    sigaddset(&broken, SIGPIPE);
    sigpending(&pending);
    bool was_pending = sigismember(&pending, SIGPIPE) == 1;
    pthread_sigmask(SIG_BLOCK, &broken, &before);
    int64_t result;
    for (;;) {
        off_t at = (off_t)offset;
        ssize_t sent = sendfile((int)socket, (int)file, &at, (size_t)count);
        if (sent >= 0) {
            result = sent;
        } else if (errno == EINTR) {
            continue;
        } else if (errno == EINVAL || errno == ENOSYS || errno == EOVERFLOW) {
            result = socket_fail_as(NET_ERROR_UNSUPPORTED);
        } else {
            result = socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }

        break;
    }

    int error = errno;
    if (result == IO_FAILED && error == EPIPE && !was_pending) {
        struct timespec none = { 0, 0 };
        while (sigtimedwait(&broken, NULL, &none) < 0 && errno == EINTR) {
        }
    }

    pthread_sigmask(SIG_SETMASK, &before, NULL);
    errno = error;
    return result;
#elif defined(__APPLE__)
    // The socket has SO_NOSIGPIPE (socket_prepare).
    for (;;) {
        off_t length = (off_t)count;
        int result = sendfile((int)file, (int)socket, (off_t)offset, &length, NULL, 0);
        if (result == 0 || length > 0) {
            return (int64_t)length;
        }

        if (errno == EINTR) {
            continue;
        }

        if (errno == ENOTSOCK || errno == EINVAL || errno == ENOTSUP || errno == EOPNOTSUPP) {
            return socket_fail_as(NET_ERROR_UNSUPPORTED);
        }

        return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
    }
#else
    (void)socket;
    (void)file;
    (void)offset;
    (void)count;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
#endif
}

// Whether a stream socket, whose own name is given, listens. macOS does not
// answer SO_ACCEPTCONN (ENOPROTOOPT): there, one with a name of its own and
// no peer is taken as listening, which a socket handed down to listen on is.
static bool socket_listens(int fd, const PlatformAddress *local) {
    int listening = 0;
    socklen_t size = sizeof listening;
    if (getsockopt(fd, SOL_SOCKET, SO_ACCEPTCONN, &listening, &size) == 0) {
        return listening != 0;
    }

    if (errno != ENOPROTOOPT) {
        return false;
    }

    struct sockaddr_storage peer;
    socklen_t peerSize = sizeof peer;
    if (getpeername(fd, (struct sockaddr *)&peer, &peerSize) == 0 || errno != ENOTCONN) {
        return false;
    }

    return local->family == NET_UNIX ? local->path_length > 0 : local->port != 0;
}

static PlatformSocket socket_adopt(int fd, int kind) {
    bool datagrams = kind == NET_ADOPT_UDP || kind == NET_ADOPT_UNIX_DATAGRAM;
    bool connected = kind == NET_ADOPT_TCP_STREAM || kind == NET_ADOPT_UNIX_STREAM;
    bool local = kind == NET_ADOPT_UNIX || kind == NET_ADOPT_UNIX_DATAGRAM || kind == NET_ADOPT_UNIX_STREAM;
    int type = 0;
    socklen_t typeSize = sizeof type;
    PlatformAddress address, peer;
    if (getsockopt(fd, SOL_SOCKET, SO_TYPE, &type, &typeSize) != 0 || type != (datagrams ? SOCK_DGRAM : SOCK_STREAM)
        || !socket_name(fd, false, &address) || address.family == NET_NONE || (address.family == NET_UNIX) != local
        || (connected && !socket_name(fd, true, &peer)) || (!datagrams && !connected && !socket_listens(fd, &address))) {
        return socket_fail_as(NET_ERROR_INVALID);
    }

#if defined(SO_PROTOCOL)
    // A ping's socket is of datagrams too, and not UDP's.
    int protocol = 0;
    socklen_t protocolSize = sizeof protocol;
    if (kind == NET_ADOPT_UDP && getsockopt(fd, SOL_SOCKET, SO_PROTOCOL, &protocol, &protocolSize) == 0
        && (protocol == IPPROTO_ICMP || protocol == IPPROTO_ICMPV6)) {
        return socket_fail_as(NET_ERROR_INVALID);
    }
#endif

    if (!socket_prepare(fd)) {
        return socket_fail();
    }

    if (kind == NET_ADOPT_TCP_STREAM) {
        // As one accepted, or connected.
        int one = 1;
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof one);
    }

    return fd;
}

#ifdef MSG_NOSIGNAL
#define SOCKET_SEND_FLAGS MSG_NOSIGNAL
#else
#define SOCKET_SEND_FLAGS 0
#endif

// A socket closed on exec: from the start on Linux; elsewhere in
// socket_prepare, and a program the runtime starts inherits none anyway.
#ifdef SOCK_CLOEXEC
#define SOCKET_CLOEXEC SOCK_CLOEXEC
#else
#define SOCKET_CLOEXEC 0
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
    } else if (length >= (socklen_t)offsetof(struct sockaddr_un, sun_path) && from->ss_family == AF_UNIX) {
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
}

// A socket for the address, prepared; or -1.
static int socket_open(const PlatformAddress *address, int kind) {
    int family = address->family == NET_IPV4 ? AF_INET : address->family == NET_IPV6 ? AF_INET6 : AF_UNIX;
#if defined(__linux__)
    // Prepared as it is made: Linux has no SIGPIPE of a socket's to turn off
    // (socket_prepare), as each send says so.
    return socket(family, kind | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
#else
    int fd = socket(family, kind | SOCKET_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }

    if (!socket_prepare(fd)) {
        int code = errno;
        close(fd);
        errno = code;
        return -1;
    }

    return fd;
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

// What is settled before a socket is bound. An IPv6 socket takes IPv4 too
// only if it is asked to, whatever the system's own default is.
static bool socket_before_bind(int fd, const PlatformAddress *address, int flags) {
    return (!(flags & NET_REUSE_ADDRESS) || socket_set(fd, SOL_SOCKET, SO_REUSEADDR, 1))
           && (!(flags & NET_REUSE_PORT) || socket_set(fd, SOL_SOCKET, SO_REUSEPORT, 1))
           && (address->family != NET_IPV6 || socket_set(fd, IPPROTO_IPV6, IPV6_V6ONLY, !(flags & NET_DUAL_STACK)));
}

static bool socket_bind(int fd, const PlatformAddress *address, int flags) {
    struct sockaddr_storage at;
    socklen_t length = socket_address(address, &at);
    if (length == 0) {
        errno = EINVAL;
        return false;
    }

    struct stat found;
    if (address->family == NET_UNIX && (flags & NET_REPLACE) && address->path[0] != '\0'
        && lstat(((struct sockaddr_un *)&at)->sun_path, &found) == 0 && S_ISSOCK(found.st_mode)) {
        unlink(((struct sockaddr_un *)&at)->sun_path);
    }

    return bind(fd, (struct sockaddr *)&at, length) == 0;
}

// The bound socket's file given the mode the flags have, if they have one:
// while it does not listen yet, so that no one connects under another. One
// that cannot be is removed again. A name of Linux's abstract space has no
// file, and so no mode.
static bool socket_set_mode(const PlatformAddress *address, int flags) {
    if (address->family != NET_UNIX || !(flags & NET_MODE)) {
        return true;
    }

    struct sockaddr_storage at;
    if (socket_address(address, &at) == 0 || address->path[0] == '\0') {
        errno = EINVAL;
        return false;
    }

    const char *path = ((struct sockaddr_un *)&at)->sun_path;
    if (chmod(path, (mode_t)(flags >> NET_MODE_SHIFT & 07777)) == 0) {
        return true;
    }

    int code = errno;
    unlink(path);
    errno = code;
    return false;
}

static PlatformSocket socket_listen(const PlatformAddress *address, int backlog, int flags) {
    int fd = socket_open(address, SOCK_STREAM);
    if (fd < 0) {
        return socket_fail();
    }

    // SO_REUSEADDR here lets a server take its port again while connections
    // of its last run are in TIME_WAIT; it lets no two listen at once.
    if (!socket_before_bind(fd, address, flags | (address->family == NET_UNIX ? 0 : NET_REUSE_ADDRESS)) || !socket_bind(fd, address, flags)
        || !socket_set_mode(address, flags) || listen(fd, backlog) != 0) {
        return socket_give_up(fd);
    }

    return fd;
}

enum { SOCKET_ACCEPT_TRIES = 128 };

static PlatformSocket socket_accept(PlatformSocket listener, PlatformAddress *peer) {
#if !defined(__linux__)
    // macOS takes the connection off the queue before it looks for a
    // descriptor to give it, and closes it where there is none: one is seen
    // to be there first. Another thread may still take it in between.
    int spare = fcntl((int)listener, F_DUPFD_CLOEXEC, 0);
    if (spare < 0) {
        return socket_fail();
    }

    close(spare);
#endif

    // How many errors that pass there were in a row: each takes a connection off
    // the queue where it is one's, so that it ends, and one that lasts, as a
    // network that is down, is the caller's to wait for.
    int passing = 0;
    for (;;) {
        struct sockaddr_storage from;
        socklen_t length = sizeof from;
#if defined(__linux__)
        int fd = accept4((int)listener, (struct sockaddr *)&from, &length, SOCK_NONBLOCK | SOCK_CLOEXEC);
#else
        int fd = accept((int)listener, (struct sockaddr *)&from, &length);
#endif
        if (fd >= 0) {
#if !defined(__linux__)
            // Its peer gone already, macOS gives a socket with no address.
            if (length == 0 || !socket_prepare(fd)) {
                close(fd);
                continue;
            }
#endif

            if (from.ss_family != AF_UNIX) {
                socket_set(fd, IPPROTO_TCP, TCP_NODELAY, 1);
            }

            socket_address_from(&from, length, peer);
            return fd;
        }

        if (errno == EINTR) {
            continue;
        }

        switch (errno) {
            // A connection that went before it was accepted is the next
            // one's turn; Linux gives its pending errors here too.
            case ECONNABORTED: case EPROTO:
#if defined(__linux__)
            case ENETDOWN: case ENOPROTOOPT: case EHOSTDOWN: case ENONET: case EHOSTUNREACH: case EOPNOTSUPP: case ENETUNREACH:
#endif
                if (++passing < SOCKET_ACCEPT_TRIES) {
                    continue;
                }
        }

        return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
    }
}

#if defined(__linux__)
// IP_BIND_ADDRESS_NO_PORT (4.2 and later), named here for older headers.
#define SOCKET_BIND_NO_PORT 24
#endif

static PlatformSocket socket_connect(const PlatformAddress *address, const PlatformAddress *from) {
    struct sockaddr_storage to;
    socklen_t length = socket_address(address, &to);
    if (length == 0) {
        return socket_fail_as(NET_ERROR_INVALID);
    }

    int fd = socket_open(address, SOCK_STREAM);
    if (fd < 0) {
        return socket_fail();
    }

    if (from != NULL) {
#if defined(__linux__)
        // The port is picked as the connection begins, where its other end is
        // known too, and so may be one that others use to other ends.
        if (from->port == 0) {
            socket_set(fd, SOL_IP, SOCKET_BIND_NO_PORT, 1);
        }
#endif
        if (!socket_bind(fd, from, 0)) {
            return socket_give_up(fd);
        }
    }

    if (connect(fd, (struct sockaddr *)&to, length) != 0 && errno != EINPROGRESS && errno != EINTR) {
        // Linux: a Unix listener whose queue is full.
        bool later = socket_blocks();
        socket_give_up(fd);
        return later ? socket_fail_as(NET_ERROR_TRY_LATER) : IO_FAILED;
    }

    if (address->family != NET_UNIX) {
        socket_set(fd, IPPROTO_TCP, TCP_NODELAY, 1);
    }

    return fd;
}

static int socket_connected(PlatformSocket socket) {
    int error = 0;
    socklen_t length = sizeof error;
    if (getsockopt((int)socket, SOL_SOCKET, SO_ERROR, &error, &length) != 0) {
        return socket_fail();
    }

    if (error != 0) {
        errno = error;
        return socket_fail();
    }

    // Writable with no error yet is not always made: a peer says it is.
    struct sockaddr_storage peer;
    socklen_t peer_length = sizeof peer;
    if (getpeername((int)socket, (struct sockaddr *)&peer, &peer_length) == 0) {
        return 0;
    }

    int code = errno;
    struct pollfd now = { .fd = (int)socket, .events = POLLOUT };
    if (poll(&now, 1, 0) == 0) {
        return IO_WOULD_BLOCK;
    }

    errno = code;
    return socket_fail();
}

static PlatformSocket socket_datagram(const PlatformAddress *address, int flags) {
    int fd = socket_open(address, SOCK_DGRAM);
    if (fd < 0) {
        return socket_fail();
    }

#if !defined(__linux__)
    // Sockets that share a port for multicast each take every datagram with
    // SO_REUSEPORT here, and SO_REUSEADDR there.
    if (flags & NET_REUSE_ADDRESS && address->family != NET_UNIX) {
        flags |= NET_REUSE_PORT;
    }
#endif
    bool unbound = address->family == NET_UNIX && address->path_length == 0;
    if (!unbound && (!socket_before_bind(fd, address, flags) || !socket_bind(fd, address, flags))) {
        return socket_give_up(fd);
    }

    return fd;
}

static int socket_connect_datagram(PlatformSocket socket, const PlatformAddress *address) {
    struct sockaddr_storage to;
    socklen_t length = socket_address(address, &to);
    if (length == 0) {
        return socket_fail_as(NET_ERROR_INVALID);
    }

    return connect((int)socket, (struct sockaddr *)&to, length) == 0 ? 0 : socket_fail();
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
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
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
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }
    }
}

static int64_t socket_peek(PlatformSocket socket, void *bytes, int64_t size) {
    for (;;) {
        ssize_t got = recv((int)socket, bytes, (size_t)size, MSG_PEEK);
        if (got >= 0) {
            return got;
        }

        if (errno != EINTR) {
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }
    }
}

static int64_t socket_write_parts(PlatformSocket socket, const NetPart *parts, int count) {
    struct iovec at[NET_PARTS_MOST];
    for (int i = 0; i < count; i++) {
        at[i].iov_base = (void *)(intptr_t)parts[i].address;
        at[i].iov_len = (size_t)parts[i].size;
    }

    struct msghdr message = { 0 };
    message.msg_iov = at;
    message.msg_iovlen = count;
    for (;;) {
        ssize_t sent = sendmsg((int)socket, &message, SOCKET_SEND_FLAGS);
        if (sent >= 0) {
            return sent;
        }

        if (errno != EINTR) {
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }
    }
}

static int64_t socket_write_descriptors(PlatformSocket socket, const void *bytes, int64_t size, const int32_t *descriptors, int count) {
    if (size <= 0 || count <= 0 || count > NET_DESCRIPTORS_MOST) {
        return socket_fail_as(NET_ERROR_INVALID);
    }

    struct iovec part = { .iov_base = (void *)bytes, .iov_len = (size_t)size };
    struct msghdr message = { 0 };
    union {
        struct cmsghdr align;
        char bytes[CMSG_SPACE(sizeof(int32_t) * NET_DESCRIPTORS_MOST)];
    } control;
    size_t length = sizeof(int32_t) * (size_t)count;
    memset(&control, 0, sizeof control);
    message.msg_iov = &part;
    message.msg_iovlen = 1;
    message.msg_control = control.bytes;
    message.msg_controllen = CMSG_SPACE(length);
    struct cmsghdr *data = CMSG_FIRSTHDR(&message);
    data->cmsg_level = SOL_SOCKET;
    data->cmsg_type = SCM_RIGHTS;
    data->cmsg_len = CMSG_LEN(length);
    memcpy(CMSG_DATA(data), descriptors, length);
    for (;;) {
        ssize_t sent = sendmsg((int)socket, &message, SOCKET_SEND_FLAGS);
        if (sent >= 0) {
            return sent;
        }

#if defined(__APPLE__)
        // What the other end has not read yet is taken from the most that one
        // message may have, so a full socket is EMSGSIZE for descriptors.
        // NET_DESCRIPTORS_MOST of them are fewer bytes than a socket has free
        // when it is told to be writable, so this is never said for good.
        if (errno == EMSGSIZE) {
            return IO_WOULD_BLOCK;
        }
#endif

        if (errno != EINTR) {
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }
    }
}

// Closed on exec from the start on Linux; elsewhere at once after, and a
// program the runtime starts inherits none anyway.
#ifdef MSG_CMSG_CLOEXEC
#define SOCKET_RECEIVE_CLOEXEC MSG_CMSG_CLOEXEC
#else
#define SOCKET_RECEIVE_CLOEXEC 0
#endif

static int64_t socket_read_descriptors(PlatformSocket socket, void *bytes, int64_t size, int32_t *descriptors, int room, int *count, bool *lost, PlatformAddress *from, bool *truncated) {
    *count = 0;
    *lost = false;
    for (;;) {
        struct iovec part = { .iov_base = bytes, .iov_len = (size_t)size };
        struct msghdr message = { 0 };
        // Room for all that any system sends at once, whatever the caller
        // has: macOS makes descriptors also of those it then has no room to
        // tell of.
        union {
            struct cmsghdr align;
            char bytes[CMSG_SPACE(sizeof(int32_t) * NET_DESCRIPTORS_ROOM)];
        } control;
        struct sockaddr_storage address;
        if (from != NULL) {
            memset(&address, 0, sizeof address);
            message.msg_name = &address;
            message.msg_namelen = sizeof address;
        }

        message.msg_iov = &part;
        message.msg_iovlen = 1;
        message.msg_control = control.bytes;
        message.msg_controllen = sizeof control.bytes;
        ssize_t got = recvmsg((int)socket, &message, SOCKET_RECEIVE_CLOEXEC);
        if (got < 0) {
            if (errno == EINTR) {
                continue;
            }

            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }

        if (from != NULL) {
            socket_address_from(&address, message.msg_namelen, from);
            *truncated = (message.msg_flags & MSG_TRUNC) != 0;
        }

        *lost = (message.msg_flags & MSG_CTRUNC) != 0;
        for (struct cmsghdr *data = CMSG_FIRSTHDR(&message); data != NULL; data = CMSG_NXTHDR(&message, data)) {
            if (data->cmsg_level != SOL_SOCKET || data->cmsg_type != SCM_RIGHTS) {
                continue;
            }

            size_t held = ((size_t)data->cmsg_len - CMSG_LEN(0)) / sizeof(int32_t);
            for (size_t i = 0; i < held; i++) {
                int32_t descriptor;
                memcpy(&descriptor, CMSG_DATA(data) + i * sizeof descriptor, sizeof descriptor);
                if (*count >= room) {
                    close(descriptor);
                    *lost = true;
                    continue;
                }

#ifndef MSG_CMSG_CLOEXEC
                fcntl(descriptor, F_SETFD, FD_CLOEXEC);
#endif
                descriptors[(*count)++] = descriptor;
            }
        }

        return got;
    }
}

// Linux's segmentation offload (4.18 and later), named here for older headers.
#if defined(__linux__)
#ifndef SOL_UDP
#define SOL_UDP 17
#endif
#ifndef UDP_SEGMENT
#define UDP_SEGMENT 103
#endif
#ifndef UDP_GRO
#define UDP_GRO 104
#endif

// The bytes sent as datagrams of 'segment' bytes each, the last the rest, in
// one call: UDP_SEGMENT's control data.
static int64_t socket_send_segments(int fd, const void *bytes, int64_t size, struct sockaddr_storage *to, socklen_t length, int64_t segment) {
    struct iovec part = { .iov_base = (void *)bytes, .iov_len = (size_t)size };
    struct msghdr message = { 0 };
    union {
        struct cmsghdr align;
        char bytes[CMSG_SPACE(sizeof(uint16_t))];
    } control;
    memset(&control, 0, sizeof control);
    message.msg_name = length == 0 ? NULL : to;
    message.msg_namelen = length;
    message.msg_iov = &part;
    message.msg_iovlen = 1;
    message.msg_control = control.bytes;
    message.msg_controllen = sizeof control.bytes;
    struct cmsghdr *data = CMSG_FIRSTHDR(&message);
    data->cmsg_level = SOL_UDP;
    data->cmsg_type = UDP_SEGMENT;
    data->cmsg_len = CMSG_LEN(sizeof(uint16_t));
    uint16_t each = (uint16_t)segment;
    memcpy(CMSG_DATA(data), &each, sizeof each);
    for (;;) {
        ssize_t sent = sendmsg(fd, &message, SOCKET_SEND_FLAGS);
        if (sent >= 0) {
            return sent;
        }

        if (errno == EINTR) {
            continue;
        }

        // An older kernel, or a device that cannot checksum what it is
        // given: the caller sends them one by one. EINVAL is a kernel's that
        // has no such option, or one's that has and will not send this run:
        // of datagrams too long for the link, or of too many.
        if (errno == EINVAL) {
            int held = 0;
            socklen_t room = sizeof held;
            return socket_fail_as(getsockopt(fd, SOL_UDP, UDP_SEGMENT, &held, &room) == 0 ? NET_ERROR_INVALID : NET_ERROR_UNSUPPORTED);
        }

        if (errno == ENOPROTOOPT || errno == EIO || errno == EOPNOTSUPP) {
            return socket_fail_as(NET_ERROR_UNSUPPORTED);
        }

        return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
    }
}
#endif

// The system marks what is sent with NET_OPTION_ECN's codepoint itself.
static int64_t socket_send_to(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address, uint8_t ecn, int64_t segment) {
    (void)ecn;
    struct sockaddr_storage to;
    socklen_t length = 0;
    if (address->family != NET_NONE) {
        length = socket_address(address, &to);
        if (length == 0) {
            return socket_fail_as(NET_ERROR_INVALID);
        }
    }

    if (segment > 0) {
#if defined(__linux__)
        return socket_send_segments((int)socket, bytes, size, &to, length, segment);
#else
        return socket_fail_as(NET_ERROR_UNSUPPORTED);
#endif
    }

    for (;;) {
        ssize_t sent = sendto((int)socket, bytes, (size_t)size, SOCKET_SEND_FLAGS, length == 0 ? NULL : (struct sockaddr *)&to, length);
        if (sent >= 0) {
            return sent;
        }

        if (errno != EINTR) {
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }
    }
}

#if defined(__linux__)
// memfd_create's and the seals' names, for a C library older than them.
#ifndef MFD_ALLOW_SEALING
#define MFD_CLOEXEC 1U
#define MFD_ALLOW_SEALING 2U
#endif
#ifndef F_ADD_SEALS
#define F_ADD_SEALS 1033
#define F_SEAL_SEAL 1
#define F_SEAL_SHRINK 2
#define F_SEAL_GROW 4
#define F_SEAL_WRITE 8
#endif

static int64_t socket_send_descriptor(int fd, int descriptor, struct sockaddr_storage *to, socklen_t length) {
    struct msghdr message = { 0 };
    union {
        struct cmsghdr align;
        char bytes[CMSG_SPACE(sizeof(int))];
    } control;
    memset(&control, 0, sizeof control);
    message.msg_name = to;
    message.msg_namelen = length;
    message.msg_control = control.bytes;
    message.msg_controllen = sizeof control.bytes;
    struct cmsghdr *data = CMSG_FIRSTHDR(&message);
    data->cmsg_level = SOL_SOCKET;
    data->cmsg_type = SCM_RIGHTS;
    data->cmsg_len = CMSG_LEN(sizeof(int));
    memcpy(CMSG_DATA(data), &descriptor, sizeof descriptor);
    for (;;) {
        if (sendmsg(fd, &message, SOCKET_SEND_FLAGS) >= 0) {
            return 0;
        }

        if (errno != EINTR) {
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }
    }
}
#endif

static int64_t socket_send_memory(PlatformSocket socket, const void *bytes, int64_t size, const PlatformAddress *address) {
#if defined(__linux__)
    struct sockaddr_storage to;
    socklen_t length = socket_address(address, &to);
    if (length == 0) {
        return socket_fail_as(NET_ERROR_INVALID);
    }

    int file = (int)syscall(SYS_memfd_create, "sable-datagram", MFD_CLOEXEC | MFD_ALLOW_SEALING);
    if (file < 0) {
        return socket_fail();
    }

    int64_t sent = 0;
    for (int64_t at = 0; at < size;) {
        ssize_t wrote = write(file, (const char *)bytes + at, (size_t)(size - at));
        if (wrote > 0) {
            at += wrote;
        } else if (wrote == 0 || errno != EINTR) {
            sent = socket_fail();
            break;
        }
    }

    if (sent == 0 && fcntl(file, F_ADD_SEALS, F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE | F_SEAL_SEAL) != 0) {
        sent = socket_fail();
    }

    if (sent == 0) {
        sent = socket_send_descriptor((int)socket, file, &to, length);
    }

    close(file);
    return sent == 0 ? size : sent;
#else
    (void)socket;
    (void)bytes;
    (void)size;
    (void)address;
    return socket_fail_as(NET_ERROR_UNSUPPORTED);
#endif
}

// macOS names these only for RFC 3542's API.
#if defined(__APPLE__)
#ifndef IPV6_TCLASS
#define IPV6_TCLASS 36
#endif
#ifndef IPV6_RECVTCLASS
#define IPV6_RECVTCLASS 35
#endif
#endif

// The ECN codepoint of a datagram received, from the control data a socket
// asked to have (NET_OPTION_ECN): the low two bits of IPv4's type of service,
// or IPv6's traffic class.
static uint8_t socket_ecn_of(struct msghdr *message) {
    for (struct cmsghdr *data = CMSG_FIRSTHDR(message); data != NULL; data = CMSG_NXTHDR(message, data)) {
        if (data->cmsg_level == IPPROTO_IP && (data->cmsg_type == IP_TOS
#ifdef IP_RECVTOS
                                                  || data->cmsg_type == IP_RECVTOS
#endif
                                                  )) {
            // One byte on Linux and macOS, an int on some others.
            if (data->cmsg_len >= CMSG_LEN(sizeof(int))) {
                int whole;
                memcpy(&whole, CMSG_DATA(data), sizeof whole);
                return (uint8_t)(whole & 3);
            }

            return *(const uint8_t *)CMSG_DATA(data) & 3;
        }

        if (data->cmsg_level == IPPROTO_IPV6 && data->cmsg_type == IPV6_TCLASS) {
            int whole;
            memcpy(&whole, CMSG_DATA(data), sizeof whole);
            return (uint8_t)(whole & 3);
        }
    }

    return 0;
}

// The size of each datagram of those that came as one (UDP_GRO), or 0.
static int64_t socket_segment_of(struct msghdr *message) {
#if defined(__linux__)
    for (struct cmsghdr *data = CMSG_FIRSTHDR(message); data != NULL; data = CMSG_NXTHDR(message, data)) {
        if (data->cmsg_level == SOL_UDP && data->cmsg_type == UDP_GRO) {
            int size;
            memcpy(&size, CMSG_DATA(data), sizeof size);
            return size;
        }
    }
#else
    (void)message;
#endif
    return 0;
}

static int64_t socket_receive(PlatformSocket socket, void *bytes, int64_t size, PlatformAddress *from, bool *truncated, uint8_t *ecn, int64_t *segment) {
    for (;;) {
        struct sockaddr_storage address;
        struct iovec part = { .iov_base = bytes, .iov_len = (size_t)size };
        struct msghdr message = { 0 };
        union {
            struct cmsghdr align;
            char bytes[CMSG_SPACE(sizeof(int)) * 3];
        } control;
        memset(&address, 0, sizeof address);
        message.msg_name = &address;
        message.msg_namelen = sizeof address;
        message.msg_iov = &part;
        message.msg_iovlen = 1;
        message.msg_control = control.bytes;
        message.msg_controllen = sizeof control.bytes;
        ssize_t got = recvmsg((int)socket, &message, 0);
        if (got >= 0) {
            socket_address_from(&address, message.msg_namelen, from);
            *truncated = (message.msg_flags & MSG_TRUNC) != 0;
            *ecn = *ecn != 0 ? socket_ecn_of(&message) : 0;
            *segment = *segment != 0 ? socket_segment_of(&message) : 0;
            return got;
        }

        if (errno != EINTR) {
            return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
        }
    }
}

#if defined(__linux__)
// The datagrams in one sendmmsg: as many as the system took. A kernel with
// no sendmmsg sends them one by one.
static int64_t socket_send_many(PlatformSocket socket, const char *bytes, const int64_t *sizes, int64_t count, const PlatformAddress *address, uint8_t ecn) {
    struct sockaddr_storage to;
    socklen_t length = 0;
    if (address->family != NET_NONE) {
        length = socket_address(address, &to);
        if (length == 0) {
            return socket_fail_as(NET_ERROR_INVALID);
        }
    }

    count = count > NET_MANY_MOST ? NET_MANY_MOST : count;
    struct mmsghdr messages[NET_MANY_MOST];
    struct iovec parts[NET_MANY_MOST];
    memset(messages, 0, sizeof messages);
    int64_t at = 0;
    for (int64_t i = 0; i < count; i++) {
        parts[i].iov_base = (void *)(bytes + at);
        parts[i].iov_len = (size_t)sizes[i];
        messages[i].msg_hdr.msg_name = length == 0 ? NULL : &to;
        messages[i].msg_hdr.msg_namelen = length;
        messages[i].msg_hdr.msg_iov = &parts[i];
        messages[i].msg_hdr.msg_iovlen = 1;
        at += sizes[i];
    }

    for (;;) {
        int sent = sendmmsg((int)socket, messages, (unsigned int)count, SOCKET_SEND_FLAGS);
        if (sent >= 0) {
            return sent;
        }

        if (errno == EINTR) {
            continue;
        }

        if (errno == ENOSYS) {
            return socket_send_each(socket, bytes, sizes, count, address, ecn);
        }

        return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
    }
}

// The datagrams waiting, up to 'most', in one recvmmsg: returns once one has
// come (MSG_WAITFORONE), the socket not blocking. A failure after some have
// is the kernel's to keep: its next receive reports it.
static int64_t socket_receive_many(PlatformSocket socket, char *bytes, int64_t slot, int64_t most, NetReceived *received, bool *failed) {
    most = most > NET_MANY_MOST ? NET_MANY_MOST : most;
    bool askEcn = received[0].ecn != 0;
    bool askSegment = received[0].segment != 0;
    struct mmsghdr messages[NET_MANY_MOST];
    struct iovec parts[NET_MANY_MOST];
    struct sockaddr_storage addresses[NET_MANY_MOST];
    union {
        struct cmsghdr align;
        char bytes[CMSG_SPACE(sizeof(int)) * 3];
    } controls[NET_MANY_MOST];
    memset(messages, 0, sizeof messages);
    memset(addresses, 0, sizeof addresses);
    for (int64_t i = 0; i < most; i++) {
        parts[i].iov_base = bytes + i * slot;
        parts[i].iov_len = (size_t)slot;
        messages[i].msg_hdr.msg_name = &addresses[i];
        messages[i].msg_hdr.msg_namelen = sizeof addresses[i];
        messages[i].msg_hdr.msg_iov = &parts[i];
        messages[i].msg_hdr.msg_iovlen = 1;
        messages[i].msg_hdr.msg_control = controls[i].bytes;
        messages[i].msg_hdr.msg_controllen = sizeof controls[i].bytes;
    }

    for (;;) {
        int got = recvmmsg((int)socket, messages, (unsigned int)most, MSG_WAITFORONE, NULL);
        if (got >= 0) {
            for (int i = 0; i < got; i++) {
                struct msghdr *message = &messages[i].msg_hdr;
                socket_address_from(&addresses[i], message->msg_namelen, &received[i].from);
                received[i].count = (int64_t)messages[i].msg_len;
                received[i].truncated = (message->msg_flags & MSG_TRUNC) != 0;
                received[i].ecn = askEcn ? socket_ecn_of(message) : 0;
                received[i].segment = askSegment ? socket_segment_of(message) : 0;
            }

            return got;
        }

        if (errno == EINTR) {
            continue;
        }

        if (errno == ENOSYS) {
            return socket_receive_each(socket, bytes, slot, most, received, failed);
        }

        return socket_blocks() ? IO_WOULD_BLOCK : socket_fail();
    }
}
#endif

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

// macOS names it only for RFC 3542's API; it is the same number on Linux.
#ifndef IPV6_DONTFRAG
#define IPV6_DONTFRAG 62
#endif

#if defined(__APPLE__)
#define SOCKET_KEEP_IDLE TCP_KEEPALIVE
#define SOCKET_LINGER SO_LINGER_SEC
#else
#define SOCKET_KEEP_IDLE TCP_KEEPIDLE
#define SOCKET_LINGER SO_LINGER
#endif

static bool socket_set_option(PlatformSocket socket, int option, int64_t value) {
    int fd = (int)socket;
    if (value < INT32_MIN || value > INT32_MAX) {
        socket_fail_as(NET_ERROR_INVALID);
        return false;
    }

    struct sockaddr_storage at;
    socklen_t length = sizeof at;
    memset(&at, 0, sizeof at);
    if (getsockname(fd, (struct sockaddr *)&at, &length) != 0) {
        socket_fail();
        return false;
    }

    bool six = at.ss_family == AF_INET6;
    int number = (int)value;
    bool done = false;
    switch (option) {
        case NET_OPTION_NO_DELAY: done = socket_set(fd, IPPROTO_TCP, TCP_NODELAY, number); break;
        case NET_OPTION_KEEP_ALIVE: done = socket_set(fd, SOL_SOCKET, SO_KEEPALIVE, number); break;
        case NET_OPTION_KEEP_IDLE: done = socket_set(fd, IPPROTO_TCP, SOCKET_KEEP_IDLE, number); break;
        case NET_OPTION_KEEP_INTERVAL: done = socket_set(fd, IPPROTO_TCP, TCP_KEEPINTVL, number); break;
        case NET_OPTION_KEEP_COUNT: done = socket_set(fd, IPPROTO_TCP, TCP_KEEPCNT, number); break;
        case NET_OPTION_RECEIVE_BUFFER: done = socket_set(fd, SOL_SOCKET, SO_RCVBUF, number); break;
        case NET_OPTION_SEND_BUFFER: done = socket_set(fd, SOL_SOCKET, SO_SNDBUF, number); break;
        case NET_OPTION_LINGER: {
            struct linger linger = { .l_onoff = number >= 0, .l_linger = number < 0 ? 0 : number };
            done = setsockopt(fd, SOL_SOCKET, SOCKET_LINGER, &linger, sizeof linger) == 0;
            break;
        }

        case NET_OPTION_HOPS:
            // A dual-stack socket's IPv4 datagrams take IPv4's option on
            // Linux; an IPv6-only one may refuse it. So with the multicast
            // ones below.
            done = six ? socket_set(fd, IPPROTO_IPV6, IPV6_UNICAST_HOPS, number) : socket_set(fd, IPPROTO_IP, IP_TTL, number);
            if (six && done) {
                (void)socket_set(fd, IPPROTO_IP, IP_TTL, number);
            }
            break;
        case NET_OPTION_BROADCAST: done = socket_set(fd, SOL_SOCKET, SO_BROADCAST, number); break;
        case NET_OPTION_DONT_FRAGMENT:
            // IPv4's option on a dual-stack socket too, for its IPv4
            // datagrams; an IPv6-only one may refuse it.
#if defined(__linux__)
            done = socket_set(fd, IPPROTO_IP, IP_MTU_DISCOVER, number != 0 ? IP_PMTUDISC_DO : IP_PMTUDISC_DONT);
#else
            done = socket_set(fd, IPPROTO_IP, IP_DONTFRAG, number != 0);
#endif
            if (six) {
                done = socket_set(fd, IPPROTO_IPV6, IPV6_DONTFRAG, number != 0);
            }
            break;
        case NET_OPTION_HEADER_INCLUDED: done = !six && socket_set(fd, IPPROTO_IP, IP_HDRINCL, number != 0); errno = six ? EINVAL : errno; break;
        case NET_OPTION_ECN:
            if (number < 0 || number > 3) {
                errno = EINVAL;
                break;
            }

            // A dual-stack socket's IPv4 datagrams take IPv4's options; an
            // IPv6-only socket may refuse them, which is no matter.
            if (six) {
                done = socket_set(fd, IPPROTO_IPV6, IPV6_TCLASS, number) && socket_set(fd, IPPROTO_IPV6, IPV6_RECVTCLASS, 1);
                (void)socket_set(fd, IPPROTO_IP, IP_TOS, number);
#ifdef IP_RECVTOS
                (void)socket_set(fd, IPPROTO_IP, IP_RECVTOS, 1);
#endif
            } else {
#ifdef IP_RECVTOS
                done = socket_set(fd, IPPROTO_IP, IP_TOS, number) && socket_set(fd, IPPROTO_IP, IP_RECVTOS, 1);
#else
                errno = ENOPROTOOPT;
#endif
            }
            break;
        case NET_OPTION_COALESCE:
#if defined(__linux__)
            done = socket_set(fd, SOL_UDP, UDP_GRO, number != 0);
#else
            errno = ENOPROTOOPT;
#endif
            break;
        case NET_OPTION_MULTICAST_LOOP: {
            unsigned char loop = number != 0;
            done = six ? socket_set(fd, IPPROTO_IPV6, IPV6_MULTICAST_LOOP, number != 0)
                       : setsockopt(fd, IPPROTO_IP, IP_MULTICAST_LOOP, &loop, sizeof loop) == 0;
            if (six && done) {
                (void)setsockopt(fd, IPPROTO_IP, IP_MULTICAST_LOOP, &loop, sizeof loop);
            }
            break;
        }

        case NET_OPTION_MULTICAST_HOPS: {
            unsigned char hops = (unsigned char)number;
            done = six ? socket_set(fd, IPPROTO_IPV6, IPV6_MULTICAST_HOPS, number)
                       : setsockopt(fd, IPPROTO_IP, IP_MULTICAST_TTL, &hops, sizeof hops) == 0;
            if (six && done) {
                (void)setsockopt(fd, IPPROTO_IP, IP_MULTICAST_TTL, &hops, sizeof hops);
            }
            break;
        }

        case NET_OPTION_MULTICAST_INTERFACE:
            if (six) {
                done = socket_set(fd, IPPROTO_IPV6, IPV6_MULTICAST_IF, number);
            } else {
                struct ip_mreqn interface = { 0 };
                interface.imr_ifindex = number;
                done = setsockopt(fd, IPPROTO_IP, IP_MULTICAST_IF, &interface, sizeof interface) == 0;
            }

            break;
        default:
            errno = ENOPROTOOPT;
    }

    if (!done) {
        socket_fail();
    }

    return done;
}

// The process, or the user, at the other end of a Unix domain socket: as
// it was when it connected.
static bool socket_peer(int fd, bool user, int64_t *value) {
#if defined(__linux__)
    struct ucred credentials;
    socklen_t length = sizeof credentials;
    if (getsockopt(fd, SOL_SOCKET, SO_PEERCRED, &credentials, &length) != 0) {
        socket_fail();
        return false;
    }

    // 0 where this process sees no such process, one of another container.
    *value = user ? (int64_t)credentials.uid : credentials.pid > 0 ? (int64_t)credentials.pid : -1;
    return true;
#else
    if (user) {
        uid_t uid;
        gid_t gid;
        if (getpeereid(fd, &uid, &gid) != 0) {
            socket_fail();
            return false;
        }

        *value = uid;
        return true;
    }

    pid_t pid = -1;
    socklen_t length = sizeof pid;
    if (getsockopt(fd, SOL_LOCAL, LOCAL_PEERPID, &pid, &length) != 0) {
        socket_fail();
        return false;
    }

    *value = pid;
    return true;
#endif
}

static bool socket_get_option(PlatformSocket socket, int option, int64_t *value) {
    int fd = (int)socket;
    if (option == NET_OPTION_PEER_PROCESS || option == NET_OPTION_PEER_USER) {
        return socket_peer(fd, option == NET_OPTION_PEER_USER, value);
    }

    struct sockaddr_storage at;
    socklen_t length = sizeof at;
    memset(&at, 0, sizeof at);
    if (getsockname(fd, (struct sockaddr *)&at, &length) != 0) {
        socket_fail();
        return false;
    }

    bool six = at.ss_family == AF_INET6;
    int level = SOL_SOCKET, name = 0;
    switch (option) {
        case NET_OPTION_NO_DELAY: level = IPPROTO_TCP; name = TCP_NODELAY; break;
        case NET_OPTION_KEEP_ALIVE: name = SO_KEEPALIVE; break;
        case NET_OPTION_KEEP_IDLE: level = IPPROTO_TCP; name = SOCKET_KEEP_IDLE; break;
        case NET_OPTION_KEEP_INTERVAL: level = IPPROTO_TCP; name = TCP_KEEPINTVL; break;
        case NET_OPTION_KEEP_COUNT: level = IPPROTO_TCP; name = TCP_KEEPCNT; break;
        case NET_OPTION_RECEIVE_BUFFER: name = SO_RCVBUF; break;
        case NET_OPTION_SEND_BUFFER: name = SO_SNDBUF; break;
        case NET_OPTION_LINGER: {
            struct linger linger = { 0 };
            length = sizeof linger;
            if (getsockopt(fd, SOL_SOCKET, SOCKET_LINGER, &linger, &length) != 0) {
                socket_fail();
                return false;
            }

            *value = linger.l_onoff ? linger.l_linger : -1;
            return true;
        }

        case NET_OPTION_HOPS: level = six ? IPPROTO_IPV6 : IPPROTO_IP; name = six ? IPV6_UNICAST_HOPS : IP_TTL; break;
        case NET_OPTION_BROADCAST: name = SO_BROADCAST; break;
        case NET_OPTION_MULTICAST_LOOP: level = six ? IPPROTO_IPV6 : IPPROTO_IP; name = six ? IPV6_MULTICAST_LOOP : IP_MULTICAST_LOOP; break;
        case NET_OPTION_MULTICAST_HOPS: level = six ? IPPROTO_IPV6 : IPPROTO_IP; name = six ? IPV6_MULTICAST_HOPS : IP_MULTICAST_TTL; break;
        case NET_OPTION_IPV6_ONLY: level = IPPROTO_IPV6; name = IPV6_V6ONLY; break;
        case NET_OPTION_ECN: {
            // Whether the codepoints of what is received are told, and if so
            // the one sent; -1 if not.
            int told = 0, sent = 0;
            bool known = false;
            length = sizeof told;
            if (six) {
                known = getsockopt(fd, IPPROTO_IPV6, IPV6_RECVTCLASS, &told, &length) == 0;
            } else {
#ifdef IP_RECVTOS
                known = getsockopt(fd, IPPROTO_IP, IP_RECVTOS, &told, &length) == 0;
#else
                errno = ENOPROTOOPT;
#endif
            }

            length = sizeof sent;
            if (!known || getsockopt(fd, six ? IPPROTO_IPV6 : IPPROTO_IP, six ? IPV6_TCLASS : IP_TOS, &sent, &length) != 0) {
                socket_fail();
                return false;
            }

            *value = told != 0 ? sent & 3 : -1;
            return true;
        }

#if defined(__linux__)
        // An older kernel may take it and not say it.
        case NET_OPTION_COALESCE: level = SOL_UDP; name = UDP_GRO; break;
#endif
        default: errno = ENOPROTOOPT; socket_fail(); return false;
    }

    // Some answer in a byte, some in an int.
    union {
        int number;
        unsigned char byte;
    } got = { 0 };
    length = sizeof got;
    if (getsockopt(fd, level, name, &got, &length) != 0) {
        socket_fail();
        return false;
    }

    *value = length == 1 ? got.byte : got.number;
    return true;
}

static bool socket_membership(PlatformSocket socket, bool join, const PlatformAddress *group, uint32_t interface) {
    struct group_req request;
    struct sockaddr_storage at;
    memset(&request, 0, sizeof request);
    socklen_t length = socket_address(group, &at);
    if (length == 0 || group->family == NET_UNIX) {
        socket_fail_as(NET_ERROR_INVALID);
        return false;
    }

    request.gr_interface = interface;
    memcpy(&request.gr_group, &at, length);
#if !defined(__linux__)
    request.gr_group.ss_len = (uint8_t)length;
#endif
    int level = group->family == NET_IPV6 ? IPPROTO_IPV6 : IPPROTO_IP;
    if (setsockopt((int)socket, level, join ? MCAST_JOIN_GROUP : MCAST_LEAVE_GROUP, &request, sizeof request) != 0) {
        socket_fail();
        return false;
    }

    return true;
}

static void socket_shutdown(PlatformSocket socket, bool writing) {
    shutdown((int)socket, writing ? SHUT_WR : SHUT_RD);
}

static void socket_close(PlatformSocket socket) {
    close((int)socket);
}

static int unix_datagram_send(const char *name, size_t name_length, const void *bytes, size_t length) {
    bool abstract = name_length > 0 && name[0] == '@';
#if !defined(__linux__)
    if (abstract) {
        return 1;
    }
#endif
    if (name_length < 2 || (!abstract && name[0] != '/')) {
        return 1;
    }

    struct sockaddr_un to;
    memset(&to, 0, sizeof to);
    to.sun_family = AF_UNIX;
    if (name_length >= sizeof to.sun_path) {
        return 2;
    }

    // An abstract name is all the bytes after a NUL in '@''s place, and no more.
    memcpy(to.sun_path, name, name_length);
    if (abstract) {
        to.sun_path[0] = '\0';
    }

    int fd = socket(AF_UNIX, SOCK_DGRAM | SOCKET_CLOEXEC, 0);
    if (fd < 0) {
        return 2;
    }

    fcntl(fd, F_SETFD, FD_CLOEXEC);
    // A receiver that has stopped reading holds its sender up, but not for ever.
    struct timeval limit = {.tv_sec = 5, .tv_usec = 0};
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof limit);
    socklen_t size = (socklen_t)(offsetof(struct sockaddr_un, sun_path) + name_length + (abstract ? 0 : 1));
    ssize_t sent;
    do {
        sent = sendto(fd, bytes, length, SOCKET_SEND_FLAGS, (struct sockaddr *)&to, size);
    } while (sent < 0 && errno == EINTR);
    close(fd);
    return sent == (ssize_t)length ? 0 : 2;
}

// ---- Names and interfaces ------------------------------------------------------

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

static int host_name_of(const PlatformAddress *address, char **name, NetFailure *failure) {
    *name = NULL;
    *failure = (NetFailure) { NET_ERROR_INVALID, 0 };
    struct sockaddr_storage to;
    socklen_t length = address->family == NET_IPV4 || address->family == NET_IPV6 ? socket_address(address, &to) : 0;
    if (length == 0) {
        return -1;
    }

    char host[1025];
    int error = getnameinfo((struct sockaddr *)&to, length, host, sizeof host, NULL, 0, NI_NAMEREQD);
    if (error != 0) {
        *failure = resolver_failure(error, errno);
        return -1;
    }

    size_t count = strlen(host);
    *name = malloc(count + 1);
    if (*name == NULL) {
        sable_trap("out of memory");
    }

    memcpy(*name, host, count + 1);
    return (int)count;
}

static uint32_t interface_index(const char *name) {
    return if_nametoindex(name);
}

static int interfaces_list(PlatformInterface **interfaces) {
    *interfaces = NULL;
    struct ifaddrs *found = NULL;
    if (getifaddrs(&found) != 0) {
        socket_fail();
        return -1;
    }

    int count = 0;
    for (struct ifaddrs *at = found; at != NULL; at = at->ifa_next) {
        count++;
    }

    PlatformInterface *all = calloc((size_t)count + 1, sizeof *all);
    if (all == NULL) {
        sable_trap("out of memory");
    }

    int probe = socket(AF_INET, SOCK_DGRAM | SOCKET_CLOEXEC, 0);
    int n = 0;
    for (struct ifaddrs *at = found; at != NULL; at = at->ifa_next) {
        PlatformInterface *row = &all[n++];
        snprintf(row->name, sizeof row->name, "%s", at->ifa_name);
        row->index = if_nametoindex(at->ifa_name);
        row->flags = (at->ifa_flags & IFF_UP ? NET_INTERFACE_UP : 0) | (at->ifa_flags & IFF_RUNNING ? NET_INTERFACE_RUNNING : 0)
                     | (at->ifa_flags & IFF_LOOPBACK ? NET_INTERFACE_LOOPBACK : 0)
                     | (at->ifa_flags & IFF_POINTOPOINT ? NET_INTERFACE_POINT_TO_POINT : 0)
                     | (at->ifa_flags & IFF_MULTICAST ? NET_INTERFACE_MULTICAST : 0)
                     | (at->ifa_flags & IFF_BROADCAST ? NET_INTERFACE_BROADCAST : 0);
        row->hardware = -1;
        struct ifreq request;
        memset(&request, 0, sizeof request);
        snprintf(request.ifr_name, sizeof request.ifr_name, "%s", at->ifa_name);
        row->mtu = probe >= 0 && ioctl(probe, SIOCGIFMTU, &request) == 0 ? request.ifr_mtu : 0;
        if (at->ifa_addr == NULL) {
            continue;
        }

        const uint8_t *hardware = NULL;
#if defined(__linux__)
        if (at->ifa_addr->sa_family == AF_PACKET && ((struct sockaddr_ll *)at->ifa_addr)->sll_halen == 6) {
            hardware = ((struct sockaddr_ll *)at->ifa_addr)->sll_addr;
        }
#else
        if (at->ifa_addr->sa_family == AF_LINK && ((struct sockaddr_dl *)at->ifa_addr)->sdl_alen == 6) {
            hardware = (const uint8_t *)LLADDR((struct sockaddr_dl *)at->ifa_addr);
        }
#endif
        if (hardware != NULL) {
            row->hardware = 0;
            for (int i = 0; i < 6; i++) {
                row->hardware = row->hardware << 8 | hardware[i];
            }
        }

        bool six = at->ifa_addr->sa_family == AF_INET6;
        if (!six && at->ifa_addr->sa_family != AF_INET) {
            continue;
        }

        struct sockaddr_storage address;
        memset(&address, 0, sizeof address);
        size_t size = six ? sizeof(struct sockaddr_in6) : sizeof(struct sockaddr_in);
        memcpy(&address, at->ifa_addr, size);
        socket_address_from(&address, (socklen_t)size, &row->address);
        if (six && row->address.high >> 54 == 0xFE80 >> 6) {
#if defined(__APPLE__)
            // The kernel keeps a link-local address's scope within it.
            row->address.high &= ~UINT64_C(0x0000FFFF00000000);
#endif
            row->address.scope = row->index;
        }

        if (at->ifa_netmask != NULL) {
            const uint8_t *mask = six ? ((struct sockaddr_in6 *)at->ifa_netmask)->sin6_addr.s6_addr
                                      : (const uint8_t *)&((struct sockaddr_in *)at->ifa_netmask)->sin_addr.s_addr;
            for (int i = 0; i < (six ? 16 : 4); i++) {
                row->prefix += __builtin_popcount(mask[i]);
            }
        }
    }

    if (probe >= 0) {
        close(probe);
    }

    freeifaddrs(found);
    *interfaces = all;
    return n;
}

// ---- Arguments, files and the environment ----------------------------------

static char **platform_arguments(int argc, char **argv, int *count) {
    *count = argc;
    return argv;
}

static FILE *open_file(const char *name, const char *mode) {
    // Closed on exec ("e"), as every descriptor the runtime opens is.
    char with[8];
    snprintf(with, sizeof with, "%se", mode);
    return fopen(name, with);
}

static bool append_file(const char *name, const char *bytes, size_t length) {
    int fd = open(name, O_WRONLY | O_APPEND | O_CREAT | O_CLOEXEC, 0644);
    if (fd < 0) {
        return false;
    }

    ssize_t written = write(fd, bytes, length);
    close(fd);
    return written == (ssize_t)length;
}

static bool file_exists(const char *name) {
    struct stat info;
    return stat(name, &info) == 0;
}

static bool is_directory(const char *name) {
    struct stat info;
    return stat(name, &info) == 0 && S_ISDIR(info.st_mode);
}

static char *environment_variable(const char *name) {
    const char *value = getenv(name);
    return value == NULL ? NULL : copy_text(value);
}

// ---- Processes (Sable.Process's floor) ----------------------------------

static char *current_directory(void) {
    // Of any length: a path walked down to may be longer than one that a
    // call takes.
    for (size_t size = 4096;; size *= 2) {
        char *path = malloc(size);
        if (path == NULL) {
            sable_trap("out of memory");
        }

        if (getcwd(path, size) != NULL) {
            return path;
        }

        // ENOENT: the directory is there no more.
        free(path);
        if (errno != ERANGE) {
            return NULL;
        }
    }
}

static int64_t process_id(void) {
    return (int64_t)getpid();
}

#if !SABLE_IOS
static char *find_program(const char *name);
#endif

// The program's file, absolute, the links to it followed: the system's word
// for it, as argv[0] is only what the caller said (a shell gives a program
// it found on PATH its bare name). Where the system does not say (Linux
// with no /proc, a file replaced since), what argv[0] names, found on PATH
// when it has no '/'; and that as it is where nothing is there.
static char *executable_path(int argc, char **argv) {
#if defined(__APPLE__)
    char path[PATH_MAX];
    uint32_t length = sizeof path;
    if (_NSGetExecutablePath(path, &length) == 0) {
        char *resolved = realpath(path, NULL);
        if (resolved != NULL) {
            return resolved;
        }
    }
#elif defined(__linux__)
    char *resolved = realpath("/proc/self/exe", NULL);
    if (resolved != NULL) {
        return resolved;
    }
#endif

    if (argc < 1 || argv[0] == NULL) {
        return NULL;
    }

#if SABLE_IOS
    char *found = copy_text(argv[0]);
#else
    char *found = find_program(argv[0]);
#endif
    if (found != NULL) {
        char *named = realpath(found, NULL);
        free(found);
        if (named != NULL) {
            return named;
        }
    }

    return copy_text(argv[0]);
}

// ---- Randomness ----------------------------------------------------------

static bool random_bytes(void *buffer, size_t length) {
#if defined(__APPLE__)
    // The system's generator in the process, which is seeded by the kernel's
    // and again after a fork, and which cannot fail: a call of getentropy
    // for each 256 bytes takes twenty times as long.
    arc4random_buf(buffer, length);
#else
    // As much as there is left: it gives less when a signal comes.
    char *next = buffer;
    while (length > 0) {
        ssize_t given = getrandom(next, length, 0);
        if (given < 0) {
            if (errno == EINTR) {
                continue;
            }

            return false;
        }

        next += given;
        length -= (size_t)given;
    }
#endif

    return true;
}

// ---- File handles ---------------------------------------------------------

#include "platform_files_posix.c"
#include "platform_fs_posix.c"
#include "platform_watch_posix.c"

// ---- Starting programs, and signals ---------------------------------------

#include "platform_process_posix.c"

// ---- The terminal ----------------------------------------------------------

#include "platform_terminal_posix.c"
#include "platform_ipc_posix.c"

// ---- A session's process -----------------------------------------------------

static void session_interrupted(int number) {
    (void)number;
}

static int session_input(bool terminal) {
    int kept = fcntl(STDIN_FILENO, F_DUPFD_CLOEXEC, 3);
    int instead = terminal ? open("/dev/tty", O_RDONLY) : -1;
    if (instead < 0) {
        instead = open("/dev/null", O_RDONLY);
    }

    if (kept < 0 || instead < 0 || dup2(instead, STDIN_FILENO) < 0) {
        return -1;
    }

    if (instead != STDIN_FILENO) {
        close(instead);
    }

    // A handler, not SIG_IGN: a program an entry starts has the default again.
    struct sigaction action;
    memset(&action, 0, sizeof action);
    action.sa_handler = session_interrupted;
    action.sa_flags = SA_RESTART;
    sigaction(SIGINT, &action, NULL);
    return kept;
}

static int64_t session_read(int input, char *bytes, size_t size) {
    ssize_t got;
    do {
        got = read(input, bytes, size);
    } while (got < 0 && errno == EINTR);

    return got < 0 ? 0 : (int64_t)got;
}

static uintptr_t stack_floor(void) {
    return (uintptr_t)thread_stack_low();
}
