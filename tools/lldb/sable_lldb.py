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
src/Sable.CodeGen/LlvmEmitter.Debug.cs): every Sable type that needs help to
read well is a typedef named as Sable names it, over a type whose name ends
in a suffix saying what kind of thing it is:

    String          -> SableString *          header, length, count, bytes
    T[]             -> T[]$list               $buffer -> header, count, capacity, elements (null when empty)
    T[:]            -> T[:]$slice             $array (a T[], the buffer viewed), start, count
    class C         -> C$ref                  $object -> header, then the fields
    union U         -> U$union                $tag (an enumeration of the cases), $payload (a C union)
    T?              -> T?$optional            the same; an optional class is the reference, null for none
    (A) -> R        -> (A) -> R$closure       $function, $context
    any P           -> any P$existential      box (the value, in an any$box$of$T), type (its metadata), a witness table per protocol
    M.Holder<T>     -> M.Holder<T>$generic    a struct of unspecialised code's: its fields
    T, T?, (T, Int) -> SableValue$dynamic     in unspecialised code: $address (where it is), $metadata (its type's)
    @inline_layout  -> S$inline               $block -> header, length, capacity, fields (the fixed-size ones, packed)
                                              then $varying: the variable-size ones, each where the last ends
    T[k]            -> T[k]                   a C array of k, where the value is (lldb's own)
    T[..k]          -> T[..k]$bounded         count, elements (a C array of k, the first count of them elements)

It also replaces two commands: 'b Demo.describe' stops in every instance of
a generic function ('Demo.describe<Int>', 'Demo.describe<T>'), and 'p' reads
an expression in Sable's syntax (variables, fields, subscripts, arithmetic),
handing what it cannot read to lldb's own. At a breakpoint on
'sable_will_throw', where each 'throw' of a build with debug information
stops, 'error' is what is thrown. The standard library's files are found where
'sable' writes them out.

The formatters match those names by regular expression, so they work with
any lldb that runs Python (no recognizer functions needed), and they read
the runtime's layouts (runtime/*.c) directly.

A value whose type only its metadata knows (#297) — one unspecialised code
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

import os
import re
import struct
import sys

import lldb

CATEGORY = "sable"

# How much of a string is read, at most.
STRING_LIMIT = 1024

# What a sane record has, at most: a type's name in bytes, its fields or
# cases, its type arguments, and the bytes a value of it takes.
NAME_LIMIT = 2048
FIELD_LIMIT = 1024
SIZE_LIMIT = 1 << 32

# How many of a dictionary's entries are looked at, and how deep a summary goes.
ENTRY_LIMIT = 4096
ARGUMENT_LIMIT = 256
DEPTH_LIMIT = 12

# What a dictionary's type is called: '[Key: Value]' is Sable.Core's
# Dictionary, a struct of its entries (in the order the keys
# were added, a hole where one was removed) and its table: the index's 2^n
# slots, then the entries' hashes, a hole's not negative.
DICTIONARY = "^Sable\\.Core\\.Dictionary<.*>$"



# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------

def _canonical_name(valobj):
    return valobj.GetType().GetCanonicalType().GetName() or ""


def _raw(valobj):
    """The value as DWARF describes it, past any synthetic children."""
    raw = valobj.GetNonSyntheticValue()
    return raw if raw.IsValid() else valobj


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


def _metadata_name(process, object_address):
    """The type name in an object's metadata: what it dynamically is; None when it is no object."""
    metadata = _word(process, object_address)
    if metadata == 0:
        return None
    key = (process.GetUniqueID(), metadata)
    if key not in _name_cache:
        name = _read_cstring(process, _word(process, metadata + 8))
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
    # Looked for in the program and the Sable libraries it has loaded alone:
    # asked of the whole target, lldb also searches the system's Swift
    # libraries, and tries to load Swift for them.
    executable = target.FindModule(target.GetExecutable())
    modules = [executable] + [m for m in (target.GetModuleAtIndex(i) for i in range(count)) if m != executable and _is_sable(m)]
    for module in modules:
        if not module.IsValid():
            continue
        holders = module.FindGlobalVariables(target, "sable.debug.types", 1 << 20)
        for i in range(holders.GetSize()):
            sbtype = holders.GetValueAtIndex(i).GetType()
            for j in range(sbtype.GetNumberOfFields()):
                field = sbtype.GetFieldAtIndex(j)
                if field.GetName() not in types:
                    types[field.GetName()] = field.GetType().GetPointeeType()
    _type_cache[key] = (count, types)
    return types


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


def _ref(field_address, bits):
    """A record's pointer to data (SableRef, runtime/objects.c), read: the distance from its field, as macOS and Linux keep it, or the address, as Windows does; 0 for none."""
    if not bits:
        return 0
    return bits if _absolute_refs else (field_address + bits) & 0xFFFFFFFFFFFFFFFF


class TypeInfo(object):
    """A SableTypeMetadata, read and checked."""

    def __init__(self, process, address, record, name):
        (self.kind, self.field_count, fields, _, _, _, self.size, self.alignment,
         self.stride, self.flags, _, self.argument_count, arguments, obj) = record
        self._fields = _ref(address + 16, fields)
        self._arguments = _ref(address + 96, arguments)
        self.object = _ref(address + 104, obj)
        self.process = process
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
                name, type_name, sbtype = _ref(at, name), _ref(at + 8, type_name), _ref(at + 32, sbtype)
                fields.append((_read_cstring(self.process, name) or str(i), _read_cstring(self.process, type_name) or "", offset, sbtype))
            self._field_list = fields if all(0 <= f[2] < SIZE_LIMIT for f in fields) else []
        return self._field_list

    def arguments(self):
        if self._argument_list is None:
            data = _read(self.process, self._arguments, 8 * self.argument_count) if self.argument_count else b""
            self._argument_list = [_ref(self._arguments + 8 * i, bits) for i, bits in enumerate(struct.unpack("<%dQ" % self.argument_count, data))] if data is not None else []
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
    text = _read_cstring(process, _ref(address + 40, name))
    if text is None:
        return None
    info = TypeInfo(process, address, record, text)
    _info_cache[key] = info
    return info


def _object_info(process, object_address):
    """The type metadata of an object's class; None for no object, and for the runtime's own objects."""
    metadata = _word(process, object_address)
    info = _type_info(process, _word(process, metadata + 64)) if metadata else None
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
    """What each type parameter of an unspecialised frame is, by name: {"T": "Int"}; empty for any other frame."""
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
KIND_SUFFIX = re.compile(r"\$(list|slice|bounded|ref|union|optional|some|closure|existential|inline|generic)$")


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
    """A frame's function and its arguments, as '${function.name-with-args}' gives them, with an unspecialised one's type arguments.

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
        # A function with no type arguments in its name: an initialiser's body, a closure.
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


def _describe(value):
    """A short text for any value: its summary, its scalar, or its children's."""
    global _depth
    if not value or not value.IsValid():
        return "?"
    if _depth >= DEPTH_LIMIT:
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
        elif ord(ch) < 0x20:
            out.append("\\u{%x}" % ord(ch))
        else:
            out.append(ch)
    out.append('"')
    return "".join(out)


# ---------------------------------------------------------------------------
# String
# ---------------------------------------------------------------------------

def string_text(valobj):
    """The text of a String value, or None if it cannot be read."""
    address = _raw(valobj).GetValueAsUnsigned(0)
    if address == 0:
        return None
    process = valobj.GetProcess()
    if _metadata_name(process, address) != "String":
        return None
    length = _word(process, address + 16)
    data = _read(process, address + 32, min(length, STRING_LIMIT)) if length <= 1 << 32 else None
    if data is None:
        return None
    text = data.decode("utf-8", "replace")
    return text + ("..." if length > STRING_LIMIT else "")


def string_summary(valobj, internal_dict):
    text = string_text(valobj)
    if text is None:
        address = _raw(valobj).GetValueAsUnsigned(0)
        return "<null>" if address == 0 else "<invalid string at 0x%x>" % address
    return _quote(text)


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

        # Their type, as the DWARF has it; in unspecialised code, as the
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
    tag = raw.GetChildMemberWithName("$tag")
    case = tag.GetValue()
    if case is None or not any(m.GetName() == case for m in tag.GetType().GetEnumMembers()):
        return None, None
    payload = raw.GetChildMemberWithName("$payload").GetChildMemberWithName(case)
    return case, payload if payload.IsValid() else None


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
    return (name.startswith("(") and not name.endswith("$closure")) or name.endswith("$case")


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


def optional_summary(valobj, internal_dict):
    case, payload = _active_case(valobj)
    if case is None:
        return "<invalid case>"
    return "none" if case != "Some" else _describe(payload)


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

def _dictionary_entries(value):
    """A dictionary's values, in the order their keys were added, each named by its key."""
    raw = _raw(value)
    elements = _list_elements(raw.GetChildMemberWithName("entries"))
    table = _list_elements(raw.GetChildMemberWithName("table"))
    base = table.count & (table.count << 1)
    children = []
    for i in range(min(elements.count, ENTRY_LIMIT)):
        hash = table.child("[%d]" % (base + i), base + i)
        entry = elements.child("[%d]" % i, i)
        if hash is None or entry is None or hash.GetValueAsSigned(0) >= 0:
            continue
        key = _describe(entry.GetChildMemberWithName("key"))
        children.append(entry.GetChildMemberWithName("value").Clone("[%s]" % key))
    return children


class DictionaryProvider(object):
    """A dictionary's values as children, each named by its key: ["ann"] = 31."""

    def get_type_name(self):
        return _type_name(self.valobj)

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self.children = []

    def update(self):
        self.children = _dictionary_entries(self.valobj)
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


def dictionary_summary(valobj, internal_dict):
    raw = _raw(valobj)
    marker = _list_elements(raw.GetChildMemberWithName("entries")).marker
    return marker or "count = %d" % (raw.GetChildMemberWithName("tally").GetValueAsSigned(0) & 0xFFFFFFFF)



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
                    # The header, and what unspecialised code's has for it: the metadata, the tables.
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
            self.text = "<uninitialised>" if self.address == 0 else "<type not known here>" if metadata == 0 else "<invalid metadata at 0x%x>" % metadata
        elif self.address == 0:
            self.text = "<uninitialised>"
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
            self.text = "none" if self.case != "Some" else _describe(self.payload) if self.payload is not None else "()"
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


class GenericProvider(object):
    """A struct of unspecialised code's: its fields, under the name its type has in the frame."""

    def __init__(self, valobj, internal_dict):
        self.valobj = valobj

    def update(self):
        return False

    def num_children(self, max_children=None):
        return self.valobj.GetNumChildren()

    def has_children(self):
        return True

    def get_child_index(self, name):
        return self.valobj.GetIndexOfChildWithName(name)

    def get_child_at_index(self, index):
        return self.valobj.GetChildAtIndex(index)

    def get_type_name(self):
        return _type_name(self.valobj)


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
    """An optional String from a PDB, 'String?$some': none, or the string."""
    held = _raw(valobj).GetChildMemberWithName("$some")
    return "none" if held.GetValueAsUnsigned(0) == 0 else string_summary(held, internal_dict)


class SomeProvider(object):
    """An optional String from a PDB: named 'String?', with no children of its own."""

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
        ("\\$slice$", "slice_summary", "-e"),
        ("\\$bounded$", "bounded_summary", "-e"),
        ("\\$inline_(bounded[0-9]+|grow)$", "inline_array_summary", "-e"),
        ("\\$union$", "union_summary", ""),
        ("\\$optional$", "optional_summary", ""),
        ("\\$some$", "some_summary", ""),
        ("\\$ref$", "object_summary", "-e"),
        ("\\$closure$", "closure_summary", ""),
        ("\\$existential$", "existential_summary", "-e"),
        ("\\$dynamic$", "dynamic_summary", "-e"),
        ("^\\(.*\\)$", "tuple_summary", ""),
        ("^SableWeakEntry \\*$", "weak_summary", "-v"),
    ]
    synthetics = [
        ("\\$list$", "ListProvider"),
        (DICTIONARY, "DictionaryProvider"),
        ("\\$slice$", "SliceProvider"),
        ("\\$bounded$", "BoundedProvider"),
        ("\\$union$", "UnionProvider"),
        ("\\$optional$", "OptionalProvider"),
        ("\\$some$", "SomeProvider"),
        ("\\$ref$", "ObjectProvider"),
        ("\\$closure$", "ClosureProvider"),
        ("\\$existential$", "ExistentialProvider"),
        ("\\$inline$", "InlineProvider"),
        ("\\$inline_(bounded[0-9]+|grow)$", "InlineArrayProvider"),
        ("\\$inline_value$", "InlineValueProvider"),
        ("\\$generic$", "GenericProvider"),
        ("\\$dynamic$", "DynamicProvider"),
    ]
    if sys.platform == "win32":
        # Only for a PDB, which names a String 'SableString *': lldb shows no
        # struct on one line that has a child with a provider.
        synthetics.append(("^SableString \\*$", "StringProvider"))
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

# A function's Sable name, with no type arguments: 'Demo.describe', 'Demo.Box.get'.
SABLE_FUNCTION = re.compile(r"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)+$")


def break_pattern(name, symbols=False):
    """The regular expression 'b' sets a breakpoint by for a Sable function's name: each part with or without type arguments.

    From a PDB (symbols), lldb names a function by its public symbol, the
    name with 'sable.' before it.
    """
    return "^" + ("(sable\\.)?" if symbols else "") + "(<.*>)?\\.".join(re.escape(part) for part in name.split(".")) + "(<.*>)?$"


def break_command(debugger, command, result, internal_dict):
    """'b', as lldb's own, but for a function's Sable name: every instance of it, 'Demo.describe<Int>' and 'Demo.describe<T>' alike."""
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
# 'p' reads an expression in Sable's syntax: variables and globals, fields
# ('line.from.x', 'pair.0', a class's, a union case's), subscripts of a list,
# a slice, an inline array or a dictionary ('numbers[1]', 'ages["ann"]'),
# '.count' of a list or a string, literals, and arithmetic and comparison as
# Sable does them: Int wraps nowhere — a result out of range is an error, as
# it would trap — and '/' and '%' truncate toward zero. What it cannot read
# (a call, a cast, lldb's own '/x' or options) goes to lldb's 'dwim-print',
# as C. 'sable-expr' is the same command by its own name.

class SableExpressionError(Exception):
    pass


_TOKEN = re.compile(r"""\s*(?:
    (?P<number>0[xX][0-9a-fA-F_]+|0[bB][01_]+|[0-9][0-9_]*(?:\.[0-9][0-9_]*)?(?:[eE][+-]?[0-9]+)?)
  | (?P<string>"(?:[^"\\]|\\.)*")
  | (?P<char>'(?:[^'\\]|\\.)')
  | (?P<name>[A-Za-z_$][A-Za-z0-9_$]*)
  | (?P<op>==|!=|<=|>=|&&|\|\||<<|>>|[-+*/%<>!()\[\].,&|^~])
)""", re.VERBOSE)

_BINARY = [
    ("||",), ("&&",), ("==", "!=", "<", "<=", ">", ">="), ("|", "^"), ("&",), ("<<", ">>"), ("+", "-"), ("*", "/", "%"),
]

INT_MIN, INT_MAX = -(1 << 63), (1 << 63) - 1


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


class _Parser(object):
    """Expressions as trees: ('name', n), ('literal', v), ('member', e, n), ('index', e, i), ('unary', op, e), ('binary', op, a, b)."""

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
            left = ("binary", op, left, self.binary(level + 1))
        return left

    def unary(self):
        if self.peek()[0] == "op" and self.peek()[1] in ("-", "!", "~", "+"):
            return ("unary", self.take()[1], self.unary())
        return self.postfix()

    def postfix(self):
        tree = self.primary()
        while self.peek()[0] == "op" and self.peek()[1] in (".", "["):
            if self.take()[1] == ".":
                kind, text = self.take()
                if kind not in ("name", "number") or kind == "number" and not text.isdigit():
                    raise SableExpressionError("expected a field's name after '.'")
                tree = ("member", tree, text)
            else:
                tree = ("index", tree, self.binary(0))
                self.take("]")
        return tree

    def primary(self):
        kind, text = self.take()
        if kind == "number":
            digits = text.replace("_", "")
            if digits[:2] in ("0x", "0X"):
                return ("literal", int(digits, 16))
            if digits[:2] in ("0b", "0B"):
                return ("literal", int(digits[2:], 2))
            return ("literal", float(digits) if "." in digits or "e" in digits or "E" in digits else int(digits))
        if kind == "string":
            return ("literal", bytes(text[1:-1], "utf-8").decode("unicode_escape"))
        if kind == "char":
            return ("literal", _Char(bytes(text[1:-1], "utf-8").decode("unicode_escape")))
        if kind == "name":
            if text in ("true", "false"):
                return ("literal", text == "true")
            if text in ("none", "nil"):
                return ("literal", None)
            return ("name", text)
        if (kind, text) == ("op", "("):
            tree = self.binary(0)
            self.take(")")
            return tree
        raise SableExpressionError("cannot read %r" % text)


class _Char(str):
    pass


def _scalar(value):
    """A value of the program's as a Python one, when it is a number, a Bool, a Char or a String; else the value."""
    if not isinstance(value, lldb.SBValue):
        return value
    raw = _raw(value)
    shown = raw.GetType().GetName() or ""
    canonical = raw.GetType().GetCanonicalType()
    basic = canonical.GetBasicType()
    if shown == "String" or _canonical_name(raw) == "SableString *":
        summary = value.GetSummary()
        if summary is not None and summary.startswith('"'):
            return bytes(summary[1:-1], "utf-8").decode("unicode_escape")
        return value
    if basic == lldb.eBasicTypeBool:
        return raw.GetValueAsUnsigned(0) != 0
    if basic in (lldb.eBasicTypeFloat, lldb.eBasicTypeDouble, lldb.eBasicTypeLongDouble, lldb.eBasicTypeHalf):
        return float(raw.GetValue())
    if basic == lldb.eBasicTypeChar32 or shown == "Char":
        return _Char(chr(raw.GetValueAsUnsigned(0)))
    if canonical.IsTypeComplete() and canonical.GetTypeClass() in (lldb.eTypeClassBuiltin,) and canonical.GetByteSize() <= 8:
        flags = canonical.GetTypeFlags()
        return raw.GetValueAsSigned(0) if flags & lldb.eTypeIsSigned else raw.GetValueAsUnsigned(0)
    return value


def _child(value, name, shown):
    """A field of a value, through the formatters' children: a struct's, an object's, a case's payload."""
    text = _scalar(value)
    if isinstance(text, str):
        if name == "count":
            # The string's own count: the summary is cut at STRING_LIMIT.
            counted = _raw(value).Dereference().GetChildMemberWithName("count")
            return counted.GetValueAsSigned(0) if counted.IsValid() else len(text)
        raise SableExpressionError("%s has no field '%s'" % (shown, name))
    raw_value = value.GetNonSyntheticValue() if value.IsSynthetic() else value
    for candidate in (value, raw_value):
        child = candidate.GetChildMemberWithName(name)
        if child.IsValid():
            return child
    # A union's case, shown as its payload's fields.
    for i in range(min(value.GetNumChildren(), FIELD_LIMIT)):
        child = value.GetChildAtIndex(i)
        if child.GetName() == name:
            return child
    if name == "count":
        if value.MightHaveChildren():
            return value.GetNumChildren()
    raise SableExpressionError("%s has no field '%s'" % (shown, name))


def _subscript(value, index, shown):
    if isinstance(index, bool) or not isinstance(index, (int, str)):
        raise SableExpressionError("%s cannot be subscripted by %r" % (shown, index))
    if isinstance(index, str):
        for name in ('["%s"]' % index, "[%s]" % index):
            child = value.GetChildMemberWithName(name)
            if child.IsValid():
                return child
        raise SableExpressionError("%s has no key %r" % (shown, index))
    count = value.GetNumChildren()
    if index < 0 or index >= count:
        raise SableExpressionError("index %d out of range: %s has %d elements" % (index, shown, count))
    return value.GetChildAtIndex(index)


def _arithmetic(op, a, b, shown):
    if a is None or b is None:
        if op in ("==", "!="):
            return (a is None and b is None) == (op == "==")
    if op in ("&&", "||"):
        if not isinstance(a, bool) or not isinstance(b, bool):
            raise SableExpressionError("'%s' takes Bools: %s" % (op, shown))
        return a and b if op == "&&" else a or b
    numbers = (int, float)
    if isinstance(a, bool) or isinstance(b, bool):
        if op in ("==", "!=") and isinstance(a, bool) and isinstance(b, bool):
            return (a == b) == (op == "==")
        raise SableExpressionError("'%s' does not take a Bool: %s" % (op, shown))
    if isinstance(a, str) and isinstance(b, str):
        if op == "+":
            return a + b
        if op in ("==", "!=", "<", "<=", ">", ">="):
            return _compare(op, a, b)
        raise SableExpressionError("'%s' does not take Strings: %s" % (op, shown))
    if not isinstance(a, numbers) or not isinstance(b, numbers):
        raise SableExpressionError("'%s' takes numbers: %s" % (op, shown))
    if op in ("==", "!=", "<", "<=", ">", ">="):
        return _compare(op, a, b)
    if isinstance(a, float) or isinstance(b, float):
        if op in ("+", "-", "*", "/"):
            a, b = float(a), float(b)
            if op == "/" and b == 0:
                return float("nan") if a == 0 or a != a else float("inf") if a > 0 else float("-inf")
            return a + b if op == "+" else a - b if op == "-" else a * b if op == "*" else a / b
        raise SableExpressionError("'%s' takes integers: %s" % (op, shown))
    if op in ("/", "%") and b == 0:
        raise SableExpressionError("division by zero: %s" % shown)
    if op == "+":
        result = a + b
    elif op == "-":
        result = a - b
    elif op == "*":
        result = a * b
    elif op == "/":
        result = abs(a) // abs(b) * (1 if (a < 0) == (b < 0) else -1)
    elif op == "%":
        result = abs(a) % abs(b) * (1 if a >= 0 else -1)
    elif op == "&":
        result = a & b
    elif op == "|":
        result = a | b
    elif op == "^":
        result = a ^ b
    elif op == "<<":
        result = a << b if 0 <= b < 64 else 0
    else:
        result = a >> b if 0 <= b < 64 else (0 if a >= 0 else -1)
    if result < INT_MIN or result > INT_MAX:
        raise SableExpressionError("integer overflow: %s" % shown)
    return result


def _compare(op, a, b):
    return {"==": a == b, "!=": a != b, "<": a < b, "<=": a <= b, ">": a > b, ">=": a >= b}[op]


def _text(tree):
    kind = tree[0]
    if kind == "name":
        return tree[1]
    if kind == "literal":
        return _shown_literal(tree[1])
    if kind == "member":
        return "%s.%s" % (_text(tree[1]), tree[2])
    if kind == "index":
        return "%s[%s]" % (_text(tree[1]), _text(tree[2]))
    if kind == "unary":
        return "%s%s" % (tree[1], _text(tree[2]))
    return "%s %s %s" % (_text(tree[2]), tree[1], _text(tree[3]))


def _shown_literal(value):
    if value is None:
        return "none"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, _Char):
        return "'%s'" % value
    if isinstance(value, str):
        return '"%s"' % value.replace("\\", "\\\\").replace('"', '\\"')
    if isinstance(value, float):
        return repr(value)
    return str(value)


def _lookup(frame, name):
    value = frame.FindVariable(name)
    if value.IsValid():
        return value
    value = frame.FindValue(name, lldb.eValueTypeVariableGlobal)
    if value.IsValid():
        return value
    value = frame.GetThread().GetProcess().GetTarget().FindFirstGlobalVariable(name)
    if value.IsValid():
        return value
    raise SableExpressionError("no variable named '%s' here" % name)


def evaluate(frame, tree):
    """What the expression's tree comes to in the frame: one of the program's values, or a Python number, Bool, Char or String."""
    kind = tree[0]
    if kind == "literal":
        return tree[1]
    if kind == "name":
        return _lookup(frame, tree[1])
    if kind == "member":
        base = evaluate(frame, tree[1])
        if not isinstance(base, lldb.SBValue):
            if tree[2] == "count" and isinstance(base, str):
                return len(base)
            raise SableExpressionError("%s has no field '%s'" % (_text(tree[1]), tree[2]))
        return _child(base, tree[2], _text(tree[1]))
    if kind == "index":
        base = evaluate(frame, tree[1])
        index = _scalar(evaluate(frame, tree[2]))
        if isinstance(base, str) and isinstance(index, int) and not isinstance(index, bool):
            raise SableExpressionError("a String is not subscripted by an Int: %s" % _text(tree))
        if not isinstance(base, lldb.SBValue):
            raise SableExpressionError("%s cannot be subscripted" % _text(tree[1]))
        return _subscript(base, index, _text(tree[1]))
    if kind == "unary":
        operand = _scalar(evaluate(frame, tree[2]))
        op = tree[1]
        if op == "!":
            if not isinstance(operand, bool):
                raise SableExpressionError("'!' takes a Bool: %s" % _text(tree))
            return not operand
        if isinstance(operand, bool) or not isinstance(operand, (int, float)):
            raise SableExpressionError("'%s' takes a number: %s" % (op, _text(tree)))
        if op == "~":
            if isinstance(operand, float):
                raise SableExpressionError("'~' takes an integer: %s" % _text(tree))
            return ~operand
        if op == "+":
            return operand
        if operand == INT_MIN:
            raise SableExpressionError("integer overflow: %s" % _text(tree))
        return -operand
    a = _scalar(evaluate(frame, tree[2]))
    b = _scalar(evaluate(frame, tree[3]))
    return _arithmetic(tree[1], a, b, _text(tree))


def _shown(value, text):
    """A result as 'frame variable' shows one, named by the expression."""
    if isinstance(value, lldb.SBValue):
        stream = lldb.SBStream()
        value.GetDescription(stream)
        description = stream.GetData() or ""
        name = value.GetName() or ""
        marker = ") %s = " % name
        at = description.find(marker)
        if at >= 0:
            return description[:at] + ") %s = " % text + description[at + len(marker):]
        return description
    if value is None:
        return "none"
    if isinstance(value, bool):
        return "(Bool) %s" % ("true" if value else "false")
    if isinstance(value, _Char):
        return "(Char) '%s'" % value
    if isinstance(value, str):
        return "(String) %s" % _shown_literal(value)
    if isinstance(value, float):
        return "(F64) %s" % repr(value)
    return "(Int) %d" % value


def expression_command(debugger, command, result, internal_dict):
    """'p <expression>' in Sable's syntax; anything else, as lldb's 'dwim-print' reads it."""
    text = command.strip()
    frame = debugger.GetSelectedTarget().GetProcess().GetSelectedThread().GetSelectedFrame()
    tree = None
    if text and not text.startswith(("/", "-")) and frame.IsValid():
        try:
            tree = _Parser(text).parse()
        except SableExpressionError:
            tree = None
    if tree is None:
        interpreter = debugger.GetCommandInterpreter()
        forwarded = "dwim-print" if interpreter.CommandExists("dwim-print") else "expression --"
        interpreter.HandleCommand("%s %s" % (forwarded, command), result)
        return
    try:
        result.AppendMessage(_shown(evaluate(frame, tree), text))
        result.SetStatus(lldb.eReturnStatusSuccessFinishResult)
    except SableExpressionError as error:
        result.SetError("error: %s" % error)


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
