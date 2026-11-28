namespace Sable.SIL;

/// <summary>
///     A temporary's slot holding a struct whose fields are only ever reached
///     one at a time becomes a slot for each field, so that a trivial one — an
///     iterator's position — can be promoted to a value (<see cref="PromoteSlots" />)
///     where the struct, holding a reference too, could not.
/// </summary>
/// <remarks>
///     <para>
///         The slot may be addressed by field (<c>struct_element_addr</c>),
///         stored whole from a <c>struct</c> made for the store alone, destroyed
///         and deallocated; nothing else. The whole store becomes a store of
///         each field, the destroy one of each field that needs it, and the
///         deallocation one of each slot, the last made first.
///     </para>
///     <para>
///         Only a temporary's slot is split (one with no name, or the
///         compiler's own, <c>$iterator</c>): a variable's slot is what a
///         debugger shows it by.
///     </para>
///     <para>
///         In an async function a slot is left whole where it is held across
///         a suspension and a field of it is trivial: its slots are fields of
///         its frame, and a trivial field is promoted to a value, which is
///         then one more field, stored and loaded again across every
///         suspension — the zip of AsyncSequenceBench, a <c>for await</c>,
///         ran 0.2 % more instructions so. A slot used only between
///         suspensions is split, as in any function; and so is one whose
///         fields are none of them trivial, as a task group's iterator is,
///         which stay fields of the frame, one each, and give a field
///         initialised from a borrowed reference its borrow.
///     </para>
/// </remarks>
public sealed class SplitSlots : ISilPass {
    public string Name => "split-slots";

    public void Run(SilFunction function) {
        for (var changed = true; changed;) {
            changed = false;
            var uses = new Uses(function);
            foreach (var slot in function.Blocks.SelectMany(static b => b.Instructions).OfType<AllocStackInst>().ToList()) {
                if (Splittable(slot, uses) is { } fields && !(function.Type.IsAsync && fields.Fields.Any(static f => f.Type.IsTrivial) && HeldAcrossSuspension(slot, uses))) {
                    Split(function, slot, fields, uses);
                    changed = true;
                }
            }
        }
    }

    static StructType? Splittable(AllocStackInst slot, Uses uses) {
        if (slot.Unmanaged || slot.VariableName is { } name && !name.StartsWith('$')
            || slot.ElementType is not StructType { Deinit: null, IsInline: false, IsNoncopyable: false, Fields.Count: > 0 } structType
            || SilType.IsIndirect(structType) || SilType.IsInMemory(structType)) {
            return null;
        }

        foreach (var user in uses.Of(slot)) {
            var fine = user switch {
                StructElementAddrInst => true,
                StoreInst store => ReferenceEquals(store.Address, slot) && !ReferenceEquals(store.Value, slot)
                    && store.Value is StructInst made && made.Block == store.Block && uses.Of(made) is [var only] && only == store,
                DestroyAddrInst or DeallocStackInst => true,
                _ => false,
            };

            if (!fine) {
                return null;
            }
        }

        return structType;
    }

    /// <summary>
    ///     Whether a suspension may come between two uses of the slot: one in
    ///     a block both reached from a use and reaching one — a loop with an
    ///     <c>await</c> in it, as <c>for await</c> is.
    /// </summary>
    static bool HeldAcrossSuspension(AllocStackInst slot, Uses uses) {
        var used = uses.Of(slot).Select(static u => u.Block!).Append(slot.Block!).ToHashSet();
        var after = Closure(used, static b => b.Successors);
        var predecessors = slot.Block!.Function.Blocks.ToDictionary(static b => b, static _ => new List<SilBlock>());
        foreach (var block in slot.Block.Function.Blocks) {
            foreach (var successor in block.Successors) {
                if (predecessors.TryGetValue(successor, out var list)) {
                    list.Add(block);
                }
            }
        }

        var before = Closure(used, b => predecessors[b]);
        return after.Where(before.Contains).Any(static b => b.Instructions.Any(AsyncLowering.IsSuspension));
    }

    static HashSet<SilBlock> Closure(IEnumerable<SilBlock> from, Func<SilBlock, IEnumerable<SilBlock>> next) {
        var seen = new HashSet<SilBlock>();
        var pending = new Stack<SilBlock>(from);
        while (pending.Count > 0) {
            var block = pending.Pop();
            if (seen.Add(block)) {
                foreach (var other in next(block)) {
                    pending.Push(other);
                }
            }
        }

        return seen;
    }

    static void Split(SilFunction function, AllocStackInst slot, StructType type, Uses uses) {
        var block = slot.Block;
        var at = block.Instructions.IndexOf(slot);
        block.Instructions.RemoveAt(at);
        var fields = new AllocStackInst[type.Fields.Count];
        for (var i = 0; i < fields.Length; i++) {
            fields[i] = new AllocStackInst(type.Fields[i].Type) { Block = block, Location = slot.Location };
            block.Instructions.Insert(at + i, fields[i]);
        }

        foreach (var user in uses.Of(slot)) {
            var host = user.Block;
            var index = host.Instructions.IndexOf(user);
            switch (user) {
                case StructElementAddrInst element:
                    host.Instructions.RemoveAt(index);
                    Uses.Replace(function, element, fields[element.Field]);
                    break;

                case StoreInst store: {
                    var made = (StructInst)store.Value;
                    host.Instructions.RemoveAt(index);
                    for (var i = fields.Length - 1; i >= 0; i--) {
                        host.Instructions.Insert(index, new StoreInst(made.Operands[i], fields[i], store.Kind) { Block = host, Location = store.Location });
                    }

                    made.Block.Instructions.Remove(made);
                    break;
                }

                case DestroyAddrInst destroy:
                    host.Instructions.RemoveAt(index);
                    for (var i = fields.Length - 1; i >= 0; i--) {
                        if (!type.Fields[i].Type.IsTrivial) {
                            host.Instructions.Insert(index, new DestroyAddrInst(fields[i]) { Block = host, Location = destroy.Location, Uncounted = destroy.Uncounted });
                        }
                    }

                    break;

                case DeallocStackInst dealloc:
                    host.Instructions.RemoveAt(index);
                    for (var i = 0; i < fields.Length; i++) {
                        host.Instructions.Insert(index, new DeallocStackInst(fields[i]) { Block = host, Location = dealloc.Location });
                    }

                    break;
            }
        }
    }
}
