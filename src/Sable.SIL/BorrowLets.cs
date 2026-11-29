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
            if (slot.Unmanaged || !OnePointer(slot.ElementType)) {
                continue;
            }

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
                // A parameter the caller lends, or part of one: alive, and the
                // same, for the whole call.
                case CopyValueInst { Value: var parameter } copy
                    when SilVerifier.OwnershipOf(parameter) == Ownership.Guaranteed && ForwardCopies.IsParameterBorrow(parameter):
                    Unmanage(slot, uses);
                    store.SetOperand(0, parameter);
                    copy.Block.Instructions.Remove(copy);
                    break;

                case LoadInst { Kind: LoadKind.Copy } load when Steady(load, store, slot, function):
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
    ///     after the slot may hold the copy. The storage is a stack slot, an
    ///     inout parameter, or a field of an object a parameter lends.
    /// </summary>
    static bool Steady(LoadInst load, StoreInst store, AllocStackInst slot, SilFunction function) {
        var exclusive = BorrowLoads.ExclusiveOf(load.Address);
        if (exclusive is null && !OfParameter(load.Address, function)) {
            return false;
        }

        // A 'let' field of what the caller lends never changes.
        if (BorrowHeld.LetField(load.Address) is not null) {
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
                if (instruction is DestroyAddrInst { Address: var destroyed } && ReferenceEquals(destroyed, slot)) {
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

    /// <summary>A field of an object a parameter lends, reached through fields and casts.</summary>
    static bool OfParameter(SilValue address, SilFunction function) =>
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
            _ => false,
        };
}
