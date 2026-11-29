using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Sable.SIL;

namespace Sable.CodeGen;

/// <summary>
///     Type metadata, value-witness tables, witness tables and protocol
///     descriptors (docs/06 §6.2) as constants: what <see cref="TypeMetadata" />
///     describes, written the first time something refers to it.
/// </summary>
/// <remarks>
///     <para>
///         Each is linked as <see cref="SharedLinkage" /> says: one unit of a
///         program compiled in several writes its own copy of what it uses,
///         <c>linkonce_odr</c> (in a COMDAT on Windows), and the linker keeps
///         one, so that a type's metadata has one address in the program.
///     </para>
///     <para>
///         A type's metadata is written for the types the program asks about
///         (<c>metadata $T</c>), each class it makes or tests, each type an
///         existential's box holds — a box class's one type argument — and
///         what those reach: field types when the module carries field
///         descriptors' types, type arguments, and witness tables.
///     </para>
/// </remarks>
public sealed partial class LlvmEmitter {
    /// <summary>The runtime's <c>SableTypeMetadata</c>: its pointers to data <see cref="Ref" />s.</summary>
    string TypeMetadataRecord => $"{{ i64, i64, {RefType}, i64, {RefType}, {RefType}, i64, i64, i64, i64, ptr, i64, {RefType}, {RefType} }}";

    /// <summary>Where each field of <c>SableTypeMetadata</c> is.</summary>
    internal const int MetadataKindField = 0, MetadataFieldCountField = 1, MetadataNameField = 5, MetadataSizeField = 6, MetadataAlignmentField = 7,
        MetadataStrideField = 8, MetadataFlagsField = 9, MetadataWitnessesField = 10, MetadataArgumentCountField = 11;

    /// <summary>The runtime's <c>SableMetadata</c> up to its vtable, and where its type's metadata is in it.</summary>
    const string ObjectMetadataHead = "{ ptr, ptr, i64, ptr, ptr, i64, i64, ptr, ptr }";

    const int ObjectMetadataTypeField = 8;

    /// <summary>Where each witness is in a value-witness table, <c>SableValueWitnesses</c>.</summary>
    internal const int CopyWitness = 0, TakeWitness = 1, AssignWitness = 2, AssignWithTakeWitness = 3, DestroyWitness = 4;

    /// <summary>The runtime's <c>SableField</c>: name, type name, offset, kind, type.</summary>
    string FieldDescriptorType => $"{{ {RefType}, {RefType}, i64, i64, {RefType} }}";

    /// <summary>
    ///     The runtime's <c>SableWitnessTable</c>, but for its requirements,
    ///     which follow inline (<see cref="WitnessTableEntries" /> bytes on).
    /// </summary>
    string WitnessTableRecord => $"{{ {RefType}, i64, {RefType}, i64, {RefType}, i64, {RefType}, i64 }}";

    /// <summary>
    ///     Whether the records' pointers to data are relative (#300,
    ///     <c>SableRef</c> in runtime/objects.c): the distance from the field
    ///     to what it points at, which the static linker resolves, so that the
    ///     loader has nothing to fix up and the record can be read-only.
    ///     Mach-O and ELF relocate such a difference in 64 bits; COFF does
    ///     only within a section, and WebAssembly has no fixups to save, so
    ///     those keep addresses, as the runtime built for them reads them.
    ///     Pointers to code — witnesses, vtables, value witnesses — stay
    ///     absolute everywhere: a call through one is as quick as before.
    /// </summary>
    bool _relative;

    /// <summary>The LLVM type of a record's pointer to data.</summary>
    internal string RefType => _relative ? "i64" : "ptr";

    /// <summary>A null <c>SableRef</c>, typed.</summary>
    string NullRef => _relative ? "i64 0" : "ptr null";

    /// <summary>
    ///     A record's pointer to <paramref name="target" /> (or to nothing, for
    ///     <c>null</c>), typed, as the field at <paramref name="field" /> — a
    ///     constant <c>getelementptr</c> into the record being written —
    ///     holds it.
    /// </summary>
    string Ref(string target, string field) =>
        target == "null" ? NullRef
        : !_relative ? $"ptr {target}"
        : $"i64 sub (i64 ptrtoint (ptr {target} to i64), i64 ptrtoint (ptr {field} to i64))";

    /// <summary>The address of field <paramref name="index" /> of the record <paramref name="global" /> of type <paramref name="type" />, as a constant.</summary>
    static string FieldOf(string type, string global, int index) => $"getelementptr inbounds ({type}, ptr {global}, i32 0, i32 {index})";

    /// <summary>The address of element <paramref name="index" /> of the array <paramref name="global" /> of <paramref name="count" /> of <paramref name="element" />, and of its field <paramref name="field" /> when given.</summary>
    static string ElementOf(string element, int count, string global, int index, int? field = null) =>
        $"getelementptr inbounds ([{count} x {element}], ptr {global}, i64 0, i64 {index}{(field is { } f ? $", i32 {f}" : "")})";

    /// <summary>An array of <c>SableRef</c>s to <paramref name="targets" />, as the constant global <paramref name="global" />, whose type is given back with it.</summary>
    (string Type, string Value) RefArray(string global, IReadOnlyList<string> targets) =>
        ($"[{targets.Count} x {RefType}]", $"[{string.Join(", ", targets.Select((t, i) => Ref(t, ElementOf(RefType, targets.Count, global, i))))}]");

    /// <summary>
    ///     Instructions that read the <c>SableRef</c> at <paramref name="address" />
    ///     into <paramref name="result" />, a <c>ptr</c>: a load, and where
    ///     records are relative, the distance's decoding.
    /// </summary>
    internal string LoadRef(string result, string address) =>
        !_relative ? $"  {result} = load ptr, ptr {address}\n"
        : $"  {result}.bits = load i64, ptr {address}\n"
          + $"  {result}.null = icmp eq i64 {result}.bits, 0\n"
          + $"  {result}.at = getelementptr i8, ptr {address}, i64 {result}.bits\n"
          + $"  {result} = select i1 {result}.null, ptr null, ptr {result}.at\n";

    /// <summary>Where a witness table's requirements start, in bytes.</summary>
    internal const int WitnessTableEntries = 64;

    /// <summary>The fields of <see cref="WitnessTableRecord" /> that point at its associated types' metadata and its bases' tables.</summary>
    internal const int WitnessTableAssociated = 2, WitnessTableBases = 6;

    /// <summary>
    ///     A type's metadata, <c>@"sable.type.T"</c>: its kind, its fields, its
    ///     conformance records, its name, its layout, its flags, its value
    ///     witnesses, its type arguments and, for a class, its object metadata.
    /// </summary>
    internal string TypeMetadataGlobal(SilType type) {
        var name = $"@\"sable.type.{Mangled(type)}\"";
        if (!_emitted.Add(name)) {
            return name;
        }

        // Everything it refers to is written first, so that no other global lands inside this one.
        var metadata = TypeMetadata.Of(type);
        _debug?.Keep(type, metadata.Name);
        var fieldTypes = _module?.FieldDescriptors == true;
        var denied = _module?.DenyReflection == true;
        var fields = metadata.FieldsIn(_module);
        var fieldArray = "null";
        if (!fields.IsEmpty) {
            fieldArray = $"@\"sable.fields.{Mangled(type)}\"";
            var descriptors = fields.Select((f, i) =>
                $"{FieldDescriptorType} {{ {Ref(denied ? "null" : TrapMessage(f.Name), ElementOf(FieldDescriptorType, fields.Length, fieldArray, i, 0))}, {Ref(denied ? "null" : TrapMessage(f.TypeName), ElementOf(FieldDescriptorType, fields.Length, fieldArray, i, 1))}, "
                + $"i64 {LlvmOffset(type, i, f)}, i64 {f.Kind}, {Ref(fieldTypes && f.Type is { } fieldType && !SilType.MentionsOpaque(fieldType) ? TypeMetadataGlobal(fieldType) : "null", ElementOf(FieldDescriptorType, fields.Length, fieldArray, i, 4))} }}").ToList();
            _globals.Append($"{fieldArray} = {SharedLinkage} constant [{fields.Length} x {FieldDescriptorType}] [{string.Join(", ", descriptors)}]{Comdat(fieldArray, SharedLinkage)}\n");
        }

        var conforming = _module?.ConformancesOf(type) ?? [];
        var conformances = conforming.Count > 0 ? $"@\"sable.conformances.{Mangled(type)}\"" : "null";
        var record = $"{{ {RefType}, {RefType} }}";
        var records = conforming.Select((r, i) => $"{record} {{ {Ref(ProtocolDescriptor(r.Protocol), ElementOf(record, conforming.Count, conformances, i, 0))}, {Ref(WitnessesOf(r.Witnesses), ElementOf(record, conforming.Count, conformances, i, 1))} }}").ToList();
        if (records.Count > 0) {
            _globals.Append($"{conformances} = {SharedLinkage} constant [{records.Count} x {record}] [{string.Join(", ", records)}]{Comdat(conformances, SharedLinkage)}\n");
        }

        var argumentList = metadata.Arguments.Select(TypeMetadataGlobal).ToList();
        var arguments = "null";
        if (argumentList.Count > 0) {
            arguments = $"@\"sable.arguments.{Mangled(type)}\"";
            var (arrayType, array) = RefArray(arguments, argumentList);
            _globals.Append($"{arguments} = {SharedLinkage} constant {arrayType} {array}{Comdat(arguments, SharedLinkage)}\n");
        }

        var witnesses = ValueWitnessTable(type, metadata);
        var typeName = TrapMessage(metadata.Name);
        var objectMetadata = type is ClassType classType ? ClassMetadata(classType) : "null";
        var flags = (int)metadata.FlagsIn(_module);
        string At(int field) => FieldOf("%SableTypeMetadata", name, field);
        _globals.Append($"{name} = {SharedLinkage} constant %SableTypeMetadata {{ i64 {(int)metadata.Kind}, i64 {fields.Length}, {Ref(fieldArray, At(2))}, ")
            .Append($"i64 {records.Count}, {Ref(conformances, At(4))}, {Ref(typeName, At(5))}, i64 {LlvmSize(type, metadata)}, i64 {LlvmAlignment(type, metadata)}, i64 {LlvmStride(type, metadata)}, ")
            .Append($"i64 {flags}, ptr {witnesses}, i64 {argumentList.Count}, {Ref(arguments, At(12))}, {Ref(objectMetadata, At(13))} }}{Comdat(name, SharedLinkage)}\n");
        return name;
    }

    // A type's layout, as LLVM computes it from the type it is given: so that
    // a native program's metadata says what the code it runs does, and a test
    // that it agrees with the interpreter's (TypeLayout's) checks the two.

    /// <summary>Whether LLVM has a type for values of this one to measure; else TypeLayout's numbers are written.</summary>
    static bool Measurable(SilType type) =>
        type != SilType.Unit && type is ScalarType or ClassType or ArrayType or SliceType or AddressType or FunctionType or ThickFunctionType or TupleType
            or WeakStorageType or UnownedStorageType or StructType or EnumType or VectorType or FixedArrayType;

    static string LlvmSize(SilType type, TypeMetadata metadata) => Measurable(type) ? SizeOf(Type(type)) : metadata.Size.ToString(CultureInfo.InvariantCulture);

    /// <summary>The stride: what an array of two of them puts between them, as LLVM lays it out.</summary>
    static string LlvmStride(SilType type, TypeMetadata metadata) =>
        Measurable(type) ? $"ptrtoint (ptr getelementptr ({Type(type)}, ptr null, i32 1) to i64)" : metadata.Stride.ToString(CultureInfo.InvariantCulture);

    /// <summary>The alignment: LLVM's, unless the aggregate is written packed, padding and all, when only the layout knows it.</summary>
    static string LlvmAlignment(SilType type, TypeMetadata metadata) =>
        Measurable(type) && LlvmAlign(type) == Align(type) ? AlignmentOf(Type(type)) : metadata.Alignment.ToString(CultureInfo.InvariantCulture);

    /// <summary>Where a field is, as LLVM lays out the type: its part's element in the LLVM type.</summary>
    static string LlvmOffset(SilType type, int field, MetadataField descriptor) =>
        type switch {
            StructType { IsInline: false } structType => $"ptrtoint (ptr getelementptr ({LayoutOf(structType).Llvm}, ptr null, i32 0, i32 {FieldSlot(structType, field)}) to i64)",
            TupleType tuple => $"ptrtoint (ptr getelementptr ({LayoutOf(tuple).Llvm}, ptr null, i32 0, i32 {LayoutOf(tuple).Slots[field]}) to i64)",
            ClassType classType => $"ptrtoint (ptr getelementptr ({ObjectType(classType)}, ptr null, i32 0, i32 {ObjectSlot(classType, field)}) to i64)",
            EnumType enumType when descriptor.Type is not null && !IsNullable(enumType) && Niche(enumType) is null && Area(enumType).Count > 0
                => $"ptrtoint (ptr getelementptr ({Type(enumType)}, ptr null, i32 0, i32 1) to i64)",
            _ => descriptor.Offset.ToString(CultureInfo.InvariantCulture),
        };

    /// <summary>
    ///     A type's value witnesses: the runtime's for a trivial value and for
    ///     one counted reference; for anything else a table of the type's own
    ///     — its copy, destroy and visit over memory, around the value witness
    ///     functions <see cref="Witness" /> writes, and the runtime's take and
    ///     assignments, which work from those through the metadata.
    /// </summary>
    string ValueWitnessTable(SilType type, TypeMetadata metadata) {
        if (metadata.Witnesses == WitnessKind.Bits) {
            return "@sable_bits_witnesses";
        }

        if (metadata.Witnesses == WitnessKind.Reference) {
            return "@sable_reference_witnesses";
        }

        var name = $"@\"sable.vwt.{Mangled(type)}\"";
        if (!_emitted.Add(name)) {
            return name;
        }

        var llvmType = Type(type);
        var noncopyable = metadata.Flags.HasFlag(MetadataFlags.Noncopyable);
        var copy = $"@\"sable.vw.copy.{Mangled(type)}\"";
        var destroy = $"@\"sable.vw.destroy.{Mangled(type)}\"";
        var visit = $"@\"sable.vw.visit.{Mangled(type)}\"";
        var body = new StringBuilder();
        if (SilType.IsInMemory(type)) {
            // Held in memory: its bits copied, then what they refer to, where they are.
            if (!noncopyable) {
                body.Append($"define internal void {copy}(ptr %d, ptr %s, ptr %t) {{\nentry:\n")
                    .Append($"  call void @llvm.memcpy.p0.p0.i64(ptr %d, ptr %s, i64 {SizeOf(llvmType)}, i1 false)\n");
                Ownership(body, "  ", true, type, "%d");
                body.Append("  ret void\n}\n\n");
            }

            body.Append($"define internal void {destroy}(ptr %e, ptr %t) {{\nentry:\n");
            Ownership(body, "  ", false, type, "%e");
            body.Append("  ret void\n}\n\n");
            body.Append($"define internal void {visit}(ptr %e, ptr %t) {{\nentry:\n");
            Ownership(body, "  ", Witnessing.Visit, type, "%e");
            body.Append("  ret void\n}\n\n");
        } else if (!noncopyable) {
            body.Append($"define internal void {copy}(ptr %d, ptr %s, ptr %t) {{\nentry:\n  %v = load {llvmType}, ptr %s{StorageAlign(type)}\n");
            Ownership(body, "  ", true, type, "%v");
            body.Append($"  store {llvmType} %v, ptr %d{StorageAlign(type)}\n  ret void\n}}\n\n");
        }

        if (!SilType.IsInMemory(type)) {
            body.Append($"define internal void {destroy}(ptr %e, ptr %t) {{\nentry:\n  %v = load {llvmType}, ptr %e{StorageAlign(type)}\n");
            Ownership(body, "  ", false, type, "%v");
            body.Append("  ret void\n}\n\n");
            body.Append($"define internal void {visit}(ptr %e, ptr %t) {{\nentry:\n  %v = load {llvmType}, ptr %e{StorageAlign(type)}\n");
            Ownership(body, "  ", Witnessing.Visit, type, "%v");
            body.Append("  ret void\n}\n\n");
        }

        _helpers.Append(body);

        var copies = noncopyable ? "ptr null, ptr @sable_vw_take, ptr null" : $"ptr {copy}, ptr @sable_vw_take, ptr @sable_vw_assign_with_copy";
        _globals.Append($"{name} = {SharedLinkage} constant {{ ptr, ptr, ptr, ptr, ptr, ptr }} {{ {copies}, ptr @sable_vw_assign_with_take, ptr {destroy}, ptr {visit} }}{Comdat(name, SharedLinkage)}\n");
        return name;
    }

    /// <summary>
    ///     What the runtime makes an optional's, an enum's or a struct's
    ///     metadata from, besides its parts' and its type arguments'
    ///     (<c>SableAggregateShape</c>, #297): its kind, its cases' or fields'
    ///     count and names, its name without its type arguments, and how many
    ///     of those there are; and the conformances its declaration has, each
    ///     with what its arguments must conform to for it to hold (none for
    ///     one that always does): an instance made at run time's records.
    /// </summary>
    internal string AggregateShape(NominalType type) {
        var name = $"@\"sable.shape.{Mangled(type)}\"";
        if (!_emitted.Add(name)) {
            return name;
        }

        var parts = type switch {
            EnumType enumType => enumType.Cases.Select(static c => c.Name).ToList(),
            StructType structType => structType.Fields.Select(static f => f.Name).ToList(),
            ClassType classType => classType.Fields.Select(static f => f.Name).ToList(),
            _ => throw new NotSupportedException($"no shape for {type}"),
        };
        var names = $"@\"sable.shape.parts.{Mangled(type)}\"";
        var written = TrapMessage(DeclaredName(type));
        var (namesType, listed) = RefArray(names, parts.Select(TrapMessage).ToList());
        _globals.Append($"{names} = {SharedLinkage} constant {namesType} {listed}{Comdat(names, SharedLinkage)}\n");

        // The labels of a union's cases' payloads, for a debugger to show.
        var labels = "null";
        if (type is EnumType { PayloadLabels.Count: > 0 } labelled) {
            labels = $"@\"sable.shape.labels.{Mangled(type)}\"";
            var (labelsType, each) = RefArray(labels, labelled.Cases.Select(c => labelled.PayloadLabels.TryGetValue(c.Name, out var of) ? TrapMessage(string.Join(", ", of)) : "null").ToList());
            _globals.Append($"{labels} = {SharedLinkage} constant {labelsType} {each}{Comdat(labels, SharedLinkage)}\n");
        }

        // Those that always hold, then the conditional ones.
        var conditional = type.ConditionalConformances;
        var always = type.Conformances.Where(p => !conditional.Exists(c => c.Protocol == p)).Select(p => (Protocol: p, Requirements: ImmutableArray<(int Argument, string Protocol)>.Empty));
        var held = always.Concat(conditional).ToList();
        var conformances = held.Count == 0 ? "null" : $"@\"sable.shape.conformances.{Mangled(type)}\"";
        var conformanceType = $"{{ {RefType}, i64, {RefType} }}";
        var requirementType = $"{{ i64, {RefType} }}";
        var records = new List<string>();
        foreach (var (protocol, requirements) in held) {
            var required = "null";
            if (requirements.Length > 0) {
                required = $"@\"sable.shape.requires.{Mangled(type)}.{records.Count}\"";
                var each = string.Join(", ", requirements.Select((r, i) => $"{requirementType} {{ i64 {r.Argument}, {Ref(ProtocolDescriptor(r.Protocol), ElementOf(requirementType, requirements.Length, required, i, 1))} }}"));
                _globals.Append($"{required} = {SharedLinkage} constant [{requirements.Length} x {requirementType}] [{each}]{Comdat(required, SharedLinkage)}\n");
            }

            var at = records.Count;
            records.Add($"{conformanceType} {{ {Ref(ProtocolDescriptor(protocol), ElementOf(conformanceType, held.Count, conformances, at, 0))}, i64 {requirements.Length}, {Ref(required, ElementOf(conformanceType, held.Count, conformances, at, 2))} }}");
        }

        if (records.Count > 0) {
            _globals.Append($"{conformances} = {SharedLinkage} constant [{records.Count} x {conformanceType}] [{string.Join(", ", records)}]{Comdat(conformances, SharedLinkage)}\n");
        }

        // A class's, in a hierarchy: its vtable, and what gives its superclass's metadata from its own.
        var vtable = "null";
        var slots = 0;
        var superclass = "null";
        if (type is ClassType inherited && SilType.MentionsOpaque(inherited)) {
            slots = inherited.VTable.Count;
            if (slots > 0) {
                vtable = $"@\"sable.shape.vtable.{Mangled(type)}\"";
                var entries = string.Join(", ", inherited.VTable.Select(m => _reachable?.Contains(m.Function) == false ? "ptr null" : $"ptr @{Global(m.Function)}"));
                _globals.Append($"{vtable} = {SharedLinkage} constant [{slots} x ptr] [{entries}]{Comdat(vtable, SharedLinkage)}\n");
            }

            if (_module?.SuperclassAccessors.TryGetValue(DeclaredName(type), out var accessor) == true) {
                superclass = $"@{Global(accessor)}";
            }
        }

        var shapeType = $"{{ i64, i64, {RefType}, {RefType}, i64, i64, {RefType}, {RefType}, i64, {RefType}, ptr }}";
        _globals.Append($"{name} = {SharedLinkage} constant {shapeType} {{ i64 {(int)TypeMetadata.KindOf(type)}, i64 {parts.Count}, {Ref(names, FieldOf(shapeType, name, 2))}, ")
            .Append($"{Ref(written, FieldOf(shapeType, name, 3))}, i64 {type.TypeArguments.Length}, i64 {records.Count}, {Ref(conformances, FieldOf(shapeType, name, 6))}, {Ref(labels, FieldOf(shapeType, name, 7))}, ")
            .Append($"i64 {slots}, {Ref(vtable, FieldOf(shapeType, name, 9))}, ptr {superclass} }}{Comdat(name, SharedLinkage)}\n");
        return name;
    }

    /// <summary>A generic type's name without its arguments: <c>Sable.Core.Outcome</c>.</summary>
    static string DeclaredName(NominalType type) {
        var display = TypeMetadata.DisplayName(type);
        return type.TypeArguments.IsEmpty || display.IndexOf('<') is not (> 0 and var open) ? display : display[..open];
    }

    int _witnessCaches;

    /// <summary>A new call's cache of the registry's answer (<c>sable_witness_table_cached</c>): one word, empty at first.</summary>
    internal string WitnessCache() => RuntimeCache();

    /// <summary>A word a call keeps what the runtime made or found the first time in: empty at first.</summary>
    internal string RuntimeCache() {
        var name = $"@\"sable.cache.{_witnessCaches++}\"";
        _globals.Append($"{name} = internal global ptr null\n");
        return name;
    }

    /// <summary>The name of a conformance's witness table.</summary>
    static string WitnessTableName(SilType conformer, string protocol) =>
        $"@\"sable.witnesses.{Mangled(conformer)}.{protocol.Replace("\"", "", StringComparison.Ordinal)}\"";

    /// <summary>
    ///     What a conformance record's witnesses are: the table, where this
    ///     module made one. A unit of several leaves it null whether it made
    ///     the table or not, and registers the tables it made as the program
    ///     starts (<see cref="WitnessRegistration" />): which tables a unit
    ///     makes depends on what its own code boxes and casts, and every
    ///     unit's copy of a type's records must be the same, as
    ///     <c>linkonce_odr</c> requires.
    /// </summary>
    string WitnessesOf(SilWitnessTable? table) => table is not null && _module?.Unit is null ? WitnessTableGlobal(table) : "null";

    /// <summary>
    ///     In one unit of several, a constructor that hands the runtime each
    ///     witness table the unit made, with its conformer's metadata
    ///     (<c>sable_register_witness_table</c>): where the registry finds the
    ///     tables a record leaves null. Null when there are none.
    /// </summary>
    /// <summary>
    ///     A constructor that hands the runtime each describer the module made,
    ///     with its type's metadata (<c>sable_register_describer</c>): what
    ///     <c>sable_opaque_describe</c> finds a value's in. Null for none reached.
    /// </summary>
    string? DescriberRegistration(SilModule module) {
        var describers = module.Describers.Values.Where(d => _reachable?.Contains(d.Function) != false && module.Find(d.Function) is not null).ToList();
        var debugDescribers = module.DebugDescribers.Values.Where(d => _reachable?.Contains(d.Function) != false && module.Find(d.Function) is not null).ToList();
        if (describers.Count == 0 && debugDescribers.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.describers.register\"() {\nentry:\n");
        foreach (var (type, function) in describers) {
            body.Append($"  call void @sable_register_describer(ptr {TypeMetadataGlobal(type)}, ptr @{Global(function)})\n");
        }

        foreach (var (type, function) in debugDescribers) {
            body.Append($"  call void @sable_register_debug_describer(ptr {TypeMetadataGlobal(type)}, ptr @{Global(function)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.describers.register\"";
    }

    /// <summary>
    ///     A constructor that hands the runtime each error eraser the module
    ///     made, with its type's metadata (<c>sable_register_error_eraser</c>):
    ///     what <c>sable_opaque_erase_error</c> boxes an error of a type
    ///     unspecialised code knows only by its metadata with. Null for none reached.
    /// </summary>
    string? ErrorEraserRegistration(SilModule module) {
        var erasers = module.ErrorErasers.Values.Where(d => _reachable?.Contains(d.Function) != false && module.Find(d.Function) is not null).ToList();
        if (erasers.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.erasers.register\"() {\nentry:\n");
        foreach (var (type, function) in erasers) {
            body.Append($"  call void @sable_register_error_eraser(ptr {TypeMetadataGlobal(type)}, ptr @{Global(function)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.erasers.register\"";
    }

    /// <summary>The generic classes whose metadata the module wrote, in a build that compiles generic code once.</summary>
    readonly List<ClassType> _genericClasses = [];

    /// <summary>
    ///     In a build that compiles generic code once, a constructor that hands
    ///     the runtime each generic class's metadata the module wrote, with
    ///     its shape (<c>sable_register_generic_class</c>): what
    ///     <c>sable_class_type</c> gives for the same type arguments, so that
    ///     an object unspecialised code makes is of the same class as one
    ///     code that knows its types makes. Null for none.
    /// </summary>
    string? GenericClassRegistration(SilModule module) {
        if (!module.UnspecialisedGenerics || _genericClasses.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.classes.register\"() {\nentry:\n");
        foreach (var type in _genericClasses.ToList()) {
            body.Append($"  call void @sable_register_generic_class(ptr {AggregateShape(type)}, ptr {TypeMetadataGlobal(type)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.classes.register\"";
    }

    /// <summary>
    ///     A constructor that hands the runtime each boxer the module made,
    ///     with its type's metadata (<c>sable_register_boxer</c>): what
    ///     <c>sable_opaque_box</c> boxes a result of a type a call opened a
    ///     Type as with (#297 stage 6). Null for none reached.
    /// </summary>
    string? BoxerRegistration(SilModule module) {
        var boxers = module.Boxers.Values.Where(d => _reachable?.Contains(d.Function) != false && module.Find(d.Function) is not null).ToList();
        if (boxers.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.boxers.register\"() {\nentry:\n");
        foreach (var (type, function) in boxers) {
            body.Append($"  call void @sable_register_boxer(ptr {TypeMetadataGlobal(type)}, ptr @{Global(function)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.boxers.register\"";
    }

    /// <summary>
    ///     A constructor that hands the runtime each type that asked for its
    ///     members to be callable, with the function that describes them
    ///     (<c>sable_register_callable</c>). Null for none reached.
    /// </summary>
    string? CallableRegistration(SilModule module) {
        var callables = module.Callables.Values.Where(d => _reachable?.Contains(d.Function) != false && module.Find(d.Function) is not null).ToList();
        if (callables.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.callables.register\"() {\nentry:\n");
        foreach (var (type, function) in callables) {
            body.Append($"  call void @sable_register_callable(ptr {TypeMetadataGlobal(type)}, ptr @{Global(function)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.callables.register\"";
    }

    /// <summary>
    ///     A constructor that hands the runtime each caster the module made,
    ///     with its existential's metadata (<c>sable_register_caster</c>): what
    ///     <c>sable_existential_cast</c> asks of a box. Null for none reached.
    /// </summary>
    string? CasterRegistration(SilModule module) {
        var casters = module.Casters.Values.Where(d => _reachable?.Contains(d.Function) != false && module.Find(d.Function) is not null).ToList();
        if (casters.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.casters.register\"() {\nentry:\n");
        foreach (var (type, function) in casters) {
            body.Append($"  call void @sable_register_caster(ptr {TypeMetadataGlobal(type)}, ptr @{Global(function)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.casters.register\"";
    }

    /// <summary>What the registry knows a template's instances by: a generic type's name, or an array's, a slice's, an optional's or a structural union's sign.</summary>
    static string TemplateName(SilType type) =>
        type == SilGen.UnionConformer ? "|" :
        SilModule.StructuralElement(type) is null ? DeclaredName((NominalType)type) : type switch { SliceType => "[:]", ArrayType => "[]", _ => "?" };

    /// <summary>
    ///     A constructor that gives the registry what arrays, slices and
    ///     optionals, and structural unions, conform to (<c>sable_register_structural</c>), in a module
    ///     that asks it. Null for another.
    /// </summary>
    string? StructuralRegistration(SilModule module) {
        if (module.StructuralConformances.Count == 0 || !module.WitnessTables.Any(static t => t.IsTemplate) && !module.Functions.Any(f => _reachable?.Contains(f.Name) != false
                && (f.AssociatedMetadata.Count > 0 || f.Blocks.Any(static b => b.Instructions.Any(static i => i is BuiltinInst { Name: var name } && AsksRegistry(name)))))) {
            return null;
        }

        const string list = "@\"sable.structural\"";
        var recordType = $"{{ {RefType}, {RefType}, i64, i64, {RefType} }}";
        var count = module.StructuralConformances.Count;
        var records = new List<string>();
        foreach (var (kind, protocol, requirements) in module.StructuralConformances) {
            var required = "null";
            if (!requirements.IsEmpty) {
                required = $"@\"sable.structural.{records.Count}\"";
                var (requiredType, each) = RefArray(required, requirements.Select(ProtocolDescriptor).ToList());
                _globals.Append($"{required} = internal constant {requiredType} {each}\n");
            }

            var at = records.Count;
            records.Add($"{recordType} {{ {Ref(ProtocolDescriptor(protocol), ElementOf(recordType, count, list, at, 0))}, {NullRef}, i64 {(int)kind}, i64 {requirements.Length}, {Ref(required, ElementOf(recordType, count, list, at, 4))} }}");
        }

        _globals.Append($"{list} = internal constant [{records.Count} x {recordType}] [{string.Join(", ", records)}]\n");
        _helpers.Append($"define internal void @\"sable.structural.register\"() {{\nentry:\n  call void @sable_register_structural(ptr @\"sable.structural\", i64 {records.Count})\n  ret void\n}}\n\n");
        return "@\"sable.structural.register\"";
    }

    /// <summary>A builtin that asks the conformance registry about a type known as the program runs.</summary>
    static bool AsksRegistry(string builtin) =>
        builtin.StartsWith("witness_table:", StringComparison.Ordinal) || builtin.StartsWith("witness_table_required:", StringComparison.Ordinal)
        || builtin.StartsWith("metadata_is", StringComparison.Ordinal) || builtin is "existential_cast" || builtin.StartsWith("class_conforms:", StringComparison.Ordinal);

    /// <summary>
    ///     A constructor that hands the runtime each template table the module
    ///     made (SilGen.Templates.cs), by its generic type's name, with the
    ///     functions that make its associated types' metadata from Self's
    ///     (<c>sable_register_template</c>). Null when there are none.
    /// </summary>
    string? TemplateRegistration(SilModule module) {
        if (!module.WitnessTables.Any(static t => t.IsTemplate)) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.templates.register\"() {\nentry:\n");
        foreach (var table in module.WitnessTables.Where(static t => t.IsTemplate)) {
            var associated = "null";
            if (HasAssociated(table)) {
                associated = WitnessTableName(table.Conformer, table.Protocol)[..^1] + ".accessors\"";
                _globals.Append($"{associated} = {SharedLinkage} constant [{table.Accessors.Count} x ptr] [{string.Join(", ", table.Accessors.Select(a => $"ptr @{Global(a)}"))}]{Comdat(associated, SharedLinkage)}\n");
            }

            body.Append($"  call void @sable_register_template(ptr {TrapMessage(TemplateName(table.Conformer))}, ptr {WitnessTableGlobal(table)}, ptr {associated})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.templates.register\"";
    }

    /// <summary>
    ///     A constructor that hands the runtime what runs the deinit of each
    ///     generic class whose objects code compiled once makes, by the
    ///     class's name (<c>sable_register_generic_deinit</c>). Null for none.
    /// </summary>
    string? GenericDeinitRegistration(SilModule module) {
        var deinits = module.GenericDeinits.Where(d => _reachable?.Contains(d.Value) != false && module.Find(d.Value) is not null).ToList();
        if (deinits.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.deinits.register\"() {\nentry:\n");
        foreach (var (type, function) in deinits) {
            body.Append($"  call void @sable_register_generic_deinit(ptr {TrapMessage(type)}, ptr @{Global(function)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.deinits.register\"";
    }

    /// <summary>Whether a template's protocol, or one it refines, has associated types: an instance then has a table of its own.</summary>
    bool HasAssociated(SilWitnessTable table) =>
        table.AssociatedTypes.Count > 0 || table.Bases.Exists(b => _module?.FindWitnessTable(table.Conformer, b) is { } refined && HasAssociated(refined));

    string? WitnessRegistration(SilModule module) {
        // A program compiled whole points a type's records at its tables; an array's, a slice's or an optional's has none.
        var registered = module.WitnessTables.Where(t => !t.IsTemplate && (module.Unit is not null || SilModule.StructuralElement(t.Conformer) is not null && _emitted.Contains($"@\"sable.type.{Mangled(t.Conformer)}\""))).ToList();
        if (registered.Count == 0) {
            return null;
        }

        var body = new StringBuilder("define internal void @\"sable.witnesses.register\"() {\nentry:\n");
        foreach (var table in registered) {
            body.Append($"  call void @sable_register_witness_table(ptr {TypeMetadataGlobal(table.Conformer)}, ptr {WitnessTableGlobal(table)})\n");
        }

        _helpers.Append(body.Append("  ret void\n}\n\n"));
        return "@\"sable.witnesses.register\"";
    }

    /// <summary>
    ///     A conformance's witness table, <c>@"sable.witnesses.T.P"</c>: the
    ///     protocol, its requirements' witnesses in order, its associated
    ///     types' metadata and what each must conform to. A witness no
    ///     reachable code can need was not built: its slot is empty.
    /// </summary>
    internal string WitnessTableGlobal(SilWitnessTable table) {
        var name = WitnessTableName(table.Conformer, table.Protocol);
        if (!_emitted.Add(name)) {
            return name;
        }

        var protocol = ProtocolDescriptor(table.Protocol);
        var associatedTypes = "null";
        if (table is { IsTemplate: false, AssociatedTypes.Count: > 0 }) {
            associatedTypes = name[..^1] + ".associated\"";
            var (typesType, types) = RefArray(associatedTypes, table.AssociatedTypes.Select(a => TypeMetadataGlobal(a.Type)).ToList());
            _globals.Append($"{associatedTypes} = {SharedLinkage} constant {typesType} {types}{Comdat(associatedTypes, SharedLinkage)}\n");
        }

        var associatedConformances = "null";
        if (table.AssociatedConformances.Count > 0) {
            associatedConformances = name[..^1] + ".associated_conformances\"";
            var record = $"{{ i64, {RefType} }}";
            var records = table.AssociatedConformances.Select((c, i) => $"{record} {{ i64 {c.AssociatedType}, {Ref(ProtocolDescriptor(c.Protocol), ElementOf(record, table.AssociatedConformances.Count, associatedConformances, i, 1))} }}").ToList();
            _globals.Append($"{associatedConformances} = {SharedLinkage} constant [{records.Count} x {record}] [{string.Join(", ", records)}]{Comdat(associatedConformances, SharedLinkage)}\n");
        }

        // The conformer's tables of the protocols this one refines, for unspecialised code to reach them by.
        var bases = "null";
        if (table.Bases.Count > 0) {
            var refined = table.Bases.Select(b => _module?.FindWitnessTable(table.Conformer, b) is { } baseTable ? WitnessTableGlobal(baseTable) : "null").ToList();
            bases = name[..^1] + ".bases\"";
            var (basesType, baseArray) = RefArray(bases, refined);
            _globals.Append($"{bases} = {SharedLinkage} constant {basesType} {baseArray}{Comdat(bases, SharedLinkage)}\n");
        }

        // Its requirements, inline: each the witness in the one calling
        // convention, or null where none is made or none can be reached.
        var entries = table.Entries.Select(e => e.Function is not { } witness || _reachable?.Contains(witness) == false || _module?.Find(witness) is null && _module?.Unit is null
            ? "ptr null"
            : $"ptr @{Global(witness)}").ToList();
        var tableRecord = $"{{ {RefType}, i64, {RefType}, i64, {RefType}, i64, {RefType}, i64, [{entries.Count} x ptr] }}";
        string At(int field) => FieldOf(tableRecord, name, field);
        _globals.Append($"{name} = {SharedLinkage} constant {tableRecord} {{ {Ref(protocol, At(0))}, ")
            .Append($"i64 {table.AssociatedTypes.Count}, {Ref(associatedTypes, At(2))}, i64 {table.AssociatedConformances.Count}, {Ref(associatedConformances, At(4))}, ")
            .Append($"i64 {table.Bases.Count}, {Ref(bases, At(6))}, i64 {entries.Count}, [{entries.Count} x ptr] [{string.Join(", ", entries)}] }}{Comdat(name, SharedLinkage)}\n");
        return name;
    }

    /// <summary>
    ///     A protocol's descriptor, <c>SableProtocol</c>: its name. Every unit
    ///     that needs one makes it, and the linker keeps one, so it is the
    ///     protocol's identity to <c>sable_conformance</c>; across images,
    ///     which each have their own, the name is.
    /// </summary>
    internal string ProtocolDescriptor(string protocol) {
        var name = $"@\"sable.protocol.{protocol.Replace("\"", "", StringComparison.Ordinal)}\"";
        if (_emitted.Add(name)) {
            var text = TrapMessage(protocol);
            _globals.Append($"{name} = {SharedLinkage} constant {{ {RefType} }} {{ {Ref(text, FieldOf($"{{ {RefType} }}", name, 0))} }}{Comdat(name, SharedLinkage)}\n");
        }

        return name;
    }

    const string MetadataDeclarations = """
                                        %SableValueWitnesses = type { ptr, ptr, ptr, ptr, ptr, ptr }
                                        @sable_bits_witnesses = external constant %SableValueWitnesses
                                        @sable_reference_witnesses = external constant %SableValueWitnesses
                                        declare void @sable_vw_take(ptr, ptr, ptr)
                                        declare void @sable_vw_assign_with_copy(ptr, ptr, ptr)
                                        declare void @sable_vw_assign_with_take(ptr, ptr, ptr)
                                        declare ptr @sable_metadata_name(ptr)
                                        declare ptr @sable_metadata_field_name(ptr, i64)
                                        declare i64 @sable_metadata_field_offset(ptr, i64)
                                        declare ptr @sable_metadata_field_type(ptr, i64)
                                        declare ptr @sable_metadata_argument(ptr, i64)
                                        declare ptr @sable_box_value_metadata(ptr)
                                        declare i1 @sable_metadata_equal(ptr, ptr)
                                        declare i64 @sable_metadata_hash(ptr)
                                        declare i1 @sable_metadata_is_subtype(ptr, ptr)
                                        declare ptr @sable_witness_table(ptr, ptr)
                                        declare void @sable_register_witness_table(ptr, ptr)
                                        declare void @sable_register_template(ptr, ptr, ptr)
                                        declare void @sable_register_structural(ptr, i64)
                                        declare void @sable_register_generic_deinit(ptr, ptr)
                                        declare ptr @sable_witness_table_cached(ptr, ptr, ptr)
                                        declare ptr @sable_array_metadata(ptr, ptr)
                                        declare ptr @sable_array_type(ptr, ptr)
                                        declare ptr @sable_slice_type(ptr, ptr)
                                        declare ptr @sable_aggregate_type(ptr, ptr, ptr)
                                        declare ptr @sable_tuple_type(ptr, i64, ptr)
                                        declare ptr @sable_class_type(ptr, ptr, ptr)
                                        declare void @sable_register_generic_class(ptr, ptr)
                                        declare void @sable_opaque_share(ptr, ptr)
                                        declare i64 @sable_enum_tag(ptr, ptr)
                                        declare void @sable_enum_inject(ptr, i64, ptr)
                                        declare ptr @sable_enum_payload(ptr, ptr)
                                        declare ptr @sable_field_address(ptr, i64, ptr)
                                        declare ptr @sable_opaque_type(ptr, ptr)
                                        declare ptr @sable_opaque_describe(ptr, ptr)
                                        declare void @sable_register_describer(ptr, ptr)
                                        declare ptr @sable_opaque_debug_describe(ptr, ptr)
                                        declare void @sable_register_debug_describer(ptr, ptr)
                                        declare ptr @sable_opaque_erase_error(ptr, ptr)
                                        declare ptr @sable_object_ancestor(ptr, ptr)
                                        declare ptr @sable_structural_union_type(i64, ptr)
                                        declare void @sable_union_inject(ptr, ptr, ptr, ptr)
                                        declare ptr @sable_union_case_metadata(ptr, ptr)
                                        declare ptr @sable_union_case_payload(ptr, ptr)
                                        declare void @sable_register_error_eraser(ptr, ptr)
                                        declare ptr @sable_opaque_alloc(ptr)
                                        declare ptr @sable_opaque_box(ptr, ptr)
                                        declare ptr @sable_existential_unique(ptr, ptr, i64)
                                        declare ptr @sable_existential_metadata(ptr, ptr)
                                        declare ptr @sable_existential_box(ptr, ptr, ptr)
                                        declare zeroext i1 @sable_existential_cast(ptr, ptr, ptr)
                                        declare void @sable_register_caster(ptr, ptr)
                                        declare ptr @sable_box_unique(ptr, ptr)
                                        declare void @sable_opaque_free(ptr)
                                        declare void @sable_register_boxer(ptr, ptr)
                                        declare void @sable_register_callable(ptr, ptr)
                                        declare i64 @sable_callable_type_count()
                                        declare ptr @sable_callable_type(i64)
                                        declare ptr @sable_callable_members(i64)
                                        declare ptr @sable_witness_table_required(ptr, ptr)
                                        declare void @llvm.memmove.p0.p0.i64(ptr, ptr, i64, i1)
                                        declare void @llvm.memset.p0.i64(ptr, i8, i64, i1)
                                        declare ptr @sable_raw_alloc(i64, i64)
                                        declare void @sable_raw_free(ptr)

                                        """;

    sealed partial class FunctionEmitter {
        /// <summary>
        ///     What the function finds once where it starts, by what it is: the
        ///     registry's tables of types known here, and the metadata of
        ///     arrays and slices of types whose metadata it has from the start.
        /// </summary>
        readonly Dictionary<string, string> _knownTables = new(StringComparer.Ordinal);

        /// <summary>True for metadata the function has where it starts: a parameter's, a constant, an opaque type's, or an array's of one.</summary>
        bool KnownAtEntry(SilValue metadata) =>
            metadata switch {
                SilArgument argument => argument.Block == function.Entry,
                MetadataInst => true,
                BuiltinInst { Name: var name } when name.StartsWith("opaque_metadata:", StringComparison.Ordinal) => true,
                BuiltinInst { Name: "metadata_array" or "metadata_slice", Operands: [var element] } => KnownAtEntry(element),
                _ => false,
            };

        /// <summary>
        ///     The builtins that read a type's metadata, call its value
        ///     witnesses, and look a conformance up in the registry; false for
        ///     any other.
        /// </summary>
        /// <summary>A load of the pointer at an index of one of a witness table's arrays, its field <paramref name="field" />.</summary>
        string TableEntry(string table, int field, int index) {
            var at = Fresh();
            Line($"{at} = getelementptr inbounds {module.WitnessTableRecord}, ptr {table}, i32 0, i32 {field}");
            var array = Fresh();
            Raw(module.LoadRef(array, at));
            var slot = Fresh();
            Line($"{slot} = getelementptr inbounds {module.RefType}, ptr {array}, i64 {index}");
            var entry = Fresh();
            Raw(module.LoadRef(entry, slot));
            return $"getelementptr i8, ptr {entry}, i64 0";
        }

        bool MetadataBuiltin(BuiltinInst builtin, string[] operands) {
            string Result() {
                var result = Fresh();
                _names[builtin] = result;
                return result;
            }

            string Field(string metadata, int field) {
                var at = Fresh();
                Line($"{at} = getelementptr inbounds %SableTypeMetadata, ptr {metadata}, i32 0, i32 {field}");
                return at;
            }

            // A witness of the metadata's value-witness table.
            string Witness(string metadata, int witness) {
                var table = Fresh();
                Line($"{table} = load ptr, ptr {Field(metadata, MetadataWitnessesField)}");
                var at = Fresh();
                Line($"{at} = getelementptr inbounds %SableValueWitnesses, ptr {table}, i32 0, i32 {witness}");
                var function = Fresh();
                Line($"{function} = load ptr, ptr {at}");
                return function;
            }

            // A value in memory of its own, for a witness to work on.
            string Slot(SilType type, string? value) {
                var slot = Fresh();
                Line($"{slot} = alloca {Type(type)}{StorageAlign(type)}");
                if (value is not null) {
                    Line($"store {Type(type)} {value}, ptr {slot}{StorageAlign(type)}");
                }

                return slot;
            }

            switch (builtin.Name) {
                case "metadata_kind" or "metadata_size" or "metadata_alignment" or "metadata_stride" or "metadata_flags" or "metadata_field_count" or "metadata_argument_count": {
                    var field = builtin.Name switch {
                        "metadata_kind" => MetadataKindField,
                        "metadata_size" => MetadataSizeField,
                        "metadata_alignment" => MetadataAlignmentField,
                        "metadata_stride" => MetadataStrideField,
                        "metadata_flags" => MetadataFlagsField,
                        "metadata_field_count" => MetadataFieldCountField,
                        _ => MetadataArgumentCountField,
                    };
                    Line($"{Result()} = load i64, ptr {Field(operands[0], field)}");
                    return true;
                }

                case "metadata_name":
                    Line($"{Result()} = call ptr @sable_metadata_name(ptr {operands[0]})");
                    return true;

                case "metadata_field_name":
                    Line($"{Result()} = call ptr @sable_metadata_field_name(ptr {operands[0]}, i64 {operands[1]})");
                    return true;

                case "metadata_field_offset":
                    Line($"{Result()} = call i64 @sable_metadata_field_offset(ptr {operands[0]}, i64 {operands[1]})");
                    return true;

                case "metadata_field_type":
                    Line($"{Result()} = call ptr @sable_metadata_field_type(ptr {operands[0]}, i64 {operands[1]})");
                    return true;

                case "metadata_argument":
                    Line($"{Result()} = call ptr @sable_metadata_argument(ptr {operands[0]}, i64 {operands[1]})");
                    return true;

                // One record per type in an image, so equal addresses are one type; across
                // images (a Sable shared library and the program) the runtime compares names.
                case "metadata_equal":
                    Line($"{Result()} = call i1 @sable_metadata_equal(ptr {operands[0]}, ptr {operands[1]})");
                    return true;

                case "callable_type_count":
                    Line($"{Result()} = call i64 @sable_callable_type_count()");
                    return true;

                case "callable_type":
                    Line($"{Result()} = call ptr @sable_callable_type(i64 {operands[0]})");
                    return true;

                case "callable_members": {
                    var accessor = Fresh();
                    Line($"{accessor} = call ptr @sable_callable_members(i64 {operands[0]})");
                    Line($"{Result()} = call {Type(builtin.Type)} {accessor}()");
                    return true;
                }

                case "metadata_hash":
                    Line($"{Result()} = call i64 @sable_metadata_hash(ptr {operands[0]})");
                    return true;

                case "metadata_is_subtype":
                    Line($"{Result()} = call i1 @sable_metadata_is_subtype(ptr {operands[0]}, ptr {operands[1]})");
                    return true;

                // An object's class, or the one it inherits from of a generic class's name.
                case var ancestor when ancestor.StartsWith("object_metadata_as:", StringComparison.Ordinal):
                    Line($"{Result()} = call ptr @sable_object_ancestor(ptr {operands[0]}, ptr {module.TrapMessage(ancestor["object_metadata_as:".Length..])})");
                    return true;

                // An object's own class: its header's object metadata's type metadata.
                case "object_metadata": {
                    var header = Fresh();
                    Line($"{header} = load ptr, ptr {operands[0]}");
                    var at = Fresh();
                    Line($"{at} = getelementptr inbounds {ObjectMetadataHead}, ptr {header}, i32 0, i32 {ObjectMetadataTypeField}");
                    Line($"{Result()} = load ptr, ptr {at}");
                    return true;
                }

                // A copy of the value, made by the metadata's initializeWithCopy (or moved by its initializeWithTake).
                case "value_witness_copy" or "value_witness_take": {
                    var type = builtin.Operands[1].Type;
                    var source = Slot(type, operands[1]);
                    var destination = Slot(type, null);
                    var witness = Witness(operands[0], builtin.Name == "value_witness_copy" ? CopyWitness : TakeWitness);
                    Line($"call void {witness}(ptr {destination}, ptr {source}, ptr {operands[0]})");
                    Line($"{Result()} = load {Type(type)}, ptr {destination}{StorageAlign(type)}");
                    return true;
                }

                // The value copied over what the storage holds, by the metadata's assignWithCopy.
                case "value_witness_assign": {
                    var type = builtin.Operands[2].Type;
                    var source = Slot(type, operands[2]);
                    var witness = Witness(operands[0], AssignWitness);
                    Line($"call void {witness}(ptr {operands[1]}, ptr {source}, ptr {operands[0]})");
                    return true;
                }

                // The value destroyed, by the metadata's destroy.
                case "value_witness_destroy": {
                    var source = Slot(builtin.Operands[1].Type, operands[1]);
                    var witness = Witness(operands[0], DestroyWitness);
                    Line($"call void {witness}(ptr {source}, ptr {operands[0]})");
                    return true;
                }

                // What an existential's box holds: its dynamic type's metadata.
                case "box_metadata":
                    Line($"{Result()} = call ptr @sable_box_value_metadata(ptr {operands[0]})");
                    return true;

                // An existential's value (#299): where its box holds it, past
                // the header, aligned as the value's type is; or, with no box
                // (step 2), its inline buffer, copied to a slot of the
                // frame's — on that path alone, so that where the existential
                // itself is never escapes to the witness and stays in registers.
                case "box_project": {
                    var layout = (StructType)builtin.Operands[0].Type;
                    var box = Fresh();
                    Line($"{box} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, 0)}");
                    var inline = Fresh();
                    Line($"{inline} = icmp eq ptr {box}, null");
                    var inBuffer = NewLabel("inline");
                    var inBox = NewLabel("boxed");
                    var projected = NewLabel("projected");
                    Line($"br i1 {inline}, label %{inBuffer}, label %{inBox}");
                    Continue(inBuffer);
                    var slot = Fresh();
                    var buffer = Fresh();
                    Line($"{buffer} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, layout.Fields.Count - 1)}");
                    _entryAllocas.Append($"  {slot} = alloca {Type(SilType.ExistentialBuffer)}, align 8\n");
                    Line($"store {Type(SilType.ExistentialBuffer)} {buffer}, ptr {slot}, align 8");
                    Line($"br label %{projected}");
                    Continue(inBox);
                    var alignment = Fresh();
                    var offset = Fresh();
                    Line($"{alignment} = load i64, ptr {Field(operands[1], MetadataAlignmentField)}");
                    var wider = Fresh();
                    Line($"{wider} = icmp ugt i64 {alignment}, {ObjectHeaderSize}");
                    Line($"{offset} = select i1 {wider}, i64 {alignment}, i64 {ObjectHeaderSize}");
                    var boxed = Fresh();
                    Line($"{boxed} = getelementptr inbounds i8, ptr {box}, i64 {offset}");
                    Line($"br label %{projected}");
                    Continue(projected);
                    Line($"{Result()} = phi ptr [ {slot}, %{inBuffer} ], [ {boxed}, %{inBox} ]");
                    return true;
                }

                // Its address: the inline buffer's, with no box; or the box's
                // value, the box first made the existential's own.
                case "box_project_unique": {
                    var layout = (StructType)((AddressType)builtin.Operands[0].Type).Pointee;
                    SiteForRuntime();
                    Line($"{Result()} = call ptr @sable_existential_unique(ptr {operands[0]}, ptr {operands[1]}, i64 {TypeLayout.FieldOffset(layout, layout.Fields.Count - 1)})");
                    return true;
                }

                // What an existential holds, its dynamic type: its metadata
                // field for a value held inline, the box's otherwise.
                case "existential_metadata": {
                    var layout = (StructType)builtin.Operands[0].Type;
                    var box = Fresh();
                    var held = Fresh();
                    Line($"{box} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, 0)}");
                    Line($"{held} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, 1)}");
                    Line($"{Result()} = call ptr @sable_existential_metadata(ptr {box}, ptr {held})");
                    return true;
                }

                // Its box, shared; or a new one, of the value its buffer holds.
                case "existential_box": {
                    var layout = (StructType)builtin.Operands[0].Type;
                    var box = Fresh();
                    var held = Fresh();
                    var buffer = Fresh();
                    Line($"{box} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, 0)}");
                    Line($"{held} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, 1)}");
                    Line($"{buffer} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, layout.Fields.Count - 1)}");
                    var slot = Fresh();
                    _entryAllocas.Append($"  {slot} = alloca {Type(SilType.ExistentialBuffer)}, align 8\n");
                    Line($"store {Type(SilType.ExistentialBuffer)} {buffer}, ptr {slot}, align 8");
                    SiteForRuntime();
                    Line($"{Result()} = call ptr @sable_existential_box(ptr {box}, ptr {slot}, ptr {held})");
                    return true;
                }

                // A buffer holding a trivial value, its bits; or zeroed, unused.
                case "existential_inline": {
                    if (builtin.Operands.Count == 0) {
                        _names[builtin] = "zeroinitializer";
                        return true;
                    }

                    var held = builtin.Operands[0].Type;
                    var slot = Fresh();
                    _entryAllocas.Append($"  {slot} = alloca {Type(SilType.ExistentialBuffer)}, align 8\n");
                    Line($"store {Type(SilType.ExistentialBuffer)} zeroinitializer, ptr {slot}, align 8");
                    Line($"store {Type(held)} {operands[0]}, ptr {slot}, align 8");
                    Line($"{Result()} = load {Type(SilType.ExistentialBuffer)}, ptr {slot}, align 8");
                    return true;
                }

                case "existential_is_inline": {
                    var layout = (StructType)builtin.Operands[0].Type;
                    var box = Fresh();
                    Line($"{box} = extractvalue {Type(layout)} {operands[0]}, {FieldSlot(layout, 0)}");
                    Line($"{Result()} = icmp eq ptr {box}, null");
                    return true;
                }

                case "existential_no_box":
                    _names[builtin] = "null";
                    return true;

                // A trivial value's storage, borrowed: a slot of the frame's, holding a copy.
                case "trivial_address": {
                    var held = builtin.Operands[0].Type;
                    var slot = Fresh();
                    _entryAllocas.Append($"  {slot} = alloca {Type(held)}{StorageAlign(held)}\n");
                    Line($"store {Type(held)} {operands[0]}, ptr {slot}{StorageAlign(held)}");
                    _names[builtin] = slot;
                    return true;
                }

                case "witness_table_exists":
                    Line($"{Result()} = icmp ne ptr {operands[0]}, null");
                    return true;

                // Unspecialised code's values (#297): an address seen as another
                // type is the same address, and a value is the address of its buffer.
                case "opaque_cast" or "opaque_address":
                    _names[builtin] = operands[0];
                    return true;
                // The metadata of an array of the type, made at run time.
                // Of an element's known where the function starts, made there,
                // once, whichever calls want it.
                case "metadata_array" or "metadata_slice": {
                    var made = $"call ptr @sable_{builtin.Name["metadata_".Length..]}_type(ptr {module.RuntimeCache()}, ptr {operands[0]})";
                    if (!KnownAtEntry(builtin.Operands[0])) {
                        Line($"{Result()} = {made}");
                        return true;
                    }

                    var key = $"{builtin.Name}:{operands[0]}";
                    if (!_knownTables.TryGetValue(key, out var found)) {
                        found = Fresh();
                        _entryAllocas.Append($"  {found} = {made}\n");
                        _knownTables[key] = found;
                    }

                    _names[builtin] = found;
                    return true;
                }
                case "opaque_borrow_as" or "opaque_take_as":
                    _names[builtin] = operands[0];
                    return true;
                case "opaque_copy_as": {
                    var known = Result();
                    Line($"{known} = load {Type(builtin.Type)}, ptr {operands[0]}, align {Math.Max(TypeLayout.Align(builtin.Type), 1)}");
                    Own(true, builtin.Type, known);
                    return true;
                }
                case "opaque_type":
                    Line($"{Result()} = call ptr @sable_opaque_type(ptr {operands[0]}, ptr {operands[1]})");
                    return true;
                // An error of one, boxed as 'any Error' by its type's eraser, which the runtime finds.
                case "union_inject":
                    Line($"call void @sable_union_inject(ptr {operands[0]}, ptr {OpaqueMetadata(builtin.Operands[0].Type)}, ptr {operands[1]}, ptr {OpaqueMetadata(((AddressType)builtin.Operands[1].Type).Pointee)})");
                    return true;
                case "union_case_metadata" or "union_case_payload":
                    Line($"{Result()} = call ptr @sable_{builtin.Name}(ptr {operands[0]}, ptr {operands[1]})");
                    return true;
                case "opaque_erase_error":
                    Line($"{Result()} = call ptr @sable_opaque_erase_error(ptr {operands[0]}, ptr {OpaqueMetadata(builtin.Operands[0].Type)})");
                    return true;
                // A call that opens a Type: a result's buffer, its box, and the buffer let go.
                case "opaque_alloc":
                    Line($"{Result()} = call ptr @sable_opaque_alloc(ptr {operands[0]})");
                    return true;
                case "opaque_box":
                    SiteForRuntime();
                    Line($"{Result()} = call ptr @sable_opaque_box(ptr {operands[0]}, ptr {operands[1]})");
                    return true;
                case "existential_cast":
                    Line($"{Result()} = call zeroext i1 @sable_existential_cast(ptr {operands[0]}, ptr {operands[1]}, ptr {operands[2]})");
                    return true;
                case "opaque_free":
                    Line($"call void @sable_opaque_free(ptr {operands[0]})");
                    return true;
                case "generic_describe":
                    SiteForRuntime();
                    Line($"{Result()} = call ptr @sable_opaque_describe(ptr {operands[0]}, ptr {operands[1]})");
                    return true;
                case "generic_debug_describe":
                    SiteForRuntime();
                    Line($"{Result()} = call ptr @sable_opaque_debug_describe(ptr {operands[0]}, ptr {operands[1]})");
                    return true;
            }

            // The table of a protocol the table's protocol refines.
            if (builtin.Name.StartsWith("witness_base:", StringComparison.Ordinal)) {
                var index = int.Parse(builtin.Name["witness_base:".Length..], CultureInfo.InvariantCulture);
                Line($"{Result()} = {TableEntry(operands[0], WitnessTableBases, index)}");
                return true;
            }

            // A table code that knows the type refers to: the constant this
            // module — or this unit, whose copy is the one the linker keeps
            // of every unit's, as the registry's is — made for it. Else the
            // registry's answer, kept the first time it is found: for a type
            // known here, found once where the function starts, whichever
            // calls want it.
            if (builtin.Name.StartsWith("witness_table_known:", StringComparison.Ordinal)) {
                var protocol = builtin.Name["witness_table_known:".Length..];
                if (builtin.Operands[0] is MetadataInst { Described: var described } metadata && !SilType.MentionsOpaque(described)) {
                    if (module._module?.FindWitnessTable(described, protocol) is { } known) {
                        _names[builtin] = module.WitnessTableGlobal(known);
                        return true;
                    }

                    var key = $"{described}:{protocol}";
                    if (!_knownTables.TryGetValue(key, out var found)) {
                        found = Fresh();
                        _entryAllocas.Append($"  {found} = call ptr @sable_witness_table_cached(ptr {module.WitnessCache()}, ptr {module.TypeMetadataGlobal(described)}, ptr {module.ProtocolDescriptor(protocol)})\n");
                        _knownTables[key] = found;
                    }

                    _names[builtin] = found;
                    return true;
                }

                var cache = module.WitnessCache();
                Line($"{Result()} = call ptr @sable_witness_table_cached(ptr {cache}, ptr {operands[0]}, ptr {module.ProtocolDescriptor(protocol)})");
                return true;
            }

            // A requirement's witness in the generic calling convention.
            if (builtin.Name.StartsWith("witness_generic:", StringComparison.Ordinal)) {
                var index = int.Parse(builtin.Name["witness_generic:".Length..], CultureInfo.InvariantCulture);
                var slot = Fresh();
                Line($"{slot} = getelementptr inbounds i8, ptr {operands[0]}, i64 {WitnessTableEntries + 8 * index}");
                Line($"{Result()} = load ptr, ptr {slot}");
                return true;
            }

            // An opaque type's metadata, found where the function starts.
            if (builtin.Name.StartsWith("opaque_metadata:", StringComparison.Ordinal)) {
                _names[builtin] = OpaqueMetadata(new OpaqueType(builtin.Name["opaque_metadata:".Length..]));
                return true;
            }

            // An associated type's metadata, as the conformance binds it.
            if (builtin.Name.StartsWith("witness_associated:", StringComparison.Ordinal)) {
                var index = int.Parse(builtin.Name["witness_associated:".Length..], CultureInfo.InvariantCulture);
                Line($"{Result()} = {TableEntry(operands[0], WitnessTableAssociated, index)}");
                return true;
            }

            // The registry's table of a type a call opened a Type as: a trap when it does not conform.
            if (builtin.Name.StartsWith("witness_table_required:", StringComparison.Ordinal)) {
                SiteForRuntime();
                Line($"{Result()} = call ptr @sable_witness_table_required(ptr {operands[0]}, ptr {module.ProtocolDescriptor(builtin.Name["witness_table_required:".Length..])})");
                return true;
            }

            // The registry: the witness table of the type's conformance to the protocol, or null.
            if (builtin.Name.StartsWith("witness_table:", StringComparison.Ordinal)) {
                Line($"{Result()} = call ptr @sable_witness_table(ptr {operands[0]}, ptr {module.ProtocolDescriptor(builtin.Name["witness_table:".Length..])})");
                return true;
            }

            return false;
        }
    }
}
