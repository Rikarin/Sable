namespace Sable.SIL;

/// <summary>
///     A <c>let</c> that copies what stays put while the binding lives —
///     <c>let label = node.name</c> in a loop over a borrowed node, or
///     <c>let x = parameter</c> — borrows it instead: the retain at the top
///     of each turn and the release at the bottom pair across the turn and
///     go (docs/02 §2.2's loop-wide ARC motion).
/// </summary>
/// <remarks>
///     <para>
///         The binding's slot is stored once, with a copy loaded from storage
///         or of a borrowed parameter, and otherwise only read and destroyed
///         — or emptied, as <c>for x in array</c> lets go of its copy of the
///         array when the loop ends: so a loop over a parameter iterates the
///         caller's array, with no retain before it and no release after.
///         A parameter the caller lends outlives the call, and nothing the
///         function does can release it. Storage must stay as it is wherever
///         the slot may hold the copy — followed from the store along every
///         path to the slot's destroys, a loop's turn however many blocks
///         long: for a stack slot or an inout parameter, nothing is given its
///         address but to read it; for a field of an object a parameter
///         lends, nothing writes outside the function's own slots or releases
///         what could run a deinit — the rule <see cref="BorrowLoads" /> holds
///         a borrow to — and nothing it calls may write that field
///         (<see cref="ObjectWrites" />, #526). A copy that publishes
///         to another task is a copy made from the binding, not the binding's
///         own, and is untouched.
///     </para>
///     <para>
///         An element read out of an array, <c>let p = items[i]</c>, is held
///         the same way whatever it is — a struct of several references, read
///         a field at a time (#408) — when the array is one the caller lends
///         or is borrowed from storage that stays as it is: read in place, as
///         <c>items[i].a</c> and <c>for p in items</c> read it.
///     </para>
///     <para>
///         Then the slot holds the value unretained, as
///         <see cref="BorrowFields" /> leaves one: <c>alloc_stack [unmanaged]</c>,
///         stored with a borrow, never destroyed.
///     </para>
/// </remarks>
public sealed class BorrowLets : ISilPass {
    public string Name => "borrow-lets";

    /// <summary>
    ///     Runs the pass over a module, with the fields each of its functions
    ///     may write (<see cref="ObjectWrites" />) summarised as they are now,
    ///     once one is asked for: a call that writes none of the field a
    ///     binding is borrowed from leaves the borrow alone (#526). A run only
    ///     turns copies into borrows, which writes less, so the summary holds
    ///     while it lasts.
    /// </summary>
    public void Run(SilModule module) {
        var (outerModule, outerWrites) = (_summarised, _objectWrites);
        (_summarised, _objectWrites) = (module, null);
        try {
            foreach (var function in module.Functions) {
                Run(function);
            }
        } finally {
            (_summarised, _objectWrites) = (outerModule, outerWrites);
        }
    }

    // The module this thread's run of the pass is over, and what its functions may write, once asked;
    // outside a run, every call may write any field.
    [ThreadStatic] static SilModule? _summarised;
    [ThreadStatic] static ObjectWrites? _objectWrites;

    static ObjectWrites? WritesOf(SilModule? module) =>
        module is null || !ReferenceEquals(module, _summarised)
            ? null
            : _objectWrites ??= ObjectWrites.Summarise(module, BorrowFields.Summarise(module));

    public void Run(SilFunction function) {
        if (function.Blocks.Count == 0) {
            return;
        }

        var uses = new Uses(function);
        foreach (var slot in function.Blocks.SelectMany(static b => b.Instructions).OfType<AllocStackInst>().ToList()) {
            if (slot.Unmanaged || slot.ElementType.IsTrivial || slot.ElementType is NominalType { IsNoncopyable: true }) {
                continue;
            }

            // A value of one reference is borrowed from wherever it is loaded;
            // a struct of several, only from an array (#408).
            var onePointer = OnePointer(slot.ElementType);

            StoreInst? store = null;
            List<StoreInst> emptied = [];
            var fits = true;
            foreach (var user in uses.Of(slot)) {
                switch (user) {
                    // A loop's copy of an array, let go as the loop ends: the
                    // empty array, which an unmanaged slot holds as well.
                    case StoreInst { Kind: StoreKind.Assign, Value: BuiltinInst { Name: "array_empty" } empty } emptying
                        when ReferenceEquals(emptying.Address, slot) && uses.Of(empty).Count == 1:
                        emptied.Add(emptying);
                        break;
                    case StoreInst stored when ReferenceEquals(stored.Address, slot) && store is null:
                        store = stored;
                        break;
                    case LoadBorrowInst or LoadInst { Kind: LoadKind.Copy } or DestroyAddrInst or DeallocStackInst:
                        break;
                    // A field of it, only read: 'p.a'.
                    case StructElementAddrInst or TupleElementAddrInst when OnlyRead(user, uses):
                        break;
                    default:
                        fits = false;
                        break;
                }
            }

            if (!fits || store is null || uses.Of(store.Value).Count != 1 || store.Value is not SilInstruction copied || copied.Block != store.Block
                || !emptied.All(e => Unread(e, store, slot))) {
                continue;
            }

            switch (copied) {
                // An element of an array that stays as it is while the binding
                // holds it — 'let p = items[i]' — is read in place, as 'for p
                // in items' reads it: the slot holds it unretained.
                case BuiltinInst { Name: "array_get" } read when ArraySteady(read, store, slot, emptied, function):
                    Unmanage(slot, uses);
                    read.Rename("array_get_borrowed");
                    // The array's borrow lasts to the store at least.
                    if (read.Operands[0] is LoadBorrowInst lent) {
                        var body = store.Block.Instructions;
                        var at = body.IndexOf(store);
                        for (var k = body.IndexOf(read) + 1; k < at; k++) {
                            if (body[k] is EndBorrowInst { Borrowed: var ended } end && ReferenceEquals(ended, lent)) {
                                body.RemoveAt(k);
                                body.Insert(body.IndexOf(store) + 1, end);
                                break;
                            }
                        }
                    }

                    break;

                // A struct of one copied reference and trivial fields beside
                // it — a view, 'let bytes = text.utf8' (#477) — holds what the
                // copy is of as a bare copy would.
                case StructInst made when Wrapped(made, uses) is var (copy, field) && copy.Block == store.Block:
                    made.Borrowed = Borrow(copy, made, field, store, slot, emptied, function, uses);
                    break;

                case not null when !onePointer:
                    break;

                case CopyValueInst or LoadInst:
                    _ = Borrow(copied, store, 0, store, slot, emptied, function, uses);
                    break;
            }
        }
    }

    /// <summary>
    ///     Holds a copy unretained where what it copies stays put while the
    ///     slot holds it: operand <paramref name="operand" /> of
    ///     <paramref name="user" /> — the store, or the struct it stores — is
    ///     then what the copy is of, borrowed. False when it is not.
    /// </summary>
    static bool Borrow(SilInstruction copied, SilInstruction user, int operand, StoreInst store, AllocStackInst slot, List<StoreInst> emptied, SilFunction function, Uses uses) {
        switch (copied) {
            // A parameter the caller lends, or part of one: alive, and the
            // same, for the whole call. Not one the function owns, which
            // it may destroy while the slot holds it (#463).
            case CopyValueInst { Value: var parameter } copy
                when SilVerifier.OwnershipOf(parameter) == Ownership.Guaranteed && ForwardCopies.IsParameterBorrow(parameter, lent: true):
                Unmanage(slot, uses);
                user.SetOperand(operand, parameter);
                copy.Block.Instructions.Remove(copy);
                return true;

            // A copy of what is borrowed from storage that stays as it is, or
            // of a field of it — 'peek()' inlined borrows all of 'self' — the
            // borrow, lasting to the store at least (#477).
            case CopyValueInst { Value: var source } copy
                when BorrowOf(source) is { } lent && lent.Block == store.Block && Steady(lent.Address, lent, store, slot, emptied, function): {
                Unmanage(slot, uses);
                user.SetOperand(operand, source);
                var body = store.Block.Instructions;
                body.Remove(copy);
                for (var k = body.IndexOf(lent) + 1; k < body.IndexOf(store); k++) {
                    if (body[k] is EndBorrowInst { Borrowed: var ended } end && ReferenceEquals(ended, lent)) {
                        body.RemoveAt(k);
                        body.Insert(body.IndexOf(store) + 1, end);
                        break;
                    }
                }

                return true;
            }

            case LoadInst { Kind: LoadKind.Copy } load when Steady(load.Address, load, store, slot, emptied, function):
                Unmanage(slot, uses);
                var borrow = new LoadBorrowInst(load.Address) { Block = load.Block, Location = load.Location };
                var instructions = load.Block.Instructions;
                instructions[instructions.IndexOf(load)] = borrow;
                user.SetOperand(operand, borrow);
                instructions.Insert(instructions.IndexOf(store) + 1, new EndBorrowInst(borrow) { Block = load.Block, Location = store.Location });
                return true;

            default:
                return false;
        }
    }

    /// <summary>The borrow of storage a value is, or is a field of.</summary>
    static LoadBorrowInst? BorrowOf(SilValue value) =>
        value switch {
            LoadBorrowInst lent => lent,
            StructExtractInst extract => BorrowOf(extract.Value),
            TupleExtractInst extract => BorrowOf(extract.Value),
            _ => null,
        };

    /// <summary>
    ///     The one field of a struct that holds a reference, when it is a copy
    ///     made for the struct alone, of one reference, and every other field
    ///     is trivial.
    /// </summary>
    static (SilInstruction Copy, int Field)? Wrapped(StructInst made, Uses uses) {
        (SilInstruction, int)? found = null;
        for (var i = 0; i < made.Operands.Count; i++) {
            var field = made.Operands[i];
            if (field.Type.IsTrivial) {
                continue;
            }

            if (found is not null || field is not (CopyValueInst or LoadInst { Kind: LoadKind.Copy }) || !OnePointer(field.Type) || uses.Of(field).Count != 1) {
                return null;
            }

            found = ((SilInstruction) field, i);
        }

        return found;
    }

    /// <summary>
    ///     One reference, which whatever holds it keeps alive: an object, an
    ///     optional one, a string, an array or a slice (its buffer, with the
    ///     start and count beside it, #389).
    /// </summary>
    static bool OnePointer(SilType type) => BorrowFields.Referential(type) || type == SilType.String || type is ArrayType or SliceType;

    static void Unmanage(AllocStackInst slot, Uses uses) {
        slot.Unmanaged = true;
        // What owns nothing need not be emptied: the stores go, and the
        // empty arrays they stored.
        foreach (var emptying in uses.Of(slot).OfType<StoreInst>().Where(s => s.Value is BuiltinInst { Name: "array_empty" } && ReferenceEquals(s.Address, slot)).ToList()) {
            var instructions = emptying.Block.Instructions;
            instructions.Remove(emptying);
            instructions.Remove((SilInstruction) emptying.Value);
        }
        foreach (var destroy in uses.Of(slot).OfType<DestroyAddrInst>().ToList()) {
            destroy.Block.Instructions.Remove(destroy);
        }
    }

    /// <summary>
    ///     True when what an emptying store leaves in the slot is never read:
    ///     no read of the slot follows it but after the binding's store again.
    /// </summary>
    static bool Unread(StoreInst emptying, StoreInst store, AllocStackInst slot) {
        var seen = new HashSet<SilBlock>();
        var pending = new Queue<SilBlock>();
        bool Walk(SilBlock block, int start) {
            for (var i = start; i < block.Instructions.Count; i++) {
                switch (block.Instructions[i]) {
                    case var instruction when instruction == store:
                        return true;
                    case LoadBorrowInst { Address: var address } when ReferenceEquals(address, slot):
                    case LoadInst { Address: var loaded } when ReferenceEquals(loaded, slot):
                        return false;
                }
            }

            foreach (var successor in block.Successors) {
                if (seen.Add(successor)) {
                    pending.Enqueue(successor);
                }
            }

            return true;
        }

        if (!Walk(emptying.Block, emptying.Block.Instructions.IndexOf(emptying) + 1)) {
            return false;
        }

        while (pending.TryDequeue(out var next)) {
            if (!Walk(next, 0)) {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     True when the storage a copy is loaded from is not changed, nor
    ///     its object released, between the load and the store and wherever
    ///     after the slot may hold the copy — until it is destroyed or
    ///     emptied (<c>for x in array</c> as the loop ends, before the array
    ///     it copied is destroyed). The storage is a stack slot, an inout
    ///     parameter, or a field of an object a parameter lends.
    /// </summary>
    static bool Steady(SilValue address, SilInstruction load, StoreInst store, AllocStackInst slot, List<StoreInst> emptied, SilFunction function) {
        var exclusive = BorrowLoads.ExclusiveOf(address);
        if (exclusive is null && !OfParameter(address, function)) {
            return false;
        }

        // A 'let' field of what the caller lends never changes.
        if (BorrowHeld.LetField(address) is not null) {
            return true;
        }

        // A branch changes nothing; a call that can throw is a call. In a
        // slot or an inout parameter, what is given another field alone —
        // 'at += 1' beside 'self.text' — cannot change this one (#477). In an
        // object's field, what writes only other fields — a call of a
        // function that writes no object, or none of this field (#526).
        var field = exclusive is null ? ObjectWrites.FieldOf(address) : null;
        bool Spared(SilInstruction instruction) =>
            field is { } named && instruction is ApplyInst or TryApplyInst or StoreInst or LoadInst or BuiltinInst
            && WritesOf(function.Module) is { } writes && writes.Spares(instruction, named);
        bool Changes(SilInstruction instruction) =>
            instruction switch {
                DestroyAddrInst { Address: var destroyed } when ReferenceEquals(destroyed, slot) => false,
                TryApplyInst => !Spared(instruction),
                { IsTerminator: true } => false,
                _ => BorrowLoads.MayWrite(instruction, exclusive, null) && (exclusive is null ? !Spared(instruction) : !Apart(instruction, address, exclusive)),
            };

        var block = store.Block;
        for (var i = block.Instructions.IndexOf(load) + 1; i < block.Instructions.IndexOf(store); i++) {
            if (Changes(block.Instructions[i])) {
                return false;
            }
        }

        // Forward from the store: where the slot may hold the copy.
        var holdingIn = new HashSet<SilBlock>();
        var pending = new Queue<SilBlock>();
        bool Walk(SilBlock from, int start) {
            var holding = true;
            for (var i = start; i < from.Instructions.Count && holding; i++) {
                var instruction = from.Instructions[i];
                if (instruction is DestroyAddrInst { Address: var destroyed } && ReferenceEquals(destroyed, slot) || emptied.Contains(instruction)) {
                    holding = false;
                } else if (instruction == store || Changes(instruction)) {
                    return false;
                }
            }

            if (holding) {
                foreach (var successor in from.Successors) {
                    if (holdingIn.Add(successor)) {
                        pending.Enqueue(successor);
                    }
                }
            }

            return true;
        }

        if (!Walk(block, block.Instructions.IndexOf(store) + 1)) {
            return false;
        }

        while (pending.TryDequeue(out var next)) {
            if (!Walk(next, 0)) {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     True when the array an element is read from stays as it is, and
    ///     alive, wherever the slot may hold the element: an array the caller
    ///     lends, which nothing the function does can change or release
    ///     (<see cref="ForwardCopies" />' rule for reading one in place), or
    ///     one borrowed from storage that <see cref="Steady" /> holds still.
    ///     An async function's is left alone: what it holds across a
    ///     suspension, its frame keeps.
    /// </summary>
    static bool ArraySteady(BuiltinInst read, StoreInst store, AllocStackInst slot, List<StoreInst> emptied, SilFunction function) {
        if (function.Type.IsAsync) {
            return false;
        }

        var array = read.Operands[0];
        return array switch {
            LoadBorrowInst lent => lent.Block == store.Block && Steady(lent.Address, lent, store, slot, emptied, function),
            _ => SilVerifier.OwnershipOf(array) == Ownership.Guaranteed && ForwardCopies.IsParameterBorrow(array, lent: true),
        };
    }

    /// <summary>
    ///     True when every address of the exclusive storage the instruction is
    ///     given is of a field apart from <paramref name="address" />'s: the
    ///     two part at some struct or tuple, each in a field of its own.
    /// </summary>
    static bool Apart(SilInstruction instruction, SilValue address, SilValue exclusive) {
        var held = PathOf(address);
        foreach (var operand in instruction.Operands) {
            if (operand.Type is not AddressType || !BorrowLoads.SameStorage(BorrowLoads.ExclusiveOf(operand), exclusive)) {
                continue;
            }

            var given = PathOf(operand);
            var parted = false;
            for (var i = 0; i < Math.Min(held.Count, given.Count) && !parted; i++) {
                if (held[i] != given[i]) {
                    // A field and a field, or an element and an element, of
                    // the same struct or tuple: they are apart. Not an enum's
                    // payload, which shares its storage with the other cases'.
                    parted = held[i].Kind == given[i].Kind && held[i].Kind != 'e';
                    if (!parted) {
                        return false;
                    }
                }
            }

            if (!parted) {
                return false;
            }
        }

        return true;
    }

    /// <summary>The fields an address goes through from its storage, outermost first: 's' a struct's, 't' a tuple's, 'e' an enum's payload.</summary>
    static List<(char Kind, int Index)> PathOf(SilValue address) {
        var path = new List<(char, int)>();
        while (true) {
            switch (address) {
                case StructElementAddrInst element:
                    path.Add(('s', element.Field));
                    address = element.Address;
                    continue;
                case TupleElementAddrInst element:
                    path.Add(('t', element.Element));
                    address = element.Address;
                    continue;
                case EnumPayloadAddrInst element:
                    path.Add(('e', element.Case));
                    address = element.Address;
                    continue;
            }

            path.Reverse();
            return path;
        }
    }

    /// <summary>A field's address only read through, a field of it at a time: <c>p.a</c>, <c>p.b.c</c>.</summary>
    internal static bool OnlyRead(SilInstruction field, Uses uses) =>
        uses.Of(field).All(user => user switch {
            LoadInst { Kind: LoadKind.Trivial or LoadKind.Copy } or LoadBorrowInst => true,
            StructElementAddrInst or TupleElementAddrInst => OnlyRead(user, uses),
            _ => false,
        });

    /// <summary>A field of an object a parameter lends, reached through fields and casts.</summary>
    internal static bool OfParameter(SilValue address, SilFunction function) =>
        address switch {
            RefElementAddrInst field => Lent(field.Reference, function),
            StructElementAddrInst element => OfParameter(element.Address, function),
            TupleElementAddrInst element => OfParameter(element.Address, function),
            EnumPayloadAddrInst element => OfParameter(element.Address, function),
            _ => false,
        };

    /// <summary>
    ///     An object the caller keeps alive for the whole call: a parameter
    ///     it lends; an object a field of one holds — a struct's, as
    ///     <c>self.tree</c> in a method of <c>struct Pass { let tree: Tree }</c>,
    ///     or an object's <c>let</c>; or what a local holds every store of
    ///     which is one of these, <c>let tree = p.tree</c> (#568). Which
    ///     object it is matters not to what may write its fields:
    ///     <see cref="ObjectWrites" /> names a field by its class, whatever
    ///     reaches it.
    /// </summary>
    static bool Lent(SilValue reference, SilFunction function, HashSet<AllocStackInst>? seen = null) =>
        reference switch {
            SilArgument argument => argument.Block == function.Entry && SilVerifier.OwnershipOf(argument) == Ownership.Guaranteed,
            UpcastInst upcast => Lent(upcast.Value, function, seen),
            UncheckedRefCastInst cast => Lent(cast.Value, function, seen),
            CopyValueInst copy => Lent(copy.Value, function, seen),
            // A field of a struct or a tuple the caller lends.
            StructExtractInst extract => Lent(extract.Value, function, seen),
            TupleExtractInst extract => Lent(extract.Value, function, seen),
            // An object held in a 'let' field of what is lent, as a closure's
            // context holds what it captured: alive, and the same, for the call.
            LoadBorrowInst { Address: RefElementAddrInst held } when BorrowHeld.LetField(held) == held => Lent(held.Reference, function, seen),
            LoadBorrowInst { Address: AllocStackInst slot } => SlotLent(slot, function, seen ?? []),
            LoadInst { Kind: LoadKind.Copy, Address: AllocStackInst slot } => SlotLent(slot, function, seen ?? []),
            _ => false,
        };

    /// <summary>
    ///     True when a stack slot holds only what is lent: stored, each time
    ///     with a lent value, and otherwise only read, destroyed or let go.
    ///     What is read from it is then one of those values.
    /// </summary>
    static bool SlotLent(AllocStackInst slot, SilFunction function, HashSet<AllocStackInst> seen) {
        if (!seen.Add(slot)) {
            return false;
        }

        var stored = false;
        foreach (var instruction in function.Blocks.SelectMany(static b => b.Instructions)) {
            if (!instruction.Operands.Any(o => ReferenceEquals(o, slot))) {
                continue;
            }

            switch (instruction) {
                case StoreInst store when ReferenceEquals(store.Address, slot) && !ReferenceEquals(store.Value, slot):
                    if (!Lent(store.Value, function, seen)) {
                        return false;
                    }

                    stored = true;
                    break;
                case LoadBorrowInst or LoadInst { Kind: LoadKind.Copy } or DestroyAddrInst or DeallocStackInst:
                    break;
                default:
                    return false;
            }
        }

        return stored;
    }
}
