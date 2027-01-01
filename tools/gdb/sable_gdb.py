"""gdb pretty-printers for Sable programs (docs/04 Phase 5).

A program built with debug information for Linux carries this file in its
.debug_gdb_scripts section, and gdb loads it from there once the program's
directory is one it trusts:

    (gdb) add-auto-load-safe-path /path/to/the/program

(or the line in ~/.config/gdb/gdbinit; `sable debug --gdb` passes it). It
can also be loaded by hand, `source sable_gdb.py`, which
`sable debug --write-plugin --gdb -o <path.py>` writes out.

It is the lldb plugin's port (tools/lldb/sable_lldb.py): the same DWARF, the
same runtime layouts, read the same way, so what the two show of a value
agrees. What the compiler's DWARF says (compiler/src/CodeGen/LlvmEmitterDebug.sb):
every Sable type that needs help to read well is a typedef named as Sable
names it, over a type whose name ends in a suffix saying what kind of thing
it is:

    String          -> SableString *          header, length, count, bytes
    T[]             -> T[]$list               $buffer -> header, count, capacity, elements (null when empty)
    T[:]            -> T[:]$slice             $array (a T[], the buffer viewed), start, count
    class C         -> C$ref                  $object -> header, then the fields
    union U         -> U$union                $tag (an enumeration of the cases), $payload (a C union)
    a case of it that holds U -> U.C$boxed    $box -> header, value (what the case holds)
    T?              -> T?$optional            the same; an optional class is the reference, null for none
    String?         -> String?$some           $some (the String, null for none)
    Bool?, Char?    -> Bool?$niche            the payload, under its case's name, over $tag (an enumeration of the other
                                              cases, values the payload never has); a union or an optional of an enum may be too,
                                              and a union of an empty case, the null, and one that holds a String or an object
    (A) -> R        -> (A) -> R$closure       $function, $context
    any P           -> any P$existential      box (the value, in an any$box$of$T), type (its metadata), a witness table per protocol
    T, T?, (T, Int) -> SableValue$dynamic     in unspecialized code: $address (where it is), $metadata (its type's)
    @inline_layout  -> S$inline               $block -> header, length, capacity, fields, then $varying
    T[..k]          -> T[..k]$bounded         count, elements (a C array of k, the first count of them elements)
    S with a deinit -> S$owned                $live (false once moved away or destroyed), then the fields
    BF16            -> BF16$bfloat            $bits (an F32's upper half)
    SIMDMask<n>     -> SIMDMask<n>$mask       $bits (a bit for each lane, the first the lowest)

The printers are chosen by those names, by regular expression, the type's
own (what its typedefs come to) first, then each typedef's from the
outermost in. gdb names a function by its linkage name, an instance's
('Demo.describe<Int>'), and 'break Steps.triple' finds a function that is
no generic's; 'sable-break Demo.describe' sets a breakpoint in every
instance of a generic one, as the lldb plugin's 'b' does, and '$_sable_thrown()'
is what is thrown at a breakpoint on sable_will_throw. What gdb does not
have of the lldb plugin: 'p' in Sable's syntax (gdb's 'print' reads C), and
frames named for an unspecialized function's type arguments. A cycle of
objects is shown to gdb's 'print max-depth' (20).

Nothing read from the program is trusted: every record is checked before it
is used, every count and name bounded, and what does not hold up is shown
as a marker in angle brackets: '<invalid list at 0x10>'.
"""

import os
import re
import struct

import gdb

# How many of a string's characters are shown where gdb has no limit of its own ('set print elements').
STRING_LIMIT = 1024

# What a sane record has, at most: a type's name in bytes, its fields or
# cases, and the bytes a value of it takes.
NAME_LIMIT = 2048
FIELD_LIMIT = 1024
SIZE_LIMIT = 1 << 32

# How many of a list's or a dictionary's elements are shown, and how deep a description goes.
ENTRY_LIMIT = 4096
DEPTH_LIMIT = 12

# How many values one description has, at most: a tree's, with the values in
# those, are more at each level.
VALUE_LIMIT = 256

# Sable.Core's Dictionary: a struct of its entries (in the order the keys
# were added, a hole where one was removed) and its table: the index's 2^n
# slots, then the entries' hashes, a hole's not negative.
DICTIONARY = r"^Sable\.Core\.Dictionary<.*>$"

# What the types of Sable.Collections are called: each is a struct.
COLLECTIONS = "Sable.Collections."
STRUCT_COLLECTIONS = r"^Sable\.Collections\.(BitSet|(Set|Deque|SmallVec|PriorityQueue|OrderedSet|OrderedDictionary|SortedSet|SortedDictionary|FrozenSet|FrozenDictionary|WeakKeyDictionary)<.*>)$"


# ---------------------------------------------------------------------------
# Reading the program
# ---------------------------------------------------------------------------

def _process():
    """What the caches are kept for: the inferior, and the process it runs."""
    inferior = gdb.selected_inferior()
    return (inferior.num, inferior.pid)


def _read(address, size):
    """Some of the program's memory; None where it cannot be read."""
    if address < 4096 or size < 0 or address + size > 1 << 56:
        return None
    if size == 0:
        return b""
    try:
        data = bytes(gdb.selected_inferior().read_memory(address, size))
    except (gdb.MemoryError, gdb.error, OverflowError):
        return None
    return data if len(data) == size else None


def _readable(address, size):
    """Whether a value's first and last bytes are the program's to read."""
    if size == 0:
        return True
    return _read(address, 1) is not None and (size == 1 or _read(address + size - 1, 1) is not None)


def _word(address):
    """A pointer-sized word; 0 where it cannot be read."""
    data = _read(address, 8)
    return struct.unpack("<Q", data)[0] if data is not None else 0


def _read_cstring(address, limit=NAME_LIMIT):
    """A name: text, all of it printable, that ends within the limit."""
    text = b""
    while len(text) < limit:
        # Up to the next such boundary, so that no page past the text's is read.
        chunk = _read(address + len(text), 256 - (address + len(text)) % 256)
        if chunk is None:
            return None
        end = chunk.find(b"\0")
        text += chunk if end < 0 else chunk[:end]
        if end >= 0:
            break
    else:
        return None
    try:
        name = text.decode("utf-8")
    except UnicodeDecodeError:
        return None
    return name if name and name.isprintable() else None


def _unsigned(value):
    """A scalar or pointer value as an unsigned number; 0 where it cannot be read."""
    try:
        return int(value.cast(gdb.lookup_type("unsigned long long"))) if value.type.strip_typedefs().code == gdb.TYPE_CODE_PTR else int(value) & 0xFFFFFFFFFFFFFFFF
    except (gdb.error, gdb.MemoryError, ValueError, OverflowError):
        return 0


def _signed(value):
    try:
        return int(value)
    except (gdb.error, gdb.MemoryError, ValueError, OverflowError):
        return 0


def _at(address, gdbtype):
    """A value of the type at the address."""
    return gdb.Value(address).cast(gdbtype.pointer()).dereference()


def _or_unit(value):
    """A value, or '()' for one of no bytes, which a debugger is told nothing of: of the type of that name the compiler keeps."""
    if value is not None and value.type.sizeof > 0:
        return value
    unit = _find_type("$unit")
    return gdb.Value(b"\0", unit) if unit is not None else value


def _of_words(words, gdbtype):
    """A value of a type of words — a reference, a $dynamic — made of them."""
    return gdb.Value(struct.pack("<%dQ" % len(words), *words), gdbtype)


def _member(value, name):
    """A struct's member by its name; None where it has none."""
    try:
        return value[name]
    except (gdb.error, KeyError, gdb.MemoryError):
        return None


def _fields(gdbtype):
    """A struct's fields, past its typedefs."""
    try:
        return gdbtype.strip_typedefs().fields()
    except (gdb.error, TypeError):
        return []


def _name(gdbtype):
    """A type's name as a regular expression is matched against: a struct's tag, a pointer's 'T *'."""
    name = gdbtype.name
    if name is None:
        name = str(gdbtype)
        for keyword in ("struct ", "union ", "enum "):
            if name.startswith(keyword):
                name = name[len(keyword):]
    return name


def _canonical_name(value):
    return _name(value.type.strip_typedefs().unqualified())


_name_cache = {}

# The counts of a string literal, two and immortal, whose metadata is null
# (LlvmEmitter.stringConstantName).
LITERAL = 1 << 32 | 2


def _metadata_name(object_address):
    """The type name in an object's metadata: what it dynamically is; None when it is no object."""
    metadata = _word(object_address)
    if metadata == 0:
        return "String" if _word(object_address + 8) == LITERAL else None
    key = (_process(), metadata)
    if key not in _name_cache:
        name = _read_cstring(_placed(metadata + 8))
        if name is None:
            return None
        _name_cache[key] = name
    return _name_cache[key]


def _strong_count(object_address):
    data = _read(object_address + 8, 8)
    if data is None:
        return None
    strong, flags = struct.unpack("<II", data)
    return "immortal" if flags & 1 else strong


_type_cache = {}


def _holders():
    """The program's sable.debug.types: one in each unit, and in each part
    of a unit compiled in parts."""
    name = "sable.debug.types"
    if hasattr(gdb, "lookup_static_symbols"):
        return gdb.lookup_static_symbols(name)
    symbol = gdb.lookup_static_symbol(name) if hasattr(gdb, "lookup_static_symbol") else None
    return [symbol] if symbol is not None else []


def _types():
    """The types the program has, by the names their metadata carries: the members of the global sable.debug.types."""
    key = (_process(), len(gdb.objfiles()))
    known = _type_cache.get(key)
    if known is not None:
        return known
    types = {}
    for holder in _holders():
        for field in _fields(holder.type):
            if field.name not in types:
                types[field.name] = field.type.strip_typedefs().target()
    _type_cache[key] = types
    return types


def _find_type(name):
    """A type by the name its metadata carries; None when the program has none."""
    return _types().get(name) if name else None


# ---------------------------------------------------------------------------
# Type metadata (runtime/objects.c)
# ---------------------------------------------------------------------------

CLASS, STRUCT, ENUM, UNION, OPTIONAL, TUPLE, FUNCTION, ARRAY, SLICE, EXISTENTIAL, METATYPE = range(1, 12)

FIELD_TYPES, NULLABLE, BOOL_NICHE, CHAR_NICHE = 16, 32, 64, 128

# An enum whose tag has values to spare: an enum of it and empty cases takes
# them (#851), from the first, which the flags hold from bit 32 on; the tag a
# byte, or four with WIDE_TAG.
SPARE_TAG, WIDE_TAG, SPARE_SHIFT = 512, 1024, 32


ELSEWHERE = 1 << 62


def _placed(address):
    """A pointer of an object's metadata, read: an address, but a distance in a program on Sable's shared libraries (SABLE_AT, runtime/objects.c)."""
    linked = any(os.path.basename(objfile.filename or "").startswith("libsable-std-") for objfile in gdb.objfiles())
    return _ref(address, _word(address)) if linked else _word(address)


def _ref(field_address, bits):
    """A record's pointer to data (SableRef, runtime/objects.c), read: the distance from its field, as an ELF program keeps it, or to a word that has the address of another image's record; 0 for none."""
    if not bits:
        return 0
    if ELSEWHERE >> 1 < bits < ELSEWHERE << 1:
        return _word(field_address + bits - ELSEWHERE)
    return (field_address + bits) & 0xFFFFFFFFFFFFFFFF


class TypeInfo(object):
    """A SableTypeMetadata, read and checked."""

    def __init__(self, address, record, name):
        (self.kind, self.field_count, fields, _, _, _, self.size, self.alignment,
         self.stride, self.flags, _, self.argument_count, arguments, obj) = record
        self._fields = _ref(address + 16, fields)
        self._arguments = _ref(address + 96, arguments)
        self.object = _ref(address + 104, obj)
        self.address = address
        self.name = name
        self._field_list = None
        self._argument_list = None
        self._layout = None

    def fields(self):
        """Its fields or cases: each a name, its type's name, its offset and its type's metadata, 0 for none."""
        if self._field_list is None:
            data = _read(self._fields, 40 * self.field_count) if self.field_count else b""
            fields = []
            for i in range(self.field_count if data is not None else 0):
                name, type_name, offset, _, metadata = struct.unpack_from("<QQqqQ", data, 40 * i)
                at = self._fields + 40 * i
                name, type_name, metadata = _ref(at, name), _ref(at + 8, type_name), _ref(at + 32, metadata)
                fields.append((_read_cstring(name) or str(i), _read_cstring(type_name) or "", offset, metadata))
            self._field_list = fields if all(0 <= f[2] < SIZE_LIMIT for f in fields) else []
        return self._field_list

    def arguments(self):
        if self._argument_list is None:
            data = _read(self._arguments, 8 * self.argument_count) if self.argument_count else b""
            self._argument_list = [_ref(self._arguments + 8 * i, bits) for i, bits in enumerate(struct.unpack("<%dQ" % self.argument_count, data))] if data is not None else []
        return self._argument_list

    def argument(self, index):
        arguments = self.arguments()
        return _type_info(arguments[index]) if index < len(arguments) else None

    def enum_layout(self):
        """How an enum's case is told — ("tag", bytes), ("null", case), ("niche", case, first value, bytes) — and where its payload is."""
        if self._layout is None:
            self._layout = self._lay_out_enum() or ()
        return self._layout or None

    def _lay_out_enum(self):
        fields = self.fields()
        if not fields:
            return None
        parts = [_type_info(f[3]) if f[3] else None for f in fields]
        if any(part is None and (f[3] or f[1]) for part, f in zip(parts, fields)):
            return None
        held = [i for i, part in enumerate(parts) if part is not None]
        if len(held) == 1:
            some, payload = held[0], parts[held[0]]
            if len(parts) == 2 and payload.flags & NULLABLE:
                return ("null", some), 0
            if payload.flags & BOOL_NICHE and len(parts) <= 255:
                return ("niche", some, 2, 1), 0
            if payload.flags & CHAR_NICHE:
                return ("niche", some, 0x110000, 4), 0
            if payload.flags & SPARE_TAG:
                first, tag = payload.flags >> SPARE_SHIFT, 4 if payload.flags & WIDE_TAG else 1
                if first + len(parts) - 1 <= (256 if tag == 1 else 0x7FFFFFFF):
                    return ("niche", some, first, tag), 0
        tag = 1 if len(parts) <= 256 else 4
        unit = max([1] + [parts[i].alignment for i in held])
        if all(parts[i].size == 0 for i in held):
            unit = 1
        return ("tag", tag), (tag + unit - 1) // unit * unit

    def case(self, address):
        """The case an enum at the address holds, by its index; a number that is no case's when it holds none."""
        (kind, *rest), _ = self.enum_layout()
        if kind == "null":
            return rest[0] if _word(address) != 0 else 1 - rest[0]
        size = rest[0] if kind == "tag" else rest[2]
        data = _read(address, size)
        if data is None:
            return -1
        value = int.from_bytes(data, "little")
        if kind == "tag":
            return value
        some, spare = rest[0], rest[1]
        if value < spare:
            return some
        empties = [i for i in range(len(self.fields())) if i != some]
        return empties[value - spare] if value - spare < len(empties) else value


def _labels(type_name):
    """The labels of a case's payload, from its type's name: '(width: Int, height: M.Label)'; none for one without."""
    if not type_name.startswith("(") or not type_name.endswith(")"):
        return []
    labels, depth, start = [], 0, 1
    for i, ch in enumerate(type_name):
        if ch in "([<":
            depth += 1
        elif ch in ")]" or ch == ">" and type_name[i - 1] != "-":
            depth -= 1
        elif ch == ":" and depth == 1:
            labels.append(type_name[start:i].split(", ")[-1])
        elif ch == "," and depth == 1:
            start = i + 1
    return [label.strip() for label in labels if label.strip()]


_info_cache = {}


def _type_info(address):
    """What a type's metadata says; None where there is no such record. Metadata never changes, so what was read once is kept."""
    key = (_process(), address)
    known = _info_cache.get(key)
    if known is not None:
        return known
    data = _read(address, 112)
    if data is None or address % 8 != 0:
        return None
    record = struct.unpack("<qqQqQQqqqqQqQQ", data)
    kind, field_count, _, _, _, name, size, alignment, stride, _, _, argument_count, _, _ = record
    if not (1 <= kind <= 15 and 0 <= field_count <= FIELD_LIMIT and 0 <= argument_count <= FIELD_LIMIT
            and 0 <= size <= SIZE_LIMIT and 0 <= stride <= SIZE_LIMIT and 0 <= alignment <= 65536 and alignment & (alignment - 1) == 0):
        return None
    text = _read_cstring(_ref(address + 40, name))
    if text is None:
        return None
    info = TypeInfo(address, record, text)
    _info_cache[key] = info
    return info


def _object_info(object_address):
    """The type metadata of an object's class; None for no object, and for the runtime's own objects."""
    metadata = _word(object_address)
    info = _type_info(_placed(metadata + 64)) if metadata else None
    return info if info is not None and info.kind == CLASS else None


def _value_at(address, info):
    """A value of a type only its metadata is had of: as the program's own type by its name, or as a $dynamic."""
    gdbtype = _find_type(info.name)
    if gdbtype is not None and gdbtype.sizeof == info.size:
        return _at(address, gdbtype)
    dynamic = _find_type("$dynamic")
    return _of_words([address, info.address], dynamic) if dynamic is not None else None


def _field_values(address, info):
    """The fields of a struct, a tuple or an object, where its metadata says, as (name, value); those whose type is known."""
    values = []
    for name, type_name, offset, metadata in info.fields():
        held = _type_info(metadata) if metadata else None
        if held is not None:
            value = _value_at(address + offset, held)
        else:
            gdbtype = _find_type(type_name)
            value = _at(address + offset, gdbtype) if gdbtype is not None else None
        if value is not None:
            values.append((name, value))
    return values


# ---------------------------------------------------------------------------
# Descriptions
# ---------------------------------------------------------------------------

def _quote(text):
    out = ['"']
    for ch in text:
        if ch == '"':
            out.append('\\"')
        elif ch == "\\":
            out.append("\\\\")
        elif ch == "\n":
            out.append("\\n")
        elif ch == "\t":
            out.append("\\t")
        elif ch == "\r":
            out.append("\\r")
        elif not ch.isprintable():
            out.append("\\u{%x}" % ord(ch))
        else:
            out.append(ch)
    out.append('"')
    return "".join(out)


_depth = 0
_described = 0


def _describe(value):
    """A short text for any value: its printer's, its scalar, or its fields'."""
    global _depth, _described
    if value is None:
        return "?"
    if _depth == 0:
        _described = 0
    _described += 1
    if _depth >= DEPTH_LIMIT or _described > VALUE_LIMIT:
        return "..."
    _depth += 1
    try:
        printer = lookup(value)
        if printer is not None:
            text = printer.to_string()
            if text is not None:
                return text if isinstance(text, str) else text.format_string()
        return _fields_text(value)
    except (gdb.error, gdb.MemoryError) as error:
        return "<%s>" % error
    finally:
        _depth -= 1


def _fields_text(value):
    """A struct's fields, '(x: 1, y: 2)', or a tuple's, '(1, "one")'; any other value as gdb prints it."""
    gdbtype = value.type.strip_typedefs()
    if gdbtype.code not in (gdb.TYPE_CODE_STRUCT, gdb.TYPE_CODE_UNION):
        return value.format_string()
    parts = []
    for field in gdbtype.fields():
        if field.name is None or field.artificial or field.name.startswith("$"):
            continue
        if len(parts) == 8:
            parts.append("...")
            break
        text = _describe(value[field])
        parts.append(text if field.name.isdigit() else "%s: %s" % (field.name, text))
    return "(" + ", ".join(parts) + ")"


def _is_tuple(value):
    """A tuple, or a union case's named fields ('U.Case$case'): shown as the case's own parentheses."""
    if _is_dynamic(value):
        info = _dynamic_info(value)
        return info is not None and info.kind == TUPLE
    name = _canonical_name(value)
    return (name.startswith("(") and name.endswith(")")) or name.endswith("$case")


class _Printer(object):
    """A printer of a value: its text, and its children as (name, value)."""

    def __init__(self, value):
        self.value = value

    def to_string(self):
        return None

    def children(self):
        return iter(())


# ---------------------------------------------------------------------------
# String, Char, Type
# ---------------------------------------------------------------------------

def _string_limit():
    """How many characters of a string gdb shows, as many as of C's ('set print elements'); None for all."""
    try:
        return gdb.parameter("print elements")
    except (gdb.error, RuntimeError):
        return STRING_LIMIT


def string_text(value):
    """The text of a String value, as much of it as gdb shows, and whether that is all; or None if it cannot be read."""
    address = _unsigned(value)
    if address == 0 or _metadata_name(address) != "String":
        return None
    length, limit = _word(address + 16), _string_limit()
    if length > 1 << 32:
        return None
    # A character has at most four bytes: those cut here are past the limit.
    data = _read(address + 32, length if limit is None else min(length, 4 * limit))
    if data is None:
        return None
    text = data.decode("utf-8", "replace")
    shown = text[:limit]
    return shown, len(data) == length and len(shown) == len(text)


class StringPrinter(_Printer):
    def to_string(self):
        found = string_text(self.value)
        if found is None:
            address = _unsigned(self.value)
            if address == 0:
                return "<null>"
            return "<invalid string at 0x%x>" % address
        text, whole = found
        # The dots after the quotes are no text of the string's.
        return _quote(text) + ("" if whole else "...")


class SomePrinter(_Printer):
    """An optional String: none, or the string."""

    def to_string(self):
        held = self.value["$some"]
        return "none" if _unsigned(held) == 0 else StringPrinter(held).to_string()


class CharPrinter(_Printer):
    def to_string(self):
        value = _unsigned(self.value)
        try:
            text = chr(value)
        except ValueError:
            return "U+%04X" % value
        if text == "'":
            return "'\\''"
        return "'\"'" if text == '"' else "'%s'" % _quote(text)[1:-1]


class BfloatPrinter(_Printer):
    """A BF16: its bits are an F32's upper half."""

    def to_string(self):
        return "%g" % struct.unpack("<f", struct.pack("<I", _unsigned(self.value["$bits"]) << 16))


class TypePrinter(_Printer):
    """A type as a value: its name."""

    def to_string(self):
        address = _unsigned(self.value)
        info = _type_info(address)
        return info.name if info is not None else "<null>" if address == 0 else "<invalid metadata at 0x%x>" % address


# ---------------------------------------------------------------------------
# Lists: T[], and the arrays and dictionaries built on it
# ---------------------------------------------------------------------------

class Elements(object):
    """An array buffer's elements: how many, where, and what each is; a marker, where there is no buffer to read."""

    def __init__(self, pointer):
        self.count = 0
        self.marker = None
        self.base = self.stride = 0
        self.gdbtype = self.info = None
        address = _unsigned(pointer) if pointer is not None else 0
        if address == 0:
            return
        header = _read(address, 40)
        name = _metadata_name(address)
        if header is None or name is None:
            self.marker = "<invalid list at 0x%x>" % address
            return
        metadata, _, _, count, capacity, self.base = struct.unpack("<QIIqqQ", header)
        if not 0 <= count <= capacity:
            self.marker = "<invalid list at 0x%x: count = %d, capacity = %d>" % (address, count, capacity)
            return

        # Their type, as the DWARF has it; in unspecialized code, as the
        # buffer's metadata does: one made at run time holds the elements',
        # and one the program has is found by its name.
        element = None
        for field in _fields(pointer.type.strip_typedefs().target()):
            if field.name == "elements":
                element = field.type.strip_typedefs().target()
        if element is not None and element.code != gdb.TYPE_CODE_VOID:
            self.gdbtype = element
        else:
            made = _type_info(metadata + 80)
            if made is not None and made.kind == ARRAY and made.name == name and made.arguments() == [_word(metadata + 72)]:
                self.info = made.argument(0)
            if self.info is None:
                known = _find_type(name)
                self.gdbtype = _list_element(known) if known is not None else None
        self.stride = self.gdbtype.sizeof if self.gdbtype is not None else self.info.stride if self.info is not None else 0
        if count * self.stride > 1 << 48 or not _readable(self.base, count * self.stride):
            self.marker = "<invalid list at 0x%x: count = %d>" % (address, count)
            return
        self.count = count

    def child(self, index):
        at = self.base + index * self.stride
        if self.gdbtype is not None:
            return _at(at, self.gdbtype)
        return _value_at(at, self.info) if self.info is not None else None


def _list_element(gdbtype):
    """A list type's elements' type."""
    fields = _fields(gdbtype)
    body = _fields(fields[0].type.strip_typedefs().target()) if len(fields) == 1 and fields[0].name == "$buffer" else []
    elements = [f for f in body if f.name == "elements"]
    return elements[0].type.strip_typedefs().target() if elements else None


def _list_elements(value):
    """A list's, given the list."""
    return Elements(_member(value, "$buffer"))


def _slice_run(value):
    """A slice's: its buffer's, where its run starts and how long it is; and a marker when it is no run of it."""
    count = _signed(value["count"])
    start = _signed(value["start"])
    elements = Elements(_member(value["$array"], "$buffer"))
    marker = elements.marker
    if marker is None and count != 0 and not (count > 0 and start >= 0 and start + count <= elements.count):
        marker = "<invalid slice: start = %d, count = %d>" % (start, count)
    return elements, start, 0 if marker else count, marker


class ListPrinter(_Printer):
    """A list: 'count = 3', and its elements."""

    def _run(self):
        elements = _list_elements(self.value)
        return elements, 0, elements.count, elements.marker

    def to_string(self):
        _, _, count, marker = self._run()
        return marker or "count = %d" % count

    def children(self):
        elements, start, count, _ = self._run()
        for i in range(min(count, ENTRY_LIMIT)):
            yield "[%d]" % i, elements.child(start + i)

    def display_hint(self):
        return "array"


class SlicePrinter(ListPrinter):
    """A slice: its run of the buffer it views."""

    def _run(self):
        return _slice_run(self.value)


class BoundedPrinter(_Printer):
    """A bounded inline array: its count, and its first count elements."""

    def _count(self):
        elements = self.value["elements"]
        low, high = elements.type.strip_typedefs().range()
        count = _signed(self.value["count"])
        return count, high - low + 1

    def to_string(self):
        count, room = self._count()
        return "count = %d" % count if 0 <= count <= room else "<invalid count: %d>" % count

    def children(self):
        count, room = self._count()
        # Storage not written yet may say anything: no more than the room.
        for i in range(count if 0 <= count <= room else 0):
            yield "[%d]" % i, self.value["elements"][i]

    def display_hint(self):
        return "array"


class MaskPrinter(_Printer):
    """A SIMD mask: each of its lanes, true or false."""

    def children(self):
        count = int(re.search(r"<(\d+)>\$mask$", _canonical_name(self.value)).group(1))
        bits = _unsigned(self.value["$bits"])
        for i in range(count):
            yield "[%d]" % i, "true" if bits >> i & 1 else "false"

    def display_hint(self):
        return "array"


# ---------------------------------------------------------------------------
# Dictionaries
# ---------------------------------------------------------------------------

def _dictionary_entries(value):
    """A dictionary's entries, in the order their keys were added: (key, value) of each."""
    elements = _list_elements(value["entries"])
    table = _list_elements(value["table"])
    base = table.count & (table.count << 1)
    entries = []
    for i in range(min(elements.count, ENTRY_LIMIT)):
        hash = table.child(base + i) if base + i < table.count else None
        entry = elements.child(i)
        if hash is None or entry is None or _signed(hash) >= 0:
            continue
        entries.append((_or_unit(_member(entry, "key")), _or_unit(_member(entry, "value"))))
    return entries


class DictionaryPrinter(_Printer):
    """A dictionary: 'count = 2', and its entries, each a key and its value."""

    def to_string(self):
        marker = _list_elements(self.value["entries"]).marker
        return marker or "count = %d" % (_signed(self.value["tally"]) & 0xFFFFFFFF)

    def children(self):
        for i, (key, value) in enumerate(_dictionary_entries(self.value)):
            yield "[%d]" % (2 * i), key
            yield "[%d]" % (2 * i + 1), value

    def display_hint(self):
        return "map"


# ---------------------------------------------------------------------------
# Unions and optionals
# ---------------------------------------------------------------------------

def _active_case(value):
    """The case a union value holds, and its payload (None when it has none); no case, when it holds none of its type's."""
    if _is_dynamic(value):
        view = DynamicView(value)
        return view.case, view.payload
    tag = value["$tag"]
    number = _signed(tag)
    if _canonical_name(value).endswith("$niche"):
        # The others' values are all past the payload's own; or the other's is the null, of a payload that is a pointer.
        empty = {f.enumval: f.name for f in tag.type.strip_typedefs().fields()}
        number &= (1 << 8 * tag.type.sizeof) - 1
        if number in empty or not empty or 0 < min(empty) <= number:
            return empty.get(number), None
        held = _fields(value.type)[0]
        return _held_by_case(held.name, value[held])
    case = next((f.name for f in tag.type.strip_typedefs().fields() if f.enumval == number), None)
    if case is None:
        return None, None
    payload = value["$payload"]
    names = [f.name for f in payload.type.strip_typedefs().fields()]
    if case not in names:
        return case, None
    return _held_by_case(case, payload[case])


def _held_by_case(case, payload):
    """A case and its payload, out of the box that one which holds its own union is in; no case, where that is no object."""
    if _canonical_name(payload).endswith("$boxed"):
        if _metadata_name(_unsigned(payload["$box"])) is None:
            return None, None
        payload = payload["$box"].dereference()["value"]
    return case, payload


def _is_dynamic(value):
    return _canonical_name(value).endswith("$dynamic")


def _dynamic_info(value):
    """The metadata a $dynamic holds; None for none."""
    return _type_info(_unsigned(value["$metadata"]))


class UnionPrinter(_Printer):
    """A union: its case, with its payload in parentheses."""

    def to_string(self):
        case, payload = _active_case(self.value)
        if case is None:
            return "<invalid case>"
        if payload is None:
            return case
        if _is_tuple(payload):
            return case + _describe(payload)
        return "%s(%s)" % (case, _describe(payload))


class OptionalPrinter(_Printer):
    """An optional: none, or what it holds."""

    def to_string(self):
        case, payload = _active_case(self.value)
        if case is None:
            return "<invalid case>"
        return "none" if case != "Some" else _some_text(payload)


def _is_optional(value):
    """Whether a value of the program's is an optional."""
    if _is_dynamic(value):
        info = _dynamic_info(value)
        return info is not None and info.kind == OPTIONAL
    canonical, name = _canonical_name(value), value.type.name or ""
    if canonical.endswith(("$optional", "$some")):
        return True
    # '() -> Int?' is a closure; '(() -> Int)?' is an optional one.
    return name.endswith("?") and (not canonical.endswith("$closure") or re.match(r"^\(.* -> .*\)\?$", name) is not None)


def _ends_in_none(value):
    """Whether an optional is none, or holds one that is, however deep."""
    while value is not None and _is_optional(value):
        canonical = _canonical_name(value)
        if canonical.endswith("$some"):
            return _unsigned(value["$some"]) == 0
        if value.type.strip_typedefs().code == gdb.TYPE_CODE_PTR:
            return _unsigned(value) == 0
        if canonical.endswith("$ref"):
            return _object_address(value) == 0
        if canonical.endswith("$closure"):
            return _unsigned(value["$function"]) == 0
        case, value = _active_case(value)
        if case is not None and case != "Some":
            return True
    return False


def _some_text(payload):
    """What an optional that is not none shows: what it holds, and of a none there that it is held, 'some(none)'."""
    text = _describe(payload)
    return "some(%s)" % text if _ends_in_none(payload) else text


class NichePrinter(_Printer):
    """A union or an optional kept in a payload's spare values."""

    def to_string(self):
        optional = _canonical_name(self.value).endswith("?$niche")
        return (OptionalPrinter if optional else UnionPrinter)(self.value).to_string()


# ---------------------------------------------------------------------------
# Class references
# ---------------------------------------------------------------------------

def _object_address(reference):
    """The address of the object a class reference (a C$ref) refers to; 0 for none."""
    return _unsigned(reference["$object"])


def _reference_of_type(address):
    """A reference to the object at the address, typed as the class its metadata names; None if not found."""
    dynamic = _metadata_name(address)
    gdbtype = _find_type(dynamic) if dynamic else None
    return _of_words([address], gdbtype) if gdbtype is not None else None


class ObjectPrinter(_Printer):
    """An object: its class, then its fields, as its dynamic class has them, then [strong], its reference count."""

    def to_string(self):
        address = _object_address(self.value)
        if address == 0:
            return "none" if (self.value.type.name or "").endswith("?") else "<null>"
        name = _metadata_name(address)
        if name is None or _object_info(address) is None:
            return "<invalid object at 0x%x>" % address
        # The metadata names a generic class's instance as its symbols do,
        # Box$of$String; its type is named as Sable writes it.
        gdbtype = _find_type(name)
        return gdbtype.name if gdbtype is not None and gdbtype.name else name

    def children(self):
        address = _object_address(self.value)
        dynamic = _metadata_name(address) if address else None
        info = _object_info(address) if dynamic else None
        if info is None:
            return
        reference = self.value
        if _canonical_name(self.value) != dynamic + "$ref":
            # Its own class's; one made at run time, as its metadata has it.
            reference = _reference_of_type(address)
            if reference is None:
                for child in _field_values(address, info):
                    yield child
                reference = self.value
        body = reference["$object"].dereference()
        for field in _fields(body.type):
            if field.name is not None and field.name != "$header" and not field.artificial:
                yield field.name, body[field]
        strong = _strong_count(address)
        if strong is not None and strong != "immortal":
            yield "[strong]", strong


class WeakPrinter(_Printer):
    def to_string(self):
        if _unsigned(self.value) == 0:
            return "none"
        target = self.value.dereference()["object"]
        if _object_address(target) == 0:
            return "none"
        return "weak " + (ObjectPrinter(target).to_string() or "")


# ---------------------------------------------------------------------------
# The collections of Sable.Collections
# ---------------------------------------------------------------------------

class Collection(object):
    """What a collection holds: how many, and each with its key, None where it has none; and a marker, where it cannot be read."""

    def __init__(self, count, items, marker=None, keyed=False):
        self.count = 0 if marker else count
        self.items = (lambda: []) if marker else items
        self.marker = marker
        self.keyed = keyed


def _collection(value):
    """What a value holds that is one of the collections; None for any other."""
    name = _canonical_name(value)
    read = _COLLECTIONS.get(name[len(COLLECTIONS):].split("<")[0]) if re.match(STRUCT_COLLECTIONS, name) else None
    return read(value) if read is not None else None


def _of_dictionary(map, keys_only=False):
    """A collection that is a dictionary inside."""
    marker = _list_elements(map["entries"]).marker
    return Collection(_signed(map["tally"]) & 0xFFFFFFFF, lambda: [(None, key) if keys_only else (key, value) for key, value in _dictionary_entries(map)], marker, not keys_only)


def _of_list(value):
    """A collection that is an array inside, in its order."""
    elements = _list_elements(value)
    return Collection(elements.count, lambda: [(None, elements.child(i)) for i in range(min(elements.count, ENTRY_LIMIT))], elements.marker)


def _deque(fields):
    """A ring of a power of two of slots, the elements in those numbered from head up to tail, a number's slot its low bits."""
    slots, head, tail = _list_elements(fields["slots"]), _unsigned(fields["head"]), _unsigned(fields["tail"])
    used, room = (tail - head) & 0xFFFFFFFFFFFFFFFF, slots.count
    marker = slots.marker
    if marker is None and (used > room or room & (room - 1)):
        marker = "<invalid deque: head = %d, tail = %d, %d slots>" % (head, tail, room)
    return Collection(used, lambda: [(None, slots.child((head + i) & (room - 1))) for i in range(min(used, ENTRY_LIMIT))], marker)


def _small_vec(fields):
    if _unsigned(fields["spilled"]) & 1:
        return _of_list(fields["heap"])
    count, elements = _signed(fields["inline"]["count"]), fields["inline"]["elements"]
    low, high = elements.type.strip_typedefs().range()
    marker = None if 0 <= count <= high - low + 1 else "<invalid count: %d>" % count
    return Collection(count, lambda: [(None, elements[i]) for i in range(count)], marker)


def _bit_set(fields):
    words, members = _list_elements(fields["words"]), fields["members"]

    def items():
        found = []
        data = _read(words.base, 8 * words.count) or b""
        for i, word in enumerate(struct.unpack("<%dQ" % (len(data) // 8), data)):
            while word != 0 and len(found) < ENTRY_LIMIT:
                bit = word & -word
                found.append((None, gdb.Value(64 * i + bit.bit_length() - 1).cast(members.type)))
                word ^= bit
        return found
    return Collection(_signed(members), items, words.marker)


def _frozen_dictionary(fields):
    keys, held = _list_elements(fields["table"]["keys"]), _list_elements(fields["held"])
    marker = keys.marker or held.marker or ("<invalid dictionary: %d keys, %d values>" % (keys.count, held.count) if keys.count != held.count else None)
    return Collection(keys.count, lambda: [(keys.child(i), _or_unit(held.child(i))) for i in range(min(keys.count, ENTRY_LIMIT))], marker, True)


def _weak_dictionary(fields):
    """The entries whose keys are there still."""
    entries = [entry for _, entry in _dictionary_entries(fields["map"])]
    alive = [e for e in entries if WeakPrinter(e["key"]).to_string() != "none"]
    return Collection(len(alive), lambda: [(e["key"], _or_unit(_member(e, "value"))) for e in alive], _list_elements(fields["map"]["entries"]).marker, True)


def _sorted(tree, keyed):
    """A B-tree's keys in order, each with its value (Sable.Collections, BTree.sb).

    Its nodes are numbered, with the same room for each in the arrays of
    keys, values and children; a leaf's first child is -1.
    """
    keys, values, children, counts, sizes = [_list_elements(tree[name]) for name in ("keys", "values", "children", "counts", "sizes")]
    root, nodes = _signed(tree["root"]), counts.count
    marker = keys.marker or children.marker or counts.marker or sizes.marker or (values.marker if keyed else None)
    if marker is None and root >= 0 and not (root < nodes == sizes.count and keys.count % nodes == 0 and children.count % nodes == 0):
        marker = "<invalid tree: root = %d, %d nodes>" % (root, nodes)

    def numbers(elements):
        data = _read(elements.base, 4 * elements.count) if elements.count else b""
        return struct.unpack("<%di" % elements.count, data) if data is not None else ()

    def items():
        found, below, held, room, branches = [], numbers(children), numbers(counts), keys.count // max(nodes, 1), children.count // max(nodes, 1)
        seen = set()

        def walk(node):
            if not 0 <= node < len(held) or node in seen or not 0 <= held[node] <= room or not below or len(found) >= ENTRY_LIMIT:
                return
            seen.add(node)
            leaf = below[node * branches] < 0
            for i in range(held[node]):
                if not leaf:
                    walk(below[node * branches + i])
                at = node * room + i
                if len(found) < ENTRY_LIMIT:
                    found.append((keys.child(at), _or_unit(values.child(at))) if keyed else (None, keys.child(at)))
            if not leaf:
                walk(below[node * branches + held[node]])
        walk(root)
        return found
    return Collection(_signed(sizes.child(root)) if marker is None and root >= 0 else 0, items, marker, keyed)


# How each is read. A PriorityQueue is a heap: the first is the one that
# comes out next, and the others are in the order it keeps them, as only the
# program's own '<' says which is before which.
_COLLECTIONS = {
    "Set": lambda f: _of_dictionary(f["map"], keys_only=True),
    "Deque": _deque,
    "SmallVec": _small_vec,
    "PriorityQueue": lambda f: _of_list(f["items"]),
    "OrderedSet": lambda f: _of_dictionary(f["map"], keys_only=True),
    "OrderedDictionary": lambda f: _of_dictionary(f["map"]),
    "SortedSet": lambda f: _sorted(f["tree"], False),
    "SortedDictionary": lambda f: _sorted(f["tree"], True),
    "BitSet": _bit_set,
    "FrozenSet": lambda f: _of_list(f["table"]["keys"]),
    "FrozenDictionary": _frozen_dictionary,
    "WeakKeyDictionary": _weak_dictionary,
}


class CollectionPrinter(_Printer):
    """A collection: 'count = 3', and its elements, or its keys and values."""

    def __init__(self, value):
        super(CollectionPrinter, self).__init__(value)
        self.collection = _collection(value)

    def to_string(self):
        return self.collection.marker or "count = %d" % self.collection.count

    def children(self):
        for i, (key, value) in enumerate(self.collection.items()):
            if self.collection.keyed:
                yield "[%d]" % (2 * i), key
                yield "[%d]" % (2 * i + 1), value
            else:
                yield "[%d]" % i, value

    def display_hint(self):
        return "map" if self.collection.keyed else "array"


# ---------------------------------------------------------------------------
# @inline_layout values
# ---------------------------------------------------------------------------
#
# The bytes of an @inline_layout value (runtime/inline_layout.c): its
# fixed-size fields first, packed, in 'fields'; then, under '$varying', its
# variable-size ones, each where the one before it ends — an array's count
# (in the bytes '$inline_bounded<w>' says, or a LEB128 varint for
# '$inline_grow') and its elements, or a nested value ('$inline_value').

def _inline_fields(value, bytes):
    """The fields of a block or an $inline_value whose bytes start at the address, as (name, value): its fixed fields, then its variable-size ones."""
    fields = _member(value, "fields")
    children = [(f.name, fields[f]) for f in _fields(fields.type)] if fields is not None else []
    varying = _member(value, "$varying")
    if varying is None:
        return children
    # A struct of no fixed fields may have no 'fields' member: there are none to pass.
    at = bytes + (fields.type.sizeof if fields is not None else 0)
    for field in _fields(varying.type):
        end = _inline_end(field.type, at)
        if end is None:
            break
        children.append((field.name, _at(at, field.type)))
        at = end
    return children


def _inline_count(gdbtype, at):
    """An inline array's count and where its elements start; None for the count where it cannot be read."""
    name = _name(gdbtype.strip_typedefs())
    if name.endswith("$inline_grow"):
        count, shift = 0, 0
        for i in range(10):
            byte = _read(at + i, 1)
            if byte is None:
                return None, at
            count |= (byte[0] & 0x7F) << shift
            shift += 7
            if not byte[0] & 0x80:
                return count, at + i + 1
        return None, at
    width = int(name.rsplit("$inline_bounded", 1)[1])
    data = _read(at, width)
    return (int.from_bytes(data, "little"), at + width) if data is not None else (None, at)


def _is_inline_array(gdbtype):
    name = _name(gdbtype.strip_typedefs())
    return name.endswith("$inline_grow") or "$inline_bounded" in name


def _inline_end(gdbtype, at, depth=0):
    """Where a value of an inline type stored at the address ends; None where its bytes cannot be walked."""
    if depth > DEPTH_LIMIT:
        return None
    gdbtype = gdbtype.strip_typedefs()
    if _is_inline_array(gdbtype):
        count, at = _inline_count(gdbtype, at)
        if count is None or count > SIZE_LIMIT:
            return None
        element = _fields(gdbtype)[0].type
        if not _name(element.strip_typedefs()).endswith("$inline_value"):
            return at + count * element.sizeof
        for _ in range(count):
            at = _inline_end(element, at, depth + 1)
            if at is None:
                return None
        return at
    if _name(gdbtype).endswith("$inline_value"):
        for field in _fields(gdbtype):
            if field.name == "fields":
                at += field.type.sizeof
        for field in _fields(gdbtype):
            if field.name != "$varying":
                continue
            for part in _fields(field.type):
                at = _inline_end(part.type, at, depth + 1)
                if at is None:
                    return None
        return at
    return at + gdbtype.sizeof


class InlinePrinter(_Printer):
    """An @inline_layout value's fields, read where its bytes are: the fixed ones, then the variable-size ones."""

    def children(self):
        block = self.value["$block"]
        address = _unsigned(block)
        if address == 0:
            return iter(())
        # The bytes start past the block's header, length and capacity.
        return iter(_inline_fields(block.dereference(), address + 32))


class InlineArrayPrinter(_Printer):
    """A variable-size field's inline array: its count, and its elements, each where the one before it ends."""

    def to_string(self):
        count, _ = _inline_count(self.value.type, int(self.value.address))
        return "count = %d" % count if count is not None else "<unreadable>"

    def children(self):
        count, at = _inline_count(self.value.type, int(self.value.address))
        element = _fields(self.value.type)[0].type
        for i in range(min(count or 0, ENTRY_LIMIT)):
            end = _inline_end(element, at)
            if end is None:
                break
            yield "[%d]" % i, _at(at, element)
            at = end

    def display_hint(self):
        return "array"


class InlineValuePrinter(_Printer):
    """A variable-size struct within another's bytes: its fixed fields, then its variable-size ones."""

    def children(self):
        return iter(_inline_fields(self.value, int(self.value.address)))


# ---------------------------------------------------------------------------
# Closures and existentials
# ---------------------------------------------------------------------------

def _function_at(address):
    """The name of the function at an address: by its debug information, or its symbol."""
    if address == 0:
        return None
    try:
        block = gdb.block_for_pc(address)
    except (RuntimeError, gdb.error):
        block = None
    while block is not None and block.function is None:
        block = block.superblock
    if block is not None:
        return block.function.print_name
    try:
        symbol = gdb.execute("info symbol 0x%x" % address, to_string=True).split(" in section ")[0].strip()
    except gdb.error:
        symbol = ""
    return symbol if symbol and not symbol.startswith("No symbol") else "0x%x" % address


class ClosurePrinter(_Printer):
    """A closure: the function it calls, and what it captured."""

    def to_string(self):
        return _function_at(_unsigned(self.value["$function"])) or "<null closure>"

    def children(self):
        context = _unsigned(self.value["$context"])
        reference = _reference_of_type(context) if context else None
        if reference is None:
            return
        body = reference["$object"].dereference()
        for field in _fields(body.type):
            # The header, and what unspecialized code's has for it: the metadata, the tables.
            if field.name is None or field.name.startswith("$") or field.artificial:
                continue
            child = body[field]
            # One captured by reference lives in a box: shown is what it holds.
            if _canonical_name(child).startswith("Box$of$") and _object_address(child) != 0:
                child = child["$object"].dereference()["value"]
            yield field.name, child


def _existential_value(value):
    """The dynamic type of what an existential holds, and the value: read from its box."""
    box_reference = _member(value, "box")
    box = _object_address(box_reference) if box_reference is not None else 0
    if box == 0:
        return None, None
    info = _type_info(_unsigned(value["type"]))
    if info is None or _metadata_name(box) is None:
        return "<invalid existential at 0x%x>" % box, None

    # The value is the box's one field, at the first place past the header
    # that its type's alignment allows.
    at = box + max(16, info.alignment)
    if not _readable(at, info.size):
        return "<invalid existential at 0x%x>" % box, None
    dynamic = info.name
    # A class held in it may be a subclass: its own metadata says.
    if info.kind == CLASS:
        held = _object_info(_word(at))
        dynamic = held.name if held is not None else dynamic
    return dynamic, _value_at(at, info)


class ExistentialPrinter(_Printer):
    """An existential: the dynamic type, then [value], the value held."""

    def to_string(self):
        dynamic, _ = _existential_value(self.value)
        return dynamic if dynamic is not None else "<empty>"

    def children(self):
        _, value = _existential_value(self.value)
        if value is not None:
            yield "[value]", value


# ---------------------------------------------------------------------------
# Values whose type only metadata knows (#297)
# ---------------------------------------------------------------------------

class DynamicView(object):
    """What a $dynamic shows: the value as the program's own type of it, or what its metadata says, or a marker."""

    def __init__(self, value):
        self.value = None      # the value, as a type the program has
        self.children = []     # else its children, as (name, value)
        self.text = None       # and its text
        self.case = None       # an enum's case, and its payload
        self.payload = None
        self.address = _unsigned(value["$address"])
        metadata = _unsigned(value["$metadata"])
        self.info = info = _type_info(metadata)
        if info is None:
            self.text = "<uninitialized>" if self.address == 0 else "<type not known here>" if metadata == 0 else "<invalid metadata at 0x%x>" % metadata
        elif self.address == 0:
            self.text = "<uninitialized>"
        elif not _readable(self.address, info.size):
            self.text = "<invalid value at 0x%x>" % self.address
        else:
            gdbtype = _find_type(info.name)
            if gdbtype is not None and gdbtype.sizeof == info.size:
                # An optional string is the string, null for none.
                if info.kind == OPTIONAL and gdbtype.strip_typedefs().code == gdb.TYPE_CODE_PTR and _word(self.address) == 0:
                    self.text = self.case = "none"
                    return
                self.value = _at(self.address, gdbtype)
                if info.kind in (ENUM, UNION, OPTIONAL):
                    self.case, self.payload = _active_case(self.value)
            else:
                self._read(info)

    def _read(self, info):
        if info.kind in (STRUCT, TUPLE):
            self.children = _field_values(self.address, info)
            if info.kind == TUPLE:
                self.text = "(" + ", ".join(_describe(c) for _, c in self.children) + ")"
                self.children = []
            elif not self.children:
                self.text = "()" if info.size == 0 else "<%s: no description>" % info.name
        elif info.kind in (ENUM, UNION, OPTIONAL):
            self._read_enum(info)
        elif info.kind == CLASS:
            self._read_object()
        elif info.kind in (ARRAY, SLICE):
            self._read_list(info)
        elif info.kind == EXISTENTIAL:
            self._read_existential()
        elif info.kind == METATYPE:
            held = _type_info(_word(self.address))
            self.text = held.name if held is not None else "<invalid metadata>"
        elif info.kind == FUNCTION:
            self.text = _function_at(_word(self.address)) or "<null closure>"
        else:
            self.text = "()" if info.size == 0 else "<%s: no description>" % info.name

    def _read_enum(self, info):
        layout = info.enum_layout()
        if layout is None:
            self.text = "<%s: no description>" % info.name
            return
        fields = info.fields()
        index = info.case(self.address)
        if not 0 <= index < len(fields):
            self.text = "<invalid case %d>" % index
            return
        self.case = fields[index][0]
        held = _type_info(fields[index][3]) if fields[index][3] else None
        if held is not None and held.size > 0:
            self.payload = _value_at(self.address + layout[1], held)
        if info.kind == OPTIONAL:
            self.text = "none" if self.case != "Some" else _some_text(self.payload) if self.payload is not None else "()"
        elif self.payload is None:
            self.text = self.case
        elif len(_labels(fields[index][1])) > 1:
            labels = _labels(fields[index][1])
            address = self.address + layout[1]
            self.children = [(label, _value_at(address + field[2], _type_info(field[3])))
                             for label, field in zip(labels, held.fields()) if field[3]]
            self.children = [c for c in self.children if c[1] is not None]
            self.text = "%s(%s)" % (self.case, ", ".join("%s: %s" % (name, _describe(c)) for name, c in self.children))
            self.children = []
        else:
            described = _describe(self.payload)
            self.text = self.case + described if _is_tuple(self.payload) else "%s(%s)" % (self.case, described)

    def _read_object(self):
        address = _word(self.address)
        if address == 0:
            self.text = "<null>"
            return
        held = _object_info(address)
        if held is None:
            self.text = "<invalid object at 0x%x>" % address
            return
        reference = _reference_of_type(address)
        if reference is not None:
            self.value = reference
            return
        self.text = held.name
        self.children = _field_values(address, held)

    def _read_list(self, info):
        buffer = _word(self.address)
        element = info.argument(0)
        start, count = 0, None
        if info.kind == SLICE:
            start, count = _word(self.address + 8), _word(self.address + 16)
        header = _read(buffer, 40) if buffer else struct.pack("<5Q", 0, 0, 0, 0, 0)
        _, _, held, capacity, base = struct.unpack("<QQqqQ", header or struct.pack("<5q", 0, 0, -1, 0, 0))
        count = held if count is None else count
        if header is None or not 0 <= held <= capacity or start + count > held or element is None or not _readable(base, held * element.stride):
            self.text = "<invalid list at 0x%x>" % buffer
            return
        self.text = "count = %d" % count
        self.children = [("[%d]" % i, _value_at(base + (start + i) * element.stride, element)) for i in range(min(count, ENTRY_LIMIT))]

    def _read_existential(self):
        box, info = _word(self.address), _type_info(_word(self.address + 8))
        if box == 0:
            self.text = "<empty>"
        elif info is None or not _readable(box + max(16, info.alignment), info.size):
            self.text = "<invalid existential at 0x%x>" % box
        else:
            self.text = info.name
            self.children = [("[value]", _value_at(box + max(16, info.alignment), info))]


class DynamicPrinter(_Printer):
    """A value of unspecialized code's: as its own type's printer, or as its metadata says."""

    def _view(self):
        return DynamicView(self.value)

    def to_string(self):
        view = self._view()
        if view.value is not None:
            printer = lookup(view.value)
            if printer is not None:
                return printer.to_string()
            return view.value.format_string()
        return view.text or ""

    def children(self):
        view = self._view()
        if view.value is not None:
            printer = lookup(view.value)
            return printer.children() if printer is not None and hasattr(printer, "children") else iter(())
        return iter([c for c in view.children if c[1] is not None])


class OwnedPrinter(_Printer):
    """A struct with a 'deinit': its fields, after '[live] = false' once it was moved away or destroyed."""

    def children(self):
        for field in self.value.type.strip_typedefs().fields():
            if field.name != "$live":
                yield field.name, self.value[field]
            elif _unsigned(self.value[field]) == 0:
                yield "[live]", "false"


class TuplePrinter(_Printer):
    """A tuple: its elements in parentheses, '(1, "one")'."""

    def to_string(self):
        return _fields_text(self.value)


# ---------------------------------------------------------------------------
# Registration
# ---------------------------------------------------------------------------

# By the type's name: a pointer to one of these, an inout parameter, is
# left alone and shows as an address.
PRINTERS = [(re.compile(regex), printer) for regex, printer in [
    (r"^String$", StringPrinter),
    (r"\$some$", SomePrinter),
    (r"^SableString \*$", StringPrinter),
    (r"^Char$", CharPrinter),
    (r"^Type$", TypePrinter),
    (r"\$list$", ListPrinter),
    (DICTIONARY, DictionaryPrinter),
    (STRUCT_COLLECTIONS, CollectionPrinter),
    (r"\$slice$", SlicePrinter),
    (r"\$bounded$", BoundedPrinter),
    (r"\$mask$", MaskPrinter),
    (r"\$bfloat$", BfloatPrinter),
    (r"\$owned$", OwnedPrinter),
    (r"\$inline_(bounded[0-9]+|grow)$", InlineArrayPrinter),
    (r"\$inline_value$", InlineValuePrinter),
    (r"\$inline$", InlinePrinter),
    (r"\$union$", UnionPrinter),
    (r"\$optional$", OptionalPrinter),
    (r"\$niche$", NichePrinter),
    (r"\$ref$", ObjectPrinter),
    (r"\$closure$", ClosurePrinter),
    (r"\$existential$", ExistentialPrinter),
    (r"\$dynamic$", DynamicPrinter),
    (r"^SableWeakEntry \*$", WeakPrinter),
    (r"^\(.*\)$", TuplePrinter),
]]


def lookup(value):
    """The printer of a Sable value: by its type's own name, then by each typedef's, from the outermost in; None for any other value."""
    try:
        gdbtype = value.type.unqualified()
        names = [_name(gdbtype.strip_typedefs().unqualified())]
        while gdbtype.code == gdb.TYPE_CODE_TYPEDEF:
            names.append(gdbtype.name)
            gdbtype = gdbtype.target().unqualified()
    except gdb.error:
        return None
    for name in names:
        for regex, printer in PRINTERS:
            if name and regex.search(name):
                if printer is OptionalPrinter:
                    # One that holds what has elements shows them.
                    case, payload = _active_case(value)
                    held = lookup(payload) if case == "Some" and payload is not None else None
                    if hasattr(held, "display_hint"):
                        return held
                return printer(value)
    return None


def break_pattern(name):
    """The regular expression 'sable-break' has 'rbreak' set breakpoints by for a Sable function's name: each part with or without type arguments.

    gdb reads it as a POSIX basic one, whose groups are '\\(...\\)'; and it
    matches a function by its linkage name, an instance's: 'Demo.describe<Int>'.
    The arguments of the name's last part start with no sign:
    'Demo.V.<<<Int>' is '<<', not '<'.
    """
    parts = [re.sub(r"[*^]", r"\\\g<0>", part) for part in name.split(".")]
    return "^" + "\\(<.*>\\)\\?\\.".join(parts) + "\\(<[^<>=].*>\\)\\?$"


# A function's Sable name, with no type arguments: 'Demo.describe', 'Demo.Box.get', 'Demo.V.+'.
SABLE_FUNCTION = re.compile(r"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)*\.([A-Za-z_]\w*|[-+*/%<>=!&|^~]+)$")


class SableBreak(gdb.Command):
    """sable-break NAME: a breakpoint on a Sable function, in every instance of it ('Demo.describe<Int>', 'Demo.describe<T>'); anything else, as 'break' reads it."""

    def __init__(self):
        super(SableBreak, self).__init__("sable-break", gdb.COMMAND_BREAKPOINTS, gdb.COMPLETE_SYMBOL)

    def invoke(self, argument, from_tty):
        text = argument.strip()
        if SABLE_FUNCTION.match(text):
            gdb.execute("rbreak %s" % break_pattern(text), from_tty)
        else:
            gdb.execute("break %s" % argument, from_tty)


class SableThrown(gdb.Function):
    """$_sable_thrown(): what is thrown, where a breakpoint on sable_will_throw stopped (#1186): each 'throw' of a program with debug information calls it first."""

    # The registers of its two arguments, where the error is and its type's metadata.
    REGISTERS = {"x86-64": ("rdi", "rsi"), "aarch64": ("x0", "x1")}

    def __init__(self):
        super(SableThrown, self).__init__("_sable_thrown")

    def invoke(self):
        frame = gdb.newest_frame()
        architecture = frame.architecture().name()
        registers = next((r for name, r in self.REGISTERS.items() if name in architecture), None)
        if registers is None or frame.name() != "sable_will_throw":
            raise gdb.GdbError("The program is not stopped in sable_will_throw.")
        address, metadata = [int(frame.read_register(r)) & 0xFFFFFFFFFFFFFFFF for r in registers]
        info = _type_info(metadata)
        value = _value_at(address, info) if info is not None and _readable(address, info.size) else None
        if value is None:
            raise gdb.GdbError("What is thrown is not known here.")
        if info.kind == EXISTENTIAL and value.type.strip_typedefs().name.endswith("$existential"):
            # 'any Error': what it holds.
            value = _existential_value(value)[1] or value
        return value


# What the DWARF names the directory the library's files are written out in,
# on every machine (#1188).
LIBRARY_ROOT = "/sable-library"


def map_library():
    """Has gdb look for the library's files where 'sable' writes them out."""
    home = os.environ.get("SABLE_HOME") or os.path.join(os.path.expanduser("~"), ".sable")
    if LIBRARY_ROOT not in gdb.execute("show substitute-path", to_string=True):
        gdb.execute('set substitute-path %s "%s"' % (LIBRARY_ROOT, os.path.join(home, "sources").replace("\\", "\\\\").replace('"', '\\"')), to_string=True)


def register(objfile=None):
    """Adds the printers: to the program's objfile, when gdb loads this from it, else to gdb's own list."""
    holder = objfile if objfile is not None else gdb
    if lookup not in holder.pretty_printers and not any(getattr(p, "__name__", "") == "lookup" and getattr(p, "__module__", "") == __name__ for p in holder.pretty_printers):
        holder.pretty_printers.append(lookup)
    if not getattr(gdb, "_sable_break", False):
        SableBreak()
        SableThrown()
        map_library()
        gdb._sable_break = True


register(gdb.current_objfile())
