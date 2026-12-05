namespace Sable.SIL;

/// <summary>
///     docs/04 §3.7: which objects made in the frame need no header. An
///     object's header — its metadata, count and flags — is read by a
///     counted retain or release, a call through its vtable, the runtime's
///     destroy (which finds the deinit through the metadata, and checks the
///     count), a deinit that tests whether the initialiser finished, and any
///     callee that does one of these to a parameter. An object promoted to the
///     stack that nothing copies (<see cref="PromoteToStack" />) and whose
///     every use is none of these — its fields reached, it borrowed, kept in
///     a local slot, handed to callees that only reach its fields, destroyed
///     uncounted — is made without one: its fields alone, when no callee is
///     handed it; otherwise its usual layout, the header never written.
/// </summary>
/// <remarks>
///     Which parameters' headers a function may read is a summary per
///     function, computed for the whole module to a fixed point, as escape
///     summaries are; a callee not known here reads them.
/// </remarks>
public static class StackHeaders {
    /// <summary>
    ///     For every function, which of its parameters' headers it may read:
    ///     of an object, any of it; of an array of elements held in registers,
    ///     more than its count and the address of its elements, which is all
    ///     a function that only counts and reads it reads (<see cref="FollowArray" />).
    /// </summary>
    public static IReadOnlyDictionary<string, bool[]> Summarise(SilModule module) {
        var summaries = new Dictionary<string, bool[]>();
        foreach (var function in module.Functions) {
            summaries[function.Name] = function.Type.Parameters.Select(static p => !IsReference(p) && p is not ThickFunctionType && !InRegisters(p)).ToArray();
            if (function.Blocks.Count == 0) {
                Array.Fill(summaries[function.Name], true);
            }
        }

        var uses = new Dictionary<SilFunction, Uses>();
        for (var changed = true; changed;) {
            changed = false;
            foreach (var function in module.Functions) {
                if (function.Blocks.Count == 0) {
                    continue;
                }

                var summary = summaries[function.Name];
                for (var i = 0; i < summary.Length && i < function.Entry.Arguments.Count; i++) {
                    if (summary[i]) {
                        continue;
                    }

                    if (!uses.TryGetValue(function, out var functionUses)) {
                        uses[function] = functionUses = new Uses(function);
                    }

                    var argument = function.Entry.Arguments[i];
                    if (argument.Type is ArrayType ? FollowArray(argument, functionUses, summaries).Reads : Follow(argument, functionUses, summaries).Reads) {
                        summary[i] = true;
                        changed = true;
                    }
                }
            }
        }

        return summaries;
    }

    /// <summary>The objects a function makes in its frame with no header, by what it knows of its callees.</summary>
    public static HeaderlessObjects Find(SilFunction function, Func<IReadOnlyDictionary<string, bool[]>> summarise) {
        if (function.Module is null) {
            return HeaderlessObjects.None;
        }

        var allocs = function.Blocks.SelectMany(static b => b.Instructions).OfType<AllocRefInst>().Where(static a => a.OnStack).ToList();
        if (allocs.Count == 0) {
            return HeaderlessObjects.None;
        }

        var summaries = summarise();
        var uses = new Uses(function);
        var flows = allocs.ToDictionary(a => a, a => Follow(a, uses, summaries));

        // A value or slot two objects may reach is left to the header.
        var owner = new Dictionary<SilValue, AllocRefInst>();
        var shared = new HashSet<AllocRefInst>();
        foreach (var (alloc, flow) in flows) {
            foreach (var holder in flow.Values.Concat(flow.Slots)) {
                if (owner.TryGetValue(holder, out var other)) {
                    shared.Add(alloc);
                    shared.Add(other);
                } else {
                    owner[holder] = alloc;
                }
            }
        }

        var result = new HeaderlessObjects();
        foreach (var (alloc, flow) in flows) {
            if (flow.Reads || shared.Contains(alloc)
                || alloc.ClassType.IsCoroutineFrame || alloc.ClassType.IsLaidOutAtRunTime
                || alloc.ClassType.IsGenericInstance && SilType.MentionsOpaque(alloc.ClassType)) {
                continue;
            }

            result.Objects[alloc] = flow.Lent;
            foreach (var value in flow.Values) {
                result.Holders[value] = alloc;
            }

            foreach (var destroy in flow.Destroys) {
                result.Destroys[destroy] = alloc;
            }
        }

        return result;
    }

    /// <summary>
    ///     How many elements past its own an array literal in the frame,
    ///     which keeps its header, is given room for: one for each append to
    ///     a slot it is stored in, when none of them is in a loop and so they
    ///     are counted, within <paramref name="bytes" /> in all. Grown so, it
    ///     appends where it is, with no call and nothing moved to the heap;
    ///     grown past them, the runtime moves its elements as before.
    /// </summary>
    public static int Room(BuiltinInst literal, int elementSize, int bytes = 256) {
        if (literal.Block?.Function is not { } function || elementSize <= 0) {
            return 0;
        }

        var uses = new Uses(function);
        var appends = 0;
        foreach (var user in uses.Of(literal)) {
            if (user is not StoreInst { Address: AllocStackInst slot } store || !ReferenceEquals(store.Value, literal)) {
                continue;
            }

            foreach (var use in uses.Of(slot)) {
                if (use is BuiltinInst { Name: "array_append" } append && ReferenceEquals(append.Operands[0], slot)) {
                    if (Cycles(append.Block)) {
                        return 0;
                    }

                    appends++;
                }
            }
        }

        return appends * elementSize <= bytes ? appends : 0;
    }

    /// <summary>Whether a block can be reached again from itself.</summary>
    static bool Cycles(SilBlock block) {
        var seen = new HashSet<SilBlock>();
        var pending = new Stack<SilBlock>(block.Successors);
        while (pending.TryPop(out var next)) {
            if (next == block) {
                return true;
            }

            if (seen.Add(next)) {
                foreach (var successor in next.Successors) {
                    pending.Push(successor);
                }
            }
        }

        return false;
    }

    /// <summary>
    ///     The array literals a function makes in its frame with no header:
    ///     its elements alone, the count a constant. An array's header — its
    ///     metadata, count, capacity, the address of its elements, and the
    ///     flags that say it is in the frame — is read by the runtime's every
    ///     operation on it (an append, a copy, a release, a slice, a callee's
    ///     anything) and by the emitter's inline ones; of those, a count, a
    ///     read, a write in place and the uncounted destroy of one nothing
    ///     copies (<see cref="PromoteToStack" />) need none: it is the only
    ///     reference to its elements, which never grow or move, so its count
    ///     is the literal's, its elements are where it made them, and a write
    ///     is in place, the element it replaces released; its destroy
    ///     releases its elements. An array of elements held in registers is
    ///     so made when it, the slots it is kept in, and what is borrowed or
    ///     taken out of one are used for only these. A loop over it borrows
    ///     it (<see cref="BorrowLets" />), into a slot that only reads it.
    ///     Appended to a counted number of times, none in a loop, it is its
    ///     count and room for as many elements more: the count the one piece
    ///     of the header that changes, written by the append in place, which
    ///     can never need more room than that.
    /// </summary>
    public static HeaderlessArrays FindArrays(SilFunction function, Func<IReadOnlyDictionary<string, bool[]>> summarise) {
        var literals = function.Blocks.SelectMany(static b => b.Instructions)
            .OfType<BuiltinInst>()
            .Where(static b => b is { Name: "array_literal_stack" } && InRegisters(b.Type))
            .ToList();
        if (literals.Count == 0 || function.Module is null) {
            return HeaderlessArrays.None;
        }

        var summaries = summarise();
        var uses = new Uses(function);
        var flows = literals.ToDictionary(l => l, l => FollowArray(l, uses, summaries));

        // A value or slot two arrays may reach is left to the header.
        var owner = new Dictionary<SilValue, BuiltinInst>();
        var shared = new HashSet<BuiltinInst>();
        foreach (var (literal, flow) in flows) {
            foreach (var holder in flow.Values.Concat(flow.Slots)) {
                if (owner.TryGetValue(holder, out var other)) {
                    shared.Add(literal);
                    shared.Add(other);
                } else {
                    owner[holder] = literal;
                }
            }
        }

        var result = new HeaderlessArrays();
        foreach (var (literal, flow) in flows) {
            if (flow.Reads || shared.Contains(literal)) {
                continue;
            }

            // Appended to: its count is run-time state, kept before its
            // elements (in the header a callee reads, for one lent). One
            // that would grow past what the frame gives it keeps the runtime's.
            if (flow.Appends > MostAppends) {
                continue;
            }

            result.Arrays.Add(literal);
            if (flow.Lent) {
                result.Lent.Add(literal);
            }

            if (flow.Appends > 0) {
                result.Appended[literal] = flow.Appends;
            }

            foreach (var holder in flow.Values.Concat(flow.Slots)) {
                result.Holders[holder] = literal;
            }

            foreach (var destroy in flow.Destroys) {
                result.Destroys[destroy] = literal;
            }
        }

        return result;
    }

    /// <summary>The most appends a headerless array is given room for in the frame.</summary>
    const int MostAppends = 16;

    /// <summary>An array whose elements are held in registers: one that may be its elements alone.</summary>
    static bool InRegisters(SilType type) => type is ArrayType { Element: var element } && !SilType.IsIndirect(element) && !SilType.IsInMemory(element);

    /// <summary>
    ///     Where an array goes — a literal, or a parameter, borrowed — and
    ///     whether anything there may read its header (<see cref="FindArrays" />).
    ///     A callee may be lent it where it only counts and reads it: it reads
    ///     the count and the elements' address of a header, and nothing else.
    ///     A parameter is only read: nothing written, stored over or let go of.
    /// </summary>
    static Flow FollowArray(SilValue root, Uses uses, IReadOnlyDictionary<string, bool[]> summaries) {
        var parameter = root is SilArgument;
        var flow = new Flow();
        var pending = new Stack<SilValue>();
        var arguments = new List<SilArgument>();
        var stores = new List<StoreInst>();

        void Push(SilValue value) {
            if (value is AllocStackInst slot ? flow.Slots.Add(slot) : flow.Values.Add(value)) {
                pending.Push(value);
            }
        }

        // The array is the first operand, and no other.
        static bool First(BuiltinInst builtin, SilValue value) =>
            builtin.Operands.Count > 0 && ReferenceEquals(builtin.Operands[0], value) && !builtin.Operands.Skip(1).Any(o => ReferenceEquals(o, value));

        Push(root);
        while (pending.TryPop(out var current) && !flow.Reads) {
            if (current is AllocStackInst slot) {
                // An unmanaged slot holds a borrow of it (a loop's, BorrowLets): read, never released.
                flow.Reads = slot.ElementType is not ArrayType || !Slot(slot);
                continue;
            }

            if (current is SilArgument argument) {
                arguments.Add(argument);
            }

            foreach (var user in uses.Of(current)) {
                if (!Value(user, current)) {
                    flow.Reads = true;
                    break;
                }
            }
        }

        if (flow.Reads || !Joins(arguments, flow)) {
            flow.Reads = true;
            return flow;
        }

        // A slot holds this array alone, and it is never stored over another, whose release would read that one's header.
        foreach (var store in stores) {
            if (!flow.Values.Contains(store.Value)
                || store.Kind == StoreKind.Assign && store.Address is AllocStackInst { Unmanaged: false } held && MayHold(held, store)) {
                flow.Reads = true;
                return flow;
            }
        }

        return flow;

        bool Slot(AllocStackInst slot) {
            foreach (var user in uses.Of(slot)) {
                switch (user) {
                    // A loop's array let go as the loop ends: its elements
                    // released there, the slot left empty for its destroy.
                    case StoreInst emptying when !parameter && ReferenceEquals(emptying.Address, slot) && PromoteToStack.Emptying(emptying):
                        flow.Destroys.Add(emptying);
                        break;

                    case StoreInst store when ReferenceEquals(store.Address, slot) && !ReferenceEquals(store.Value, slot):
                        stores.Add(store);
                        break;

                    case LoadBorrowInst:
                    case LoadInst { Kind: LoadKind.Take }:
                        Push(user);
                        break;

                    case DestroyAddrInst { Uncounted: true } when !parameter:
                        flow.Destroys.Add(user);
                        break;

                    case DeallocStackInst:
                        break;

                    // Appended to, outside any loop: counted, so that the
                    // array is given room for them and grows where it is.
                    case BuiltinInst { Name: "array_append" } append when !parameter && First(append, slot) && !Cycles(append.Block!):
                        flow.Appends++;
                        break;

                    // Written or addressed in place: the only reference, its elements where they were made.
                    case BuiltinInst { Name: "array_set" or "array_set_unique" or "array_element_addr" or "array_element_addr_unique" or "array_make_unique" } change
                        when !parameter && First(change, slot):
                        break;

                    default:
                        return false;
                }
            }

            return true;
        }

        bool Value(SilInstruction user, SilValue value) {
            switch (user) {
                case BuiltinInst { Name: "array_count" or "array_get" or "array_get_borrowed" } read when First(read, value):
                case EndBorrowInst:
                    return true;

                case DestroyValueInst { Uncounted: true } when !parameter:
                    flow.Destroys.Add(user);
                    return true;

                case StoreInst store when ReferenceEquals(store.Value, value) && store.Address is AllocStackInst slot:
                    Push(slot);
                    return true;

                // Lent to a function that only counts and reads it.
                case ApplyInst apply:
                    return Lend(apply.Callee, apply.Arguments, value);

                case TryApplyInst apply:
                    return Lend(apply.Callee, apply.Arguments, value);

                case BranchInst branch:
                    for (var i = 0; i < branch.Operands.Count; i++) {
                        if (ReferenceEquals(branch.Operands[i], value)) {
                            Push(branch.Target.Arguments[i]);
                        }
                    }

                    return true;

                case CondBranchInst condition when !ReferenceEquals(condition.Condition, value): {
                    var trueArguments = condition.TrueArguments.ToList();
                    var falseArguments = condition.FalseArguments.ToList();
                    for (var i = 0; i < trueArguments.Count; i++) {
                        if (ReferenceEquals(trueArguments[i], value)) {
                            Push(condition.WhenTrue.Arguments[i]);
                        }
                    }

                    for (var i = 0; i < falseArguments.Count; i++) {
                        if (ReferenceEquals(falseArguments[i], value)) {
                            Push(condition.WhenFalse.Arguments[i]);
                        }
                    }

                    return true;
                }

                default:
                    return false;
            }
        }

        // Each argument it is must be a parameter its function only counts and reads.
        bool Lend(SilValue callee, IEnumerable<SilValue> arguments, SilValue value) {
            if (ReferenceEquals(callee, value) || callee is not FunctionRefInst reference || !summaries.TryGetValue(reference.Function, out var summary)) {
                return false;
            }

            var i = 0;
            foreach (var argument in arguments) {
                if (ReferenceEquals(argument, value)) {
                    if (i >= summary.Length || summary[i]) {
                        return false;
                    }

                    flow.Lent = true;
                }

                i++;
            }

            return true;
        }
    }

    /// <summary>A block argument is only such a value when every branch to it brings one.</summary>
    static bool Joins(List<SilArgument> arguments, Flow flow) {
        foreach (var argument in arguments) {
            var index = argument.Block.Arguments.IndexOf(argument);
            foreach (var block in argument.Block.Function.Blocks) {
                if (block.Instructions.Count == 0 || !block.Successors.Contains(argument.Block)) {
                    continue;
                }

                switch (block.Instructions[^1]) {
                    case BranchInst branch when !flow.Values.Contains(branch.Operands[index]):
                    case CondBranchInst condition when ReferenceEquals(condition.WhenTrue, argument.Block) && !flow.Values.Contains(condition.TrueArguments.ElementAt(index)):
                    case CondBranchInst condition2 when ReferenceEquals(condition2.WhenFalse, argument.Block) && !flow.Values.Contains(condition2.FalseArguments.ElementAt(index)):
                    case not (BranchInst or CondBranchInst):
                        return false;
                }
            }
        }

        return true;
    }

    /// <summary>A reference's type: a class's, or an object of a class not known (a closure's context).</summary>
    static bool IsReference(SilType type) => type is ClassType || ReferenceEquals(type, SilType.Object);

    sealed class Flow {
        public readonly HashSet<SilValue> Values = [];
        public readonly HashSet<AllocStackInst> Slots = [];
        public readonly List<SilInstruction> Destroys = [];
        public bool Reads;

        /// <summary>A callee is handed the object: it needs its usual layout, though not its header.</summary>
        public bool Lent;

        /// <summary>The appends to a slot holding the array, none in a loop: how many elements past its own it may come to hold.</summary>
        public int Appends;
    }

    /// <summary>Where an object — made here, or a parameter — goes in the function, and whether anything there may read its header.</summary>
    static Flow Follow(SilValue root, Uses uses, IReadOnlyDictionary<string, bool[]> summaries) {
        var flow = new Flow();
        var pending = new Stack<SilValue>();
        var arguments = new List<SilArgument>();
        var stores = new List<StoreInst>();

        bool Callee(SilValue callee, int parameter) =>
            callee is FunctionRefInst reference && summaries.TryGetValue(reference.Function, out var summary)
            && parameter < summary.Length && !summary[parameter];

        void Push(SilValue value) {
            if (value is AllocStackInst slot ? flow.Slots.Add(slot) : flow.Values.Add(value)) {
                pending.Push(value);
            }
        }

        // An object's deinits are handed it as it goes.
        if (root is AllocRefInst made) {
            for (var level = made.ClassType; level is not null; level = level.Superclass) {
                if (level.HasGenericDeinit || level.Deinit is { } deinit && !(summaries.TryGetValue(deinit, out var summary) && summary is [false, ..])) {
                    flow.Reads = true;
                    return flow;
                }

                flow.Lent |= level.Deinit is not null;
            }
        }

        Push(root);
        while (pending.TryPop(out var current) && !flow.Reads) {
            if (current is AllocStackInst slot) {
                flow.Reads = !IsReference(slot.ElementType) && slot.ElementType is not ThickFunctionType || !Slot(slot);
                continue;
            }

            if (current is SilArgument argument && !ReferenceEquals(current, root)) {
                arguments.Add(argument);
            }

            foreach (var user in uses.Of(current)) {
                if (!Value(user, current)) {
                    flow.Reads = true;
                    break;
                }
            }
        }

        if (flow.Reads) {
            return flow;
        }

        if (!Joins(arguments, flow)) {
            flow.Reads = true;
            return flow;
        }

        // A slot holds such objects alone, and one is never stored over
        // another, whose counted release would read its header.
        foreach (var store in stores) {
            if (!flow.Values.Contains(store.Value)
                || store.Kind == StoreKind.Assign && store.Address is AllocStackInst { Unmanaged: false } slot && MayHold(slot, store)) {
                flow.Reads = true;
                return flow;
            }
        }

        return flow;

        bool Slot(AllocStackInst slot) {
            foreach (var user in uses.Of(slot)) {
                switch (user) {
                    case StoreInst store when ReferenceEquals(store.Address, slot) && !ReferenceEquals(store.Value, slot):
                        stores.Add(store);
                        break;

                    case LoadBorrowInst:
                    case LoadInst { Kind: LoadKind.Take }:
                        Push(user);
                        break;

                    case DestroyAddrInst when slot.Unmanaged:
                    case DestroyAddrInst { Uncounted: true }:
                        flow.Destroys.Add(user);
                        break;

                    case DeallocStackInst:
                        break;

                    default:
                        return false;
                }
            }

            return true;
        }

        bool Value(SilInstruction user, SilValue value) {
            switch (user) {
                case RefElementAddrInst element:
                    return element.Reference.Type is not ClassType { IsLaidOutAtRunTime: true };

                case EndBorrowInst:
                    return true;

                case DestroyValueInst { Uncounted: true }:
                    flow.Destroys.Add(user);
                    return true;

                case UpcastInst or OwnedUpcastInst or UncheckedRefCastInst:
                    Push(user);
                    return true;

                case StoreInst store when ReferenceEquals(store.Value, value) && store.Address is AllocStackInst slot:
                    Push(slot);
                    return true;

                case BranchInst branch:
                    for (var i = 0; i < branch.Operands.Count; i++) {
                        if (ReferenceEquals(branch.Operands[i], value)) {
                            Push(branch.Target.Arguments[i]);
                        }
                    }

                    return true;

                case CondBranchInst condition when !ReferenceEquals(condition.Condition, value): {
                    var trueArguments = condition.TrueArguments.ToList();
                    var falseArguments = condition.FalseArguments.ToList();
                    for (var i = 0; i < trueArguments.Count; i++) {
                        if (ReferenceEquals(trueArguments[i], value)) {
                            Push(condition.WhenTrue.Arguments[i]);
                        }
                    }

                    for (var i = 0; i < falseArguments.Count; i++) {
                        if (ReferenceEquals(falseArguments[i], value)) {
                            Push(condition.WhenFalse.Arguments[i]);
                        }
                    }

                    return true;
                }

                // A closure made with it as its context, whose code only reaches the context's fields.
                case PartialApplyInst closure when ReferenceEquals(closure.Context, value) && !ReferenceEquals(closure.Function, value):
                    if (closure.Function is not FunctionRefInst code || !Callee(code, ((FunctionType)code.Type).Parameters.Length - 1)) {
                        return false;
                    }

                    flow.Lent = true;
                    Push(closure);
                    return true;

                case ApplyInst apply:
                    return Call(apply.Callee, [..apply.Arguments], value);

                case TryApplyInst apply:
                    return Call(apply.Callee, [..apply.Arguments], value);

                default:
                    return false;
            }
        }

        // Calling a closure hands its context to the closure's code alone:
        // where the closure was made, that code was found to read no header.
        bool Call(SilValue callee, List<SilValue> arguments, SilValue value) {
            if (ReferenceEquals(callee, value) && value.Type is not ThickFunctionType) {
                return false;
            }

            for (var i = 0; i < arguments.Count; i++) {
                if (ReferenceEquals(arguments[i], value)) {
                    if (!Callee(callee, i)) {
                        return false;
                    }

                    flow.Lent = true;
                }
            }

            return true;
        }
    }

    /// <summary>Whether the slot may hold one of the objects where the store is: on some path from the function's entry, stored and not yet emptied.</summary>
    static bool MayHold(AllocStackInst slot, StoreInst at) {
        var function = at.Block.Function;
        var holdingOut = new Dictionary<SilBlock, bool>();
        bool Walk(SilBlock block, bool holding, SilInstruction? stop) {
            foreach (var instruction in block.Instructions) {
                if (ReferenceEquals(instruction, stop)) {
                    return holding;
                }

                switch (instruction) {
                    case StoreInst store when ReferenceEquals(store.Address, slot):
                        holding = true;
                        break;

                    case DestroyAddrInst destroy when ReferenceEquals(destroy.Address, slot):
                    case LoadInst { Kind: LoadKind.Take } load when ReferenceEquals(load.Address, slot):
                        holding = false;
                        break;
                }
            }

            return holding;
        }

        // To a fixed point: what each block ends with, from what may reach it.
        var predecessors = function.Blocks.ToDictionary(static b => b, static _ => new List<SilBlock>());
        foreach (var block in function.Blocks) {
            foreach (var successor in block.Successors) {
                predecessors[successor].Add(block);
            }
        }

        bool Into(SilBlock block) => block != function.Entry && predecessors[block].Any(p => holdingOut.GetValueOrDefault(p));
        for (var changed = true; changed;) {
            changed = false;
            foreach (var block in function.Blocks) {
                var after = Walk(block, Into(block), null);
                if (after && !holdingOut.GetValueOrDefault(block)) {
                    holdingOut[block] = true;
                    changed = true;
                }
            }
        }

        return Walk(at.Block, Into(at.Block), at);
    }
}

/// <summary>
///     The objects a function makes in its frame with no header (<see cref="StackHeaders" />):
///     each with whether a callee is handed it, the values that are it, and its destroys.
/// </summary>
public sealed class HeaderlessObjects {
    public static HeaderlessObjects None { get; } = new();

    /// <summary>Each such object, and true when a callee is handed it, so that it keeps its usual layout.</summary>
    public Dictionary<AllocRefInst, bool> Objects { get; } = [];

    /// <summary>The values that are such an object, or a closure made with one as its context.</summary>
    public Dictionary<SilValue, AllocRefInst> Holders { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The uncounted destroys of such an object, of a slot holding one, or of a closure made with one.</summary>
    public Dictionary<SilInstruction, AllocRefInst> Destroys { get; } = new(ReferenceEqualityComparer.Instance);
}

/// <summary>
///     The array literals a function makes in its frame with no header
///     (<see cref="StackHeaders.FindArrays" />): each its elements alone, the
///     values and slots that are it, and its destroys, which release its
///     elements.
/// </summary>
public sealed class HeaderlessArrays {
    public static HeaderlessArrays None { get; } = new();

    /// <summary>Each such literal: its count is its operands'.</summary>
    public HashSet<BuiltinInst> Arrays { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    ///     Those lent to a function that only counts and reads them: laid out
    ///     as a header and the elements after it, of the header only the
    ///     count, the capacity and the elements' address written.
    /// </summary>
    public HashSet<BuiltinInst> Lent { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    ///     Those appended to, each with the number of appends, none in a loop:
    ///     laid out as their count and room for their elements and as many
    ///     more, the count read and written there.
    /// </summary>
    public Dictionary<BuiltinInst, int> Appended { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The values that are such an array, and the slots that hold one.</summary>
    public Dictionary<SilValue, BuiltinInst> Holders { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>Their uncounted destroys, each of the literal it destroys: its elements released, as many as its operands.</summary>
    public Dictionary<SilInstruction, BuiltinInst> Destroys { get; } = new(ReferenceEqualityComparer.Instance);
}
