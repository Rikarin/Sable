"""lldb formatters for Sable programs (docs/04 Phase 5).

Load it into lldb with

    (lldb) command script import tools/lldb/sable_lldb.py

or have every lldb load it: `sable debug --lldbinit >> ~/.lldbinit` (the one
way on Linux, where lldb loads no program's Python by itself). `sable debug
<file.sb>` loads it for you, and on macOS `sable build -g` copies it into the
program's .dSYM, where lldb finds it once `settings set
target.load-script-from-symbol-file true` is set. gdb has its own port,
tools/gdb/sable_gdb.py, which a Linux program carries.

From a PDB (Windows), where CodeView keeps no typedef of a variable's type,
it names a value's type as Sable writes it by the type less its suffix
below ('Int[]$list' is 'Int[]'), and a function without the 'sable.' of the
public symbol lldb names it by; a scalar, which a PDB names by C's type,
by Sable's (SCALAR_NAMES: Int and I64 are one type there, as are UInt and
U64).

What the compiler's DWARF says, and what this file builds on (see
compiler/src/CodeGen/LlvmEmitterDebug.sb): every Sable type that needs help to
read well is a typedef named as Sable names it, over a type whose name ends
in a suffix saying what kind of thing it is:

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
    M.Holder<T>     -> M.Holder<T>$generic    a struct of unspecialized code's: its fields
    T, T?, (T, Int) -> SableValue$dynamic     in unspecialized code: $address (where it is), $metadata (its type's)
    @inline_layout  -> S$inline               $block -> header, length, capacity, fields (the fixed-size ones, packed)
                                              then $varying: the variable-size ones, each where the last ends
    T[k]            -> T[k]                   a C array of k, where the value is (lldb's own)
    T[..k]          -> T[..k]$bounded         count, elements (a C array of k, the first count of them elements)
    S with a deinit -> S$owned                $live (false once moved away or destroyed), then the fields
    BF16            -> BF16$bfloat            $bits (an F32's upper half)
    SIMDMask<n>     -> SIMDMask<n>$mask       $bits (a bit for each lane, the first the lowest)

It also replaces two commands: 'b Demo.describe' stops in every instance of
a generic function ('Demo.describe<Int>', 'Demo.describe<T>'), and 'p' reads
an expression in Sable's syntax (variables, fields, subscripts, arithmetic),
handing what it cannot read to lldb's own. A breakpoint's condition that lldb
cannot read as C is read as Sable. For an editor's debugger, 'sable-eval' says
an expression's value and 'sable-async --json' the callers of an async
function, as JSON; at a breakpoint on 'sable_will_throw', where each 'throw'
of a build with debug information stops, 'error' is what is thrown; and the
standard library's files are found where 'sable' writes them out.

The formatters match those names by regular expression, so they work with
any lldb that runs Python (no recognizer functions needed), and they read
the runtime's layouts (runtime/*.c) directly.

A value whose type only its metadata knows (#297) — one unspecialized code
holds, what an existential holds — is shown as the type the program has
under the metadata's name, one of 'sable.debug.types'' members; one of a
type made at run time, which no DWARF describes, from the metadata's own
field descriptors.

Nothing read from the program is trusted: where a breakpoint stops before a
variable is written, or a program has overwritten its memory, what is there
may be anything. Every record is checked before it is used, every count and
name is bounded, and what does not hold up is shown as a marker in angle
brackets: '<invalid list at 0x10>'.
"""

import json
import math
import os
import re
import struct
import sys

import lldb

CATEGORY = "sable"

# How much of a string is shown, at most, in bytes.
STRING_LIMIT = 1024

# What a sane record has, at most: a type's name in bytes, its fields or
# cases, its type arguments, and the bytes a value of it takes.
NAME_LIMIT = 2048
FIELD_LIMIT = 1024
SIZE_LIMIT = 1 << 32

# How many entries of a dictionary with weak keys are looked at, and how deep a summary goes.
ENTRY_LIMIT = 4096
ARGUMENT_LIMIT = 256
DEPTH_LIMIT = 12

# How many values one summary describes, at most: a tree's, with the values
# in those, are more at each level.
VALUE_LIMIT = 256

# What a dictionary's type is called: '[Key: Value]' is Sable.Core's
# Dictionary, a struct of its entries (in the order the keys
# were added, a hole where one was removed) and its table: the index's 2^n
# slots, then the entries' hashes, a hole's not negative.
DICTIONARY = "^Sable\\.Core\\.Dictionary<.*>$"

# What the types of Sable.Collections are called: each is a struct.
COLLECTIONS = "Sable.Collections."
STRUCT_COLLECTIONS = "^Sable\\.Collections\\.(BitSet|(Set|Deque|SmallVec|PriorityQueue|OrderedSet|OrderedDictionary|SortedSet|SortedDictionary|FrozenSet|FrozenDictionary|WeakKeyDictionary)<.*>)$"
# What an optional of what has elements is called, under its count shown with
# them as that is: 'Int[]?', '[String: Int]?', 'Set<Int>?'.
OPTIONAL_COLLECTION = "(\\[\\]|\\[:\\]|\\[\\.\\.[0-9]+\\]|^Sable\\.(Core\\.Dictionary|Collections\\.(Set|Deque|SmallVec|PriorityQueue|OrderedSet|OrderedDictionary|SortedSet|SortedDictionary|FrozenSet|FrozenDictionary|WeakKeyDictionary))<.*>)\\?\\$optional$"



# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------

def _canonical_name(valobj):
    return valobj.GetType().GetCanonicalType().GetName() or ""


def _raw(valobj):
    """The value as DWARF describes it, past any synthetic children."""
    raw = valobj.GetNonSyntheticValue()
    return raw if raw.IsValid() else valobj


def _provided(valobj):
    """A member of a value that _raw gave, with its own children and type's name: lldb reads each member of a raw value raw too."""
    valobj.SetPreferSyntheticValue(True)
    return valobj


def _read(process, address, size):
    """Some of the program's memory; None where it cannot be read."""
    if address < 4096 or size < 0 or address + size > 1 << 56:
        return None
    if size == 0:
        return b""
    error = lldb.SBError()
    data = process.ReadMemory(address, size, error)
    return data if error.Success() and data is not None and len(data) == size else None


def _readable(process, address, size):
    """Whether a value's first and last bytes are the program's to read."""
    if size == 0:
        return True
    return _read(process, address, 1) is not None and (size == 1 or _read(process, address + size - 1, 1) is not None)


def _word(process, address):
    """A pointer-sized word; 0 where it cannot be read."""
    data = _read(process, address, 8)
    return struct.unpack("<Q", data)[0] if data is not None else 0


def _read_cstring(process, address, limit=NAME_LIMIT):
    """A name: text, all of it printable, that ends within the limit."""
    text = b""
    while len(text) < limit:
        # Up to the next such boundary, so that no page past the text's is read.
        chunk = _read(process, address + len(text), 256 - (address + len(text)) % 256)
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


_name_cache = {}

# The counts of a string literal, two and immortal, whose metadata is null
# (LlvmEmitter.stringConstantName).
LITERAL = 1 << 32 | 2


def _metadata_name(process, object_address):
    """The type name in an object's metadata: what it dynamically is; None when it is no object."""
    metadata = _word(process, object_address)
    if metadata == 0:
        return "String" if _word(process, object_address + 8) == LITERAL else None
    key = (process.GetUniqueID(), metadata)
    if key not in _name_cache:
        name = _read_cstring(process, _placed(process, metadata + 8))
        if name is None:
            return None
        _name_cache[key] = name
    return _name_cache[key]


def _strong_count(process, object_address):
    error = lldb.SBError()
    strong = process.ReadUnsignedFromMemory(object_address + 8, 4, error)
    flags = process.ReadUnsignedFromMemory(object_address + 12, 4, error)
    if not error.Success():
        return None
    return "immortal" if flags & 1 else strong


_type_cache = {}

# As many as there are. Of a macOS program's debug map lldb asks the object
# files one after another, and with any other number stops at the first that
# has a match, however few that gives (#6464).
ALL_MATCHES = 0xFFFFFFFF


def _types(target):
    """The types the program has, by the names their metadata carries.

    The compiler keeps them as the members of a global, sable.debug.types —
    one in each unit, and in each part of a unit compiled in parts — so that
    they are found without a search by name, which in some lldbs asks every
    language's type system, Swift's included, at some cost.
    """
    count = target.GetNumModules()
    key = (target.GetProcess().GetUniqueID(), target.GetExecutable().fullpath)
    known = _type_cache.get(key)
    if known is not None and known[0] == count:
        return known[1]
    types = {}
    for holder in _holders(target):
        sbtype = holder.GetType()
        for j in range(sbtype.GetNumberOfFields()):
            field = sbtype.GetFieldAtIndex(j)
            if field.GetName() not in types:
                types[field.GetName()] = field.GetType().GetPointeeType()
    _type_cache[key] = (count, types)
    return types


def _holders(target):
    """The program's globals sable.debug.types."""
    # Looked for in the program and the Sable libraries it has loaded alone:
    # asked of the whole target, lldb also searches the system's Swift
    # libraries, and tries to load Swift for them.
    executable = target.FindModule(target.GetExecutable())
    modules = [executable] + [m for m in (target.GetModuleAtIndex(i) for i in range(target.GetNumModules())) if m != executable and _is_sable(m)]
    for module in modules:
        if not module.IsValid():
            continue
        holders = module.FindGlobalVariables(target, "sable.debug.types", ALL_MATCHES)
        for i in range(holders.GetSize()):
            yield holders.GetValueAtIndex(i)


_global_cache = {}


def _globals(target):
    """The program's globals, by their whole names, 'Main.Config.shared': where the pointer to each is, and its type.

    The compiler keeps them with the types, in a program that is not
    optimized, each a pointer to the global that is one in the program too.
    """
    count = target.GetNumModules()
    key = (target.GetProcess().GetUniqueID(), target.GetExecutable().fullpath)
    known = _global_cache.get(key)
    if known is not None and known[0] == count:
        return known[1]
    named = {}
    for holder in _holders(target):
        start, sbtype = holder.GetLoadAddress(), holder.GetType()
        if start == lldb.LLDB_INVALID_ADDRESS:
            return {}
        for i in range(sbtype.GetNumberOfFields()):
            field = sbtype.GetFieldAtIndex(i)
            if (field.GetName() or "").startswith(GLOBAL_PREFIX):
                named.setdefault(field.GetName()[len(GLOBAL_PREFIX):], (start + field.GetOffsetInBytes(), field.GetType().GetPointeeType()))
    _global_cache[key] = (count, named)
    return named


# What a global's member of sable.debug.types is named, before its name.
GLOBAL_PREFIX = "$global."


def _is_sable(module):
    """Whether a loaded library is a Sable one, by the start its symbol table has."""
    path = module.GetFileSpec().fullpath or ""
    if path.startswith(("/usr/lib/", "/System/", "/lib/", "/lib64/")):
        return False
    return module.FindSymbol("sable.library.start").IsValid()


def _find_type(target, name):
    """A type by the name its metadata carries; None when the program has none."""
    return _types(target).get(name) if name else None


def _function_names(target):
    """From a PDB: a function's name as Sable writes it, 'Gen.show<Int>', by its symbol, 'sable.Gen.show$of$~M', for each whose symbol is not 'sable.' and its name.

    The compiler keeps them with the types, as members named by the symbol:
    lldb names a function by its symbol there, which says type arguments
    and shortens names its own way ('sable.~b.Stack.push$of$~M'), and the
    PDB's record of it has a generic's name alone.
    """
    types = _types(target)
    known = _function_names_cache.get(id(types))
    if known is None:
        known = {name: sbtype.GetName() for name, sbtype in types.items() if name.startswith("sable.")}
        _function_names_cache.clear()
        _function_names_cache[id(types)] = known
    return known


_function_names_cache = {}


# ---------------------------------------------------------------------------
# Type metadata (runtime/objects.c)
# ---------------------------------------------------------------------------

CLASS, STRUCT, ENUM, UNION, OPTIONAL, TUPLE, FUNCTION, ARRAY, SLICE, EXISTENTIAL, METATYPE = range(1, 12)

FIELD_TYPES, NULLABLE, BOOL_NICHE, CHAR_NICHE = 16, 32, 64, 128

# An enum whose tag has values to spare: an enum of it and empty cases takes
# them (#851), from the first, which the flags hold from bit 32 on; the tag a
# byte, or four with WIDE_TAG.
SPARE_TAG, WIDE_TAG, SPARE_SHIFT = 512, 1024, 32


# Whether the program being read keeps its records' pointers as addresses
# (Windows: COFF relocates a distance only within a section) rather than as
# distances (macOS and Linux): set from the target each time a record is read.
_absolute_refs = False


ELSEWHERE = 1 << 62


def _placed(process, address):
    """A pointer of an object's metadata, read: an address, but a distance in a program on Sable's shared libraries (SABLE_AT, runtime/objects.c)."""
    target = process.GetTarget()
    linked = any((module.GetFileSpec().GetFilename() or "").startswith("libsable-std-") for module in (target.GetModuleAtIndex(i) for i in range(target.GetNumModules())))
    return _ref(process, address, _word(process, address)) if linked else _word(process, address)


def _ref(process, field_address, bits):
    """A record's pointer to data (SableRef, runtime/objects.c), read: the distance from its field, as macOS and Linux keep it, or to a word that has the address of another image's record, or the address, as Windows does; 0 for none."""
    if not bits:
        return 0
    if ELSEWHERE >> 1 < bits < ELSEWHERE << 1:
        return _word(process, field_address + bits - ELSEWHERE)
    return bits if _absolute_refs else (field_address + bits) & 0xFFFFFFFFFFFFFFFF


class TypeInfo(object):
    """A SableTypeMetadata, read and checked."""

    def __init__(self, process, address, record, name):
        (self.kind, self.field_count, fields, _, _, _, self.size, self.alignment,
         self.stride, self.flags, _, self.argument_count, arguments, obj) = record
        self.process = process
        self._fields = _ref(process, address + 16, fields)
        self._arguments = _ref(self.process, address + 96, arguments)
        self.object = _ref(self.process, address + 104, obj)
        self.address = address
        self.name = name
        self._field_list = None
        self._argument_list = None
        self._layout = None

    def fields(self):
        """Its fields or cases: each a name, its type's name, its offset and its type's metadata, 0 for none."""
        if self._field_list is None:
            data = _read(self.process, self._fields, 40 * self.field_count) if self.field_count else b""
            fields = []
            for i in range(self.field_count if data is not None else 0):
                name, type_name, offset, _, sbtype = struct.unpack_from("<QQqqQ", data, 40 * i)
                at = self._fields + 40 * i
                name, type_name, sbtype = _ref(self.process, at, name), _ref(self.process, at + 8, type_name), _ref(self.process, at + 32, sbtype)
                fields.append((_read_cstring(self.process, name) or str(i), _read_cstring(self.process, type_name) or "", offset, sbtype))
            self._field_list = fields if all(0 <= f[2] < SIZE_LIMIT for f in fields) else []
        return self._field_list

    def arguments(self):
        if self._argument_list is None:
            data = _read(self.process, self._arguments, 8 * self.argument_count) if self.argument_count else b""
            self._argument_list = [_ref(self.process, self._arguments + 8 * i, bits) for i, bits in enumerate(struct.unpack("<%dQ" % self.argument_count, data))] if data is not None else []
        return self._argument_list

    def argument(self, index):
        arguments = self.arguments()
        return _type_info(self.process, arguments[index]) if index < len(arguments) else None

    def enum_layout(self):
        """How an enum's case is told — ("tag", bytes), ("null", case), ("niche", case, first value, bytes) — and where its payload is.

        As the runtime lays one out (lay_out_enum); None for one whose cases
        the metadata does not describe.
        """
        if self._layout is None:
            self._layout = self._lay_out_enum() or ()
        return self._layout or None

    def _lay_out_enum(self):
        fields = self.fields()
        if not fields:
            return None
        parts = [_type_info(self.process, f[3]) if f[3] else None for f in fields]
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
            return rest[0] if _word(self.process, address) != 0 else 1 - rest[0]
        size = rest[0] if kind == "tag" else rest[2]
        data = _read(self.process, address, size)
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


def _type_info(process, address):
    """What a type's metadata says; None where there is no such record.

    Metadata never changes and is never freed, so what was read once is kept.
    """
    global _absolute_refs
    _absolute_refs = "windows" in (process.GetTarget().GetTriple() or "")
    key = (process.GetUniqueID(), address)
    known = _info_cache.get(key)
    if known is not None:
        return known
    data = _read(process, address, 112)
    if data is None or address % 8 != 0:
        return None
    record = struct.unpack("<qqQqQQqqqqQqQQ", data)
    kind, field_count, _, _, _, name, size, alignment, stride, _, _, argument_count, _, _ = record
    if not (1 <= kind <= 15 and 0 <= field_count <= FIELD_LIMIT and 0 <= argument_count <= FIELD_LIMIT
            and 0 <= size <= SIZE_LIMIT and 0 <= stride <= SIZE_LIMIT and 0 <= alignment <= 65536 and alignment & (alignment - 1) == 0):
        return None
    text = _read_cstring(process, _ref(process, address + 40, name))
    if text is None:
        return None
    info = TypeInfo(process, address, record, text)
    _info_cache[key] = info
    return info


def _object_info(process, object_address):
    """The type metadata of an object's class; None for no object, and for the runtime's own objects."""
    metadata = _word(process, object_address)
    info = _type_info(process, _placed(process, metadata + 64)) if metadata else None
    return info if info is not None and info.kind == CLASS else None


def _value_at(valobj, name, address, info):
    """A value of a type only its metadata is had of: as the program's own type by its name, or as a $dynamic."""
    target = valobj.GetTarget()
    sbtype = _find_type(target, info.name)
    if sbtype is not None and sbtype.GetByteSize() == info.size:
        return valobj.CreateValueFromAddress(name, address, sbtype)
    dynamic = _find_type(target, "$dynamic")
    if dynamic is None:
        return None
    data = lldb.SBData.CreateDataFromUInt64Array(target.GetByteOrder(), target.GetAddressByteSize(), [address, info.address])
    return valobj.CreateValueFromData(name, data, dynamic)


def _field_values(valobj, address, info):
    """The fields of a struct, a tuple or an object, where its metadata says; those whose type is known."""
    values = []
    for name, type_name, offset, metadata in info.fields():
        held = _type_info(valobj.GetProcess(), metadata) if metadata else None
        if held is not None:
            values.append(_value_at(valobj, name, address + offset, held))
        else:
            sbtype = _find_type(valobj.GetTarget(), type_name)
            if sbtype is not None:
                values.append(valobj.CreateValueFromAddress(name, address + offset, sbtype))
    return [v for v in values if v is not None]


# ---------------------------------------------------------------------------
# Type parameters
# ---------------------------------------------------------------------------

_parameter_cache = {}


def _type_arguments(frame):
    """What each type parameter of an unspecialized frame is, by name: {"T": "Int"}; empty for any other frame."""
    if frame is None or not frame.IsValid():
        return {}
    function = frame.GetFunction()
    if not function.IsValid():
        return {}
    process = frame.GetThread().GetProcess()
    key = (process.GetUniqueID(), function.GetStartAddress().GetLoadAddress(process.GetTarget()))
    names = _parameter_cache.get(key)
    if names is None:
        variables = function.GetBlock().GetVariables(process.GetTarget(), True, True, False)
        names = sorted({v.GetName() for v in variables if (v.GetName() or "").startswith("$metadata.")})
        _parameter_cache[key] = names
    arguments = {}
    for name in names:
        info = _type_info(process, frame.FindVariable(name).GetValueAsUnsigned(0))
        if info is not None:
            arguments[name[len("$metadata."):]] = info.name
    return arguments


def _substitute(text, arguments):
    """A name with each type parameter in it the type it is: 'T[]' is 'Int[]'."""
    if not arguments:
        return text
    names = "|".join(re.escape(n) for n in sorted(arguments, key=len, reverse=True))
    return re.sub(r"(?<![\w.$])(?:%s)(?![\w.])" % names, lambda m: arguments[m.group(0)], text)


# What a type's name ends in that says what kind of thing it is: a PDB names
# a value's type by it, where DWARF has the typedef over it, the Sable name.
KIND_SUFFIX = re.compile(r"\$(list|slice|bounded|ref|union|optional|niche|some|closure|existential|inline|generic|mask|bfloat|owned)$")


def _sable_name(name):
    """A type's name as Sable writes it: 'Int[]' for 'Int[]$list'."""
    return KIND_SUFFIX.sub("", name)


def _type_name(valobj):
    """A value's type's name, as Sable writes it, with the frame's type parameters the types they are."""
    name = _sable_name(_raw(valobj).GetTypeName() or "")
    return _substitute(name, _type_arguments(valobj.GetFrame()))


def _shown_type_name(valobj):
    """A value's type's name as Sable writes it: from a PDB, which keeps no typedef of a variable's type, 'Int[]', not 'Int[]$list'."""
    return _sable_name(_raw(valobj).GetTypeName() or "")


_frame_format = None


def frame_name(frame, internal_dict):
    """A frame's function and its arguments, as '${function.name-with-args}' gives them, with an unspecialized one's type arguments.

    From a PDB, lldb names a function by its public symbol, 'sable.Steps.triple':
    it is shown without the 'sable.', as the PDB's own record of it has it.
    """
    global _frame_format
    symbol = frame.GetFunctionName() or ""
    written = _function_names(frame.GetThread().GetProcess().GetTarget()).get(symbol) if symbol.startswith("sable.") else None
    name = written or _unprefixed(symbol)
    # A thunk the compiler made is its own name.
    arguments = _type_arguments(frame) if not name.startswith("$") and ("<" in name or "$generic" in name) else {}
    if not arguments:
        if _frame_format is None:
            _frame_format = lldb.SBFormat("${function.name-with-args}", lldb.SBError())
        stream = lldb.SBStream()
        described = frame.GetDescriptionWithFormat(_frame_format, stream).Success()
        text = stream.GetData() or "" if described else frame.GetDisplayFunctionName() or ""
        return written + text[len(symbol):] if written and text.startswith(symbol) else _unprefixed(text)
    shown = _substitute(name, arguments)
    if shown == name:
        # A function with no type arguments in its name: an initializer's body, a closure.
        shown = "%s<%s>" % (name.replace("$generic", ""), ", ".join(arguments[n] for n in arguments))
    given = ["%s=%s" % (a.GetName(), _describe(a)[:ARGUMENT_LIMIT]) for a in frame.GetVariables(True, False, False, True)]
    return "%s(%s)" % (shown, ", ".join(given)) if given else shown


def return_value(thread, internal_dict):
    """The line 'finish' shows a function's result on, as a variable is shown; none when it has none."""
    value = thread.GetStopReturnValue()
    if not value or not value.IsValid():
        return ""
    stream = lldb.SBStream()
    value.GetDescription(stream)
    return "\nReturn value: " + (stream.GetData() or "").rstrip("\n")


def _unprefixed(name):
    """A function's name without the 'sable.' its symbol has, which lldb names it by from a PDB."""
    return name[len("sable."):] if name.startswith("sable.") else name


def _or_unit(valobj, held):
    """A value, or '()' for one of no bytes, which lldb has no values of: of the type of that name the compiler keeps, with the byte it says it takes."""
    if held is not None and held.IsValid() and held.GetByteSize() > 0:
        return held
    sbtype = _find_type(valobj.GetTarget(), "$unit")
    if sbtype is None:
        return held if held is not None else lldb.SBValue()
    data = lldb.SBData()
    data.SetData(lldb.SBError(), b"\0", valobj.GetTarget().GetByteOrder(), valobj.GetTarget().GetAddressByteSize())
    return valobj.CreateValueFromData("value", data, sbtype)


def _pointer_value(valobj, name, address, sbtype):
    """A value of a pointer-sized type — a pointer, a class reference — holding the address given."""
    target = valobj.GetTarget()
    data = lldb.SBData.CreateDataFromUInt64Array(target.GetByteOrder(), target.GetAddressByteSize(), [address])
    return valobj.CreateValueFromData(name, data, sbtype)


def _object_address(reference):
    """The address of the object a class reference (a C$ref) refers to; 0 for none."""
    return _raw(reference).GetChildMemberWithName("$object").GetValueAsUnsigned(0)


def _object_body(reference):
    """The object a class reference refers to: header and fields."""
    return _raw(reference).GetChildMemberWithName("$object").Dereference()


def _reference_of_type(valobj, name, address):
    """A reference to the object at the address, typed as the class its metadata names; None if not found."""
    dynamic = _metadata_name(valobj.GetProcess(), address)
    sbtype = _find_type(valobj.GetTarget(), dynamic) if dynamic else None
    return _pointer_value(valobj, name, address, sbtype) if sbtype is not None else None


_depth = 0
_described = 0


def _describe(value):
    """A short text for any value: its summary, its scalar, or its children's."""
    global _depth, _described
    if not value or not value.IsValid():
        return "?"
    if _depth == 0:
        _described = 0
    _described += 1
    if _depth >= DEPTH_LIMIT or _described > VALUE_LIMIT:
        return "..."
    _depth += 1
    try:
        return _description(value)
    finally:
        _depth -= 1


def _description(value):
    summary = value.GetSummary()
    if summary:
        return summary
    scalar = value.GetValue()
    if scalar is not None and value.GetNumChildren() == 0:
        return scalar
    count = value.GetNumChildren()
    if count == 0:
        return scalar if scalar is not None else "()"
    parts = []
    for i in range(min(count, 8)):
        child = value.GetChildAtIndex(i)
        name = child.GetName() or ""
        text = _describe(child)
        parts.append(text if name.isdigit() or name.startswith("[") else "%s: %s" % (name, text))
    if count > 8:
        parts.append("...")
    return "(" + ", ".join(parts) + ")"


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


# ---------------------------------------------------------------------------
# String
# ---------------------------------------------------------------------------

def string_text(valobj):
    """The text of a String value, as much of it as is shown, and whether that is all; or None if it cannot be read."""
    address = _raw(valobj).GetValueAsUnsigned(0)
    if address == 0:
        return None
    process = valobj.GetProcess()
    if _metadata_name(process, address) != "String":
        return None
    length = _word(process, address + 16)
    # A byte more, which says whether the limit is in the middle of a character.
    data = _read(process, address + 32, min(length, STRING_LIMIT + 1)) if length <= 1 << 32 else None
    if data is None:
        return None
    end = len(data)
    if length > STRING_LIMIT:
        end = next((at for at in range(STRING_LIMIT, STRING_LIMIT - 4, -1) if data[at] & 0xC0 != 0x80), STRING_LIMIT)
    return data[:end].decode("utf-8", "replace"), end == length


def string_summary(valobj, internal_dict):
    found = string_text(valobj)
    if found is None:
        address = _raw(valobj).GetValueAsUnsigned(0)
        return "<null>" if address == 0 else "<invalid string at 0x%x>" % address
    text, whole = found
    # The dots after the quotes are no text of the string's.
    return _quote(text) + ("" if whole else "...")


# From a PDB a scalar's type is C's: CodeView keeps no typedef of a
# variable's type, so an Int is a 'long long' there (DWARF has the typedef
# 'Int' over it). The C names are named back. Two Sable types are one C
# type, and so one to lldb on Windows: Int and I64 are both 'long long',
# shown as Int; UInt and U64 'unsigned long long', shown as UInt. A Char is
# C's char32_t, shown as Sable writes it ('x'). lldb's own
# expressions still see C's types, and compute with them as C does.
SCALAR_NAMES = {
    "long long": "Int",
    "unsigned long long": "UInt",
    "signed char": "I8",
    "unsigned char": "U8",
    "short": "I16",
    "unsigned short": "U16",
    "int": "I32",
    "unsigned int": "U32",
    "__int128": "I128",
    "unsigned __int128": "U128",
    "bool": "Bool",
    "double": "F64",
    "float": "F32",
    "__fp16": "F16",
    "char32_t": "Char",
}

SCALARS = "^(%s)$" % "|".join(SCALAR_NAMES)


class ScalarProvider(object):
    """A scalar from a PDB: its value as lldb has it, its type named as Sable names it ('Int', not 'long long')."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj

    def update(self):
        return False

    def num_children(self, max_children=None):
        return 0

    def has_children(self):
        return False

    def get_child_index(self, name):
        return -1

    def get_child_at_index(self, index):
        return None

    def get_type_name(self):
        name = self.valobj.GetTypeName() or ""
        return SCALAR_NAMES.get(name, name)


def _bfloat(value):
    """A BF16's number: its bits are an F32's upper half."""
    bits = _raw(value).GetChildMemberWithName("$bits").GetValueAsUnsigned(0)
    return struct.unpack("<f", struct.pack("<I", bits << 16))[0]


def bfloat_summary(valobj, internal_dict):
    return "%g" % _bfloat(valobj)


class BfloatProvider(object):
    """A BF16: its number is its summary, and it has no children."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj

    def update(self):
        return False

    def num_children(self, max_children=None):
        return 0

    def has_children(self):
        return False

    def get_child_index(self, name):
        return -1

    def get_child_at_index(self, index):
        return None

    def get_type_name(self):
        return _type_name(self.valobj)


class StringProvider(object):
    """A String: no children, its summary being its text; named String from a PDB too, which names its type 'SableString *' (CodeView keeps no typedef of a variable's type)."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj

    def update(self):
        return False

    def num_children(self, max_children=None):
        return 0

    def has_children(self):
        return False

    def get_child_index(self, name):
        return -1

    def get_child_at_index(self, index):
        return None

    def get_type_name(self):
        name = self.valobj.GetTypeName() or ""
        return "String" if name in ("SableString *", "SableString") else name


# ---------------------------------------------------------------------------
# Lists: T[], and the arrays and dictionaries built on it
# ---------------------------------------------------------------------------

class Elements(object):
    """An array buffer's elements: how many, where, and what each is; a marker, where there is no buffer to read."""

    def __init__(self, valobj, pointer):
        self.valobj = valobj
        self.count = 0
        self.marker = None
        self.base = self.stride = 0
        self.sbtype = self.info = None
        address = pointer.GetValueAsUnsigned(0)
        if address == 0:
            return
        process = valobj.GetProcess()
        header = _read(process, address, 40)
        name = _metadata_name(process, address)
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
        element = pointer.Dereference().GetChildMemberWithName("elements").GetType().GetPointeeType()
        if element.GetBasicType() != lldb.eBasicTypeVoid:
            self.sbtype = element
        else:
            made = _type_info(process, metadata + 80)
            if made is not None and made.kind == ARRAY and made.name == name and made.arguments() == [_word(process, metadata + 72)]:
                self.info = made.argument(0)
            if self.info is None:
                known = _find_type(valobj.GetTarget(), name)
                self.sbtype = _list_element(known) if known is not None else None
        self.stride = self.sbtype.GetByteSize() if self.sbtype is not None else self.info.stride if self.info is not None else 0
        if count * self.stride > 1 << 48 or not _readable(process, self.base, count * self.stride):
            self.marker = "<invalid list at 0x%x: count = %d>" % (address, count)
            return
        self.count = count

    def child(self, name, index):
        at = self.base + index * self.stride
        if self.sbtype is not None:
            return self.valobj.CreateValueFromAddress(name, at, self.sbtype)
        return _value_at(self.valobj, name, at, self.info) if self.info is not None else None


def _list_element(sbtype):
    """A list type's elements' type."""
    fields = sbtype.GetCanonicalType().get_fields_array()
    body = fields[0].GetType().GetPointeeType().get_fields_array() if len(fields) == 1 and fields[0].GetName() == "$buffer" else []
    elements = [f for f in body if f.GetName() == "elements"]
    return elements[0].GetType().GetPointeeType() if elements else None


def _list_elements(valobj):
    """A list's, given the list."""
    return Elements(valobj, _raw(valobj).GetChildMemberWithName("$buffer"))


def _slice_run(valobj):
    """A slice's: its buffer's, where its run starts and how long it is; and a marker when it is no run of it."""
    raw = _raw(valobj)
    count = raw.GetChildMemberWithName("count").GetValueAsSigned(0)
    start = raw.GetChildMemberWithName("start").GetValueAsSigned(0)
    elements = Elements(valobj, _raw(raw.GetChildMemberWithName("$array")).GetChildMemberWithName("$buffer"))
    marker = elements.marker
    if marker is None and count != 0 and not (count > 0 and start >= 0 and start + count <= elements.count):
        marker = "<invalid slice: start = %d, count = %d>" % (start, count)
    return elements, start, 0 if marker else count, marker


class ListProvider(object):
    """A list's elements as children: [0], [1], ..."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.elements = None
        self.start = self.count = 0

    def update(self):
        self.elements = _list_elements(self.valobj)
        self.count = self.elements.count
        return False

    def num_children(self, max_children=None):
        return self.count

    def has_children(self):
        return True

    def get_child_index(self, name):
        try:
            return int(name.lstrip("[").rstrip("]"))
        except ValueError:
            return -1

    def get_child_at_index(self, index):
        if index < 0 or index >= self.count:
            return None
        return self.elements.child("[%d]" % index, self.start + index)

    def get_type_name(self):
        return _type_name(self.valobj)


class SliceProvider(ListProvider):
    """A slice's elements as children, [0] to [count - 1]: its run of the buffer it views."""

    def update(self):
        self.elements, self.start, self.count, _ = _slice_run(self.valobj)
        return False


def slice_summary(valobj, internal_dict):
    _, _, count, marker = _slice_run(valobj)
    return marker or "count = %d" % count


class BoundedProvider(object):
    """A bounded inline array's elements as children, [0] to [count - 1], where it is."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.elements = None
        self.count = 0

    def update(self):
        raw = _raw(self.valobj)
        self.elements = raw.GetChildMemberWithName("elements")
        room = self.elements.GetNumChildren() if self.elements.IsValid() else 0
        count = raw.GetChildMemberWithName("count").GetValueAsSigned(0)
        # Storage not written yet may say anything: no more than the room.
        self.count = count if 0 <= count <= room else 0
        return False

    def num_children(self, max_children=None):
        return self.count

    def has_children(self):
        return True

    def get_child_index(self, name):
        try:
            return int(name.lstrip("[").rstrip("]"))
        except ValueError:
            return -1

    def get_child_at_index(self, index):
        if index < 0 or index >= self.count:
            return None
        element = self.elements.GetChildAtIndex(index)
        return self.valobj.CreateValueFromData("[%d]" % index, element.GetData(), element.GetType())

    def get_type_name(self):
        return _type_name(self.valobj)


def bounded_summary(valobj, internal_dict):
    raw = _raw(valobj)
    count = raw.GetChildMemberWithName("count").GetValueAsSigned(0)
    room = raw.GetChildMemberWithName("elements").GetNumChildren()
    return "count = %d" % count if 0 <= count <= room else "<invalid count: %d>" % count


def list_summary(valobj, internal_dict):
    elements = _list_elements(valobj)
    return elements.marker or "count = %d" % elements.count


# ---------------------------------------------------------------------------
# Unions and optionals
# ---------------------------------------------------------------------------

def _active_case(valobj):
    """The case a union value holds, and its payload (None when it has none); no case, when it holds none of its type's."""
    if _is_dynamic(valobj):
        view = DynamicView(valobj)
        return view.case, view.payload
    raw = _raw(valobj)
    members = [f.GetName() for f in raw.GetType().GetCanonicalType().get_fields_array()]
    if members != [raw.GetChildAtIndex(i).GetName() for i in range(raw.GetNumChildren())] and raw.GetLoadAddress() != lldb.LLDB_INVALID_ADDRESS:
        # Of what a recognizer gave (ThrowRecognizer) lldb keeps the children it shows alone, not these: the value that is there, read again.
        raw = _raw(raw.CreateValueFromAddress(raw.GetName() or "", raw.GetLoadAddress(), raw.GetType()))
    tag = raw.GetChildMemberWithName("$tag")
    if _canonical_name(valobj).endswith("$niche"):
        # The others' values are all past the payload's own; or the other's is the null, of a payload that is a pointer.
        number, empty = tag.GetValueAsUnsigned(0), {m.GetValueAsUnsigned(): m.GetName() for m in tag.GetType().GetEnumMembers()}
        if number in empty or not empty or 0 < min(empty) <= number:
            return empty.get(number), None
        payload = raw.GetChildAtIndex(0)
        return _held_by_case(payload.GetName(), payload)
    case = tag.GetValue()
    if case is None or not any(m.GetName() == case for m in tag.GetType().GetEnumMembers()):
        return None, None
    payload = raw.GetChildMemberWithName("$payload").GetChildMemberWithName(case)
    if not payload.IsValid():
        return case, None
    return _held_by_case(case, payload)


def _held_by_case(case, payload):
    """A case and its payload, out of the box that one which holds its own union is in; no case, where that is no object."""
    if _canonical_name(payload).endswith("$boxed"):
        box = _raw(payload).GetChildMemberWithName("$box")
        if _metadata_name(payload.GetProcess(), box.GetValueAsUnsigned(0)) is None:
            return None, None
        payload = box.Dereference().GetChildMemberWithName("value")
    return case, _provided(payload)


def _is_dynamic(value):
    return _canonical_name(value).endswith("$dynamic")


def _dynamic_info(value):
    """The metadata a $dynamic holds; None for none."""
    return _type_info(value.GetProcess(), _raw(value).GetChildMemberWithName("$metadata").GetValueAsUnsigned(0))


def _is_tuple(value):
    """A tuple, or a union case's named fields ('U.Case$case'): shown as the case's own parentheses."""
    if _is_dynamic(value):
        info = _dynamic_info(value)
        return info is not None and info.kind == TUPLE
    name = value.GetType().GetCanonicalType().GetName() or ""
    return (name.startswith("(") and name.endswith(")")) or name.endswith("$case")


class UnionProvider(object):
    """The active case's payload: a tuple's elements, or the one value."""

    def get_type_name(self):
        return _shown_type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.children = []

    def update(self):
        self.children = []
        case, payload = _active_case(self.valobj)
        if payload is None:
            return False
        if _is_tuple(payload):
            for i in range(payload.GetNumChildren()):
                self.children.append(payload.GetChildAtIndex(i))
        else:
            self.children.append(payload.Clone(case))
        return False

    def num_children(self, max_children=None):
        return len(self.children)

    def has_children(self):
        return True

    def get_child_index(self, name):
        for i, child in enumerate(self.children):
            if child.GetName() == name:
                return i
        return -1

    def get_child_at_index(self, index):
        return self.children[index] if 0 <= index < len(self.children) else None


def union_summary(valobj, internal_dict):
    case, payload = _active_case(valobj)
    if case is None:
        return "<invalid case>"
    if payload is None:
        return case
    if _is_tuple(payload):
        return case + _describe(payload)
    return "%s(%s)" % (case, _describe(payload))


class OptionalProvider(object):
    """What a 'some' holds: its children, if it has any."""

    def get_type_name(self):
        return _shown_type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.payload = None

    def update(self):
        case, payload = _active_case(self.valobj)
        self.payload = payload if case == "Some" else None
        return False

    def num_children(self, max_children=None):
        return self.payload.GetNumChildren() if self.payload is not None else 0

    def has_children(self):
        return self.payload is not None and self.payload.MightHaveChildren()

    def get_child_index(self, name):
        return self.payload.GetIndexOfChildWithName(name) if self.payload is not None else -1

    def get_child_at_index(self, index):
        return self.payload.GetChildAtIndex(index) if self.payload is not None else None


class NicheProvider(object):
    """A union or an optional kept in a payload's spare values: what the one or the other shows."""

    def __new__(cls, valobj, internal_dict):
        return (OptionalProvider if _is_optional(valobj) else UnionProvider)(valobj, internal_dict)


def niche_summary(valobj, internal_dict):
    return (optional_summary if _is_optional(valobj) else union_summary)(valobj, internal_dict)


def optional_summary(valobj, internal_dict):
    case, payload = _active_case(valobj)
    if case is None:
        return "<invalid case>"
    return "none" if case != "Some" else _some_text(payload)


def _ends_in_none(value):
    """Whether an optional is none, or holds one that is, however deep."""
    try:
        while isinstance(value, _Optional) or isinstance(value, lldb.SBValue) and _is_optional(value):
            value = _held(value, "it")
            if value is None:
                return True
    except SableExpressionError:
        pass
    return False


def _some_text(payload):
    """What an optional that is not none shows: what it holds, and of a none there that it is held, 'some(none)'."""
    text = _describe(payload)
    return "some(%s)" % text if payload is not None and _ends_in_none(payload) else text


# ---------------------------------------------------------------------------
# Class references
# ---------------------------------------------------------------------------

# How many values a value may be inside, at most, for an object's fields to
# be shown (each object level is two or three): so that objects that hold one another in a
# cycle — which ARC leaks, and a debugger is asked to look at — are shown to
# a depth, not without end, as 'p' would (an expression's result is printed
# to any depth, and a reference shown as its object is no pointer, whose
# depth lldb would limit).
OBJECT_DEPTH_LIMIT = 16


def _value_depth(valobj):
    # Counted in the value's expression path ('n.$object->next...'), one for
    # each member or pointee taken, as lldb itself builds it. A walk of the
    # value's parents through SBValue is not: lldb 18 hands back a parent
    # wrapped as a dynamic or synthetic value again, and every object was
    # taken for one too deep to show.
    stream = lldb.SBStream()
    valobj.GetExpressionPath(stream)
    path = stream.GetData() or ""
    return path.count(".") + path.count("->") + path.count("[")


class ObjectProvider(object):
    """An object's fields, as its dynamic class has them, then [strong], its reference count."""

    def get_type_name(self):
        return _type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.children = []

    def update(self):
        self.children = []
        address = _object_address(self.valobj)
        if address == 0 or _value_depth(self.valobj) >= OBJECT_DEPTH_LIMIT:
            return False
        process = self.valobj.GetProcess()
        dynamic = _metadata_name(process, address)
        info = _object_info(process, address)
        if dynamic is None or info is None:
            return False
        reference = self.valobj
        made = False
        # Its class's reference is named by the class's symbol in DWARF
        # ('Box$of$Int$ref'), as Sable writes it from a PDB ('Box<Int>$ref').
        # An optional of its class is its reference too: from a PDB a type
        # of its own, 'C?$ref', whose $object is the class's. Typed again,
        # it would lose the expression path its depth is counted in.
        known = _find_type(self.valobj.GetTarget(), dynamic)
        own = known.GetCanonicalType().GetName() if known is not None else dynamic + "$ref"
        if _canonical_name(self.valobj) not in (own, own[:-len("$ref")] + "?$ref"):
            # Its own class's; one made at run time, as its metadata has it.
            known = _reference_of_type(self.valobj, self.valobj.GetName(), address)
            made = known is None
            reference = known or reference
        body = _object_body(reference)
        if made:
            self.children = _field_values(self.valobj, address, info)
        else:
            for i in range(body.GetNumChildren()):
                child = body.GetChildAtIndex(i)
                if child.GetName() != "$header":
                    self.children.append(child)
        # The count is the header's own field, so its type comes from the
        # program's DWARF: a basic type asked of the target would set up every
        # language's scratch context, Swift's included, which can hang.
        if _strong_count(self.valobj.GetProcess(), address) != "immortal":
            strong = body.GetChildMemberWithName("$header").GetChildMemberWithName("strong")
            if strong.IsValid():
                self.children.append(strong.Clone("[strong]"))
        return False

    def has_children(self):
        return _object_address(self.valobj) != 0 and _value_depth(self.valobj) < OBJECT_DEPTH_LIMIT

    def num_children(self, max_children=None):
        return len(self.children)

    def get_child_index(self, name):
        for i, child in enumerate(self.children):
            if child.GetName() == name:
                return i
        return -1

    def get_child_at_index(self, index):
        return self.children[index] if 0 <= index < len(self.children) else None


# ---------------------------------------------------------------------------
# @inline_layout values
# ---------------------------------------------------------------------------

class InlineProvider(object):
    """An @inline_layout value's fields, read where its bytes are: the fixed ones, then the variable-size ones."""

    def get_type_name(self):
        return _shown_type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.children = []

    def update(self):
        block = _raw(self.valobj).GetChildMemberWithName("$block")
        self.children = []
        if block.IsValid() and block.GetValueAsUnsigned(0) != 0:
            # The bytes start past the block's header, length and capacity.
            self.children = _inline_fields(block.Dereference(), block.GetValueAsUnsigned(0) + 32)
        return False

    def num_children(self, max_children=None):
        return len(self.children)

    def has_children(self):
        return True

    def get_child_index(self, name):
        return next((i for i, child in enumerate(self.children) if child.GetName() == name), -1)

    def get_child_at_index(self, index):
        return self.children[index] if 0 <= index < len(self.children) else None


# The bytes of an @inline_layout value (runtime/inline_layout.c): its
# fixed-size fields first, packed, in 'fields'; then, under '$varying', its
# variable-size ones, each where the one before it ends — an array's count
# (in the bytes '$inline_bounded<w>' says, or a LEB128 varint for
# '$inline_grow') and its elements, or a nested value ('$inline_value').

def _inline_fields(value, bytes):
    """The children of a block or an $inline_value whose bytes start at the address: its fixed fields, then its variable-size ones."""
    fields = value.GetChildMemberWithName("fields")
    children = [fields.GetChildAtIndex(i) for i in range(fields.GetNumChildren())] if fields.IsValid() else []
    varying = value.GetChildMemberWithName("$varying")
    if not varying.IsValid():
        return children
    process = value.GetProcess()
    # A struct of no fixed fields may have no 'fields' member: there are none to pass.
    at = bytes + (fields.GetType().GetByteSize() if fields.IsValid() else 0)
    sbtype = varying.GetType()
    for i in range(sbtype.GetNumberOfFields()):
        field = sbtype.GetFieldAtIndex(i)
        end = _inline_end(process, field.GetType(), at)
        if end is None:
            break
        children.append(value.CreateValueFromAddress(field.GetName(), at, field.GetType()))
        at = end
    return children


def _inline_count(process, sbtype, at):
    """An inline array's count and where its elements start; None for the count where it cannot be read."""
    name = sbtype.GetName() or ""
    if name.endswith("$inline_grow"):
        count, shift = 0, 0
        for i in range(10):
            byte = _read(process, at + i, 1)
            if byte is None:
                return None, at
            count |= (byte[0] & 0x7F) << shift
            shift += 7
            if not byte[0] & 0x80:
                return count, at + i + 1
        return None, at
    width = int(name.rsplit("$inline_bounded", 1)[1])
    data = _read(process, at, width)
    return (int.from_bytes(data, "little"), at + width) if data is not None else (None, at)


def _is_inline_array(sbtype):
    name = sbtype.GetName() or ""
    return name.endswith("$inline_grow") or "$inline_bounded" in name


def _inline_end(process, sbtype, at, depth=0):
    """Where a value of an inline type stored at the address ends; None where its bytes cannot be walked."""
    if depth > DEPTH_LIMIT:
        return None
    name = sbtype.GetName() or ""
    if _is_inline_array(sbtype):
        count, at = _inline_count(process, sbtype, at)
        if count is None or count > SIZE_LIMIT:
            return None
        element = sbtype.GetFieldAtIndex(0).GetType()
        if not (element.GetName() or "").endswith("$inline_value"):
            return at + count * element.GetByteSize()
        for _ in range(count):
            at = _inline_end(process, element, at, depth + 1)
            if at is None:
                return None
        return at
    if name.endswith("$inline_value"):
        for i in range(sbtype.GetNumberOfFields()):
            if sbtype.GetFieldAtIndex(i).GetName() == "fields":
                at += sbtype.GetFieldAtIndex(i).GetType().GetByteSize()
        for i in range(sbtype.GetNumberOfFields()):
            if sbtype.GetFieldAtIndex(i).GetName() != "$varying":
                continue
            varying = sbtype.GetFieldAtIndex(i).GetType()
            for j in range(varying.GetNumberOfFields()):
                at = _inline_end(process, varying.GetFieldAtIndex(j).GetType(), at, depth + 1)
                if at is None:
                    return None
        return at
    return at + sbtype.GetByteSize()


class InlineArrayProvider(object):
    """A variable-size field's inline array: its elements, [0] to [count - 1], each where the one before it ends."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.children = []

    def update(self):
        self.children = []
        raw = _raw(self.valobj)
        sbtype = raw.GetType()
        process = raw.GetProcess()
        count, at = _inline_count(process, sbtype, raw.GetLoadAddress())
        element = sbtype.GetFieldAtIndex(0).GetType()
        for i in range(min(count or 0, ENTRY_LIMIT)):
            end = _inline_end(process, element, at)
            if end is None:
                break
            self.children.append(raw.CreateValueFromAddress("[%d]" % i, at, element))
            at = end
        return False

    def num_children(self, max_children=None):
        return len(self.children)

    def has_children(self):
        return True

    def get_child_index(self, name):
        try:
            return int(name.lstrip("[").rstrip("]"))
        except ValueError:
            return -1

    def get_child_at_index(self, index):
        return self.children[index] if 0 <= index < len(self.children) else None


def inline_array_summary(valobj, internal_dict):
    raw = _raw(valobj)
    count, _ = _inline_count(raw.GetProcess(), raw.GetType(), raw.GetLoadAddress())
    return "count = %d" % count if count is not None else "<unreadable>"


class InlineValueProvider(InlineArrayProvider):
    """A variable-size struct within another's bytes: its fixed fields, then its variable-size ones."""

    def update(self):
        raw = _raw(self.valobj)
        self.children = _inline_fields(raw, raw.GetLoadAddress())
        return False

    def get_child_index(self, name):
        return next((i for i, child in enumerate(self.children) if child.GetName() == name), -1)


# ---------------------------------------------------------------------------
# Dictionaries
# ---------------------------------------------------------------------------

class Items(object):
    """What is in a collection, by number: each its key, None where it has none, and its value, made when it is asked for."""

    def __init__(self, count, value, key=None):
        self.count = count
        self.value = value
        self.key = key or (lambda index: None)

    def name(self, index):
        """What a debugger shows an item as: its key, or its number."""
        key = self.key(index)
        return "[%s]" % (index if key is None else _describe(key))


def _dictionary_items(value):
    """A dictionary's entries, in the order their keys were added."""
    raw = _raw(value)
    entries = _list_elements(raw.GetChildMemberWithName("entries"))
    count, places = entries.count, None
    if count != raw.GetChildMemberWithName("tally").GetValueAsSigned(0) & 0xFFFFFFFF:
        # Some are holes: those whose hash, after the table's slots, is not negative.
        table = _list_elements(raw.GetChildMemberWithName("table"))
        base = table.count & (table.count << 1)
        size = {4: "i", 8: "q"}.get(table.stride)
        count = min(count, max(table.count - base, 0))
        data = _read(raw.GetProcess(), table.base + base * table.stride, count * table.stride) if size is not None else None
        places = [i for i, hash in enumerate(struct.unpack("<%d%s" % (count, size), data)) if hash < 0] if data is not None else []
        count = len(places)

    def part(name):
        def at(index):
            entry = entries.child("entry", index if places is None else places[index])
            return _or_unit(raw, entry.GetChildMemberWithName(name)) if entry is not None else None
        return at
    return Items(count, part("value"), part("key"))


class ItemsProvider(object):
    """What is in a collection as children, each named by its key, ["ann"] = 31, or by its number."""

    def get_type_name(self):
        return _type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.items = Items(0, None)

    def update(self):
        self.items = _collection(self.valobj).items()
        return False

    def num_children(self, max_children=None):
        return self.items.count

    def has_children(self):
        return True

    def get_child_index(self, name):
        for i in range(self.items.count):
            if self.items.name(i) == name:
                return i
        return -1

    def get_child_at_index(self, index):
        value = self.items.value(index) if 0 <= index < self.items.count else None
        return value.Clone(self.items.name(index)) if value is not None and value.IsValid() else None


class DictionaryProvider(ItemsProvider):
    """A dictionary's values."""

    def update(self):
        self.items = _dictionary_items(self.valobj)
        return False


def dictionary_summary(valobj, internal_dict):
    raw = _raw(valobj)
    marker = _list_elements(raw.GetChildMemberWithName("entries")).marker
    return marker or "count = %d" % (raw.GetChildMemberWithName("tally").GetValueAsSigned(0) & 0xFFFFFFFF)


# ---------------------------------------------------------------------------
# The collections of Sable.Collections
# ---------------------------------------------------------------------------

class Collection(object):
    """What a collection holds: how many; what makes its Items; what it is subscripted by, "index", "key" or None; its fields; and a marker, where it cannot be read."""

    def __init__(self, fields, count, items, by=None, marker=None):
        self.fields = fields
        self.count = 0 if marker else count
        self.items = (lambda: Items(0, None)) if marker else items
        self.by = by
        self.marker = marker

    def summary(self):
        return self.marker or "count = %d" % self.count


def _collection(valobj):
    """What a value holds that is one of the collections; None for any other."""
    name = _canonical_name(valobj)
    read = _COLLECTIONS.get(name[len(COLLECTIONS):].split("<")[0]) if re.match(STRUCT_COLLECTIONS, name) else None
    return read(_raw(valobj)) if read is not None else None


def _of_dictionary(fields, map, by=None, keys_only=False):
    """A collection that is a dictionary inside."""
    map = _raw(map)
    marker = _list_elements(map.GetChildMemberWithName("entries")).marker
    count = map.GetChildMemberWithName("tally").GetValueAsSigned(0) & 0xFFFFFFFF

    def items():
        found = _dictionary_items(map)
        return Items(found.count, found.key) if keys_only else found
    return Collection(fields, count, items, by, marker)


def _of_list(fields, name, by=None):
    """A collection that is an array inside, in its order."""
    elements = _list_elements(fields.GetChildMemberWithName(name))
    return Collection(fields, elements.count, lambda: Items(elements.count, lambda i: elements.child("value", i)), by, elements.marker)


def _deque(fields):
    """A ring of a power of two of slots, the elements in those numbered from head up to tail, a number's slot its low bits."""
    slots = _list_elements(fields.GetChildMemberWithName("slots"))
    head, tail = [fields.GetChildMemberWithName(name).GetValueAsUnsigned(0) for name in ("head", "tail")]
    used, room = (tail - head) & 0xFFFFFFFFFFFFFFFF, slots.count
    marker = slots.marker
    if marker is None and (used > room or room & (room - 1)):
        marker = "<invalid deque: head = %d, tail = %d, %d slots>" % (head, tail, room)
    return Collection(fields, used, lambda: Items(used, lambda i: slots.child("value", (head + i) & (room - 1))), "index", marker)


def _small_vec(fields):
    if fields.GetChildMemberWithName("spilled").GetValueAsUnsigned(0) & 1:
        return _of_list(fields, "heap", "index")
    inline = fields.GetChildMemberWithName("inline")
    count, elements = inline.GetChildMemberWithName("count").GetValueAsSigned(0), inline.GetChildMemberWithName("elements")
    marker = None if 0 <= count <= elements.GetNumChildren() else "<invalid count: %d>" % count
    return Collection(fields, count, lambda: Items(count, lambda i: _provided(elements.GetChildAtIndex(i))), "index", marker)


def _bit_set(fields):
    words, members = _list_elements(fields.GetChildMemberWithName("words")), fields.GetChildMemberWithName("members")
    target = fields.GetTarget()

    def items():
        found = []
        data = _read(fields.GetProcess(), words.base, 8 * words.count) or b""
        for i, word in enumerate(struct.unpack("<%dQ" % (len(data) // 8), data)):
            while word != 0:
                bit = word & -word
                found.append(64 * i + bit.bit_length() - 1)
                word ^= bit

        def member(index):
            number = lldb.SBData.CreateDataFromUInt64Array(target.GetByteOrder(), target.GetAddressByteSize(), [found[index]])
            return fields.CreateValueFromData("value", number, members.GetType())
        return Items(len(found), member)
    return Collection(fields, members.GetValueAsSigned(0), items, None, words.marker)


def _frozen_dictionary(fields):
    keys, held = _list_elements(fields.GetChildMemberWithName("table").GetChildMemberWithName("keys")), _list_elements(fields.GetChildMemberWithName("held"))
    marker = keys.marker or held.marker or ("<invalid dictionary: %d keys, %d values>" % (keys.count, held.count) if keys.count != held.count else None)
    return Collection(fields, keys.count, lambda: Items(keys.count, lambda i: _or_unit(fields, held.child("value", i)), lambda i: keys.child("key", i)), "key", marker)


def _weak_dictionary(fields):
    """The entries whose keys are there still."""
    map = _raw(fields.GetChildMemberWithName("map"))
    found = _dictionary_items(map)
    entries = [found.value(i) for i in range(min(found.count, ENTRY_LIMIT))]
    alive = [e for e in entries if weak_summary(e.GetChildMemberWithName("key"), None) != "none"]
    marker = _list_elements(map.GetChildMemberWithName("entries")).marker
    return Collection(fields, len(alive), lambda: Items(len(alive), lambda i: _or_unit(fields, _provided(_raw(alive[i]).GetChildMemberWithName("value"))), lambda i: _provided(_raw(alive[i]).GetChildMemberWithName("key"))), None, marker)


def _sorted(fields, keyed):
    """A B-tree's keys in order, each with its value (Sable.Collections, BTree.sb).

    Its nodes are numbered, with the same room for each in the arrays of
    keys, values and children; a leaf's first child is -1.
    """
    tree = fields.GetChildMemberWithName("tree")
    keys, values, children, counts, sizes = [_list_elements(tree.GetChildMemberWithName(name)) for name in ("keys", "values", "children", "counts", "sizes")]
    root, nodes, process = tree.GetChildMemberWithName("root").GetValueAsSigned(-1), counts.count, fields.GetProcess()
    marker = keys.marker or children.marker or counts.marker or sizes.marker or (values.marker if keyed else None)
    if marker is None and root >= 0 and not (root < nodes == sizes.count and keys.count % nodes == 0 and children.count % nodes == 0):
        marker = "<invalid tree: root = %d, %d nodes>" % (root, nodes)

    def numbers(elements):
        data = _read(process, elements.base, 4 * elements.count) if elements.count else b""
        return struct.unpack("<%di" % elements.count, data) if data is not None else ()

    def items():
        found, below, held, room, branches = [], numbers(children), numbers(counts), keys.count // max(nodes, 1), children.count // max(nodes, 1)
        seen = set()

        def walk(node):
            if not 0 <= node < len(held) or node in seen or not 0 <= held[node] <= room or not below:
                return
            seen.add(node)
            leaf = below[node * branches] < 0
            for i in range(held[node]):
                if not leaf:
                    walk(below[node * branches + i])
                found.append(node * room + i)
            if not leaf:
                walk(below[node * branches + held[node]])
        walk(root)
        if not keyed:
            return Items(len(found), lambda i: keys.child("value", found[i]))
        return Items(len(found), lambda i: _or_unit(fields, values.child("value", found[i])), lambda i: keys.child("key", found[i]))
    count = sizes.child("size", root).GetValueAsSigned(0) if marker is None and root >= 0 else 0
    return Collection(fields, count, items, "key" if keyed else None, marker)


# How each is read. A PriorityQueue is a heap: the first is the one that
# comes out next, and the others are in the order it keeps them, as only the
# program's own '<' says which is before which.
_COLLECTIONS = {
    "Set": lambda f: _of_dictionary(f, f.GetChildMemberWithName("map"), keys_only=True),
    "Deque": _deque,
    "SmallVec": _small_vec,
    "PriorityQueue": lambda f: _of_list(f, "items"),
    "OrderedSet": lambda f: _of_dictionary(f, f.GetChildMemberWithName("map"), "index", keys_only=True),
    "OrderedDictionary": lambda f: _of_dictionary(f, f.GetChildMemberWithName("map"), "key"),
    "SortedSet": lambda f: _sorted(f, False),
    "SortedDictionary": lambda f: _sorted(f, True),
    "BitSet": _bit_set,
    "FrozenSet": lambda f: _of_list(f.GetChildMemberWithName("table"), "keys"),
    "FrozenDictionary": _frozen_dictionary,
    "WeakKeyDictionary": _weak_dictionary,
}


def collection_summary(valobj, internal_dict):
    return _collection(valobj).summary()


def object_summary(valobj, internal_dict):
    raw = _raw(valobj)
    address = _object_address(raw)
    if address == 0:
        # An optional class: the class's typedef 'C?' in DWARF, 'C?$ref' from a PDB.
        return "none" if _sable_name(raw.GetType().GetName() or "").endswith("?") else "<null>"
    process = valobj.GetProcess()
    name = _metadata_name(process, address)
    if name is None or _object_info(process, address) is None:
        return "<invalid object at 0x%x>" % address
    # The metadata names a generic class's instance as its symbols do,
    # Box$of$String; its type is named as Sable writes it.
    sbtype = _find_type(valobj.GetTarget(), name)
    return _sable_name(sbtype.GetName()) if sbtype is not None and sbtype.GetName() else name


# ---------------------------------------------------------------------------
# Closures and existentials
# ---------------------------------------------------------------------------

def _function_name(value):
    return _function_at(value.GetTarget(), value.GetValueAsUnsigned(0))


def _function_at(target, address):
    if address == 0:
        return None
    sbaddress = target.ResolveLoadAddress(address)
    function = sbaddress.GetFunction()
    if function.IsValid():
        return _unprefixed(function.GetDisplayName() or function.GetName())
    symbol = sbaddress.GetSymbol()
    return _unprefixed(symbol.GetName()) if symbol.IsValid() else "0x%x" % address


class ClosureProvider(object):
    """The function a closure calls, and what it captured."""

    def get_type_name(self):
        return _shown_type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.children = []

    def update(self):
        self.children = []
        raw = self.valobj
        function = raw.GetChildMemberWithName("$function")
        self.children.append(function.Clone("[function]"))
        context = raw.GetChildMemberWithName("$context").GetValueAsUnsigned(0)
        if context != 0:
            reference = _reference_of_type(raw, "$context", context)
            if reference is not None:
                body = _object_body(reference)
                for i in range(body.GetNumChildren()):
                    child = body.GetChildAtIndex(i)
                    # The header, and what unspecialized code's has for it: the metadata, the tables.
                    if (child.GetName() or "").startswith("$"):
                        continue
                    # One captured by reference lives in a box: shown is what it holds.
                    if _canonical_name(child).startswith(("Box$of$", "Box<")) and _object_address(child) != 0:
                        child = _object_body(child).GetChildMemberWithName("value").Clone(child.GetName())
                    self.children.append(child)
        return False

    def num_children(self, max_children=None):
        return len(self.children)

    def has_children(self):
        return True

    def get_child_index(self, name):
        for i, child in enumerate(self.children):
            if child.GetName() == name:
                return i
        return -1

    def get_child_at_index(self, index):
        return self.children[index] if 0 <= index < len(self.children) else None


def closure_summary(valobj, internal_dict):
    name = _function_name(_raw(valobj).GetChildMemberWithName("$function"))
    return name or "<null closure>"


def _existential_value(valobj):
    """The dynamic type of what an existential holds, and the value: read from its box."""
    raw = _raw(valobj)
    box = _object_address(raw.GetChildMemberWithName("box"))
    if raw.GetNumChildren() == 0 or box == 0:
        return None, None
    process = raw.GetProcess()
    info = _type_info(process, raw.GetChildMemberWithName("type").GetValueAsUnsigned(0))
    if info is None or _metadata_name(process, box) is None:
        return "<invalid existential at 0x%x>" % box, None

    # The value is the box's one field, at the first place past the header
    # that its type's alignment allows.
    at = box + max(16, info.alignment)
    if not _readable(process, at, info.size):
        return "<invalid existential at 0x%x>" % box, None
    dynamic = info.name
    # A class held in it may be a subclass: its own metadata says.
    if info.kind == CLASS:
        held = _object_info(process, _word(process, at))
        dynamic = held.name if held is not None else dynamic
    return dynamic, _value_at(raw, "value", at, info)


class ExistentialProvider(object):
    """[type], the dynamic type, and [value], the value held."""

    def get_type_name(self):
        return _shown_type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.children = []

    def update(self):
        self.children = []
        dynamic, value = _existential_value(self.valobj)
        if value is not None:
            self.children.append(value.Clone("[value]"))
        return False

    def num_children(self, max_children=None):
        return len(self.children)

    def has_children(self):
        return True

    def get_child_index(self, name):
        return 0 if name == "[value]" and self.children else -1

    def get_child_at_index(self, index):
        return self.children[index] if 0 <= index < len(self.children) else None


def existential_summary(valobj, internal_dict):
    dynamic, value = _existential_value(valobj)
    if dynamic is None:
        return "<empty>"
    return dynamic


def _mask_lanes(value):
    """A SIMD mask's lanes, a bool each; None where they cannot be read."""
    raw = _raw(value)
    count = int(re.search(r"<(\d+)>\$mask$", _canonical_name(value)).group(1))
    error = lldb.SBError()
    data = raw.GetData().ReadRawData(error, 0, raw.GetByteSize()) if raw.GetByteSize() * 8 >= count else None
    if data is None or error.Fail():
        return None
    return [data[i // 8] >> (i % 8) & 1 != 0 for i in range(count)]


class MaskProvider(object):
    """A SIMD mask's lanes as children, [0] to [n - 1], each a Bool."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.lanes = []

    def update(self):
        self.lanes = _mask_lanes(self.valobj) or []
        return False

    def num_children(self, max_children=None):
        return len(self.lanes)

    def has_children(self):
        return True

    def get_child_index(self, name):
        try:
            return int(name.lstrip("[").rstrip("]"))
        except ValueError:
            return -1

    def get_child_at_index(self, index):
        if index < 0 or index >= len(self.lanes):
            return None
        target = self.valobj.GetTarget()
        data = lldb.SBData()
        data.SetData(lldb.SBError(), bytes([self.lanes[index]]), target.GetByteOrder(), target.GetAddressByteSize())
        return self.valobj.CreateValueFromData("[%d]" % index, data, target.GetBasicType(lldb.eBasicTypeBool))

    def get_type_name(self):
        return _type_name(self.valobj)


# ---------------------------------------------------------------------------
# Values whose type only metadata knows (#297)
# ---------------------------------------------------------------------------

def _children(value):
    """A value's children, as many as are shown: none for a pointer's — a string's — which its summary says all of."""
    if value is None or value.GetType().GetCanonicalType().IsPointerType():
        return []
    return [value.GetChildAtIndex(i) for i in range(value.GetNumChildren(256))]


class DynamicView(object):
    """What a $dynamic shows: the value as the program's own type of it, or what its metadata says, or a marker."""

    def __init__(self, valobj):
        raw = _raw(valobj)
        self.valobj = raw
        self.value = None      # the value, as a type the program has
        self.children = []     # else its children
        self.text = None       # and its summary
        self.case = None       # an enum's case, and its payload
        self.payload = None
        process = raw.GetProcess()
        self.address = raw.GetChildMemberWithName("$address").GetValueAsUnsigned(0)
        metadata = raw.GetChildMemberWithName("$metadata").GetValueAsUnsigned(0)
        self.info = info = _type_info(process, metadata)
        if info is None:
            self.text = "<uninitialized>" if self.address == 0 else "<type not known here>" if metadata == 0 else "<invalid metadata at 0x%x>" % metadata
        elif self.address == 0:
            self.text = "<uninitialized>"
        elif not _readable(process, self.address, info.size):
            self.text = "<invalid value at 0x%x>" % self.address
        elif (sbtype := _find_type(raw.GetTarget(), info.name)) is not None and sbtype.GetByteSize() == info.size:
            # An optional string is the string, null for none, which lldb would call NULL.
            if info.kind == OPTIONAL and sbtype.GetCanonicalType().IsPointerType() and _word(process, self.address) == 0:
                self.text = self.case = "none"
                return
            self.value = raw.CreateValueFromAddress(raw.GetName(), self.address, sbtype)
            if info.kind in (ENUM, UNION, OPTIONAL):
                self.case, self.payload = _active_case(self.value)
        else:
            self._read(process, info)

    def _read(self, process, info):
        if info.kind in (STRUCT, TUPLE):
            self.children = _field_values(self.valobj, self.address, info)
            if info.kind == TUPLE:
                self.text = "(" + ", ".join(_describe(c) for c in self.children) + ")"
                self.children = []
            elif not self.children:
                self.text = "()" if info.size == 0 else "<%s: no description>" % info.name
        elif info.kind in (ENUM, UNION, OPTIONAL):
            self._read_enum(process, info)
        elif info.kind == CLASS:
            self._read_object(process)
        elif info.kind in (ARRAY, SLICE):
            self._read_list(process, info)
        elif info.kind == EXISTENTIAL:
            self._read_existential(process)
        elif info.kind == METATYPE:
            held = _type_info(process, _word(process, self.address))
            self.text = held.name if held is not None else "<invalid metadata>"
        elif info.kind == FUNCTION:
            self.text = _function_at(self.valobj.GetTarget(), _word(process, self.address)) or "<null closure>"
        else:
            self.text = "()" if info.size == 0 else "<%s: no description>" % info.name

    def _read_enum(self, process, info):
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
        held = _type_info(process, fields[index][3]) if fields[index][3] else None
        if held is not None and held.size > 0:
            self.payload = _value_at(self.valobj, self.case, self.address + layout[1], held)
        if info.kind == OPTIONAL:
            self.text = "none" if self.case != "Some" else _some_text(self.payload) if self.payload is not None else "()"
            self.children = _children(self.payload)
        elif self.payload is None:
            self.text = self.case
        elif len(_labels(fields[index][1])) > 1:
            labels = _labels(fields[index][1])
            address = self.address + layout[1]
            self.children = [
                _value_at(self.valobj, label, address + field[2], _type_info(process, field[3]))
                for label, field in zip(labels, held.fields()) if field[3]]
            self.children = [c for c in self.children if c is not None]
            self.text = "%s(%s)" % (self.case, ", ".join("%s: %s" % (c.GetName(), _describe(c)) for c in self.children))
        else:
            described = _describe(self.payload)
            tuple_held = _is_tuple(self.payload)
            self.text = self.case + described if tuple_held else "%s(%s)" % (self.case, described)
            self.children = _children(self.payload) if tuple_held else [self.payload]

    def _read_object(self, process):
        address = _word(process, self.address)
        if address == 0:
            self.text = "<null>"
            return
        held = _object_info(process, address)
        if held is None:
            self.text = "<invalid object at 0x%x>" % address
            return
        sbtype = _find_type(self.valobj.GetTarget(), _metadata_name(process, address))
        if sbtype is not None:
            self.value = _pointer_value(self.valobj, self.valobj.GetName(), address, sbtype)
            return
        self.text = held.name
        self.children = _field_values(self.valobj, address, held)

    def _read_list(self, process, info):
        buffer = _word(process, self.address)
        element = info.argument(0)
        start, count = 0, None
        if info.kind == SLICE:
            start, count = _word(process, self.address + 8), _word(process, self.address + 16)
        header = _read(process, buffer, 40) if buffer else struct.pack("<5Q", 0, 0, 0, 0, 0)
        _, _, held, capacity, base = struct.unpack("<QQqqQ", header or struct.pack("<5q", 0, 0, -1, 0, 0))
        count = held if count is None else count
        if header is None or not 0 <= held <= capacity or start + count > held or element is None or not _readable(process, base, held * element.stride):
            self.text = "<invalid list at 0x%x>" % buffer
            return
        self.text = "count = %d" % count
        # As many as lldb shows, at most: there is no provider of its own to ask for more.
        self.children = [_value_at(self.valobj, "[%d]" % i, base + (start + i) * element.stride, element) for i in range(min(count, 256))]

    def _read_existential(self, process):
        box, info = _word(process, self.address), _type_info(process, _word(process, self.address + 8))
        if box == 0:
            self.text = "<empty>"
        elif info is None or not _readable(process, box + max(16, info.alignment), info.size):
            self.text = "<invalid existential at 0x%x>" % box
        else:
            self.text = info.name
            self.children = [_value_at(self.valobj, "[value]", box + max(16, info.alignment), info)]


class DynamicProvider(object):
    """A $dynamic's children: the value's own."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.view = None

    def update(self):
        self.view = DynamicView(self.valobj)
        self.children = [c for c in self.view.children if c is not None]
        return False

    def num_children(self, max_children=None):
        if self.view.value is None:
            return len(self.children)
        return 0 if self.view.value.GetType().GetCanonicalType().IsPointerType() else self.view.value.GetNumChildren()

    def has_children(self):
        return self.num_children() > 0

    def get_child_index(self, name):
        if self.view.value is not None:
            return self.view.value.GetIndexOfChildWithName(name)
        for i, child in enumerate(self.children):
            if child.GetName() == name:
                return i
        return -1

    def get_child_at_index(self, index):
        if self.view.value is not None:
            return self.view.value.GetChildAtIndex(index)
        return self.children[index] if 0 <= index < len(self.children) else None

    def get_type_name(self):
        # Asked before update is, at times.
        info = _dynamic_info(self.valobj)
        return info.name if info is not None else _type_name(self.valobj)


def dynamic_summary(valobj, internal_dict):
    view = DynamicView(valobj)
    if view.value is not None:
        return view.value.GetSummary() or view.value.GetValue() or ""
    return view.text or ""


class StructProvider(object):
    """A struct of unspecialized code's, or one with a 'deinit': its fields, under the name its type has in the frame.

    One that was moved away or destroyed has a '[live] = false' before them.
    """

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.hidden = 0
        self.dead = 0

    def update(self):
        live = self.valobj.GetChildAtIndex(0)
        self.hidden = 1 if live.IsValid() and live.GetName() == "$live" else 0
        self.dead = 1 if self.hidden and live.GetValueAsUnsigned(1) == 0 else 0
        return False

    def num_children(self, max_children=None):
        return self.valobj.GetNumChildren() - self.hidden + self.dead

    def has_children(self):
        return True

    def get_child_index(self, name):
        if name == "[live]":
            return 0 if self.dead else -1
        index = self.valobj.GetIndexOfChildWithName(name)
        return index - self.hidden + self.dead if self.hidden <= index < self.valobj.GetNumChildren() else -1

    def get_child_at_index(self, index):
        if self.dead and index == 0:
            return self.valobj.GetChildAtIndex(0).Clone("[live]")
        return self.valobj.GetChildAtIndex(index + self.hidden - self.dead) if index >= 0 else None

    def get_type_name(self):
        return _type_name(self.valobj)


class OwnedPointerProvider(StructProvider):
    """A pointer to a struct with a 'deinit' from a PDB, 'self' of its methods: as lldb has it, its type named as Sable names it."""

    def update(self):
        return False

    def get_type_name(self):
        # The pointer's name or what it points at's, as with StringProvider.
        return re.sub(r"(\$owned)?( \*)?$", "", self.valobj.GetTypeName() or "", count=1) + " *"


# ---------------------------------------------------------------------------
# Tuples and weak references
# ---------------------------------------------------------------------------

def char_summary(valobj, internal_dict):
    value = _raw(valobj).GetValueAsUnsigned(0)
    try:
        text = chr(value)
    except ValueError:
        return "U+%04X" % value
    if text == "'":
        return "'\\''"
    return "'\"'" if text == '"' else "'%s'" % _quote(text)[1:-1]


def type_summary(valobj, internal_dict):
    """A type as a value: its name."""
    address = _raw(valobj).GetValueAsUnsigned(0)
    info = _type_info(valobj.GetProcess(), address)
    return info.name if info is not None else "<null>" if address == 0 else "<invalid metadata at 0x%x>" % address


def tuple_summary(valobj, internal_dict):
    raw = _raw(valobj)
    if _canonical_name(raw).endswith("$closure"):
        return closure_summary(valobj, internal_dict)
    if _is_dynamic(raw):
        return dynamic_summary(valobj, internal_dict)
    return _describe(raw)


def some_summary(valobj, internal_dict):
    """An optional String, 'String?$some': none, or the string."""
    held = _raw(valobj).GetChildMemberWithName("$some")
    return "none" if held.GetValueAsUnsigned(0) == 0 else string_summary(held, internal_dict)


class SomeProvider(object):
    """An optional String: named 'String?', with no children of its own."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj

    def get_type_name(self):
        return _type_name(self.valobj)

    def update(self):
        return False

    def has_children(self):
        return False

    def num_children(self, max_children=None):
        return 0

    def get_child_index(self, name):
        return -1

    def get_child_at_index(self, index):
        return None


def weak_summary(valobj, internal_dict):
    raw = _raw(valobj)
    if raw.GetValueAsUnsigned(0) == 0:
        return "none"
    target = raw.Dereference().GetChildMemberWithName("object")
    if _object_address(target) == 0:
        return "none"
    return "weak " + (object_summary(target, internal_dict) or "")


# ---------------------------------------------------------------------------
# Registration
# ---------------------------------------------------------------------------

def _register(debugger, module):
    def run(command):
        result = lldb.SBCommandReturnObject()
        debugger.GetCommandInterpreter().HandleCommand(command, result)
        if not result.Succeeded():
            print("sable_lldb: %s: %s" % (command, result.GetError()))

    # Pointers to these and references to them are left alone (-p, -r): an
    # inout parameter shows as an address, which 'frame variable *name' reads.
    # A string's address is not shown (-v), only its text; a list, an object
    # and an existential show their children under the summary (-e).
    summaries = [
        ("^String$", "string_summary", "-v"),
        ("^SableString \\*$", "string_summary", "-v"),
        ("^Char$", "char_summary", "-v"),
        ("^Type$", "type_summary", "-v"),
        ("\\$list$", "list_summary", "-e"),
        (DICTIONARY, "dictionary_summary", "-e"),
        (STRUCT_COLLECTIONS, "collection_summary", "-e"),
        ("\\$slice$", "slice_summary", "-e"),
        ("\\$bounded$", "bounded_summary", "-e"),
        ("\\$inline_(bounded[0-9]+|grow)$", "inline_array_summary", "-e"),
        ("\\$union$", "union_summary", ""),
        ("\\$optional$", "optional_summary", ""),
        ("\\$niche$", "niche_summary", ""),
        (OPTIONAL_COLLECTION, "optional_summary", "-e"),
        ("\\$some$", "some_summary", ""),
        ("\\$ref$", "object_summary", "-e"),
        ("\\$closure$", "closure_summary", ""),
        ("\\$existential$", "existential_summary", "-e"),
        ("\\$dynamic$", "dynamic_summary", "-e"),
        ("^\\(.*\\)$", "tuple_summary", ""),
        ("\\$bfloat$", "bfloat_summary", ""),
        ("^SableWeakEntry \\*$", "weak_summary", "-v"),
    ]
    synthetics = [
        ("\\$list$", "ListProvider"),
        (DICTIONARY, "DictionaryProvider"),
        (STRUCT_COLLECTIONS, "ItemsProvider"),
        ("\\$slice$", "SliceProvider"),
        ("\\$bounded$", "BoundedProvider"),
        ("\\$mask$", "MaskProvider"),
        ("\\$bfloat$", "BfloatProvider"),
        ("\\$union$", "UnionProvider"),
        ("\\$optional$", "OptionalProvider"),
        ("\\$niche$", "NicheProvider"),
        ("\\$some$", "SomeProvider"),
        ("\\$ref$", "ObjectProvider"),
        ("\\$closure$", "ClosureProvider"),
        ("\\$existential$", "ExistentialProvider"),
        ("\\$inline$", "InlineProvider"),
        ("\\$inline_(bounded[0-9]+|grow)$", "InlineArrayProvider"),
        ("\\$inline_value$", "InlineValueProvider"),
        ("\\$(generic|owned)$", "StructProvider"),
        ("\\$dynamic$", "DynamicProvider"),
    ]
    # A byte is a number, which lldb 18 shows as a character.
    run('type format add -w %s -f decimal I8' % CATEGORY)
    run('type format add -w %s -f unsigned U8' % CATEGORY)
    if sys.platform == "win32":
        # Only for a PDB, which names a String 'SableString *': lldb shows no
        # struct on one line that has a child with a provider.
        synthetics.append(("^SableString \\*$", "StringProvider"))
        synthetics.append(("\\$owned \\*$", "OwnedPointerProvider"))
        # A scalar is C's there: named back (SCALAR_NAMES), and a byte shown
        # as its number rather than as a character.
        synthetics.append((SCALARS, "ScalarProvider"))
        run('type format add -w %s -f decimal "signed char"' % CATEGORY)
        run('type format add -w %s -f unsigned "unsigned char"' % CATEGORY)
        # A Char is C's char32_t there, which lldb shows as U+0078 U'x'.
        run('type summary add -w %s -p -r -v -x "^char32_t$" -F %s.char_summary' % (CATEGORY, module))
    for regex, function, flags in summaries:
        run('type summary add -w %s -p -r %s -x "%s" -F %s.%s' % (CATEGORY, flags, regex, module, function))
    for regex, provider in synthetics:
        run('type synthetic add -w %s -p -r -x "%s" -l %s.%s' % (CATEGORY, regex, module, provider))
    run("type category enable %s" % CATEGORY)

    # A frame is named for the types its type parameters are, in a backtrace
    # and where the program stops, where the format has the function's name
    # (a format the user wrote without it is left alone).
    if hasattr(lldb.SBFrame, "GetDescriptionWithFormat"):
        shown = debugger.GetInternalVariableValue("frame-format", debugger.GetInstanceName())
        text = shown.GetStringAtIndex(0) if shown is not None and shown.GetSize() > 0 else ""
        text = text[1:-1] if len(text) > 1 and text.startswith('"') and text.endswith('"') else text
        if "${function.name-with-args}" in text:
            text = text.replace("${function.name-with-args}", "${script.frame:%s.frame_name}" % module)
            debugger.SetInternalVariable("frame-format", text, debugger.GetInstanceName())

    # From a PDB, 'finish' shows a function's result by C's type, '(long
    # long) $0 = 3': the format's ${thread.return-value} is printed without
    # the category's names. There it is shown as a variable is, '(Int) $0 = 3'.
    if sys.platform == "win32":
        shown = debugger.GetInternalVariableValue("thread-stop-format", debugger.GetInstanceName())
        text = shown.GetStringAtIndex(0) if shown is not None and shown.GetSize() > 0 else ""
        text = text[1:-1] if len(text) > 1 and text.startswith('"') and text.endswith('"') else text
        # Its newline as the setting shows it, escaped, or not.
        for returned in ("{\\nReturn value: ${thread.return-value}}", "{\nReturn value: ${thread.return-value}}"):
            if returned in text:
                text = text.replace(returned, "${script.thread:%s.return_value}" % module)
                debugger.SetInternalVariable("thread-stop-format", text, debugger.GetInstanceName())
                break

    # 'b Demo.describe' stops in every instance of a generic function. Its
    # DWARF name is the generic's, its linkage name the instance's, which a
    # backtrace shows; lldb matches a name taken whole against the linkage
    # name, so the plugin's 'b' finds such a name by a regular expression.
    run("command script add -o -f %s.break_command sable-break" % module)
    run("command alias b sable-break")

    # 'p' reads Sable: variables, fields, subscripts, arithmetic. lldb turns
    # 'p/x' into an option only a parsed command takes: '/x' is
    # 'dwim-print/x', or 'frame variable -f x'.
    run("command script add -o -f %s.expression_command sable-expr" % module)
    run("command alias p sable-expr")

    # And a program that debugs, as JSON.
    run("command script add -o -f %s.eval_command sable-eval" % module)
    run("command script add -o -f %s.async_command sable-async" % module)
    run("target stop-hook add -P %s.ConditionHook" % module)

    # 'b sable_will_throw' stops at every 'throw', where 'error' is what it throws.
    run("frame recognizer add -l %s.ThrowRecognizer -f false -x -s .* -n ^sable_will_throw$" % module)
    _map_library(debugger, run)

    # A function is found by its Sable name, 'b Demo.Point.length', which is
    # its whole DWARF name. With no language given, an lldb may read the name
    # as Swift's or C++'s would be and look up only what follows the last dot
    # ('length'), which no function is called; as C, the name is taken whole.
    # The compile unit's language is Sable's own, which lldb knows nothing
    # of: what 'p' passes on, and 'expression', are read as C. A language
    # the user chose is left alone.
    language =debugger.GetInternalVariableValue("target.language", debugger.GetInstanceName())
    if language is None or language.GetSize() == 0 or language.GetStringAtIndex(0) in ("", "unknown"):
        run("settings set target.language c")


# ---------------------------------------------------------------------------
# Breakpoints
# ---------------------------------------------------------------------------

# A function's Sable name, with no type arguments: 'Demo.describe', 'Demo.Box.get', 'Demo.V.+'.
SABLE_FUNCTION = re.compile(r"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)*\.([A-Za-z_]\w*|[-+*/%<>=!&|^~]+)$")


def break_pattern(name, symbols=False):
    """The regular expression 'b' sets a breakpoint by for a Sable function's name: each part with or without type arguments.

    From a PDB (symbols), lldb names a function by its public symbol, the
    name with 'sable.' before it. The arguments of the name's last part
    start with no sign: 'Demo.V.<<<Int>' is '<<', not '<'.
    """
    return "^" + ("(sable\\.)?" if symbols else "") + "(<.*>)?\\.".join(re.escape(part) for part in name.split(".")) + "(<[^<>=].*>)?$"


def break_command(debugger, command, result, internal_dict):
    """'b', as lldb's own, but for a function's Sable name: every instance of it, 'Demo.describe<Int>' and 'Demo.describe<T>' alike. With a condition after it, 'b main.sb:30 if name == other', which is read as Sable alone."""
    match = re.match(r"(?s)^\s*(\S.*?)\s+if\s+(\S.*?)\s*$", command)
    if match is None:
        _break(debugger, command, result)
        return
    try:
        _shallow(lambda: _parsed(match.group(2)))
    except SableExpressionError as error:
        result.SetError("error: no breakpoint is set, as its condition cannot be read, '%s': %s" % (match.group(2), error))
        return
    target = debugger.GetSelectedTarget()
    target = target if target.IsValid() else debugger.GetDummyTarget()
    before = {target.GetBreakpointAtIndex(i).GetID() for i in range(target.GetNumBreakpoints())}
    _break(debugger, match.group(1), result)
    for i in range(target.GetNumBreakpoints()):
        if target.GetBreakpointAtIndex(i).GetID() not in before:
            target.GetBreakpointAtIndex(i).SetCondition(_sable_condition(match.group(2)))


def _break(debugger, command, result):
    text = command.strip()
    bare = text[1:-1] if len(text) > 1 and text[0] == text[-1] and text[0] in "'\"" else text
    target = debugger.GetSelectedTarget()
    windows = "windows" in (target.GetTriple() or "")
    # From a PDB a function's symbol says type arguments, and shortens
    # names, its own way ('sable.Demo.describe$of$~L'): it is found by its
    # name as Sable writes it ('Demo.describe<String>'), and set by symbol.
    written = _function_names(target) if windows else {}
    exact = sorted(s for s, shown in written.items() if shown == bare)
    if exact:
        forwarded = "breakpoint set " + " ".join("--name '%s'" % s for s in exact)
    elif SABLE_FUNCTION.match(bare):
        pattern = break_pattern(bare, symbols=windows)
        named = re.compile(break_pattern(bare))
        symbols = sorted(s for s, shown in written.items() if named.match(shown))
        if symbols:
            pattern = "%s|^(%s)$" % (pattern, "|".join(re.escape(s) for s in symbols))
        forwarded = "breakpoint set --func-regex '%s'" % pattern
    else:
        forwarded = "_regexp-break " + command
    debugger.GetCommandInterpreter().HandleCommand(forwarded, result)


# ---------------------------------------------------------------------------
# Expressions
# ---------------------------------------------------------------------------
#
# 'p' reads an expression in Sable's syntax: variables, globals ('limit',
# 'Config.shared' for a type's static variable, 'Main.Config.shared'), fields
# ('line.from.x', 'pair.0', a class's, a union case's), subscripts of a list,
# a slice, an inline array or a dictionary ('numbers[1]', 'ages["ann"]'),
# '.count' and '.isEmpty' of those and of a string, optionals ('a?.b', 'a!',
# 'a?[i]', 'a ?? b', 'a == none'), literals, and arithmetic and comparison as Sable
# does them: both sides of one type, a literal taking the other side's, a
# result out of its type's range an error, as it would trap, '/' and '%'
# truncating toward zero. What it cannot read (a call, a cast, lldb's own
# '/x' or options, which end with a '--'), and what names a result or a
# register of lldb's ('$0', '$rip'), goes to lldb's 'dwim-print', as C.
# 'sable-expr' is the same command by its own name.
#
# 'sable-eval' reads the same expressions for a program, such as an editor's
# debugger: it answers in JSON, and hands nothing on. Neither runs any code
# of the program's, nor writes to it; and what an expression says that is
# not known here is an error, never a guess.

class SableExpressionError(Exception):
    pass


_TOKEN = re.compile(r"""\s*(?:
    (?P<number>0[xX][0-9a-fA-F][0-9a-fA-F_]*(?:(?:\.[0-9a-fA-F][0-9a-fA-F_]*)?[pP][+-]?[0-9][0-9_]*)?
        |0[bB][01][01_]*|0[oO][0-7][0-7_]*|[0-9][0-9_]*(?:\.[0-9][0-9_]*)?(?:[eE][+-]?[0-9][0-9_]*)?)
  | (?P<string>"(?:[^"\\]|\\.)*")
  | (?P<raw>(?P<hashes>\#+)"(?!""(?!(?P=hashes)))(?:(?!"(?P=hashes)).)*"(?P=hashes))
  | (?P<char>'(?:[^'\\]|\\u\{[0-9a-fA-F]+\}|\\.)')
  | (?P<name>[^\W\d]\w*|\$\w+)
  | (?P<op>===|!==|==|!=|<=|>=|&&|\|\||<<|>>|&\+|&-|&\*|\?\?|\?\.|\?\[|[-+*/%<>!()\[\].,&|^~])
)""", re.VERBOSE)

# Loosest first (spec/SYNTAX.md, "Expressions and operators").
_BINARY = [
    ("??",), ("||",), ("&&",), ("|",), ("^",), ("&",), ("==", "!="), ("<", "<=", ">", ">="),
    ("<<", ">>"), ("+", "-", "&+", "&-"), ("*", "/", "%", "&*"),
]

COMPARISONS = ("==", "!=", "<", "<=", ">", ">=")

# How much of a string an expression reads, at most: one longer is an error, not compared by its start.
WHOLE_STRING_LIMIT = 1 << 20

INTEGERS = {"Int": (64, True), "UInt": (64, False)}
for _bits in (8, 16, 32, 64, 128):
    INTEGERS["I%d" % _bits] = (_bits, True)
    INTEGERS["U%d" % _bits] = (_bits, False)
FLOATS = {"F16": "<e", "F32": "<f", "F64": "<d"}


def _tokens(text):
    tokens, at = [], 0
    while at < len(text):
        if text[at:].strip() == "":
            break
        match = _TOKEN.match(text, at)
        if match is None or match.end() == at:
            raise SableExpressionError("cannot read %r" % text[at:].strip())
        kind = match.lastgroup
        tokens.append((kind, match.group(kind)))
        at = match.end()
    return tokens


class _Number(object):
    """A number and its Sable type; a literal's is None, until it meets one that has one."""

    def __init__(self, value, type=None):
        self.value = value
        self.type = type


class _Char(object):
    def __init__(self, value):
        self.value = value


class _None(object):
    """The literal 'none'."""


class _Optional(object):
    """An optional made here: a dictionary's value for a key, 'a?.b'. Its type's name, and what it holds: None for none."""

    def __init__(self, type, held):
        self.type = type
        self.held = held


ESCAPES = {"n": "\n", "t": "\t", "r": "\r", "0": "\0", "\\": "\\", '"': '"', "'": "'"}


def _unescaped(text):
    """What a string or character literal's text stands for."""
    def one(match):
        if match.group(1):
            value = int(match.group(1), 16)
            if value > 0x10FFFF or 0xD800 <= value < 0xE000:
                raise SableExpressionError("'%s' is no character" % match.group(0))
            return chr(value)
        if match.group(2) not in ESCAPES:
            raise SableExpressionError("cannot read '%s' in a literal" % match.group(0))
        return ESCAPES[match.group(2)]
    return re.sub(r"(?s)\\(?:u\{([0-9a-fA-F]{1,8})\}|(.))", one, text)


def _number(text):
    """What a number literal's text stands for: an int, or a float."""
    digits = text.replace("_", "").lower()
    base = {"0x": 16, "0b": 2, "0o": 8}.get(digits[:2], 10)
    if base == 16 and "p" in digits or base == 10 and re.search("[.e]", digits):
        try:
            value = float.fromhex(digits) if base == 16 else float(digits)
        except OverflowError:
            value = float("inf")
        if math.isinf(value):
            raise SableExpressionError("%s is too large for an F64" % text)
        return value
    # Python refuses a decimal one of some thousand digits, which is none of Sable's either.
    if base == 10 and len(digits.lstrip("0")) > 39 or int(digits, 0 if base != 10 else 10) >> 128:
        raise SableExpressionError("%s is too large for an integer" % (text if len(text) <= 50 else text[:50] + "..."))
    return int(digits, 0 if base != 10 else 10)


class _Parser(object):
    """Expressions as trees: ('name', n), ('literal', v), ('member', e, n), ('chain', e, n), ('force', e), ('index', e, i), ('chainindex', e, i), ('unary', op, e), ('binary', op, a, b)."""

    def __init__(self, text):
        self.tokens = _tokens(text)
        self.at = 0

    def peek(self):
        return self.tokens[self.at] if self.at < len(self.tokens) else (None, None)

    def take(self, op=None):
        token = self.peek()
        if token[0] is None or op is not None and token != ("op", op):
            raise SableExpressionError("expected %s" % (repr(op) if op else "more"))
        self.at += 1
        return token

    def parse(self):
        tree = self.binary(0)
        if self.at != len(self.tokens):
            raise SableExpressionError("cannot read %r" % self.peek()[1])
        return tree

    def binary(self, level):
        if level == len(_BINARY):
            return self.unary()
        left = self.binary(level + 1)
        while self.peek()[0] == "op" and self.peek()[1] in _BINARY[level]:
            op = self.take()[1]
            # 'a ?? b ?? c' is 'a ?? (b ?? c)'; every other groups from the left.
            left = ("binary", op, left, self.binary(level if op == "??" else level + 1))
        return left

    def unary(self):
        if self.peek()[0] == "op" and self.peek()[1] in ("-", "!", "~"):
            return ("unary", self.take()[1], self.unary())
        return self.postfix()

    def postfix(self):
        tree = self.primary()
        while self.peek()[0] == "op" and self.peek()[1] in (".", "[", "!", "?.", "?["):
            op = self.take()[1]
            if op in (".", "?."):
                kind, text = self.take()
                if kind == "number" and re.match(r"^\d+\.\d+$", text):
                    # 'pair.0.1': the scanner took '0.1' for a number.
                    first, text = text.split(".")
                    tree = ("chain" if op == "?." else "member", tree, first)
                    op = "."
                elif kind not in ("name", "number") or kind == "number" and not text.isdigit():
                    raise SableExpressionError("expected a field's name after '%s'" % op)
                tree = ("chain" if op == "?." else "member", tree, text)
            elif op == "!":
                tree = ("force", tree)
            else:
                tree = ("index" if op == "[" else "chainindex", tree, self.binary(0))
                self.take("]")
        return tree

    def primary(self):
        kind, text = self.take()
        if kind == "number":
            return ("literal", _Number(_number(text)))
        if kind == "string":
            return ("literal", _unescaped(text[1:-1]))
        if kind == "raw":
            hashes = text.index('"')
            return ("literal", text[hashes + 1:-hashes - 1])
        if kind == "char":
            return ("literal", _Char(_unescaped(text[1:-1])))
        if kind == "name":
            if text in ("true", "false"):
                return ("literal", text == "true")
            if text == "none":
                return ("literal", _None())
            return ("name", text)
        if (kind, text) == ("op", "("):
            tree = self.binary(0)
            self.take(")")
            return tree
        raise SableExpressionError("cannot read %r" % text)


def _known(value, shown):
    """A value of the program's that can be read: past a $dynamic, which says where it is, as the type it has."""
    error = value.GetError()
    if not value.IsValid() or error is not None and error.Fail():
        raise SableExpressionError("%s cannot be read here: %s" % (shown, error.GetCString() if error is not None else "it is not known"))
    if _is_dynamic(value):
        view = DynamicView(value)
        if view.value is not None:
            return view.value
        if view.info is None or view.address == 0 or (view.text or "").startswith("<"):
            raise SableExpressionError("%s cannot be read: %s" % (shown, view.text or "it is not known"))
    return value


def _is_optional(value):
    """Whether a value of the program's is an optional."""
    if _is_dynamic(value):
        info = _dynamic_info(value)
        return info is not None and info.kind == OPTIONAL
    name = _sable_name(_raw(value).GetTypeName() or "")
    canonical = _canonical_name(value)
    if canonical.endswith(("$optional", "$some")):
        return True
    # '() -> Int?' is a closure; '(() -> Int)?' is an optional one.
    return name.endswith("?") and (not canonical.endswith("$closure") or re.match(r"^\(.* -> .*\)\?$", name) is not None)


def _named_unwrapped(value):
    """An optional reference that is one, by the type without the '?': its bits are the same."""
    name = value.GetTypeName() or ""
    # Of a function and 'any Error' in parentheses: '(() -> Int)?'.
    held = name[1:-2] if re.match(r"^\((.* -> .*|any Error)\)\?$", name) else name[:-1]
    sbtype = value.GetTarget().FindFirstType(held) if name.endswith("?") else None
    if sbtype is None or not sbtype.IsValid() or sbtype.GetCanonicalType() != value.GetType().GetCanonicalType():
        return value
    unwrapped = value.Cast(sbtype)
    return unwrapped if unwrapped.IsValid() and unwrapped.GetError().Success() else value


def _held(value, shown):
    """What an optional holds, itself or None for none; any other value, itself."""
    if isinstance(value, _Optional):
        return value.held
    if not isinstance(value, lldb.SBValue):
        return value
    value = _known(value, shown)
    if not _is_optional(value):
        return value
    raw = _raw(value)
    canonical = _canonical_name(value)
    if canonical.endswith("$some"):
        held = raw.GetChildMemberWithName("$some")
        return _provided(held) if held.GetValueAsUnsigned(0) != 0 else None
    if raw.GetType().GetCanonicalType().IsPointerType():
        return _named_unwrapped(value) if raw.GetValueAsUnsigned(0) != 0 else None
    if canonical.endswith("$ref"):
        return _named_unwrapped(value) if _object_address(value) != 0 else None
    if canonical.endswith("$closure"):
        return _named_unwrapped(value) if raw.GetChildMemberWithName("$function").GetValueAsUnsigned(0) != 0 else None
    case, payload = _active_case(value)
    if case not in ("none", "None", "Some"):
        raise SableExpressionError("%s holds no value of its type" % shown)
    if case != "Some":
        return None
    if payload is None:
        raise SableExpressionError("what %s holds is not described" % shown)
    return payload


def _whole_text(value, shown):
    """All of a String's text."""
    process, address = value.GetProcess(), _raw(value).GetValueAsUnsigned(0)
    if _metadata_name(process, address) != "String":
        raise SableExpressionError("%s holds no String" % shown)
    length = _word(process, address + 16)
    if length > WHOLE_STRING_LIMIT:
        raise SableExpressionError("%s is too long to read: %d bytes" % (shown, length))
    data = _read(process, address + 32, length)
    try:
        return data.decode("utf-8")
    except (AttributeError, UnicodeDecodeError):
        raise SableExpressionError("%s holds no String" % shown)


def _is_string(value):
    return _canonical_name(value) == "SableString *"


def _scalar(value, shown="the value"):
    """A value as one of this file's own, when it is a number (_Number), a Bool (bool), a Char (_Char) or a String (str); else the value."""
    if not isinstance(value, lldb.SBValue):
        return value
    value = _known(value, shown)
    if _is_optional(value):
        return value
    if _is_string(value):
        return _whole_text(value, shown)
    raw = _raw(value)
    canonical = raw.GetType().GetCanonicalType()
    if canonical.GetName() == "BF16$bfloat":
        return _Number(_bfloat(value), "BF16")
    if canonical.GetTypeClass() != lldb.eTypeClassBuiltin:
        return value
    size, basic = canonical.GetByteSize(), canonical.GetBasicType()
    error = lldb.SBError()
    data = raw.GetData().ReadRawData(error, 0, size) if size in (1, 2, 4, 8, 16) else None
    if data is None or error.Fail():
        raise SableExpressionError("%s cannot be read here" % shown)
    name = _type_name(raw)
    name = SCALAR_NAMES.get(name, name)
    if basic == lldb.eBasicTypeBool:
        if data[0] > 1:
            raise SableExpressionError("%s holds no Bool" % shown)
        return data[0] != 0
    if basic == lldb.eBasicTypeChar32 or name == "Char":
        code = int.from_bytes(data, "little")
        if code > 0x10FFFF or 0xD800 <= code < 0xE000:
            raise SableExpressionError("%s holds no Char" % shown)
        return _Char(chr(code))
    if basic in (lldb.eBasicTypeFloat, lldb.eBasicTypeDouble, lldb.eBasicTypeHalf):
        name = {2: "F16", 4: "F32", 8: "F64"}[size]
        return _Number(struct.unpack(FLOATS[name], data)[0], name)
    if basic in (lldb.eBasicTypeVoid, lldb.eBasicTypeLongDouble, lldb.eBasicTypeInvalid):
        return value
    signed = INTEGERS[name][1] if name in INTEGERS else bool(canonical.GetTypeFlags() & lldb.eTypeIsSigned)
    if name not in INTEGERS:
        name = "%s%d" % ("I" if signed else "U", 8 * size)
    return _Number(int.from_bytes(data, "little", signed=signed), name)


def _sequence(value, shown):
    """How many elements a list, a slice, an inline array, a dictionary or another collection has; None for any other value."""
    raw = _raw(value)
    canonical = _canonical_name(value)
    if _is_dynamic(value):
        view = DynamicView(value)
        if view.info.kind not in (ARRAY, SLICE):
            return None
        return int((view.text or "").split(" = ")[-1])
    if canonical.endswith("$list"):
        elements = _list_elements(value)
        count, marker = elements.count, elements.marker
    elif canonical.endswith("$slice"):
        _, _, count, marker = _slice_run(value)
    elif canonical.endswith("$bounded"):
        count = raw.GetChildMemberWithName("count").GetValueAsSigned(-1)
        marker = None if 0 <= count <= raw.GetChildMemberWithName("elements").GetNumChildren() else "<invalid count: %d>" % count
    elif canonical.endswith("$mask"):
        lanes = _mask_lanes(value)
        count, marker = len(lanes or []), None if lanes is not None else "<unreadable>"
    elif _is_inline_array(raw.GetType()):
        count, _ = _inline_count(raw.GetProcess(), raw.GetType(), raw.GetLoadAddress())
        marker = None if count is not None else "<unreadable>"
    elif re.match(DICTIONARY, canonical):
        marker = _list_elements(raw.GetChildMemberWithName("entries")).marker
        count = raw.GetChildMemberWithName("tally").GetValueAsSigned(0) & 0xFFFFFFFF
    elif raw.GetType().GetCanonicalType().GetTypeClass() == lldb.eTypeClassArray:
        count, marker = raw.GetNumChildren(), None
    else:
        collection = _collection(value)
        if collection is None:
            return None
        count, marker = collection.count, collection.marker
    if marker:
        raise SableExpressionError("%s cannot be read: %s" % (shown, marker))
    return count


def _child(value, name, shown):
    """A field of a value, through the formatters' children: a struct's, an object's, a case's payload."""
    value = _held(value, shown)
    if value is None:
        raise SableExpressionError("%s is none" % shown)
    if isinstance(value, lldb.SBValue):
        value = _known(value, shown)
    if isinstance(value, str) or isinstance(value, lldb.SBValue) and _is_string(value):
        if name == "count":
            # Counted in scalars, as the string's own count is.
            return _Number(len(value if isinstance(value, str) else _whole_text(value, shown)), "Int")
        if name == "isEmpty":
            return (value if isinstance(value, str) else _whole_text(value, shown)) == ""
        raise SableExpressionError("%s, a String, has no '%s' that can be read here" % (shown, name))
    if not isinstance(value, lldb.SBValue):
        raise SableExpressionError("%s has no field '%s'" % (shown, name))
    if re.match(r"^\$\d{1,9}$", name):
        # The child of that number, for one no field's name reaches.
        index = int(name[1:])
        if index >= value.GetNumChildren():
            raise SableExpressionError("%s has %d children" % (shown, value.GetNumChildren()))
        return value.GetChildAtIndex(index)
    if name in ("count", "isEmpty"):
        count = _sequence(value, shown)
        if count is not None:
            return _Number(count, "Int") if name == "count" else count == 0
    if _canonical_name(value).endswith("$ref"):
        summary = object_summary(value, None)
        if summary.startswith("<"):
            raise SableExpressionError("%s cannot be read: %s" % (shown, summary))
    if not _canonical_name(value).endswith(("$list", "$slice", "$bounded", "$closure", "$existential")):
        for i in range(min(value.GetNumChildren(), FIELD_LIMIT)):
            child = value.GetChildAtIndex(i)
            if child.GetName() == name:
                return child
    collection = _collection(value)
    if collection is not None and collection.fields.GetChildMemberWithName(name).IsValid():
        return _provided(collection.fields.GetChildMemberWithName(name))
    raise SableExpressionError("%s has no field '%s' (only what is stored can be read, not computed)" % (shown, name))


def _keyed_items(value):
    """The entries of what is subscripted by a key; None for any other value."""
    if re.match(DICTIONARY, _canonical_name(value)):
        return _dictionary_items(value)
    collection = _collection(value)
    return collection.items() if collection is not None and collection.by == "key" else None


def _is_indexed(value):
    """Whether what has elements is subscripted by their numbers."""
    collection = _collection(value)
    return collection is None or collection.by == "index"


def _subscript(value, index, shown):
    value = _held(value, shown)
    if value is None:
        raise SableExpressionError("%s is none" % shown)
    if not isinstance(value, lldb.SBValue):
        raise SableExpressionError("%s cannot be subscripted" % shown)
    value = _known(value, shown)
    count = _sequence(value, shown)
    if count is None:
        raise SableExpressionError("%s cannot be subscripted here" % shown)
    keyed = _keyed_items(value)
    if keyed is not None:
        held = re.match(r"^[\w.]+<(.*)>$", _type_name(value))
        for i in range(keyed.count):
            if _operate("==", _scalar(keyed.key(i), "a key"), index, "a key of %s == the subscript" % shown):
                found = keyed.value(i)
                return _Optional(_type_of(found) + "?", found)
        return _Optional(_last_argument(held.group(1)) + "?" if held else "none", None)
    if not _is_indexed(value):
        raise SableExpressionError("%s cannot be subscripted here" % shown)
    if not isinstance(index, _Number) or not isinstance(index.value, int) or index.type not in (None, "Int"):
        raise SableExpressionError("%s is subscripted by an Int" % shown)
    if index.value < 0 or index.value >= count:
        raise SableExpressionError("index %d out of range: %s has %d elements" % (index.value, shown, count))
    child = value.GetChildAtIndex(index.value)
    if not child.IsValid() or child.GetName() != "[%d]" % index.value:
        raise SableExpressionError("element %d of %s cannot be read here" % (index.value, shown))
    return child


def _last_argument(text):
    """The last of the types written 'String, (Int, Bool)[]'."""
    depth, start = 0, 0
    for i, ch in enumerate(text):
        if ch in "([<":
            depth += 1
        elif ch in ")]" or ch == ">" and text[i - 1] != "-":
            depth -= 1
        elif ch == "," and depth == 0:
            start = i + 1
    return text[start:].strip()


def _fits(value, type):
    """Whether an integer type has the number."""
    bits, signed = INTEGERS[type]
    return (-(1 << bits - 1) if signed else 0) <= value < 1 << (bits - 1 if signed else bits)


def _fitted(value, type, shown):
    """A number as its type holds it; an error where an integer type cannot."""
    if type is None or type in INTEGERS and isinstance(value, int):
        if isinstance(value, float):
            return _Number(value)
        if not _fits(value, type or "Int"):
            raise SableExpressionError("integer overflow: %s" % shown)
        return _Number(value, type)
    try:
        if type == "BF16":
            # The nearest whose bits are an F32's upper half, the even one of two.
            bits = struct.unpack("<I", struct.pack("<f", value))[0]
            if value == value and not math.isinf(value):
                bits += 0x7FFF + (bits >> 16 & 1)
            return _Number(struct.unpack("<f", struct.pack("<I", bits & 0xFFFF0000))[0], type)
        return _Number(struct.unpack(FLOATS[type], struct.pack(FLOATS[type], value))[0], type)
    except OverflowError:
        return _Number(float("inf") if value > 0 else float("-inf"), type)


def _paired(op, a, b, shown):
    """Two numbers as one type's: a literal is the other's."""
    if a.type is None and b.type is None:
        if isinstance(a.value, float) != isinstance(b.value, float):
            a, b = _Number(float(a.value)), _Number(float(b.value))
        return a, b
    kind = a.type or b.type
    if a.type is not None and b.type is not None and a.type != b.type:
        raise SableExpressionError("'%s' takes two of one type, not %s and %s: %s" % (op, a.type, b.type, shown))
    for one in (a, b):
        if kind in INTEGERS and (isinstance(one.value, float) or one.type is None and not _fits(one.value, kind)):
            raise SableExpressionError("%s is no %s: %s" % (one.value, kind, shown))
    return _fitted(a.value, kind, shown), _fitted(b.value, kind, shown)


def _operate(op, a, b, shown):
    """What an operator that takes both its sides comes to."""
    if op in ("==", "!="):
        return _equal(a, b, shown) == (op == "==")
    for one in (a, b):
        if isinstance(one, (_None, _Optional)) or isinstance(one, lldb.SBValue) and _is_optional(one):
            raise SableExpressionError("'%s' does not take an optional: %s" % (op, shown))
    if isinstance(a, bool) or isinstance(b, bool):
        raise SableExpressionError("'%s' does not take a Bool: %s" % (op, shown))
    if isinstance(a, str) and isinstance(b, str) and (op == "+" or op in COMPARISONS):
        return a + b if op == "+" else _compare(op, a, b)
    if isinstance(a, _Char) and isinstance(b, _Char) and op in COMPARISONS:
        return _compare(op, a.value, b.value)
    if not isinstance(a, _Number) or not isinstance(b, _Number):
        raise SableExpressionError("'%s' takes numbers: %s" % (op, shown))
    a, b = _paired(op, a, b, shown)
    kind, x, y = a.type, a.value, b.value
    if op in COMPARISONS:
        return _compare(op, x, y)
    if isinstance(x, float):
        if op == "/" and y == 0:
            result = float("nan") if x == 0 or x != x else float("inf") if (x > 0) == (math.copysign(1, y) > 0) else float("-inf")
        elif op == "%":
            result = float("nan") if y == 0 or math.isinf(x) else math.fmod(x, y)
        elif op in ("+", "-", "*", "/"):
            result = x + y if op == "+" else x - y if op == "-" else x * y if op == "*" else x / y
        else:
            raise SableExpressionError("'%s' takes integers: %s" % (op, shown))
        return _fitted(result, kind, shown)
    bits, signed = INTEGERS[kind or "Int"]
    if op in ("/", "%") and y == 0:
        raise SableExpressionError("division by zero: %s" % shown)
    if op in ("<<", ">>") and not 0 <= y < bits:
        raise SableExpressionError("shift out of range: %s" % shown)
    if op in ("&+", "&-", "&*", "<<"):
        result = x + y if op == "&+" else x - y if op == "&-" else x * y if op == "&*" else x << y
        result &= (1 << bits) - 1
        result -= 1 << bits if signed and result >> bits - 1 else 0
    elif op == "/":
        result = abs(x) // abs(y) * (1 if (x < 0) == (y < 0) else -1)
    elif op == "%":
        result = abs(x) % abs(y) * (1 if x >= 0 else -1)
    else:
        result = {"+": x + y, "-": x - y, "*": x * y, "&": x & y, "|": x | y, "^": x ^ y, ">>": x >> y if op == ">>" else 0}[op]
    return _fitted(result, kind, shown)


def _compare(op, a, b):
    return {"==": a == b, "!=": a != b, "<": a < b, "<=": a <= b, ">": a > b, ">=": a >= b}[op]


def _equal(a, b, shown):
    """Whether two values are equal, where that is known without running the program's own '=='."""
    optionals = [isinstance(v, (_None, _Optional)) or isinstance(v, lldb.SBValue) and _is_optional(v) for v in (a, b)]
    if any(optionals):
        if isinstance(a, _None) and not optionals[1] or isinstance(b, _None) and not optionals[0]:
            raise SableExpressionError("what is no optional is not compared with none: %s" % shown)
        a, b = [None if isinstance(v, _None) else _held(v, shown) for v in (a, b)]
        if a is None or b is None:
            return a is None and b is None
        return _equal(_scalar(a, shown), _scalar(b, shown), shown)
    if isinstance(a, bool) and isinstance(b, bool) or isinstance(a, str) and isinstance(b, str):
        return a == b
    if isinstance(a, _Char) and isinstance(b, _Char):
        return a.value == b.value
    if isinstance(a, _Number) and isinstance(b, _Number):
        a, b = _paired("==", a, b, shown)
        return a.value == b.value
    raise SableExpressionError("only numbers, Bools, Chars and Strings of one type are compared here: %s" % shown)


def _text(tree):
    kind = tree[0]
    if kind == "name":
        return tree[1]
    if kind == "literal":
        return _shown_literal(tree[1])
    if kind in ("member", "chain"):
        return "%s%s%s" % (_operand(tree[1]), "." if kind == "member" else "?.", tree[2])
    if kind == "force":
        return "%s!" % _operand(tree[1])
    if kind in ("index", "chainindex"):
        return "%s%s%s]" % (_operand(tree[1]), "[" if kind == "index" else "?[", _text(tree[2]))
    if kind == "unary":
        return "%s%s" % (tree[1], _operand(tree[2]) if tree[2][0] == "binary" else _text(tree[2]))
    return "%s %s %s" % tuple(_operand(t) if isinstance(t, tuple) and t[0] == "binary" else _text(t) if isinstance(t, tuple) else t for t in (tree[2], tree[1], tree[3]))


def _operand(tree):
    """An operand's text, in parentheses where it has an operator of its own."""
    return "(%s)" % _text(tree) if tree[0] in ("unary", "binary") else _text(tree)


def _shown_literal(value):
    if isinstance(value, _None):
        return "none"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, _Char):
        return "'\"'" if value.value == '"' else "'\\''" if value.value == "'" else "'%s'" % _quote(value.value)[1:-1]
    if isinstance(value, str):
        return _quote(value)
    return _shown_float(value) if isinstance(value.value, float) else str(value.value)


def _shown_float(number):
    """A float as Sable writes it: with the fewest digits that are it in its type, '0.1' for the F32 nearest to that."""
    value = number.value
    if number.type not in (None, "F64") and math.isfinite(value):
        for digits in range(9):
            shorter = float("%.*e" % (digits, value))
            if _fitted(shorter, number.type, "").value == value:
                return repr(shorter)
    return repr(value)


class _FrameScope(object):
    """The names a frame's code can use: its variables, the fields of its 'self', the program's globals."""

    def __init__(self, frame):
        self.frame = frame

    def lookup(self, name):
        value = self.frame.FindVariable(name)
        if value.IsValid():
            self._check_declared(value, name)
            return value
        if name == "error" and self.frame.GetFunctionName() == "sable_will_throw":
            value = thrown_error(self.frame)
            if value is not None:
                return value
        value = _field_of_self(self.frame.FindVariable("self"), name)
        if value is not None:
            return value
        value = self._global(name)
        if value is None:
            value = self._described_global(name)
        if value is None:
            raise SableExpressionError("no variable named '%s' here" % name)
        return value

    def qualified(self, path):
        """The global a dotted name says, 'Config.shared', by the end of its whole name; None for none, and where the name's start is a variable."""
        first = path.split(".")[0]
        if self.frame.FindVariable(first).IsValid() or _field_of_self(self.frame.FindVariable("self"), first) is not None:
            return None
        return self._global(path)

    def _global(self, name):
        """The global whose whole name ends in the name, one of the module the frame's function is in before another's; None for none."""
        target = self.frame.GetThread().GetProcess().GetTarget()
        named = _globals(target)
        found = [full for full in named if full == name or full.endswith("." + name)]
        symbol = self.frame.GetFunctionName() or ""
        module = (_function_names(target).get(symbol) or _unprefixed(symbol)).split(".")[0]
        found = [full for full in found if full.split(".")[0] == module] or found
        if len(found) > 1:
            raise _more_than_one(name, found)
        if not found:
            return None
        slot, sbtype = named[found[0]]
        address = _word(target.GetProcess(), slot)
        # The distance from the pointer, or, on Windows, the address (_ref).
        if address and "windows" not in (target.GetTriple() or ""):
            address = (slot + address) & 0xFFFFFFFFFFFFFFFF
        value = target.CreateValueFromAddress(name, lldb.SBAddress(address, target), sbtype) if address else None
        return value if value is not None and value.IsValid() else None

    def _described_global(self, name):
        """A global as the debug information alone has it, by its last part: an optimized program's."""
        found = self.frame.GetThread().GetProcess().GetTarget().FindGlobalVariables(name, ALL_MATCHES)
        if found.GetSize() > 1:
            value = self.frame.FindValue(name, lldb.eValueTypeVariableGlobal)
            # Two of one module, by their linkage names.
            names = {found.GetValueAtIndex(i).GetName() or "" for i in range(found.GetSize())}
            if not value.IsValid() or len(names) > 1:
                raise _more_than_one(name, names)
            return value
        return found.GetValueAtIndex(0) if found.GetSize() == 1 else None

    def _check_declared(self, value, name):
        """An error for a local the frame is not past the declaration of: what is there is no value of its."""
        if value.GetValueType() == lldb.eValueTypeVariableArgument:
            return
        declared, at = value.GetDeclaration(), self.frame.GetLineEntry()
        if not at.IsValid() or at.GetLine() == 0:
            return
        if not declared.IsValid() or declared.GetLine() == 0:
            self._check_line(name, self._declared_in_a_pdb(name), at)
            return
        if declared.GetFileSpec().GetFilename() != at.GetFileSpec().GetFilename():
            return
        # What a closure captured, or an async function was given, is
        # declared where the function is.
        function = self.frame.GetFunction()
        if function.IsValid() and declared.GetLine() == function.GetStartAddress().GetLineEntry().GetLine():
            return
        self._check_line(name, declared.GetLine(), at)

    def _check_line(self, name, line, at):
        """An error for a local declared on a line that the frame, which is at 'at', is not past, or not known to be."""
        if line < at.GetLine():
            return
        # A breakpoint and a step stop where the line's code begins; the call a caller's frame is in is further on.
        if line > at.GetLine() or self.frame.GetFrameID() == 0 and self.frame.GetPCAddress() == at.GetStartAddress():
            raise SableExpressionError("'%s' has no value yet: it is declared on line %d" % (name, line))
        if not self._is_past_declaration(name, at):
            raise SableExpressionError("'%s' may have no value yet: it is declared on line %d, which the frame is at" % (name, line))

    def _is_past_declaration(self, name, at):
        """Whether the code the frame is at, on the line that declares a local, comes after that has its value.

        No debugger says what in a line a local is declared by: its text does.
        What a 'for' or an 'if let' declares has its value in the body, what a
        statement does after the statement. DWARF has the frame's column; where
        there is none, a call on such a line is taken to be the body's.
        """
        try:
            with open(at.GetFileSpec().fullpath, encoding="utf-8") as file:
                text = next(text for number, text in enumerate(file, 1) if number == at.GetLine())
        except (OSError, TypeError, ValueError, StopIteration):
            return False
        # What a literal or a comment says is no code.
        text = re.sub(r'"(?:[^"\\\n]|\\.)*"|//.*', lambda quoted: ("x" if quoted.group()[0] == '"' else " ") * len(quoted.group()), text.rstrip("\n"))
        declared = re.search(r"\b(for|let|var)\b(?:(?!\b(?:let|var|in)\b)[^=;{])*?\b%s\b" % re.escape(name), text)
        if declared is None:
            return False
        before = text[:declared.start()].rstrip()
        bound = declared.group(1) == "for" or re.search(r"(\b(if|while|case|catch)|[,(])$", before) is not None and re.search(r"\bguard\b", before) is None
        body = re.search(r"(\{|=>)\s*(?=[^\s}])" if bound else r";\s*(?=[^\s}])", text[declared.end():])
        if body is None:
            return False
        column = at.GetColumn()
        return column > declared.end() + body.start() if column else bound

    def _declared_in_a_pdb(self, name):
        """The line a local is declared on, which a PDB's own record of it has no place for: the compiler keeps each function's, 'total@12', with the types. 0 where it is not known."""
        if self.frame.IsInlined():
            return 0
        kept = _types(self.frame.GetThread().GetProcess().GetTarget()).get("$lines." + (self.frame.GetFunctionName() or ""))
        lines = [int(m.GetName().rpartition("@")[2]) for m in kept.GetEnumMembers() if m.GetName().rpartition("@")[0] == name] if kept is not None else []
        # The innermost block that has one: the first declared in it.
        block = self.frame.GetBlock()
        while block.IsValid() and not any(v.GetName() == name for v in block.GetVariables(self.frame, True, True, False, lldb.eNoDynamicValues)):
            block = block.GetParent()
        if not block.IsValid() or block.GetNumRanges() == 0:
            return min(lines) if lines else 0
        start = min(block.GetRangeStartAddress(i).GetLineEntry().GetLine() for i in range(block.GetNumRanges()))
        return min([line for line in lines if line >= start], default=0)


def _more_than_one(name, found):
    whole = sorted(full for full in found if "." in full)
    return SableExpressionError("more than one global is named '%s'%s" % (name, ": " + ", ".join(whole) if whole else ""))


def _dotted(tree):
    """A tree that is names alone as they are written, 'Config.shared'; None for any other."""
    if tree[0] == "name":
        return tree[1]
    first = _dotted(tree[1]) if tree[0] == "member" else None
    return "%s.%s" % (first, tree[2]) if first is not None else None


def _field_of_self(value, name):
    """A field of the 'self' a method runs on, which its code names alone; None for none."""
    if not value.IsValid() or name.startswith("$"):
        return None
    if value.GetType().GetCanonicalType().IsPointerType() and not _is_string(value):
        value = value.Dereference()
    if _is_string(value) or _collection(value) is None and _sequence_or_none(value) is not None:
        return None
    try:
        return _child(value, name, "self")
    except SableExpressionError:
        return None


def _sequence_or_none(value):
    try:
        return _sequence(value, "self")
    except SableExpressionError:
        return 0


def evaluate(scope, tree):
    """What the expression's tree comes to in a scope: one of the program's values, or this file's own: a _Number, a bool, a _Char, a str, a _None or an _Optional."""
    kind = tree[0]
    if kind == "literal":
        return tree[1]
    if kind == "name":
        return scope.lookup(tree[1])
    if kind == "member":
        path = _dotted(tree)
        value = scope.qualified(path) if path is not None else None
        if value is not None:
            return value
        return _child(evaluate(scope, tree[1]), tree[2], _operand(tree[1]))
    if kind in ("chain", "chainindex"):
        held = _held(evaluate(scope, tree[1]), _operand(tree[1]))
        if held is None or isinstance(held, _None):
            return _None()
        found = _child(held, tree[2], _operand(tree[1])) if kind == "chain" else _subscript(held, _scalar(evaluate(scope, tree[2]), _text(tree[2])), _operand(tree[1]))
        return found if _is_an_optional(found, _text(tree)) else _Optional(_type_of(found) + "?", found)
    if kind == "force":
        base = evaluate(scope, tree[1])
        held = _held(base, _operand(tree[1]))
        if held is None or isinstance(held, _None):
            raise SableExpressionError("%s is none" % _operand(tree[1]))
        return held
    if kind == "index":
        base = evaluate(scope, tree[1])
        return _subscript(base, _scalar(evaluate(scope, tree[2]), _text(tree[2])), _operand(tree[1]))
    if kind == "unary":
        operand = _scalar(evaluate(scope, tree[2]), _text(tree[2]))
        op = tree[1]
        if op == "!":
            if not isinstance(operand, bool):
                raise SableExpressionError("'!' takes a Bool: %s" % _text(tree))
            return not operand
        if not isinstance(operand, _Number):
            raise SableExpressionError("'%s' takes a number: %s" % (op, _text(tree)))
        if op == "~":
            if isinstance(operand.value, float):
                raise SableExpressionError("'~' takes an integer: %s" % _text(tree))
            bits, signed = INTEGERS[operand.type or "Int"]
            return _Number(~operand.value if signed else operand.value ^ (1 << bits) - 1, operand.type)
        if operand.type in INTEGERS and not INTEGERS[operand.type][1]:
            raise SableExpressionError("'-' does not take a %s: %s" % (operand.type, _text(tree)))
        return _fitted(-operand.value, operand.type, _text(tree))
    op = tree[1]
    if op in ("&&", "||"):
        # The right side only where the left does not say, as in Sable.
        for side in (tree[2], tree[3]):
            value = _scalar(evaluate(scope, side), _text(side))
            if not isinstance(value, bool):
                raise SableExpressionError("'%s' takes Bools: %s" % (op, _text(tree)))
            if value == (op == "||"):
                break
        return value
    if op == "??":
        base = evaluate(scope, tree[2])
        if not _is_an_optional(base, _text(tree[2])):
            raise SableExpressionError("'??' takes an optional: %s" % _text(tree))
        held = None if isinstance(base, _None) else _held(base, _text(tree[2]))
        if held is None:
            return evaluate(scope, tree[3])
        try:
            # With an optional on the right, it is one.
            return base if _is_an_optional(evaluate(scope, tree[3]), _text(tree[3])) else held
        except SableExpressionError:
            return held
    return _operate(op, _scalar(evaluate(scope, tree[2]), _text(tree[2])), _scalar(evaluate(scope, tree[3]), _text(tree[3])), _text(tree))


def _is_an_optional(value, shown):
    """Whether what an expression came to is an optional: one of the program's, or one made here."""
    return isinstance(value, (_None, _Optional)) or isinstance(value, lldb.SBValue) and _is_optional(_known(value, shown))


def _result(scope, tree):
    """An expression's value to show: a literal's in the range of its type, one of the program's read."""
    value = evaluate(scope, tree)
    if isinstance(value, _Number) and value.type is None:
        return _fitted(value.value, "F64" if isinstance(value.value, float) else "Int", _text(tree))
    return _known(value, _text(tree)) if isinstance(value, lldb.SBValue) else value


def _type_of(value):
    """A value's type's name."""
    if isinstance(value, lldb.SBValue):
        name = _type_name(value)
        return SCALAR_NAMES.get(name, name) if not _is_string(value) or name.endswith("?") else "String"
    if isinstance(value, _Number):
        return value.type or ("F64" if isinstance(value.value, float) else "Int")
    if isinstance(value, _Optional):
        return value.type
    return "Bool" if isinstance(value, bool) else "Char" if isinstance(value, _Char) else "String" if isinstance(value, str) else "none"


def _shown(value, text):
    """A result as 'frame variable' shows one, named by the expression."""
    if isinstance(value, _Optional):
        if value.held is None:
            return "(%s) %s = none" % (value.type, text)
        if not isinstance(value.held, lldb.SBValue):
            return "(%s) %s" % (value.type, _shown_literal(value.held))
        if _ends_in_none(value.held):
            return "(%s) %s = %s" % (value.type, text, _some_text(value.held))
    held = value.held if isinstance(value, _Optional) else value
    if isinstance(held, lldb.SBValue):
        stream = lldb.SBStream()
        held.GetDescription(stream)
        description = stream.GetData() or ""
        name = held.GetName() or ""
        marker = ") %s = " % name
        at = description.find(marker)
        if at >= 0:
            shown = "(" + value.type if isinstance(value, _Optional) else description[:at]
            return shown + ") %s = " % text + description[at + len(marker):]
        return description
    if isinstance(value, _None):
        return "none"
    return "(%s) %s" % (_type_of(value), _shown_literal(value))


def _parsed(text):
    """An expression's tree."""
    return _Parser(text).parse()


def _shallow(work):
    """What the work on an expression comes to; an error for one that nests too deep to read, evaluate or write, as a sum of some thousand terms does."""
    try:
        return work()
    except RecursionError:
        raise SableExpressionError("the expression nests too deep")


def _names(tree):
    """The names an expression reads that are no field's."""
    left, names = [tree], []
    while left:
        tree = left.pop()
        if tree[0] == "name":
            names.append(tree[1])
        elif tree[0] != "literal":
            left += [part for part in tree[1:] if isinstance(part, tuple)]
    return names


def expression_command(debugger, command, result, internal_dict):
    """'p <expression>' in Sable's syntax; anything else, as lldb's 'dwim-print' reads it."""
    text = command.strip()
    frame = debugger.GetSelectedTarget().GetProcess().GetSelectedThread().GetSelectedFrame()
    tree = None
    # lldb's own options end with a '--': '-f x -- value', where '-value' is an expression.
    if text and not text.startswith("/") and not re.match(r"-.*\s--(\s|$)", text, re.DOTALL) and frame.IsValid():
        try:
            tree = _shallow(lambda: _parsed(text))
        except SableExpressionError:
            tree = None
    # A result of lldb's, '$0', or a register, '$rip'.
    if tree is None or any(name.startswith("$") and not frame.FindVariable(name).IsValid() for name in _names(tree)):
        interpreter = debugger.GetCommandInterpreter()
        forwarded = "dwim-print" if interpreter.CommandExists("dwim-print") else "expression --"
        # A format is part of lldb's command: 'dwim-print/x value'.
        interpreter.HandleCommand("%s%s%s" % (forwarded, "" if text.startswith("/") else " ", text), result)
        return
    try:
        result.AppendMessage(_shallow(lambda: _shown(_result(_FrameScope(frame), tree), text)))
        result.SetStatus(lldb.eReturnStatusSuccessFinishResult)
    except SableExpressionError as error:
        result.SetError("error: %s" % error)


# ---------------------------------------------------------------------------
# For a program that debugs: expressions as JSON (#1174)
# ---------------------------------------------------------------------------

def _count_of(value):
    """How many children a value is shown with."""
    if isinstance(value, _Optional):
        value = value.held
    if not isinstance(value, lldb.SBValue) or value.GetType().GetCanonicalType().IsPointerType():
        return 0
    return value.GetNumChildren()


def _value_text(value):
    """A value in a line: a summary, a scalar, or its fields'."""
    if isinstance(value, _Optional):
        return "none" if value.held is None else _some_text(value.held) if isinstance(value.held, lldb.SBValue) else _value_text(value.held)
    return _describe(value) if isinstance(value, lldb.SBValue) else _shown_literal(value)


def _json_value(value, expression):
    """What 'sable-eval' says of a value: its type and it, each as Sable writes them, how many children it has, and the expression that is it."""
    return {"expression": expression, "type": _type_of(value), "value": _value_text(value), "count": _count_of(value)}


def _json_children(value, tree, start, count):
    """Some of a value's children, as _json_value, each with its name."""
    # An optional's are those of what it holds.
    held = _held(value, _text(tree))
    if held is not value:
        tree = ("force", tree)
    value, children = held, []
    if value is None or not isinstance(value, lldb.SBValue):
        return children
    keyed, first = _keyed_items(value), {}
    for i in range(start, min(_count_of(value), start + count)):
        child = value.GetChildAtIndex(i)
        name = child.GetName() or "$%d" % i
        numbered = ("member", tree, "$%d" % i)
        path = numbered
        if keyed is not None:
            key = _scalar(keyed.key(i), "a key") if i < keyed.count else None
            if isinstance(key, (_Number, _Char, str)):
                path = ("force", ("index", tree, ("literal", key)))
        elif re.match(r"^\[\d+\]$", name):
            path = ("index", tree, ("literal", _Number(int(name[1:-1])))) if _sequence(value, "") is not None and _is_indexed(value) else numbered
        elif re.match(r"^(?:[^\W\d]\w*|\d+)$", name) and first.setdefault(name, i) == i:
            path = ("member", tree, name)
        children.append(dict({"name": name}, **_json_value(child, _text(path))))
    return children


def _options(command, flags):
    """A command's options, '--start 5', before what they are of: a number for each of the flags, and the rest."""
    values, rest = dict(flags), command.strip()
    while True:
        match = re.match(r"^--([a-z]+)[ =]([0-9]{1,9})(?:\s+|$)", rest)
        if match is None or match.group(1) not in values:
            return values, rest
        values[match.group(1)] = int(match.group(2))
        rest = rest[match.end():]


def _evaluated(scope, text, start, count):
    """What 'sable-eval' answers for an expression that has a value."""
    tree = _parsed(text)
    value = _result(scope, tree)
    answer = _json_value(value, text)
    answer["children"] = _json_children(value, tree, start, count)
    return answer


def eval_command(debugger, command, exe_ctx, result, internal_dict):
    """sable-eval [--start N] [--count N] [--call N] <expression>: an expression's value, in Sable's syntax, for a program to read.

    A line of JSON: {"expression", "type", "value", "count", "children"},
    where "count" is how many children the value has, and "children" those
    from N on, at most 100 or --count, each the same but for its own
    children, with its "name", and an "expression" that says it again (for
    its own children); or {"error"}, saying why there is no value. With
    --call, in that one of the calls 'sable-async --json' lists.

    It runs no code of the program's and changes nothing in it.
    """
    options, text = _options(command, {"start": 0, "count": 100, "call": -1})
    try:
        frame = exe_ctx.GetFrame()
        if not frame.IsValid():
            raise SableExpressionError("the program is not stopped in a frame")
        scope = _FrameScope(frame) if options["call"] < 0 else _call_scope(frame, options["call"])
        answer = _shallow(lambda: _evaluated(scope, text, options["start"], options["count"]))
    except SableExpressionError as error:
        answer = {"expression": text, "error": str(error)}
    result.AppendMessage(json.dumps(answer))
    result.SetStatus(lldb.eReturnStatusSuccessFinishResult)


# ---------------------------------------------------------------------------
# Breakpoints' conditions in Sable
# ---------------------------------------------------------------------------
#
# lldb reads a breakpoint's condition as C, which knows no 'box.items.count':
# it says so and stops. The hook, asked at each stop, then reads the
# condition as Sable, and has the program run on where it does not hold. It
# also writes the condition again, as one that C reads as true and that says
# the Sable one after it, for lldb not to say so at every hit; an editor
# that gives the condition that way itself, '1 // sable: name == "ann"', has
# it read as Sable alone, where C would read it too, and otherwise: C reads
# 'a == b' of two Strings, and holds it false, as it compares where they are;
# then there is no stop to ask at. 'b main.sb:30 if a == b' sets one so.

SABLE_CONDITION = "1 // sable: "


def _sable_condition(text):
    """A condition that lldb has read as Sable alone."""
    return SABLE_CONDITION + " ".join(text.split("\n"))


def _condition_holds(place, frame, stream):
    """Whether a breakpoint's, or its location's, condition holds as Sable, or is not for this to say; True, with why written out, where that is not known."""
    condition = place.GetCondition() or ""
    text = condition[len(SABLE_CONDITION):] if condition.startswith(SABLE_CONDITION) else condition
    try:
        tree = _shallow(lambda: _parsed(text))
    except SableExpressionError as error:
        if text != condition:
            stream.Print("stopped at a condition that cannot be read, '%s': %s\n" % (text, error))
        return True
    try:
        value = _shallow(lambda: _scalar(_result(_FrameScope(frame), tree), text))
        if not isinstance(value, bool):
            raise SableExpressionError("it is no Bool")
    except SableExpressionError as error:
        stream.Print("stopped at a condition that cannot be evaluated, '%s': %s\n" % (text, error))
        return True
    if text == condition:
        place.SetCondition(_sable_condition(text))
    return value


class ConditionHook(object):
    """Stops where a breakpoint's condition holds, read as Sable."""

    def __init__(self, target, extra_args, internal_dict=None):
        # The target is lldb's placeholder where the plugin was loaded before
        # the program was: a stop's own is asked instead.
        pass

    def handle_stop(self, exe_ctx, stream):
        target = exe_ctx.GetTarget()
        thread, frame = exe_ctx.GetThread(), exe_ctx.GetFrame()
        if not thread.IsValid() or not frame.IsValid() or thread.GetStopReason() != lldb.eStopReasonBreakpoint:
            return True
        numbers = [thread.GetStopReasonDataAtIndex(i) for i in range(thread.GetStopReasonDataCount())]
        for number, location in zip(numbers[0::2], numbers[1::2]):
            breakpoint = target.FindBreakpointByID(number)
            place = breakpoint.FindLocationByID(location) if breakpoint.IsValid() else None
            # A location's own condition is asked before its breakpoint's.
            if place is not None and not place.GetCondition():
                place = breakpoint
            if place is None or not place.GetCondition() or _condition_holds(place, frame, stream):
                return True
        return not numbers


# ---------------------------------------------------------------------------
# Thrown errors (#1186)
# ---------------------------------------------------------------------------

class ThrowRecognizer(object):
    """The error a 'throw' is about to throw, as the argument 'error' of the runtime function each calls first, sable_will_throw(address, metadata)."""

    # The registers of the first two arguments, by the target.
    REGISTERS = {("x86_64", True): ("rcx", "rdx"), ("x86_64", False): ("rdi", "rsi"), ("aarch64", True): ("x0", "x1"), ("aarch64", False): ("x0", "x1")}

    def get_recognized_arguments(self, frame):
        value = thrown_error(frame)
        return [value] if value is not None else []

    def should_hide(self, frame):
        """Whether a backtrace leaves the frame out: no. Some lldbs ask every recognizer, and write an error for one that has no answer (#6470)."""
        return False


def thrown_error(frame):
    """What is thrown, in a frame of sable_will_throw's: a value named 'error'; None where it is not known."""
    triple = frame.GetThread().GetProcess().GetTarget().GetTriple() or ""
    machine = triple.split("-")[0].replace("arm64", "aarch64")
    registers = ThrowRecognizer.REGISTERS.get((machine, "windows" in triple))
    if registers is None:
        return None
    # Past the scalar's provider, through which lldb 23 gives a register another number.
    address, metadata = [_raw(frame.FindRegister(name)) for name in registers]
    info = _type_info(address.GetProcess(), metadata.GetValueAsUnsigned(0))
    if info is None or not _readable(address.GetProcess(), address.GetValueAsUnsigned(0), info.size):
        return None
    target = address.GetTarget()
    sbtype = _find_type(target, info.name)
    # lldb keeps of a recognizer's value what is in the program's memory
    # alone, and so nothing of a $dynamic, which this would make.
    if sbtype is None or sbtype.GetByteSize() != info.size:
        return None
    if info.size == 0:
        # It makes no value of no bytes: where one would be.
        data = lldb.SBData.CreateDataFromUInt64Array(target.GetByteOrder(), target.GetAddressByteSize(), [address.GetValueAsUnsigned(0)])
        return address.CreateValueFromData("error", data, sbtype.GetPointerType())
    value = address.CreateValueFromAddress("error", address.GetValueAsUnsigned(0), sbtype)
    # 'any Error': what it holds.
    held = _existential_value(value)[1] if info.kind == EXISTENTIAL else None
    return held.Clone("error") if held is not None and not _is_dynamic(held) else value


# ---------------------------------------------------------------------------
# The callers of an async function (#1187)
# ---------------------------------------------------------------------------
#
# A call to an async function that is not finished has a frame in its task's
# memory: the object header, then the function that goes on with it
# ('Demo.work$resume'), one that drops it, and its state, the number of the
# await it was last suspended at. A task's frames are one after another, the
# outermost first (runtime/tasks.c, slab_frames); a running task's are on its
# thread's stack too, each called by the one before, and a waiting one's on
# none. sable_debug_tasks says where the program's tasks are and how each is
# laid out, and what a frame holds is said by the debug information: a type
# kept for each resume function by its symbol, '$frame.sable.Demo.work$resume',
# whose '$state' is an enumeration of the awaits, '<number> <line>:<column>',
# and whose other members are the parameters and the locals, 'total@2,3' for
# one in scope at awaits 2 and 3 (LlvmEmitterDebug.sb, asyncFrame).

TASK_LIMIT = 1 << 16
FRAME_CHAIN_LIMIT = 64


class Tasks(object):
    """The program's tasks, as runtime/tasks.c's sable_debug_tasks says to read them."""

    NAMES = ("version", "lists", "list_stride", "list_head", "next_alive", "parent", "waiters", "next_waiter", "group", "group_waiter", "serial",
             "suspended", "slab_top", "slab_chunk", "first_frames", "chunk_previous", "chunk_previous_top", "chunk_frames")

    def __init__(self, process):
        self.process = process
        self.target = process.GetTarget()
        data = None
        found = self.target.FindSymbols("sable_debug_tasks")
        for i in range(found.GetSize()):
            address = found.GetContextAtIndex(i).GetSymbol().GetStartAddress().GetLoadAddress(self.target)
            if address != lldb.LLDB_INVALID_ADDRESS:
                data = _read(process, address, 4 * len(self.NAMES) + 16)
                break
        if data is None:
            raise SableExpressionError("the program has no Sable runtime with tasks")
        for name, value in zip(self.NAMES, struct.unpack_from("<%di" % len(self.NAMES), data)):
            setattr(self, name, value)
        self.program_task, self.alive = struct.unpack_from("<2Q", data, 4 * len(self.NAMES))
        if self.version != 1:
            raise SableExpressionError("the program's runtime is of another version than this plugin: its tasks are laid out as %d says" % self.version)

    def all(self):
        """Each task not yet freed, the program's own first."""
        yield self.program_task
        seen = 0
        for i in range(min(self.lists, 1024)):
            task = _word(self.process, self.alive + i * self.list_stride + self.list_head)
            while task != 0 and seen < TASK_LIMIT:
                yield task
                seen += 1
                task = _word(self.process, task + self.next_alive)

    def number(self, task):
        """How many tasks were spawned before it; -1 for the program's own."""
        return -1 if task == self.program_task else struct.unpack("<q", struct.pack("<Q", _word(self.process, task + self.serial)))[0]

    def frames(self, task):
        """The addresses of its calls' frames, the outermost first."""
        chunks = []
        chunk = _word(self.process, task + self.slab_chunk)
        while chunk != 0 and len(chunks) < FRAME_CHAIN_LIMIT:
            chunks.append(chunk)
            chunk = _word(self.process, chunk + self.chunk_previous)
        regions = [task + self.first_frames] + [chunk + self.chunk_frames for chunk in reversed(chunks)]
        ends = [_word(self.process, chunk + self.chunk_previous_top) for chunk in reversed(chunks)] + [_word(self.process, task + self.slab_top)]
        frames = []
        for at, end in zip(regions, ends):
            while at < end and len(frames) < TASK_LIMIT:
                header = _read(self.process, at, 40)
                size = struct.unpack_from("<I", header, 8)[0] if header is not None else 0
                if size < 40:
                    break
                frames.append(at)
                at += (size + 15) & ~15
        return frames

    def awaiting(self, task):
        """The task that waits for this one, or for the group it is in, and True; else the one that spawned it, and False; 0 for none."""
        waiter = _word(self.process, task + self.waiters)
        if waiter > 1:
            return waiter, True
        group = _word(self.process, task + self.group)
        if group > 1:
            waiter = _word(self.process, group + self.group_waiter)
            if waiter > 1:
                return waiter, True
        return _word(self.process, task + self.parent), False


def _unboxed(child):
    """A variable that a closure captured to change it is in a box: what that holds; any other as it is."""
    if _canonical_name(child).startswith(("Box$of$", "Box<")) and _object_address(child) != 0:
        return _object_body(child).GetChildMemberWithName("value")
    return child


class AsyncCall(object):
    """A call to an async function that is not finished: its function, where it is, and its variables."""

    def __init__(self, target, address, native=None, suspended=True):
        self.target = target
        self.address = address
        self.native = native      # its frame on a thread's stack; None for one that is on none
        self.suspended = suspended  # whether its task waits; where one another thread runs is is not in its frame
        self.innermost = False    # whether it runs, rather than waits for a call
        process = target.GetProcess()
        resume = target.ResolveLoadAddress(_word(process, address + 16))
        self.function = resume.GetFunction()
        symbol = _function_name_at(target, resume)
        self.name = symbol.split("$resume")[0]
        self.body = "$task.run" in symbol
        sbtype = _find_type(target, "$frame." + (resume.GetSymbol().GetName() or ""))
        self.value = target.CreateValueFromAddress("$frame", lldb.SBAddress(address, target), sbtype) if sbtype is not None else None
        self.awaits = self._awaits()
        self.state = struct.unpack("<q", struct.pack("<Q", _word(process, address + 32)))[0]
        self.file = self.function.GetStartAddress().GetLineEntry().GetFileSpec() if self.function.IsValid() else None
        self.line = self.column = 0
        if native is not None:
            at = native.GetLineEntry()
            self.line, self.column = at.GetLine(), at.GetColumn()
            if at.IsValid():
                self.file = at.GetFileSpec()
            # Calling, it is at an await, which its state may not say yet: it
            # does once the call has not finished at once.
            here = [k for k, place in self.awaits.items() if place[0] == self.line]
            self.states = [k for k in here if self.column == 0 or self.awaits[k][1] == self.column] or here
            if self.states and not self.column:
                self.column = self.awaits[self.states[0]][1] if len(self.states) == 1 else 0
        elif not suspended:
            self.states = []
        else:
            self.line, self.column = self.awaits.get(self.state, (0, 0))
            self.states = [self.state] if self.state in self.awaits else []

    def _awaits(self):
        """Where each await is, by its number: a line and a column."""
        if self.value is None:
            return {}
        places = {}
        for member in self.value.GetChildMemberWithName("$state").GetType().GetEnumMembers():
            match = re.match(r"^(\d+) (\d+):(\d+)$", member.GetName() or "")
            if match:
                places[int(match.group(1))] = (int(match.group(2)), int(match.group(3)))
        return places

    def variables(self):
        """Its parameters, and its locals in scope that have their value, the innermost of each name."""
        if self.innermost and self.native is not None:
            named, scope = {}, _FrameScope(self.native)
            for variable in self.native.GetVariables(True, True, False, True):
                name = variable.GetName() or ""
                if name.startswith("$") or name in named:
                    continue
                try:
                    named[name] = scope.lookup(name)
                except SableExpressionError:
                    pass
            return list(named.values())
        if self.value is None:
            return []
        named = {}
        for i in range(self.value.GetNumChildren()):
            child = self.value.GetChildAtIndex(i)
            name, _, states = (child.GetName() or "").partition("@")
            if name.startswith("$") or states and not (self.states and all(str(k) in states.split(",") for k in self.states)):
                continue
            child = _unboxed(child)
            if (child.GetType().GetCanonicalType().GetName() or "").endswith("$indirect"):
                child = self._indirect(child)
            if child is not None and child.IsValid():
                named[name] = child.Clone(name)
        # What a closure captured, where the closure's context has it: a local of the same name hides it.
        captures = self.value.GetChildMemberWithName("$captures")
        if captures.IsValid() and captures.GetValueAsUnsigned(0) != 0:
            captured = captures.Dereference()
            for i in range(captured.GetNumChildren()):
                child = _unboxed(captured.GetChildAtIndex(i))
                name = captured.GetChildAtIndex(i).GetName() or ""
                if name not in named and child.IsValid():
                    named[name] = child.Clone(name)
        return list(named.values())

    def _indirect(self, child):
        """A value whose type a type parameter is: at an address, its type's metadata in the frame too."""
        name = child.GetType().GetName() or ""
        metadata = self.value.GetChildMemberWithName("$metadata." + name)
        info = _type_info(child.GetProcess(), metadata.GetValueAsUnsigned(0)) if metadata.IsValid() else None
        address = child.GetChildMemberWithName("$address").GetValueAsUnsigned(0)
        return _value_at(child, "value", address, info) if info is not None and address != 0 else None


class _CallScope(object):
    """The names in scope where a suspended call is."""

    def __init__(self, call):
        self.call = call
        self.named = {v.GetName(): v for v in call.variables()}

    def lookup(self, name):
        found = self.named.get(name)
        if found is None:
            found = _field_of_self(self.named.get("self", lldb.SBValue()), name)
        if found is None:
            raise SableExpressionError("no variable named '%s' in %s where it is suspended" % (name, self.call.name))
        return found

    def qualified(self, path):
        return None


def _function_name_at(target, address):
    """The name of the function at an address, as Sable writes it."""
    symbol = address.GetSymbol().GetName() or ""
    written = _function_names(target).get(symbol)
    name = written or address.GetFunction().GetName() or symbol
    return _unprefixed(name)


def async_calls(thread):
    """The async calls the thread's code is in, the innermost first: those of the task it runs, then those of the task that waits for that one, and so on.

    A list of tasks, each its number, how it comes to be here ("running",
    "awaiting" the one before, or "spawned" it), and its calls. A task that
    spawned it may run on another thread, or be about to: where its calls
    are is then on that thread's stack, and not said here.
    """
    tasks = Tasks(thread.GetProcess())
    target = tasks.target
    task, native = _running_task(tasks, thread)
    listed, seen, relation = [], set(), "running"
    while task > 1 and task not in seen and len(listed) < FRAME_CHAIN_LIMIT:
        seen.add(task)
        waits = relation != "running" and (_read(tasks.process, task + tasks.suspended, 4) or b"") not in (b"", bytes(4))
        calls = [AsyncCall(target, address, native.get(address), waits) for address in reversed(tasks.frames(task))]
        if relation == "running" and calls:
            calls[0].innermost = True
        listed.append((tasks.number(task), relation, calls))
        task, waits = tasks.awaiting(task)
        relation = "awaiting" if waits else "spawned"
    return listed


def _running_task(tasks, thread):
    """The task the thread runs, and its calls' frames on the thread's stack, by their frames' addresses.

    The calls are on the stack in the order they are in the task's memory,
    the outermost first, each a function that is given its frame's address
    and has it on the stack or in a register: no other task that is not
    suspended has these functions and those addresses.
    """
    # The function each frame on the stack is in, by where it starts: the resume functions', from the outermost.
    stack = [f for f in thread if not f.IsInlined()]
    stack.reverse()
    native = [(f, f.GetSymbol().GetStartAddress().GetLoadAddress(tasks.target)) for f in stack if "$resume" in (f.GetSymbol().GetName() or "")]
    if not native:
        raise SableExpressionError("the thread runs no async function here")
    process, held = tasks.process, set()
    for i, frame in enumerate(stack):
        if "$resume" not in (frame.GetSymbol().GetName() or ""):
            continue
        end = stack[i - 1].GetSP() if i > 0 else frame.GetSP() + 4096
        data = _read(process, frame.GetSP(), min(end - frame.GetSP(), 1 << 20) & ~7) if end > frame.GetSP() else None
        held.update(struct.unpack("<%dQ" % (len(data) // 8), data) if data else ())
        for group in frame.GetRegisters():
            if "general" in (group.GetName() or "").lower():
                held.update(_raw(register).GetValueAsUnsigned(0) for register in group)
    found = []
    for task in tasks.all():
        suspended = _read(process, task + tasks.suspended, 4)
        if suspended is None or suspended != b"\0\0\0\0":
            continue
        frames = tasks.frames(task)
        matched = {}
        for address, (frame, start) in zip(frames, native):
            if _word(process, address + 16) != start or address not in held:
                break
            matched[address] = frame
        if len(matched) == len(native):
            found.append((task, matched))
    if len(found) != 1:
        raise SableExpressionError("which task the thread runs is not known" if found else "the task the thread runs is not found")
    return found[0]


def _call_scope(frame, number):
    """The scope of the call 'sable-async' gives the number."""
    calls = [call for _, _, calls in async_calls(frame.GetThread()) for call in calls]
    if number >= len(calls):
        raise SableExpressionError("there is no async call %d" % number)
    return _CallScope(calls[number])


def async_command(debugger, command, exe_ctx, result, internal_dict):
    """sable-async [--json]: the calls of async functions the selected thread is in, the innermost first, across tasks.

    A thread's stack has the calls of the task it runs; whoever awaits that
    task is suspended, on no stack. This lists both, each with the line it is
    at. With --json, for a program to read, a line: {"tasks"}, each {"task":
    its number, -1 for the program's own, "relation": "running", "awaiting"
    the one before or "spawned" it, "calls"}, each {"call": its number, for
    'sable-eval --call', "function", "file", "line", "column", "suspended",
    "variables": as sable-eval says a value}; or {"error"}.

    It runs no code of the program's and changes nothing in it.
    """
    as_json = command.strip() == "--json"
    try:
        thread = exe_ctx.GetThread()
        if not thread.IsValid():
            raise SableExpressionError("the program is not stopped in a thread")
        listed = async_calls(thread)
    except SableExpressionError as error:
        if as_json:
            result.AppendMessage(json.dumps({"error": str(error)}))
        else:
            result.SetError("error: %s" % error)
        return
    number, tasks, lines = 0, [], []
    for task, relation, calls in listed:
        name = "the program's own task" if task < 0 else "task %d" % task
        lines.append(name + {"running": ", running:", "awaiting": ", which awaits it:", "spawned": ", which spawned it:"}[relation])
        described = []
        for call in calls:
            suspended = not call.innermost and (call.native is not None or call.suspended)
            path = call.file.fullpath if call.file is not None and call.file.IsValid() else None
            if as_json:
                described.append({
                    "call": number, "function": call.name, "file": path, "line": call.line, "column": call.column, "suspended": suspended,
                    "variables": [dict({"name": v.GetName()}, **_json_value(v, v.GetName())) for v in call.variables()]})
            elif not call.body:
                place = " at %s:%d" % (call.file.GetFilename(), call.line) if path and call.line else "" if suspended or call.innermost else ", which is not suspended"
                lines.append("  %d: %s%s" % (number, call.name, place))
            number += 1
        tasks.append({"task": task, "relation": relation, "calls": described})
    result.AppendMessage(json.dumps({"tasks": tasks}) if as_json else "\n".join(lines))
    result.SetStatus(lldb.eReturnStatusSuccessFinishResult)


# ---------------------------------------------------------------------------
# The standard library's files (#1188)
# ---------------------------------------------------------------------------

# What the DWARF names the directory the library's files are written out in, on every machine.
LIBRARY_ROOT = "/sable-library"


def _map_library(debugger, run):
    """Has lldb look for the library's files, which the DWARF names by a directory no machine has, where 'sable' writes them out."""
    home = os.environ.get("SABLE_HOME") or os.path.join(os.path.expanduser("~"), ".sable")
    sources = os.path.join(home, "sources")
    shown = debugger.GetInternalVariableValue("target.source-map", debugger.GetInstanceName())
    mapped = [shown.GetStringAtIndex(i) or "" for i in range(shown.GetSize())] if shown is not None else []
    if not any(LIBRARY_ROOT[1:] in text for text in mapped):
        run('settings append target.source-map "%s" "%s"' % (LIBRARY_ROOT, sources.replace("\\", "\\\\").replace('"', '\\"')))


def __lldb_init_module(debugger, internal_dict):
    _register(debugger, __name__)
