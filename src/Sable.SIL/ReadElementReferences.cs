namespace Sable.SIL;

/// <summary>
///     A <c>T&amp;</c> binding of an array's element that is only read
///     through — <c>let p = &amp;items[i]; sum += p.a</c> — is lowered as the
///     read <c>let p = items[i]</c> is (#414): a read access and the element
///     read in place into an unmanaged slot (<see cref="BorrowLets" />' form),
///     not a modify access and the element's address, which makes the array
///     unique, marks it shared where it is an object's, and keeps an address
///     in a slot.
/// </summary>
/// <remarks>
///     It runs before <see cref="PromoteSlots" />, which would make the
///     binding's slot the address itself. The array must stay as it is
///     wherever the slot is read, by <see cref="Steady" />'s rule for a
///     <c>let</c>: storage only what is given its address can change (a stack
///     slot, an inout parameter), or a field of an object a parameter lends —
///     a closure's captured <c>let</c> among them — that nothing calls out or
///     writes over.
/// </remarks>
public sealed class ReadElementReferences : ISilPass {
    public string Name => "read-element-references";

    public void Run(SilFunction function) {
        if (function.Blocks.Count == 0 || function.Type.IsAsync) {
            return;
        }

        var uses = new Uses(function);
        foreach (var slot in function.Blocks.SelectMany(static b => b.Instructions).OfType<AllocStackInst>().ToList()) {
            if (slot is not { Unmanaged: false, ElementType: AddressType { Pointee: var elementType } } || elementType is NominalType { IsNoncopyable: true }) {
                continue;
            }

            StoreInst? store = null;
            List<LoadInst> reads = [];
            var fits = true;
            foreach (var user in uses.Of(slot)) {
                switch (user) {
                    case StoreInst stored when ReferenceEquals(stored.Address, slot) && store is null:
                        store = stored;
                        break;
                    // The element's address, read through: 'p.a', or 'p' whole.
                    case LoadInst { Kind: LoadKind.Trivial } through when uses.Of(through).All(u => u switch {
                        LoadInst { Kind: LoadKind.Trivial or LoadKind.Copy } or LoadBorrowInst => true,
                        StructElementAddrInst or TupleElementAddrInst => BorrowLets.OnlyRead(u, uses),
                        _ => false,
                    }):
                        reads.Add(through);
                        break;
                    case DeallocStackInst:
                        break;
                    default:
                        fits = false;
                        break;
                }
            }

            if (!fits || store is not { Value: BuiltinInst { Name: "array_element_addr", Operands: [{ Type: AddressType { Pointee: ArrayType } } array, var index] } element }
                || element.Block != store.Block || uses.Of(element).Count != 1 || !Steady(array, store, reads, function)) {
                continue;
            }

            var body = store.Block.Instructions;
            // The access the element's address was checked for, a read now.
            for (var k = body.IndexOf(element) - 1; k >= 0; k--) {
                if (body[k] is BuiltinInst { Name: "access_check_modify", Operands: [var checkedAddress] } check && ReferenceEquals(checkedAddress, array)) {
                    check.Rename("access_check_read");
                    break;
                }
            }

            var held = new AllocStackInst(elementType) { Block = slot.Block, Location = slot.Location, VariableName = slot.VariableName, Unmanaged = true };
            slot.Block.Instructions[slot.Block.Instructions.IndexOf(slot)] = held;
            var lent = new LoadBorrowInst(array) { Block = store.Block, Location = element.Location };
            var read = new BuiltinInst("array_get_borrowed", elementType, lent, index) { Block = store.Block, Location = element.Location };
            var at = body.IndexOf(element);
            body[at] = read;
            body.Insert(at, lent);
            store.SetOperand(0, read);

            // The array's borrow, and those it is reached through ('s' of
            // 's.items'), last to the store at least.
            var ended = new List<SilInstruction> { new EndBorrowInst(lent) { Block = store.Block, Location = store.Location } };
            for (var k = body.IndexOf(read) + 1; k < body.IndexOf(store);) {
                if (body[k] is EndBorrowInst end) {
                    body.RemoveAt(k);
                    ended.Add(end);
                } else {
                    k++;
                }
            }

            body.InsertRange(body.IndexOf(store) + 1, ended);
            foreach (var address in reads) {
                Uses.Replace(function, address, held);
                address.Block.Instructions.Remove(address);
            }

            Uses.Replace(function, slot, held);
        }
    }

    /// <summary>
    ///     True when the array an element binding reads stays as it is, and
    ///     alive, from the binding's store to each read of its slot.
    /// </summary>
    static bool Steady(SilValue array, StoreInst store, List<LoadInst> reads, SilFunction function) {
        var exclusive = BorrowLoads.ExclusiveOf(array);
        if (exclusive is null && !BorrowLets.OfParameter(array, function)) {
            return false;
        }

        if (BorrowHeld.LetField(array) is not null) {
            return true;
        }

        // A branch changes nothing; a call that can throw is a call.
        bool Changes(SilInstruction instruction) =>
            instruction switch {
                TryApplyInst => true,
                { IsTerminator: true } => false,
                _ => BorrowLoads.MayWrite(instruction, exclusive, null),
            };

        // Back from each read to the store: where the slot holds the element.
        var predecessors = function.Blocks.SelectMany(static b => b.Successors.Select(s => (From: b, To: s))).ToLookup(static e => e.To, static e => e.From);
        var seen = new HashSet<SilBlock>();
        var pending = new Queue<SilBlock>();
        bool Walk(SilBlock block, int end) {
            for (var i = end - 1; i >= 0; i--) {
                var instruction = block.Instructions[i];
                if (instruction == store) {
                    return true;
                }

                if (Changes(instruction)) {
                    return false;
                }
            }

            // A read the store does not reach first.
            if (block == function.Entry) {
                return false;
            }

            foreach (var predecessor in predecessors[block]) {
                if (seen.Add(predecessor)) {
                    pending.Enqueue(predecessor);
                }
            }

            return true;
        }

        foreach (var read in reads) {
            if (!Walk(read.Block, read.Block.Instructions.IndexOf(read))) {
                return false;
            }
        }

        while (pending.TryDequeue(out var next)) {
            if (!Walk(next, next.Instructions.Count)) {
                return false;
            }
        }

        return true;
    }
}
