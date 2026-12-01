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
///         lends, nothing calls out, writes outside the function's own slots,
///         or releases what could run a deinit — the rule
///         <see cref="BorrowLoads" /> holds a borrow to. A copy that publishes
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

                case not null when !onePointer:
                    break;

                // A parameter the caller lends, or part of one: alive, and the
                // same, for the whole call. Not one the function owns, which
                // it may destroy while the slot holds it (#463).
                case CopyValueInst { Value: var parameter } copy
                    when SilVerifier.OwnershipOf(parameter) == Ownership.Guaranteed && ForwardCopies.IsParameterBorrow(parameter, lent: true):
                    Unmanage(slot, uses);
                    store.SetOperand(0, parameter);
                    copy.Block.Instructions.Remove(copy);
                    break;

                case LoadInst { Kind: LoadKind.Copy } load when Steady(load.Address, load, store, slot, emptied, function):
                    Unmanage(slot, uses);
                    var borrow = new LoadBorrowInst(load.Address) { Block = load.Block, Location = load.Location };
                    var instructions = load.Block.Instructions;
                    instructions[instructions.IndexOf(load)] = borrow;
                    store.SetOperand(0, borrow);
                    instructions.Insert(instructions.IndexOf(store) + 1, new EndBorrowInst(borrow) { Block = load.Block, Location = store.Location });
                    break;
            }
        }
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

        // A branch changes nothing; a call that can throw is a call.
        bool Changes(SilInstruction instruction) =>
            instruction switch {
                DestroyAddrInst { Address: var destroyed } when ReferenceEquals(destroyed, slot) => false,
                TryApplyInst => true,
                { IsTerminator: true } => false,
                _ => BorrowLoads.MayWrite(instruction, exclusive, null),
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

    static bool Lent(SilValue reference, SilFunction function) =>
        reference switch {
            SilArgument argument => argument.Block == function.Entry && SilVerifier.OwnershipOf(argument) == Ownership.Guaranteed,
            UpcastInst upcast => Lent(upcast.Value, function),
            UncheckedRefCastInst cast => Lent(cast.Value, function),
            // An object held in a 'let' field of what is lent, as a closure's
            // context holds what it captured: alive, and the same, for the call.
            LoadBorrowInst { Address: RefElementAddrInst held } when BorrowHeld.LetField(held) == held => Lent(held.Reference, function),
            _ => false,
        };
}
