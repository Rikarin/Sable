// The Sable runtime: lines — a backtrace's frames named by the line of the
// source they are at, from the program's own DWARF line table.
// Part of sable_runtime.c, which includes every part in order (see there).
//
// A debug build (-g) describes every instruction's place in the source in
// its line table, .debug_line: the table a debugger reads. On macOS it is
// in the .dSYM beside the program, which clang's dsymutil writes; on Linux,
// in the program itself. The platform layer finds it (line_sections) and
// this reads it, run as the small program DWARF writes it in, until the row
// for the address asked about. No library does the reading, and nothing is
// run beside the program, so a trap names its lines wherever it stops.
//
// Windows describes a debug build in CodeView, in the PDB, which the
// platform layer reads through DbgHelp instead; WASI has no frames to name.
// An optimized build without -g has no line table: its frames are named by
// symbol and offset, as they always were.

#if !defined(_WIN32) && !defined(__wasi__)
#include <sys/mman.h>

// What a cursor over a section reads; 'end' is past its last byte, and a
// read past it leaves the cursor at the end, failed.
typedef struct LineCursor {
    const uint8_t *at, *end;
    bool failed;
} LineCursor;

static uint64_t line_read(LineCursor *cursor, int size) {
    if (cursor->end - cursor->at < size) {
        cursor->at = cursor->end;
        cursor->failed = true;
        return 0;
    }

    uint64_t value = 0;
    for (int i = 0; i < size; i++) {
        value |= (uint64_t)cursor->at[i] << (8 * i);
    }

    cursor->at += size;
    return value;
}

static uint64_t line_uleb(LineCursor *cursor) {
    uint64_t value = 0;
    for (int shift = 0; cursor->at < cursor->end; shift += 7) {
        uint8_t byte = *cursor->at++;
        if (shift < 64) {
            value |= (uint64_t)(byte & 0x7f) << shift;
        }

        if ((byte & 0x80) == 0) {
            return value;
        }
    }

    cursor->failed = true;
    return value;
}

static int64_t line_sleb(LineCursor *cursor) {
    int64_t value = 0;
    int shift = 0;
    uint8_t byte = 0x80;
    while ((byte & 0x80) != 0 && cursor->at < cursor->end) {
        byte = *cursor->at++;
        if (shift < 64) {
            value |= (int64_t)(byte & 0x7f) << shift;
        }

        shift += 7;
    }

    if ((byte & 0x80) != 0) {
        cursor->failed = true;
    } else if (shift < 64 && (byte & 0x40) != 0) {
        value |= -((int64_t)1 << shift);
    }

    return value;
}

static void line_skip(LineCursor *cursor, uint64_t size) {
    if ((uint64_t)(cursor->end - cursor->at) < size) {
        cursor->at = cursor->end;
        cursor->failed = true;
    } else {
        cursor->at += size;
    }
}

// DWARF's names for what a header's entries hold, and how.
enum {
    LNCT_PATH = 1,
    LNCT_DIRECTORY_INDEX = 2,
    FORM_BLOCK = 0x09,
    FORM_DATA1 = 0x0b,
    FORM_DATA2 = 0x05,
    FORM_DATA4 = 0x06,
    FORM_DATA8 = 0x07,
    FORM_DATA16 = 0x1e,
    FORM_STRING = 0x08,
    FORM_STRP = 0x0e,
    FORM_LINE_STRP = 0x1f,
    FORM_UDATA = 0x0f,
};

// One value of an entry, read as its form says: a string as 'text', a
// number as 'number'. False for a form the reader does not know.
static bool line_form(LineCursor *cursor, uint64_t form, int offset_size, const LineSections *sections, const char **text, uint64_t *number) {
    *text = NULL;
    *number = 0;
    switch (form) {
        case FORM_STRING: {
            const char *start = (const char *)cursor->at;
            const uint8_t *nul = memchr(cursor->at, 0, (size_t)(cursor->end - cursor->at));
            if (nul == NULL) {
                cursor->failed = true;
                return false;
            }

            cursor->at = nul + 1;
            *text = start;
            return true;
        }

        case FORM_LINE_STRP:
            *text = line_string_at(sections->line_str, sections->line_str_size, line_read(cursor, offset_size));
            return true;
        case FORM_STRP:
            *text = line_string_at(sections->str, sections->str_size, line_read(cursor, offset_size));
            return true;
        case FORM_UDATA:
            *number = line_uleb(cursor);
            return true;
        case FORM_DATA1:
            *number = line_read(cursor, 1);
            return true;
        case FORM_DATA2:
            *number = line_read(cursor, 2);
            return true;
        case FORM_DATA4:
            *number = line_read(cursor, 4);
            return true;
        case FORM_DATA8:
            *number = line_read(cursor, 8);
            return true;
        case FORM_DATA16:
            line_skip(cursor, 16);
            return true;
        case FORM_BLOCK:
            line_skip(cursor, line_uleb(cursor));
            return true;
        default:
            return false;
    }
}

// A version 5 header's table of directories or of files: the path and
// directory of entry 'wanted' (or of none, when it is past the end), the
// cursor left after the table.
static bool line_entries(LineCursor *cursor, int offset_size, const LineSections *sections, uint64_t wanted, const char **path, uint64_t *directory) {
    uint64_t formats[16][2];
    int format_count = (int)line_read(cursor, 1);
    if (format_count > 16) {
        return false;
    }

    for (int i = 0; i < format_count; i++) {
        formats[i][0] = line_uleb(cursor);
        formats[i][1] = line_uleb(cursor);
    }

    uint64_t count = line_uleb(cursor);
    for (uint64_t entry = 0; entry < count && !cursor->failed; entry++) {
        for (int i = 0; i < format_count; i++) {
            const char *text;
            uint64_t number;
            if (!line_form(cursor, formats[i][1], offset_size, sections, &text, &number)) {
                return false;
            }

            if (entry == wanted && formats[i][0] == LNCT_PATH) {
                *path = text;
            } else if (entry == wanted && formats[i][0] == LNCT_DIRECTORY_INDEX) {
                *directory = number;
            }
        }
    }

    return !cursor->failed;
}

// A version 4 header's directories, or its files: strings until an empty
// one, a file's with its directory, time and size after it.
static bool line_entries_v4(LineCursor *cursor, bool files, uint64_t wanted, const char **path, uint64_t *directory) {
    for (uint64_t entry = 0;; entry++) {
        const char *start = (const char *)cursor->at;
        const uint8_t *nul = memchr(cursor->at, 0, (size_t)(cursor->end - cursor->at));
        if (nul == NULL) {
            return false;
        }

        cursor->at = nul + 1;
        if (*start == '\0') {
            return true;
        }

        uint64_t index = files ? line_uleb(cursor) : 0;
        if (files) {
            line_uleb(cursor);
            line_uleb(cursor);
        }

        if (entry == wanted) {
            *path = start;
            *directory = index;
        }
    }
}

// The file a row names, as a trap's place names it: by its name, under the
// directory it is in when that is relative ('lib/Sable.Core/Array.sb');
// the program's own, in the directory it was compiled in, by name alone.
// 'whole', where it is given, is its path with the directory it is in, and,
// where that is relative, the compilation's, which only version 5 says.
static bool line_file(const uint8_t *header, const uint8_t *end, int version, int offset_size, const LineSections *sections, uint64_t file, char *text, size_t size, char *whole, size_t whole_size) {
    LineCursor cursor = { header, end, false };
    const char *name = NULL, *directory_name = NULL, *compiled_in = NULL;
    uint64_t directory = 0, ignored = 0;
    if (version >= 5) {
        if (!line_entries(&cursor, offset_size, sections, UINT64_MAX, &directory_name, &ignored)) {
            return false;
        }

        if (!line_entries(&cursor, offset_size, sections, file, &name, &directory)) {
            return false;
        }

        cursor.at = header;
        cursor.failed = false;
        if (directory != 0 && !line_entries(&cursor, offset_size, sections, directory, &directory_name, &ignored)) {
            return false;
        }

        cursor.at = header;
        cursor.failed = false;
        if (whole != NULL && !line_entries(&cursor, offset_size, sections, 0, &compiled_in, &ignored)) {
            return false;
        }
    } else {
        // Version 4 counts files and directories from 1; 0 is the
        // compilation's own directory.
        if (file == 0) {
            return false;
        }

        if (!line_entries_v4(&cursor, false, UINT64_MAX, &directory_name, &ignored)) {
            return false;
        }

        if (!line_entries_v4(&cursor, true, file - 1, &name, &directory)) {
            return false;
        }

        cursor.at = header;
        if (directory != 0 && !line_entries_v4(&cursor, false, directory - 1, &directory_name, &ignored)) {
            return false;
        }
    }

    if (name == NULL) {
        return false;
    }

    if (directory != 0 && directory_name != NULL && directory_name[0] != '/' && name[0] != '/') {
        snprintf(text, size, "%s/%s", directory_name, name);
    } else {
        const char *slash = strrchr(name, '/');
        snprintf(text, size, "%s", slash != NULL && directory == 0 ? slash + 1 : name);
    }

    if (whole != NULL) {
        const char *in = directory != 0 && directory_name != NULL ? directory_name : "";
        const char *under = compiled_in != NULL && in[0] != '/' ? compiled_in : "";
        if (name[0] == '/') {
            in = under = "";
        }

        snprintf(whole, whole_size, "%s%s%s%s%s", under, under[0] != '\0' ? "/" : "", in, in[0] != '\0' ? "/" : "", name);
    }

    return true;
}

// One unit of the line table: what its header says, and where its entries
// (directories and files) and its program are.
typedef struct LineUnit {
    int version, offset_size, address_size, minimum_length, line_base, line_range, opcode_base;
    uint8_t lengths[256];
    const uint8_t *entries, *program, *end;
} LineUnit;

// The unit's header read, the cursor left at the next one's. False where it
// is none this can read.
static bool line_header(LineCursor *units, LineUnit *unit) {
    uint64_t length = line_read(units, 4);
    unit->offset_size = 4;
    if (length == 0xffffffff) {
        length = line_read(units, 8);
        unit->offset_size = 8;
    }

    if (units->failed || length > (uint64_t)(units->end - units->at)) {
        units->at = units->end;
        return false;
    }

    LineCursor cursor = { units->at, units->at + length, false };
    units->at += length;

    unit->version = (int)line_read(&cursor, 2);
    if (unit->version < 2 || unit->version > 5) {
        return false;
    }

    unit->address_size = 8;
    if (unit->version >= 5) {
        unit->address_size = (int)line_read(&cursor, 1);
        line_read(&cursor, 1); // the segment selector's size
    }

    uint64_t header_length = line_read(&cursor, unit->offset_size);
    unit->program = cursor.at + header_length;
    unit->end = cursor.end;
    if (cursor.failed || header_length > (uint64_t)(cursor.end - cursor.at)) {
        return false;
    }

    unit->minimum_length = (int)line_read(&cursor, 1);
    if (unit->version >= 4) {
        line_read(&cursor, 1); // operations per instruction: 1, but on VLIW
    }

    line_read(&cursor, 1); // whether a row is a statement's unless said
    unit->line_base = (int8_t)line_read(&cursor, 1);
    unit->line_range = (int)line_read(&cursor, 1);
    unit->opcode_base = (int)line_read(&cursor, 1);
    for (int i = 1; i < unit->opcode_base; i++) {
        unit->lengths[i] = (uint8_t)line_read(&cursor, 1);
    }

    unit->entries = cursor.at;
    return !cursor.failed && unit->line_range != 0;
}

typedef struct LineRow {
    uint64_t address, file, line, column;
} LineRow;

// A row its unit's program can be gone on from: what comes after it is at
// 'next'. The address is first, as what sort_by_address asks for.
typedef struct LineMark {
    uint64_t address;
    const uint8_t *unit, *next;
    uint32_t file, line, column;
} LineMark;

// Every so many bytes of a program have a mark, and the first row of each
// sequence: what is read to find an address is no more than that.
enum { LINE_MARK_BYTES = 512 };

// The program's line table by address, made as the first address is asked
// for, in memory of its own (index_memory).
static LineMark *line_marks;
static size_t line_mark_count, line_mark_most;

// The unit's line program run from 'mark', or from its start where that is
// NULL, until the row holding 'address': each row holds what is from its
// address to the next one's, in its sequence. Run from a mark it ends with the
// sequence. With 'unit_start', the unit's place, nothing is looked for: the
// program is run to its end and marked.
static bool line_run(const LineUnit *unit, const LineMark *mark, uint64_t address, const uint8_t *unit_start, LineRow *found) {
    LineCursor cursor = { mark == NULL ? unit->program : mark->next, unit->end, false };
    LineRow row = { 0, 1, 1, 0 }, previous = { 0, 0, 0, 0 };
    bool started = false;
    bool is_left_out = false; // a function the linker left out: it is at 0
    const uint8_t *marked = NULL;
    if (mark != NULL) {
        row = (LineRow){ mark->address, mark->file, mark->line, mark->column };
        previous = row;
        started = true;
    }

    while (cursor.at < cursor.end && !cursor.failed) {
        int opcode = (int)line_read(&cursor, 1);
        bool is_row = false, is_last = false;
        if (opcode >= unit->opcode_base) {
            int adjusted = opcode - unit->opcode_base;
            row.address += (uint64_t)(adjusted / unit->line_range) * (uint64_t)unit->minimum_length;
            row.line += (uint64_t)(int64_t)(unit->line_base + adjusted % unit->line_range);
            is_row = true;
        } else {
            switch (opcode) {
                case 0: { // extended
                    uint64_t extended = line_uleb(&cursor);
                    if (extended == 0 || extended > (uint64_t)(cursor.end - cursor.at)) {
                        cursor.failed = true;
                        break;
                    }

                    const uint8_t *next = cursor.at + extended;
                    int sub = (int)line_read(&cursor, 1);
                    if (sub == 1) { // the end of a sequence: a row past its last
                        is_row = is_last = true;
                    } else if (sub == 2) { // an address
                        row.address = line_read(&cursor, unit->address_size);
                    }

                    cursor.at = next;
                    break;
                }

                case 1: // copy
                    is_row = true;
                    break;
                case 2: // advance the address
                    row.address += line_uleb(&cursor) * (uint64_t)unit->minimum_length;
                    break;
                case 3: // advance the line
                    row.line += (uint64_t)line_sleb(&cursor);
                    break;
                case 4:
                    row.file = line_uleb(&cursor);
                    break;
                case 5:
                    row.column = line_uleb(&cursor);
                    break;
                case 8: // the address a special opcode 255 would advance by
                    row.address += (uint64_t)((255 - unit->opcode_base) / unit->line_range) * (uint64_t)unit->minimum_length;
                    break;
                case 9:
                    row.address += line_read(&cursor, 2);
                    break;
                default:
                    for (int i = 0; i < unit->lengths[opcode]; i++) {
                        line_uleb(&cursor);
                    }

                    break;
            }
        }

        if (!is_row) {
            continue;
        }

        if (unit_start == NULL && started && !is_left_out && previous.address <= address && address < row.address) {
            *found = previous;
            return true;
        }

        if (is_last) {
            if (mark != NULL) {
                return false;
            }

            started = false;
            row = (LineRow){ 0, 1, 1, 0 };
            continue;
        }

        is_left_out = started ? is_left_out : row.address == 0;
        if (unit_start != NULL && !is_left_out && (!started || cursor.at - marked >= LINE_MARK_BYTES)) {
            if (line_mark_count == line_mark_most) {
                return false;
            }

            line_marks[line_mark_count++] = (LineMark){ row.address, unit_start, cursor.at, (uint32_t)row.file, (uint32_t)row.line, (uint32_t)row.column };
            marked = cursor.at;
        }

        started = true;
        previous = row;
    }

    return unit_start != NULL;
}

// The row as a place, 'file:line:column', and in 'parts' too where it is
// given. Line 0 is code that is no line's: a place none of its own.
static bool line_place(const LineUnit *unit, const LineRow *row, const LineSections *sections, char *place, size_t size, FramePlace *parts) {
    char file_name[256];
    if (row->line == 0 || !line_file(unit->entries, unit->program, unit->version, unit->offset_size, sections, row->file, file_name,
            sizeof file_name, parts == NULL ? NULL : parts->file, parts == NULL ? 0 : sizeof parts->file)) {
        return false;
    }

    if (parts != NULL) {
        parts->line = row->line;
        parts->column = row->column;
    }

    if (row->column != 0) {
        snprintf(place, size, "%s:%llu:%llu", file_name, (unsigned long long)row->line, (unsigned long long)row->column);
    } else {
        snprintf(place, size, "%s:%llu", file_name, (unsigned long long)row->line);
    }

    return true;
}

// Room for so many entries of an index, kept for as long as the program
// runs; NULL where the system gives none. Not malloc's, whose heap may be what
// a trap is about; and no page of it is there until it is written.
static void *index_memory(size_t count, size_t size) {
#ifdef MAP_NORESERVE
    int flags = MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE;
#else
    int flags = MAP_PRIVATE | MAP_ANONYMOUS;
#endif
    void *memory = mmap(NULL, count * size, PROT_READ | PROT_WRITE, flags, -1, 0);
    return memory == MAP_FAILED ? NULL : memory;
}

static uint64_t index_address(const char *entries, size_t size, size_t i) {
    uint64_t address;
    memcpy(&address, entries + i * size, sizeof address);
    return address;
}

// The entries, each with its address first, sorted by it in place: a heap
// sort, as qsort may ask malloc. Most come in order, and are left.
static void sort_by_address(void *array, size_t count, size_t size) {
    char *entries = array;
    char moved[64];
    size_t ordered = 1;
    while (ordered < count && index_address(entries, size, ordered - 1) <= index_address(entries, size, ordered)) {
        ordered++;
    }

    if (ordered >= count) {
        return;
    }

    for (size_t end = count, top = count / 2; end > 1;) {
        if (top > 0) {
            top--;
            memcpy(moved, entries + top * size, size);
        } else {
            end--;
            memcpy(moved, entries + end * size, size);
            memcpy(entries + end * size, entries, size);
        }

        uint64_t address = index_address(moved, size, 0);
        size_t hole = top;
        for (size_t child; (child = hole * 2 + 1) < end; hole = child) {
            if (child + 1 < end && index_address(entries, size, child + 1) > index_address(entries, size, child)) {
                child++;
            }

            if (index_address(entries, size, child) <= address) {
                break;
            }

            memcpy(entries + hole * size, entries + child * size, size);
        }

        memcpy(entries + hole * size, moved, size);
    }
}

// How many of the entries, sorted, are at the address or before it.
static size_t index_until(const void *entries, size_t count, size_t size, uint64_t address) {
    size_t low = 0, high = count;
    while (low < high) {
        size_t middle = low + (high - low) / 2;
        if (index_address(entries, size, middle) <= address) {
            low = middle + 1;
        } else {
            high = middle;
        }
    }

    return low;
}

// Something found or made once in the program, by whichever thread first
// asks, the others waiting for it; whether there is one. 'state': 0 not yet
// looked for, 1 being looked for, 2 found, 3 there is none.
static bool line_once(int *state, bool (*find)(void)) {
    int now = 0;
    if (__atomic_load_n(state, __ATOMIC_ACQUIRE) == 0
        && __atomic_compare_exchange_n(state, &now, 1, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        __atomic_store_n(state, find() ? 2 : 3, __ATOMIC_RELEASE);
    }

    while ((now = __atomic_load_n(state, __ATOMIC_ACQUIRE)) == 1) {
        thread_yield();
    }

    return now == 2;
}

static LineSections line_table;
static int line_table_state, line_marks_state;

static bool find_line_table(void) {
    return line_sections(&line_table);
}

// The address as the program's debug information has it, unmoved; false
// where the program has none, or the address is not in the program itself
// ('image', where the system's dladdr says it is).
static bool line_address(const void *at, const void *image, uint64_t *address) {
    // glibc's dladdr gives an image's first mapping, musl's its load bias.
    if (!line_once(&line_table_state, find_line_table) || (image != line_table.image && image != (const void *)line_table.slide)) {
        return false;
    }

    *address = (uint64_t)((uintptr_t)at - (uintptr_t)line_table.slide);
    return true;
}

// The line table read through once. False where there is no memory for the
// marks, or they do not all fit it.
static bool make_line_marks(void) {
    // A sequence takes some 16 bytes at the least: an address, a row, its end.
    line_mark_most = line_table.line_size / 16 + 1;
    line_marks = index_memory(line_mark_most, sizeof *line_marks);
    if (line_marks == NULL) {
        return false;
    }

    LineCursor units = { line_table.line, line_table.line + line_table.line_size, false };
    while (units.at < units.end && !units.failed) {
        const uint8_t *start = units.at;
        LineUnit unit;
        if (line_header(&units, &unit) && !line_run(&unit, NULL, 0, start, NULL)) {
            return false;
        }
    }

    sort_by_address(line_marks, line_mark_count, sizeof *line_marks);
    return true;
}

// The place in the source of the instruction at 'at' (a return address
// less one: in the call), as 'file:line:column'; false where the program
// has no line table, or the address is not in the program itself. In 'parts'
// too, where it is given.
static bool frame_place(const void *at, const void *image, char *place, size_t size, FramePlace *parts) {
    uint64_t address;
    if (!line_address(at, image, &address)) {
        return false;
    }

    LineUnit unit;
    LineRow row;
    if (line_once(&line_marks_state, make_line_marks)) {
        size_t i = index_until(line_marks, line_mark_count, sizeof *line_marks, address);
        for (uint64_t from = i > 0 ? line_marks[i - 1].address : 0; i > 0 && line_marks[i - 1].address == from; i--) {
            LineCursor units = { line_marks[i - 1].unit, line_table.line + line_table.line_size, false };
            if (line_header(&units, &unit) && line_run(&unit, &line_marks[i - 1], address, NULL, &row)) {
                return line_place(&unit, &row, &line_table, place, size, parts);
            }
        }

        return false;
    }

    // No index: every unit read up to the address.
    LineCursor units = { line_table.line, line_table.line + line_table.line_size, false };
    while (units.at < units.end && !units.failed) {
        if (line_header(&units, &unit) && line_run(&unit, NULL, address, NULL, &row)) {
            return line_place(&unit, &row, &line_table, place, size, parts);
        }
    }

    return false;
}

// ---- Functions by their DWARF (#300) ----------------------------------------
//
// A program may have its local symbols stripped (a profile's strip =
// "local"): a frame in one of its functions then has no symbol of its own,
// and dladdr names it by the nearest one that is left, before it. Its name
// is in the debug information all the same: the DW_TAG_subprogram whose
// addresses hold it, in .debug_info, its attributes read as .debug_abbrev
// says, of DWARF 4 or 5.

enum {
    TAG_SUBPROGRAM = 0x2e,
    AT_NAME = 0x03,
    AT_LOW_PC = 0x11,
    AT_HIGH_PC = 0x12,
    AT_ABSTRACT_ORIGIN = 0x31,
    AT_SPECIFICATION = 0x47,
    AT_STR_OFFSETS_BASE = 0x72,
    AT_ADDR_BASE = 0x73,
};

// One attribute's value, as its form says: an address, a number, an
// offset or a string; 'kind' says which: 0 none, 1 a number (or an index,
// for strx and addrx: 'index' set), 2 a string, 3 an address.
typedef struct DwarfValue {
    int kind;
    bool index;
    uint64_t number;
    const char *text;
} DwarfValue;

typedef struct DwarfUnit {
    const uint8_t *start; // the unit's header
    int offset_size, address_size, version;
    uint64_t str_offsets_base, addr_base;
} DwarfUnit;

static bool dwarf_value(LineCursor *cursor, uint64_t form, int64_t implicit, const DwarfUnit *unit, const LineSections *sections, DwarfValue *value) {
    value->kind = 1;
    value->index = false;
    value->number = 0;
    value->text = NULL;
    switch (form) {
    case 0x01: // addr
        value->kind = 3;
        value->number = line_read(cursor, unit->address_size);
        return true;
    case 0x1b: // addrx
        value->kind = 3;
        value->index = true;
        value->number = line_uleb(cursor);
        return true;
    case 0x29: case 0x2a: case 0x2b: case 0x2c: // addrx1, 2, 3, 4
        value->kind = 3;
        value->index = true;
        value->number = line_read(cursor, form == 0x29 ? 1 : form == 0x2a ? 2 : form == 0x2b ? 3 : 4);
        return true;
    case 0x08: // string
    case 0x0e: // strp
    case 0x1f: // line_strp
        if (!line_form(cursor, form, unit->offset_size, sections, &value->text, &value->number)) {
            return false;
        }

        value->kind = 2;
        return true;
    case 0x1a: // strx
        value->kind = 2;
        value->index = true;
        value->number = line_uleb(cursor);
        return true;
    case 0x25: case 0x26: case 0x27: case 0x28: // strx1, 2, 3, 4
        value->kind = 2;
        value->index = true;
        value->number = line_read(cursor, form == 0x25 ? 1 : form == 0x26 ? 2 : form == 0x27 ? 3 : 4);
        return true;
    case 0x0b: value->number = line_read(cursor, 1); return true;  // data1
    case 0x05: value->number = line_read(cursor, 2); return true;  // data2
    case 0x06: value->number = line_read(cursor, 4); return true;  // data4
    case 0x07: value->number = line_read(cursor, 8); return true;  // data8
    case 0x0d: value->number = (uint64_t)line_sleb(cursor); return true; // sdata
    case 0x0f: value->number = line_uleb(cursor); return true;     // udata
    case 0x11: value->number = line_read(cursor, 1); return true;  // ref1
    case 0x12: value->number = line_read(cursor, 2); return true;  // ref2
    case 0x13: value->number = line_read(cursor, 4); return true;  // ref4
    case 0x14: value->number = line_read(cursor, 8); return true;  // ref8
    case 0x15: value->number = line_uleb(cursor); return true;     // ref_udata
    case 0x0c: value->number = line_read(cursor, 1); return true;  // flag
    case 0x19: value->number = 1; return true;                     // flag_present
    case 0x21: value->number = (uint64_t)implicit; return true;    // implicit_const
    case 0x10: case 0x17: // ref_addr, sec_offset
        value->number = line_read(cursor, unit->offset_size);
        return true;
    case 0x22: case 0x23: // loclistx, rnglistx
        value->number = line_uleb(cursor);
        return true;
    case 0x1c: line_skip(cursor, 4); value->kind = 0; return true; // ref_sup4
    case 0x20: case 0x24: line_skip(cursor, 8); value->kind = 0; return true; // ref_sig8, ref_sup8
    case 0x1e: line_skip(cursor, 16); value->kind = 0; return true; // data16
    case 0x0a: line_skip(cursor, line_read(cursor, 1)); value->kind = 0; return true; // block1
    case 0x03: line_skip(cursor, line_read(cursor, 2)); value->kind = 0; return true; // block2
    case 0x04: line_skip(cursor, line_read(cursor, 4)); value->kind = 0; return true; // block4
    case 0x09: case 0x18: line_skip(cursor, line_uleb(cursor)); value->kind = 0; return true; // block, exprloc
    case 0x16: { // indirect
        uint64_t actual = line_uleb(cursor);
        return actual != 0x16 && dwarf_value(cursor, actual, 0, unit, sections, value);
    }
    default:
        return false;
    }
}

// A string or an address that a value names by its index, looked up.
static const char *dwarf_text(const DwarfValue *value, const DwarfUnit *unit, const LineSections *sections) {
    if (value->kind != 2 || !value->index) {
        return value->kind == 2 ? value->text : NULL;
    }

    uint64_t at = unit->str_offsets_base + value->number * (uint64_t)unit->offset_size;
    if (sections->str_offsets == NULL || at + (uint64_t)unit->offset_size > sections->str_offsets_size) {
        return NULL;
    }

    LineCursor cursor = { sections->str_offsets + at, sections->str_offsets + sections->str_offsets_size, false };
    return line_string_at(sections->str, sections->str_size, line_read(&cursor, unit->offset_size));
}

static bool dwarf_address(const DwarfValue *value, const DwarfUnit *unit, const LineSections *sections, uint64_t *address) {
    if (value->kind != 3) {
        return false;
    }

    if (!value->index) {
        *address = value->number;
        return true;
    }

    uint64_t at = unit->addr_base + value->number * (uint64_t)unit->address_size;
    if (sections->addr == NULL || at + (uint64_t)unit->address_size > sections->addr_size) {
        return false;
    }

    LineCursor cursor = { sections->addr + at, sections->addr + sections->addr_size, false };
    *address = line_read(&cursor, unit->address_size);
    return true;
}

// Where each abbreviation of one table is, by its code less one, while every
// DIE is read (make_dwarf_functions), if they are numbered from 1 in order,
// as compilers number them; any other is looked for from the table's start.
static const uint8_t **dwarf_abbreviations;
static size_t dwarf_abbreviation_count;
static uint64_t dwarf_abbreviations_at;

// The next abbreviation of a table: its code, 0 at the table's end, and a
// cursor at its tag.
static uint64_t dwarf_next_abbreviation(LineCursor *cursor, LineCursor *found) {
    uint64_t code = line_uleb(cursor);
    if (code == 0 || cursor->failed) {
        return 0;
    }

    *found = *cursor;
    line_uleb(cursor); // the tag
    line_skip(cursor, 1); // whether it has children
    for (;;) {
        uint64_t attribute = line_uleb(cursor), form = line_uleb(cursor);
        if (form == 0x21) {
            line_sleb(cursor);
        }

        if ((attribute == 0 && form == 0) || cursor->failed) {
            return code;
        }
    }
}

static void dwarf_read_abbreviations(const LineSections *sections, uint64_t offset) {
    if (offset == dwarf_abbreviations_at && dwarf_abbreviation_count > 0) {
        return;
    }

    dwarf_abbreviations_at = offset;
    dwarf_abbreviation_count = 0;
    if (offset < sections->abbrev_size) {
        LineCursor cursor = { sections->abbrev + offset, sections->abbrev + sections->abbrev_size, false }, found;
        while (dwarf_next_abbreviation(&cursor, &found) == dwarf_abbreviation_count + 1) {
            dwarf_abbreviations[dwarf_abbreviation_count++] = found.at;
        }
    }
}

// The abbreviation 'code' of the table at 'offset': a cursor at its tag.
static bool dwarf_abbreviation(const LineSections *sections, uint64_t offset, uint64_t code, LineCursor *found) {
    if (dwarf_abbreviations != NULL && offset == dwarf_abbreviations_at && code - 1 < dwarf_abbreviation_count) {
        *found = (LineCursor){ dwarf_abbreviations[code - 1], sections->abbrev + sections->abbrev_size, false };
        return true;
    }

    if (offset >= sections->abbrev_size) {
        return false;
    }

    LineCursor cursor = { sections->abbrev + offset, sections->abbrev + sections->abbrev_size, false };
    for (uint64_t each; (each = dwarf_next_abbreviation(&cursor, found)) != 0;) {
        if (each == code) {
            return true;
        }
    }

    return false;
}

// One DIE read at 'cursor', which is left after it: its tag, whether it has
// children, and the attributes asked about. False at the end of a list of
// children (a 0 code) — 'tag' 0 — or where it cannot be read.
typedef struct DwarfDie {
    uint64_t tag;
    bool children;
    const char *name;
    bool low, high_is_offset, has_high;
    uint64_t low_pc, high_pc, origin;
    bool has_origin;
} DwarfDie;

static bool dwarf_die(LineCursor *cursor, DwarfUnit *unit, uint64_t abbrev_offset, const LineSections *sections, DwarfDie *die) {
    memset(die, 0, sizeof *die);
    uint64_t code = line_uleb(cursor);
    if (cursor->failed) {
        return false;
    }

    if (code == 0) {
        return true;
    }

    LineCursor abbreviation;
    if (!dwarf_abbreviation(sections, abbrev_offset, code, &abbreviation)) {
        return false;
    }

    die->tag = line_uleb(&abbreviation);
    die->children = line_read(&abbreviation, 1) != 0;
    DwarfValue name = { 0, false, 0, NULL };
    for (;;) {
        uint64_t attribute = line_uleb(&abbreviation), form = line_uleb(&abbreviation);
        int64_t implicit = form == 0x21 ? line_sleb(&abbreviation) : 0;
        if (abbreviation.failed) {
            return false;
        }

        if (attribute == 0 && form == 0) {
            break;
        }

        DwarfValue value;
        if (!dwarf_value(cursor, form, implicit, unit, sections, &value) || cursor->failed) {
            return false;
        }

        switch (attribute) {
        case AT_NAME:
            name = value;
            break;
        case AT_LOW_PC:
            die->low = true;
            die->low_pc = value.number;
            if (value.kind == 3 && !dwarf_address(&value, unit, sections, &die->low_pc)) {
                die->low = false;
            }

            break;
        case AT_HIGH_PC:
            die->has_high = true;
            die->high_is_offset = value.kind != 3;
            die->high_pc = value.number;
            if (value.kind == 3 && !dwarf_address(&value, unit, sections, &die->high_pc)) {
                die->has_high = false;
            }

            break;
        case AT_ABSTRACT_ORIGIN:
        case AT_SPECIFICATION:
            die->has_origin = form != 0x10; // within the unit
            die->origin = value.number;
            break;
        case AT_STR_OFFSETS_BASE:
            unit->str_offsets_base = value.number;
            break;
        case AT_ADDR_BASE:
            unit->addr_base = value.number;
            break;
        default:
            break;
        }
    }

    die->name = dwarf_text(&name, unit, sections);
    return true;
}

// The name of the DIE at 'offset' in the unit: what a concrete function
// that has no name of its own is named by, its abstract origin's.
static const char *dwarf_name_at(DwarfUnit *unit, uint64_t abbrev_offset, uint64_t offset, const LineSections *sections, int depth) {
    LineCursor cursor = { unit->start + offset, sections->info + sections->info_size, false };
    DwarfDie die;
    if (depth > 4 || cursor.at >= cursor.end || !dwarf_die(&cursor, unit, abbrev_offset, sections, &die)) {
        return NULL;
    }

    return die.name != NULL || !die.has_origin ? die.name : dwarf_name_at(unit, abbrev_offset, die.origin, sections, depth + 1);
}

// The header of a unit read, the cursor left at the next one's; 'cursor' at
// its first DIE. False where it is not a unit compiled, as one of types.
static bool dwarf_header(LineCursor *units, DwarfUnit *unit, LineCursor *cursor, uint64_t *abbrev_offset) {
    *unit = (DwarfUnit){ units->at, 4, 8, 0, 0, 0 };
    uint64_t length = line_read(units, 4);
    if (length == 0xffffffff) {
        unit->offset_size = 8;
        length = line_read(units, 8);
    }

    if (units->failed || length > (uint64_t)(units->end - units->at)) {
        units->failed = true;
        return false;
    }

    *cursor = (LineCursor){ units->at, units->at + length, false };
    units->at += length;
    unit->version = (int)line_read(cursor, 2);
    if (unit->version >= 5) {
        uint64_t type = line_read(cursor, 1);
        unit->address_size = (int)line_read(cursor, 1);
        *abbrev_offset = line_read(cursor, unit->offset_size);
        return type == 1; // DW_UT_compile
    }

    *abbrev_offset = line_read(cursor, unit->offset_size);
    unit->address_size = (int)line_read(cursor, 1);
    return true;
}

// A function of the program's: its code, from 'low' to 'high', and its DIE
// and the unit that is in, as offsets in .debug_info.
typedef struct DwarfFunction {
    uint64_t low, high;
    uint64_t unit, die;
} DwarfFunction;

static DwarfFunction *dwarf_functions;
static size_t dwarf_function_count;
static int dwarf_functions_state;

// Each DIE of each unit read once, children among them; the unit's own first,
// which gives the bases its indices are read from. Every function that has
// code is kept, in no more than 'most' places: true if they all fit. With
// 'found' none is: true as soon as the one at 'address' is read, which it is
// then.
static bool dwarf_read_functions(size_t most, uint64_t address, DwarfFunction *found) {
    const LineSections *sections = &line_table;
    LineCursor units = { sections->info, sections->info + sections->info_size, false };
    while (units.at < units.end && !units.failed) {
        DwarfUnit unit;
        LineCursor cursor;
        uint64_t abbrev_offset;
        if (!dwarf_header(&units, &unit, &cursor, &abbrev_offset)) {
            continue;
        }

        if (dwarf_abbreviations != NULL) {
            dwarf_read_abbreviations(sections, abbrev_offset);
        }

        while (cursor.at < cursor.end && !cursor.failed) {
            DwarfDie die;
            const uint8_t *at = cursor.at;
            if (!dwarf_die(&cursor, &unit, abbrev_offset, sections, &die)) {
                break;
            }

            // One the linker left out is at 0.
            if (die.tag != TAG_SUBPROGRAM || !die.low || !die.has_high || die.low_pc == 0) {
                continue;
            }

            DwarfFunction function = {
                die.low_pc, die.high_is_offset ? die.low_pc + die.high_pc : die.high_pc,
                (uint64_t)(unit.start - sections->info), (uint64_t)(at - sections->info),
            };
            if (found != NULL) {
                if (function.low <= address && address < function.high) {
                    *found = function;
                    return true;
                }
            } else if (dwarf_function_count == most) {
                return false;
            } else {
                dwarf_functions[dwarf_function_count++] = function;
            }
        }
    }

    return found == NULL;
}

// Every function by its address. False where there is no memory for them.
static bool make_dwarf_functions(void) {
    const LineSections *sections = &line_table;
    // One has an abbreviation's code, an address or its index, a size and a
    // name or an origin: 7 bytes and more.
    size_t most = sections->info_size / 6 + 1;
    dwarf_functions = index_memory(most, sizeof *dwarf_functions);
    dwarf_abbreviations = index_memory(sections->abbrev_size / 4 + 1, sizeof *dwarf_abbreviations);
    bool made = dwarf_functions != NULL && dwarf_abbreviations != NULL && dwarf_read_functions(most, 0, NULL);
    if (dwarf_abbreviations != NULL) {
        munmap(dwarf_abbreviations, (sections->abbrev_size / 4 + 1) * sizeof *dwarf_abbreviations);
        dwarf_abbreviations = NULL;
        dwarf_abbreviation_count = 0;
    }

    if (made) {
        sort_by_address(dwarf_functions, dwarf_function_count, sizeof *dwarf_functions);
    }

    return made;
}

// The function at 'at' by the program's debug information, where its
// symbol is gone (#300): its name, and where it starts in memory. False
// where the program has none, or 'at' is not in the program itself.
static bool frame_function(const void *at, const void *image, const char **name, const void **start) {
    uint64_t address;
    if (!line_once(&line_table_state, find_line_table) || !line_address(at, image == NULL ? line_table.image : image, &address) || line_table.info == NULL || line_table.abbrev == NULL) {
        return false;
    }

    DwarfFunction function;
    if (line_once(&dwarf_functions_state, make_dwarf_functions)) {
        size_t i = index_until(dwarf_functions, dwarf_function_count, sizeof *dwarf_functions, address);
        if (i == 0 || address >= dwarf_functions[i - 1].high) {
            return false;
        }

        function = dwarf_functions[i - 1];
    } else if (!dwarf_read_functions(0, address, &function)) { // no index: read up to it
        return false;
    }

    // Its DIE read again, after its unit's own, which has the bases.
    LineCursor units = { line_table.info + function.unit, line_table.info + line_table.info_size, false };
    DwarfUnit unit;
    LineCursor cursor;
    uint64_t abbrev_offset;
    DwarfDie die;
    if (!dwarf_header(&units, &unit, &cursor, &abbrev_offset) || !dwarf_die(&cursor, &unit, abbrev_offset, &line_table, &die)) {
        return false;
    }

    *name = dwarf_name_at(&unit, abbrev_offset, function.die - function.unit, &line_table, 0);
    *start = (const void *)(uintptr_t)(function.low + (uint64_t)line_table.slide);
    return *name != NULL;
}
#endif
