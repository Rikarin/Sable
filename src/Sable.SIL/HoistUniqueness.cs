namespace Sable.SIL;

/// <summary>
///     Copy-on-write, checked once per loop rather than once per write.
/// </summary>
/// <remarks>
///     Writing an element of an array first makes the array the only
///     reference to its buffer — a check, and a call to copy it when it is
///     shared, on every write. In a loop whose only uses of the array's
///     variable are reading it and writing its elements, nothing in the loop
///     can share the buffer again: so it is made unique once, before the
///     loop, and every write inside stores in place (<c>array_set_unique</c>,
///     <c>array_element_addr_unique</c> for a field of one,
///     and <c>simd_store_unique</c> for a vector's),
///     with no call that could change the variable — which lets LLVM keep the
///     buffer and its count in registers. The variable is a local slot or an
///     inout parameter, which exclusivity keeps unshared for the call, or an
///     array field of one (<c>self.keys</c> in a mutating method): then the
///     loop may do anything with the other fields, but must neither copy the
///     struct nor lend it whole, either of which could share the buffer.
/// </remarks>
public sealed class HoistUniqueness : ISilPass {
    public string Name => "hoist-uniqueness";

    public void Run(SilFunction function) {
        if (function.Blocks.Count == 0) {
            return;
        }

        var dominators = SilVerifier.Dominators(function);
        var predecessors = function.Blocks.ToDictionary(static b => b, static _ => new List<SilBlock>());
        foreach (var block in function.Blocks) {
            foreach (var successor in block.Successors) {
                if (predecessors.TryGetValue(successor, out var list)) {
                    list.Add(block);
                }
            }
        }

        // Natural loops: a header, and every block that reaches a back edge into it without passing it.
        var loops = new Dictionary<SilBlock, HashSet<SilBlock>>();
        foreach (var block in function.Blocks) {
            foreach (var header in block.Successors) {
                if (!dominators.TryGetValue(block, out var dominating) || !dominating.Contains(header)) {
                    continue;
                }

                if (!loops.TryGetValue(header, out var body)) {
                    loops[header] = body = [header];
                }

                var pending = new Stack<SilBlock>([block]);
                while (pending.Count > 0) {
                    var next = pending.Pop();
                    if (body.Add(next)) {
                        foreach (var predecessor in predecessors[next]) {
                            pending.Push(predecessor);
                        }
                    }
                }
            }
        }

        var uses = new Uses(function);
        UniqueViews(function, uses);
        uses = new Uses(function);

        // Outermost first: a whole nest made unique once, before all of it.
        foreach (var (header, body) in loops.OrderByDescending(static l => l.Value.Count)) {
            var places = body.SelectMany(static b => b.Instructions)
                .OfType<BuiltinInst>()
                .Where(static b => IsCheckedWrite(b.Name))
                .Select(static b => PlaceOf(b.Operands[0]))
                .OfType<Place>()
                .Distinct()
                .ToList();

            foreach (var place in places) {
                var outsides = predecessors[header].Where(p => !body.Contains(p)).ToList();
                if (!OnlyFieldReadAndWritten(place.Root, place.Steps, 0, body, uses)
                    || place.Path.Length > 0 && !WrittenBeforeLeaving(place, header, body, dominators)
                    || place.Root is AllocStackInst { Block: var made } && outsides.Any(o => !dominators.TryGetValue(o, out var over) || !over.Contains(made!))) {
                    continue;
                }

                foreach (var outside in outsides) {
                    var at = place.Root;
                    foreach (var step in place.Steps) {
                        SilInstruction projection = step.Tuple ? new TupleElementAddrInst(at, step.Index) : new StructElementAddrInst(at, step.Index);
                        projection.Block = outside;
                        projection.Location = outside.Terminator?.Location;
                        outside.Instructions.Insert(outside.Instructions.Count - 1, projection);
                        at = projection;
                    }

                    var unique = new BuiltinInst("array_make_unique", SilType.Unit, at) { Block = outside, Location = outside.Terminator?.Location };
                    outside.Instructions.Insert(outside.Instructions.Count - 1, unique);
                }

                foreach (var write in body.SelectMany(static b => b.Instructions).OfType<BuiltinInst>()
                             .Where(b => IsCheckedWrite(b.Name) && place.Equals(PlaceOf(b.Operands[0]))).ToList()) {
                    write.Rename(InPlace(write.Name));
                }

                uses = new Uses(function);
            }
        }
    }

    /// <summary>
    ///     A place an array is in: a local slot or an inout parameter, or a
    ///     field of one, through the struct fields and tuple elements named —
    ///     <c>self.keys</c> of a collection that is a struct of arrays, or
    ///     <c>g.1.cells</c> of an inout tuple. The path is its steps, each
    ///     <c>s</c> or <c>t</c> and an index, joined by dots.
    /// </summary>
    sealed record Place(SilValue Root, string Path) {
        public Step[] Steps => Path.Length == 0 ? [] : [..Path.Split('.').Select(static s => new Step(s[0] == 't', int.Parse(s[1..])))];

        public bool Equals(Place? other) => other is not null && ReferenceEquals(Root, other.Root) && Path == other.Path;

        public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Root), Path);
    }

    /// <summary>
    ///     Whether every way out of the loop but its test at the top comes
    ///     after a write of the place: a field's array is made unique before
    ///     a loop only where the loop goes on to write it, not where it
    ///     mostly leaves first — MessagePackParser's loop closing what is
    ///     open returns at its first turn, nearly always, before it writes.
    /// </summary>
    static bool WrittenBeforeLeaving(Place place, SilBlock header, HashSet<SilBlock> body, Dictionary<SilBlock, HashSet<SilBlock>> dominators) {
        var writes = body.Where(b => b.Instructions.OfType<BuiltinInst>().Any(w => IsCheckedWrite(w.Name) && place.Equals(PlaceOf(w.Operands[0])))).ToList();
        foreach (var exit in body.Where(b => b != header && b.Successors.Any(s => !body.Contains(s)))) {
            if (!dominators.TryGetValue(exit, out var over) || !writes.Any(over.Contains)) {
                return false;
            }
        }

        return true;
    }

    /// <summary>A step of a place's path: a struct's field, or a tuple's element.</summary>
    readonly record struct Step(bool Tuple, int Index) {
        public override string ToString() => (Tuple ? "t" : "s") + Index;
    }

    /// <summary>The step a projection of an address, or an extract from a borrowed value, takes; null for anything else.</summary>
    static Step? StepOf(SilInstruction projection) => projection switch {
        StructElementAddrInst field => new Step(false, field.Field),
        TupleElementAddrInst element => new Step(true, element.Element),
        StructExtractInst field => new Step(false, field.Field),
        TupleExtractInst element => new Step(true, element.Element),
        _ => null,
    };

    /// <summary>The place an address is, or null where it is not a slot or an inout parameter, or an array field of one.</summary>
    static Place? PlaceOf(SilValue address) {
        if (address is StructElementAddrInst or TupleElementAddrInst && address.Type is not AddressType { Pointee: ArrayType }) {
            return null;
        }

        var steps = new List<Step>();
        while (address is StructElementAddrInst or TupleElementAddrInst) {
            var projection = (SilInstruction)address;
            steps.Insert(0, StepOf(projection)!.Value);
            address = projection.Operands[0];
        }

        return address is AllocStackInst or SilArgument { Type: AddressType } ? new Place(address, string.Join('.', steps)) : null;
    }

    /// <summary>
    ///     True when, inside the loop, the array at the fields below the
    ///     address is only read and its elements written: the address is
    ///     only projected to a field — another field is another place,
    ///     whatever is done with it — or borrowed to read the fields on the
    ///     way, never copied, stored or lent whole, which could share the
    ///     array's buffer.
    /// </summary>
    static bool OnlyFieldReadAndWritten(SilValue address, Step[] steps, int depth, HashSet<SilBlock> body, Uses uses) {
        if (depth == steps.Length) {
            return OnlyReadAndWritten(address, body, uses);
        }

        foreach (var user in uses.Of(address)) {
            if (!body.Contains(user.Block)) {
                continue;
            }

            var fine = user switch {
                StructElementAddrInst or TupleElementAddrInst when StepOf(user) != steps[depth] => true,
                StructElementAddrInst or TupleElementAddrInst => OnlyFieldReadAndWritten(user, steps, depth + 1, body, uses),
                LoadBorrowInst borrowed => FieldOnlyRead(borrowed, steps, depth, uses),
                _ => false,
            };

            if (!fine) {
                return false;
            }
        }

        return true;
    }

    /// <summary>A borrow of a struct or a tuple on the way to the array: its other fields used anyhow, and the array only read.</summary>
    static bool FieldOnlyRead(SilValue value, Step[] steps, int depth, Uses uses) {
        foreach (var user in uses.Of(value)) {
            var fine = user switch {
                EndBorrowInst => true,
                StructExtractInst or TupleExtractInst when StepOf(user) != steps[depth] => true,
                StructExtractInst or TupleExtractInst when depth + 1 == steps.Length => uses.Of(user).All(static reader => IsRead(reader)),
                StructExtractInst or TupleExtractInst => FieldOnlyRead(user, steps, depth + 1, uses),
                _ => false,
            };

            if (!fine) {
                return false;
            }
        }

        return true;
    }

    /// <summary>A read of an array that keeps nothing of its buffer.</summary>
    static bool IsRead(SilInstruction reader) =>
        reader is BuiltinInst { Name: "array_get" or "array_get_borrowed" or "array_count" or "simd_load" }
        || reader is BuiltinInst read && read.Name.StartsWith("bytes_load_", StringComparison.Ordinal);

    /// <summary>A write that first makes its array the only reference to its buffer: an element, or an integer as bytes.</summary>
    static bool IsCheckedWrite(string name) =>
        name is "array_set" or "array_element_addr" or "simd_store" || name.StartsWith("bytes_store_U", StringComparison.Ordinal) || name.StartsWith("bytes_store_array_U", StringComparison.Ordinal);

    /// <summary>
    ///     An element's address is a write only of what it is used for: a
    ///     field stored or read where it is, as <c>a[i].x = v</c> does, and
    ///     not a call it is lent to.
    /// </summary>
    static bool PartsOnly(SilInstruction address, Uses uses) =>
        address.Type is not AddressType || uses.Of(address).All(user => user switch {
            StructElementAddrInst or TupleElementAddrInst or EnumPayloadAddrInst => PartsOnly(user, uses),
            StoreInst store => ReferenceEquals(store.Address, address) && !ReferenceEquals(store.Value, address),
            LoadInst { Kind: not LoadKind.Take } => true,
            _ => false,
        });

    /// <summary>The same write, of an array known to be that.</summary>
    static string InPlace(string name) =>
        name is "array_set" or "array_element_addr" or "simd_store" ? name + "_unique"
        : name.StartsWith("bytes_store_array_", StringComparison.Ordinal) ? "bytes_store_array_unique_" + name["bytes_store_array_".Length..]
        : "bytes_store_unique_" + name["bytes_store_".Length..];

    /// <summary>
    ///     An array's place viewed whole for a mutating member of
    ///     <c>Element[:]</c>, the member inlined: the array was made the only
    ///     reference to its buffer and moved into the view, so while the view
    ///     is only read and written in place — never copied, nor handed to a
    ///     call — every write through it stores in place, with no check.
    /// </summary>
    static void UniqueViews(SilFunction function, Uses uses) {
        foreach (var slot in function.Blocks.SelectMany(static b => b.Instructions).OfType<AllocStackInst>().ToList()) {
            if (slot.ElementType is not SliceType || !IsUniqueView(slot, uses)) {
                continue;
            }

            if (StoredInPlace(slot, uses)) {
                continue;
            }

            foreach (var write in uses.Of(slot).OfType<BuiltinInst>().ToList()) {
                if (IsCheckedWrite(write.Name)) {
                    write.Rename(InPlace(write.Name));
                }
            }
        }
    }

    /// <summary>
    ///     A view made for one store of an integer's bytes — what
    ///     <c>bytes.writeU32(…)</c> comes to — is not made: the store is of the
    ///     array in its place, which a loop of them can then make unique once,
    ///     where a view in each step moves the array out and back.
    /// </summary>
    static bool StoredInPlace(AllocStackInst slot, Uses uses) {
        StoreInst? made = null;
        BuiltinInst? written = null;
        LoadInst? taken = null;
        foreach (var user in uses.Of(slot)) {
            switch (user) {
                case StoreInst store when made is null:
                    made = store;
                    break;

                case BuiltinInst write when written is null && write.Name.StartsWith("bytes_store_U", StringComparison.Ordinal):
                    written = write;
                    break;

                case LoadInst { Kind: LoadKind.Take } take when taken is null:
                    taken = take;
                    break;

                case DestroyAddrInst or DeallocStackInst:
                    break;

                default:
                    return false;
            }
        }

        // All of it in one block, the array taken from a place of its own and
        // put back there, and nothing else of the place's between.
        if (made is not { Value: BuiltinInst { Name: "slice_of_take", Operands: [LoadInst { Address: var place } array] } view }
            || written is null || taken is null
            || place is not (AllocStackInst or SilArgument)
            || uses.Of(taken) is not [BuiltinInst { Name: "array_of_slice_take" } back]
            || uses.Of(back) is not [StoreInst { Kind: StoreKind.Init } put]
            || !ReferenceEquals(put.Address, place)) {
            return false;
        }

        var block = array.Block!;
        var instructions = block.Instructions;
        var first = instructions.IndexOf(array) - 1;
        var last = instructions.IndexOf(put);
        if (written.Block != block || last < first
            || uses.Of(place).Any(u => u.Block == block && instructions.IndexOf(u) is var at && at > first + 1 && at < last)) {
            return false;
        }

        written.Rename("bytes_store_array_" + written.Name["bytes_store_".Length..]);
        written.SetOperand(0, place);
        HashSet<SilInstruction> gone = [instructions[first], array, view, made, taken, back, put, slot];
        foreach (var user in uses.Of(slot)) {
            if (user is DestroyAddrInst or DeallocStackInst) {
                gone.Add(user);
            }
        }

        foreach (var holder in gone.Select(static i => i.Block!).Distinct().ToList()) {
            holder.Instructions.RemoveAll(gone.Contains);
        }

        return true;
    }

    static bool IsUniqueView(AllocStackInst slot, Uses uses) {
        var made = false;
        foreach (var user in uses.Of(slot)) {
            switch (user) {
                case StoreInst { Kind: StoreKind.Init, Value: BuiltinInst { Name: "slice_of_take", Operands: [LoadInst { Kind: LoadKind.Take } taken] } } store
                    when !made && ReferenceEquals(store.Address, slot) && MadeUniqueJustBefore(taken):
                    made = true;
                    break;

                case BuiltinInst { Name: var name } write when (name.StartsWith("bytes_store_", StringComparison.Ordinal) || name is "array_set" or "array_set_unique" or "array_element_addr" or "array_element_addr_unique" or "simd_store" or "simd_store_unique")
                    && PartsOnly(write, uses) && ReferenceEquals(write.Operands[0], slot) && !write.Operands.Skip(1).Any(o => ReferenceEquals(o, slot)):
                    break;

                case LoadBorrowInst borrowed:
                    foreach (var reader in uses.Of(borrowed)) {
                        var reads = reader is EndBorrowInst
                            || reader is BuiltinInst { Name: var read } && (read is "array_get" or "array_get_borrowed" or "array_count" or "simd_load" || read.StartsWith("bytes_load_", StringComparison.Ordinal));
                        if (!reads) {
                            return false;
                        }
                    }

                    break;

                case LoadInst { Kind: LoadKind.Take }:
                case DestroyAddrInst:
                case DeallocStackInst:
                    break;

                case BuiltinInst marker when SharedStorage.IsMarker(marker.Name):
                    break;

                default:
                    return false;
            }
        }

        return made;
    }

    /// <summary>The array was taken from its place right after it was made the only reference to its buffer.</summary>
    static bool MadeUniqueJustBefore(LoadInst taken) {
        var instructions = taken.Block!.Instructions;
        var at = instructions.IndexOf(taken);
        return at > 0 && instructions[at - 1] is BuiltinInst { Name: "array_make_unique" } unique && ReferenceEquals(unique.Operands[0], taken.Address);
    }

    /// <summary>True when, inside the loop, the array is only borrowed to be read, and its elements written.</summary>
    static bool OnlyReadAndWritten(SilValue address, HashSet<SilBlock> body, Uses uses) {
        foreach (var user in uses.Of(address)) {
            if (!body.Contains(user.Block)) {
                continue;
            }

            switch (user) {
                case BuiltinInst write when (IsCheckedWrite(write.Name) || write.Name is "array_set_unique" or "array_element_addr_unique" or "simd_store_unique" || write.Name.StartsWith("bytes_store_", StringComparison.Ordinal))
                    && PartsOnly(write, uses)
                    && ReferenceEquals(write.Operands[0], address)
                    && !write.Operands.Skip(1).Any(o => ReferenceEquals(o, address)):
                    break;

                case LoadBorrowInst borrowed:
                    foreach (var reader in uses.Of(borrowed)) {
                        if (reader is not EndBorrowInst && !IsRead(reader)) {
                            return false;
                        }
                    }

                    break;

                default:
                    return false;
            }
        }

        return true;
    }
}
