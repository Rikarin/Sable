namespace Sable.SIL;

/// <summary>
///     A closure made in the frame holds what it captures without owning it,
///     where something else keeps that alive for longer: no retain as the
///     closure is made, no release as it goes (#573).
/// </summary>
/// <remarks>
///     <para>
///         <c>tree.cast(ray) { … self.triangle(i) … }</c>, in a method of a
///         struct of four arrays, copied <c>self</c> into the closure's
///         context for every call: four retains and four releases, of counts
///         every thread asking the same tree writes — so that ten threads
///         sharing one tree ran slower than one. The context is made in the
///         frame (<see cref="PromoteToStack" />), which it does not outlive,
///         and the closure only reads what it captured; what the copy was
///         of is a parameter, which the caller keeps for the whole call, or
///         a value the function holds until after every destroy of the
///         context. The field then holds it unretained: stored without the
///         copy, and left out when the context is destroyed
///         (<see cref="ClassType.UnmanagedFields" />), as an
///         <c>alloc_stack [unmanaged]</c> slot is (<see cref="BorrowFields" />).
///     </para>
///     <para>
///         The field is the context class's, so every context of that class
///         made anywhere must be such a one, and every function that reaches
///         the field — the closure's code, and any copy of it — may only read
///         it: a load that copies or borrows, never one that takes, nor a
///         store but the one that captures. Async functions are left alone:
///         what one holds across a suspension its frame keeps.
///     </para>
///     <para>
///         A program compiled in units makes a class's metadata, and so its
///         destroy, in each unit that needs it, and the linker keeps one: a
///         unit holds a field unowned only where every function of it that
///         makes the class or reaches the field is one only that unit has
///         (<see cref="SilUnitInfo.Owned" />), and a program built for hot
///         reload, whose patches bring functions of their own, never does.
///     </para>
/// </remarks>
public sealed class BorrowCaptures : ISilPass {
    public string Name => "borrow-captures";

    public void Run(SilFunction function) {
        if (function.Module is { } module) {
            Run(module);
        }
    }

    public void Run(SilModule module) {
        if (module.HotPatch || module.HotManifest is not null) {
            return;
        }

        // Each capture that may be held unowned, by the context's class and field.
        var captures = new Dictionary<(ClassType Type, int Field), List<Capture>>();
        // How many contexts of each class are made, here or anywhere.
        var made = new Dictionary<ClassType, int>(ReferenceEqualityComparer.Instance);
        // Every field of a class some function reaches other than to read it or to capture into it.
        var written = new HashSet<(ClassType, int)>();
        // The classes a function another unit may have as well makes or reaches.
        var shared = new HashSet<ClassType>(ReferenceEqualityComparer.Instance);
        foreach (var function in module.Functions) {
            if (function.Blocks.Count == 0) {
                continue;
            }

            if (module.Unit is { } unit && !unit.Owned.Contains(function.Name)) {
                foreach (var instruction in function.Blocks.SelectMany(static b => b.Instructions)) {
                    switch (instruction) {
                        case AllocRefInst alloc:
                            shared.Add(alloc.ClassType);
                            break;
                        case RefElementAddrInst { Reference.Type: ClassType reached }:
                            shared.Add(reached);
                            break;
                    }
                }

                continue;
            }

            var uses = new Uses(function);
            var captured = new HashSet<StoreInst>(ReferenceEqualityComparer.Instance);
            foreach (var alloc in function.Blocks.SelectMany(static b => b.Instructions).OfType<AllocRefInst>()) {
                made[alloc.ClassType] = made.GetValueOrDefault(alloc.ClassType) + 1;
                if (function.Type.IsAsync) {
                    continue;
                }

                foreach (var (field, capture) in Captures(alloc, function, uses)) {
                    captured.Add(capture.Store);
                    var key = (alloc.ClassType, field);
                    if (!captures.TryGetValue(key, out var list)) {
                        captures[key] = list = [];
                    }

                    list.Add(capture);
                }
            }

            foreach (var field in function.Blocks.SelectMany(static b => b.Instructions).OfType<RefElementAddrInst>()) {
                if (field.Reference.Type is ClassType type && !OnlyRead(field, uses, captured)) {
                    written.Add((type, field.Field));
                }
            }
        }

        foreach (var ((type, field), list) in captures) {
            // Each context of the class made captures into the field so, and nothing else writes it.
            if (list.Count != made[type] || written.Contains((type, field)) || shared.Contains(type)) {
                continue;
            }

            type.UnmanagedFields.Add(field);
            foreach (var capture in list) {
                capture.Borrow();
            }
        }
    }

    /// <summary>
    ///     A copy stored into a context's field: of a value, or loaded out of
    ///     a local's slot — then borrowed from the slot until each of the
    ///     context's destroys.
    /// </summary>
    sealed record Capture(SilInstruction Copy, StoreInst Store, HashSet<SilInstruction>? Destroys) {
        public void Borrow() {
            var block = Copy.Block;
            switch (Copy) {
                case CopyValueInst copy:
                    Store.SetOperand(0, copy.Value);
                    block.Instructions.Remove(copy);
                    break;

                case LoadInst load:
                    var borrow = new LoadBorrowInst(load.Address) { Block = block, Location = load.Location };
                    block.Instructions[block.Instructions.IndexOf(load)] = borrow;
                    Store.SetOperand(0, borrow);
                    foreach (var destroy in Destroys!) {
                        destroy.Block.Instructions.Insert(destroy.Block.Instructions.IndexOf(destroy) + 1, new EndBorrowInst(borrow) { Block = destroy.Block, Location = destroy.Location });
                    }

                    break;
            }
        }
    }

    /// <summary>
    ///     The fields of a closure's context made in the frame that a copy is
    ///     stored into, once, of what lasts longer than the context: each
    ///     field's copy and its store. None for anything else.
    /// </summary>
    static IEnumerable<(int Field, Capture Capture)> Captures(AllocRefInst alloc, SilFunction function, Uses uses) {
        if (!alloc.OnStack || alloc.ClassType is { IsCoroutineFrame: true } or { Deinit: not null } or { HasGenericDeinit: true } or { Superclass: not null }) {
            yield break;
        }

        // Made, its fields stored, and made a closure's context: nothing else.
        PartialApplyInst? closure = null;
        var fields = new List<RefElementAddrInst>();
        foreach (var user in uses.Of(alloc)) {
            switch (user) {
                case RefElementAddrInst field:
                    fields.Add(field);
                    break;
                case PartialApplyInst made when ReferenceEquals(made.Context, alloc) && closure is null:
                    closure = made;
                    break;
                default:
                    yield break;
            }
        }

        if (closure is null || closure.ThickType.Signature.IsAsync) {
            yield break;
        }

        // Where the closure goes, if only to calls and its destroys: those destroys.
        HashSet<SilInstruction>? destroys = [];
        foreach (var user in uses.Of(closure)) {
            switch (user) {
                case DestroyValueInst destroy:
                    destroys.Add(destroy);
                    break;
                case ApplyInst or TryApplyInst when !Uses.Consumes(user, closure):
                    break;
                default:
                    destroys = null;
                    break;
            }

            if (destroys is null) {
                break;
            }
        }

        var switches = new Dictionary<SilBlock, SwitchEnumInst?>(ReferenceEqualityComparer.Instance);
        foreach (var block in function.Blocks) {
            if (block.Terminator is SwitchEnumInst switched) {
                foreach (var (_, target) in switched.Cases) {
                    switches[target] = switches.ContainsKey(target) ? null : switched;
                }
            }
        }

        foreach (var group in fields.GroupBy(static f => f.Field)) {
            var type = alloc.ClassType.Fields[group.Key].Type;
            if (type.IsTrivial || SilType.IsIndirect(type) || SilType.MentionsOpaque(type) || type is NominalType { IsNoncopyable: true }) {
                continue;
            }

            StoreInst? store = null;
            var fits = true;
            foreach (var user in group.SelectMany(f => uses.Of(f))) {
                switch (user) {
                    case StoreInst { Kind: StoreKind.Init } stored when store is null && group.Any(f => ReferenceEquals(f, stored.Address)):
                        store = stored;
                        break;
                    case BuiltinInst { Name: "access_check_modify" or "access_check_read" }:
                        break;
                    default:
                        fits = false;
                        break;
                }
            }

            if (!fits || store is null || Held(store, closure, function, uses, destroys, switches) is not { } capture) {
                continue;
            }

            yield return (group.Key, capture);
        }
    }

    /// <summary>The capture a store into a context's field is, where what it copies outlives the context; null where it may not.</summary>
    static Capture? Held(StoreInst store, PartialApplyInst closure, SilFunction function, Uses uses, HashSet<SilInstruction>? destroys, Dictionary<SilBlock, SwitchEnumInst?> switches) {
        if (store.Value is not (CopyValueInst or LoadInst { Kind: LoadKind.Copy }) || uses.Of(store.Value) is not [var only] || !ReferenceEquals(only, store)) {
            return null;
        }

        var copy = (SilInstruction)store.Value;
        var at = copy.Block.Instructions.IndexOf(copy);
        if (copy is CopyValueInst { Value: var value }) {
            // A parameter the caller lends outlives the frame, and so the
            // context; anything else must outlive each of its destroys.
            return BorrowHeld.Keepers(value, function, switches) is { } keepers
                && (keepers.Count == 0 || destroys is { Count: > 0 } && BorrowHeld.Lives(copy, at, null, destroys, keepers))
                ? new(copy, store, destroys)
                : null;
        }

        // A local's slot, its address given to nothing: borrowed from it
        // until the context goes, where nothing on the way writes it.
        // The load comes before the closure is made, in its block, so that
        // every destroy of the closure has the borrow begun.
        if (((LoadInst)copy).Address is not AllocStackInst { Unmanaged: false } slot || destroys is not { Count: > 0 }
            || !ReferenceEquals(copy.Block, closure.Block) || at > closure.Block.Instructions.IndexOf(closure)
            || !uses.Of(slot).All(static u => u is StoreInst or LoadInst or LoadBorrowInst or DestroyAddrInst or DeallocStackInst or BuiltinInst { Name: "access_check_modify" or "access_check_read" })) {
            return null;
        }

        return BorrowHeld.Lives(copy, at, destroys, u => u.Operands.Contains(slot) && u is not (LoadInst { Kind: not LoadKind.Take } or LoadBorrowInst or BuiltinInst { Name: "access_check_read" }))
            ? new(copy, store, destroys)
            : null;
    }

    /// <summary>Whether a field's address is only read through — a load that copies or borrows — or is that of a capture's store.</summary>
    static bool OnlyRead(SilValue address, Uses uses, HashSet<StoreInst> captured) {
        foreach (var user in uses.Of(address)) {
            var read = user switch {
                LoadInst { Kind: not LoadKind.Take } or LoadBorrowInst => true,
                StoreInst store => captured.Contains(store) && ReferenceEquals(store.Address, address),
                BuiltinInst { Name: "access_check_modify" or "access_check_read" } => true,
                StructElementAddrInst or TupleElementAddrInst => OnlyRead(user, uses, captured),
                _ => false,
            };

            if (!read) {
                return false;
            }
        }

        return true;
    }
}
