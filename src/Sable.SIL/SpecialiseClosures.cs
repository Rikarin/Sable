namespace Sable.SIL;

/// <summary>
///     Specialises a function that loops over a closure it is given for the
///     closure it is given (#179): a copy of the callee whose calls of that
///     closure are calls of its code, inlined, where the call passes a
///     closure the caller made: as an argument, one with no context — a
///     literal one that captures nothing — or, with a context or none, a
///     field of a struct it made, as a lazy sequence holds its filter's and
///     its map's (#228).
/// </summary>
/// <remarks>
///     <para>
///         <c>values.reduce(0) { $0 + $1 }</c> calls <c>reduce</c>, a loop
///         too big to inline, with a closure it calls for each element: each
///         is a call through a function value. The copy calls the closure's
///         code directly and inlines it; it is called from where the closure
///         is made, and from any other call passing the same code there.
///         The copy is given the closure as before, so nothing changes of
///         what is owned: only where its calls go. A closure with a context
///         is called with its context, taken as the copy starts and
///         borrowed for the call (copied, of a parameter it owns), and the trivial fields its inlined code
///         reads are read there once (<see cref="HoistReads" />).
///     </para>
///     <para>
///         A closure converted to a function type that throws, or throws
///         another error, is one of the conversion thunks of
///         <see cref="SilGen.ConversionThunk" />, whose context is a box
///         holding the closure converted. Where that is a closure with no
///         context, the thunk is specialised for it first: a copy that calls
///         its code and needs no box, so that the conversion is a closure
///         with no context too.
///     </para>
///     <para>
///         A callee is copied once for each set of closures it is given, and
///         only one with a loop (another is inlined whole) costing at most
///         <see cref="Limit" />; one that is async, generic in how it is
///         called, or calls itself is left alone. A build for size makes none.
///     </para>
/// </remarks>
public sealed class SpecialiseClosures : ISilPass {
    /// <summary>The most a looping callee may cost (<see cref="Inliner.Cost" />) to be copied.</summary>
    public const int Limit = 2 * Inliner.SingleCallerThreshold;

    public string Name => "specialise-closures";

    public void Run(SilFunction function) {
        if (function.Module is { } module) {
            Run(function, module);
        }
    }

    public void Run(SilModule module) {
        foreach (var function in module.Functions.ToList()) {
            Run(function, module);
        }
    }

    static void Run(SilFunction function, SilModule module) {
        if (function.Blocks.Count == 0 || function.IsUnspecialised) {
            return;
        }

        var changed = false;
        foreach (var closure in function.Blocks.SelectMany(static b => b.Instructions).OfType<PartialApplyInst>().ToList()) {
            changed |= UnboxConversion(function, module, closure);
        }

        foreach (var call in function.Blocks.SelectMany(static b => b.Instructions).Where(static i => i is ApplyInst or TryApplyInst).ToList()) {
            changed |= Specialise(function, module, call);
        }

        if (changed) {
            new Simplify().Run(function);
        }
    }

    /// <summary>The code of a closure with no context, not async, that the module has: what a call of it can call directly.</summary>
    static SilFunction? Code(SilValue value, SilModule module) =>
        value is PartialApplyInst { Context: null, Function: FunctionRefInst code, ThickType.Signature.IsAsync: false }
        && module.Find(code.Function) is { Blocks.Count: > 0, IsUnspecialised: false } found
            ? found
            : null;

    // ---- Conversions --------------------------------------------------------

    /// <summary>
    ///     A conversion thunk's closure, whose box holds a closure with no
    ///     context and is used for nothing else, made a closure of the thunk
    ///     specialised for that code, with no context.
    /// </summary>
    static bool UnboxConversion(SilFunction function, SilModule module, PartialApplyInst closure) {
        if (closure is not { Function: FunctionRefInst thunkRef, Context: AllocRefInst box }
            || !thunkRef.Function.StartsWith("$convert$", StringComparison.Ordinal)
            || module.Find(thunkRef.Function) is not { Blocks.Count: > 0 } thunk) {
            return false;
        }

        var uses = new Uses(function);
        var held = uses.Of(box);
        if (held.Count != 2 || !held.Contains(closure) || held.OfType<RefElementAddrInst>().SingleOrDefault() is not { Field: 0 } field
            || Accesses(uses, field) is not ([StoreInst { Kind: StoreKind.Init } store], var checks) || !ReferenceEquals(store.Address, field)
            || store.Value is not PartialApplyInst inner || Code(inner, module) is not { } code || uses.Of(inner) is not [_]) {
            return false;
        }

        var name = $"{thunk.Name}$for${code.Name}";
        if (module.Find(name) is null) {
            if (Unboxed(thunk, name, inner, code) is not { } made) {
                return false;
            }

            module.Add(made);
            new Simplify().Run(made);
        }

        var specialised = module.Find(name)!;
        var block = closure.Block;
        var at = block.Instructions.IndexOf(closure);
        var reference = new FunctionRefInst(specialised.Name, specialised.Type) { Block = block, Location = closure.Location };
        var replacement = new PartialApplyInst(reference, null, closure.ThickType) { Block = block, Location = closure.Location };
        block.Instructions[at] = replacement;
        block.Instructions.Insert(at, reference);
        Uses.Replace(function, closure, replacement);
        foreach (var gone in checks.Concat([store, field, box, inner])) {
            gone.Block.Instructions.Remove(gone);
        }

        return true;
    }

    /// <summary>The thunk, copied, its call of the closure in its box a call of the closure's code.</summary>
    static SilFunction? Unboxed(SilFunction thunk, string name, PartialApplyInst inner, SilFunction code) {
        var copy = Copy(thunk, name);
        var context = copy.Entry.Arguments[^1];
        var uses = new Uses(copy);
        if (uses.Of(context) is not [UncheckedRefCastInst cast] || uses.Of(cast) is not [RefElementAddrInst field]
            || Accesses(uses, field) is not ([LoadBorrowInst callee], var checks)) {
            return null;
        }

        var calls = uses.Of(callee).Where(u => u is ApplyInst or TryApplyInst && ReferenceEquals(u.Operands[0], callee)).ToList();
        if (calls is not [var call] || uses.Of(callee).Any(u => u is not EndBorrowInst && u != call) || call.Operands.Skip(1).Contains(callee)) {
            return null;
        }

        var direct = CallDirectly(copy, call, (FunctionRefInst)inner.Function, inner.ThickType);
        foreach (var end in uses.Of(callee).OfType<EndBorrowInst>()) {
            end.Block.Instructions.Remove(end);
        }

        foreach (var gone in checks.Concat([callee, field, cast])) {
            gone.Block.Instructions.Remove(gone);
        }

        if (Inliner.WouldInline(code)) {
            Inliner.Inline(copy, direct, code);
            copy.RemoveUnreachableBlocks();
        }

        return copy;
    }

    /// <summary>
    ///     The uses of a box's field, apart from its dynamic exclusivity
    ///     checks: a field no one else can reach is never accessed in
    ///     conflict, and its checks go with it.
    /// </summary>
    static (List<SilInstruction> Uses, List<SilInstruction> Checks) Accesses(Uses uses, SilValue field) {
        var all = uses.Of(field);
        var checks = all.Where(static u => u is BuiltinInst { Name: "access_check_modify" or "access_check_read" }).ToList();
        return ([..all.Except(checks)], checks);
    }

    // ---- Looping callees ----------------------------------------------------

    /// <summary>
    ///     A call of a looping function given closures it calls — as
    ///     arguments, or as fields of the structs it is given, as a lazy
    ///     sequence holds its filter's and its map's — a call of its copy for
    ///     them.
    /// </summary>
    static bool Specialise(SilFunction function, SilModule module, SilInstruction call, IReadOnlyDictionary<SilValue, PartialApplyInst>? passed = null) {
        if (call.Operands[0] is not FunctionRefInst reference || module.Find(reference.Function) is not { } callee || callee == function || !Copyable(callee)) {
            return false;
        }

        var parameters = callee.Entry.Arguments;
        var given = new Tracer(function);
        var known = new List<(int Index, int[] Path, PartialApplyInst Closure, SilFunction Code)>();
        for (var i = 0; i < parameters.Count && i + 1 < call.Operands.Count; i++) {
            // A closure with a context is called directly only where a struct holds it: given as the argument
            // itself (a sort's comparison, an iterate's body), copies for it cost instructions where LLVM
            // had already inlined well (FrozenCreate 1.5 %, Collate 0.4 %, OffsetAllocators 0.3 % more).
            foreach (var (path, closure) in Closures(given, call.Operands[i + 1], call, [], 0, passed)) {
                if (CodeOf(closure, module) is { } code && (closure.Context is null || path.Length > 0)) {
                    known.Add((i, path, closure, code));
                }
            }
        }

        if (known.Count == 0) {
            return false;
        }

        // What the callee does with each: calls it, or passes it on to
        // another function, which a copy then calls a copy of, given it.
        var called = new Tracer(callee);
        known.RemoveAll(k => Called(callee, called, k.Index, k.Path).Count == 0 && !PassesOn(callee, called, k));
        if (known.Count == 0) {
            return false;
        }

        // Copied for its loop, or for the copies it passes the closure on
        // to, and not too big; one given the closure by a copy is copied as
        // its caller was, whatever it costs: the closure's way down a
        // sort's helpers, each then the code written for that comparison.
        if (passed is null
            && (Inliner.Cost(callee, Limit) > Limit || !Inliner.Loops(callee) && !known.Any(k => PassesOn(callee, called, k)))) {
            return false;
        }

        var name = $"{callee.Name}$closures${string.Join("$", known.Select(static k => $"{string.Join(".", [k.Index, ..k.Path])}${((FunctionRefInst)k.Closure.Function).Function}"))}";
        if (module.Find(name) is null) {
            var copy = Copy(callee, name);
            var tracer = new Tracer(copy);
            var through = known.Select(k => Called(copy, tracer, k.Index, k.Path)).ToList();
            var contexts = new List<SilValue>();
            var direct = new List<(SilInstruction Call, SilFunction Code)>();
            for (var k = 0; k < known.Count; k++) {
                var (index, path, closure, code) = known[k];
                var context = closure.Context is null ? null : Context(copy, index, path);
                if (context is not null) {
                    contexts.Add(context);
                }

                foreach (var site in through[k]) {
                    var value = site.Operands[0];
                    var made = CallDirectly(copy, site, (FunctionRefInst)closure.Function, closure.ThickType, context);
                    Unborrow(copy, value);
                    if (Inliner.WouldInline(code)) {
                        direct.Add((made, code));
                    }
                }
            }

            foreach (var (made, code) in direct) {
                Inliner.Inline(copy, made, code);
            }

            foreach (var context in contexts) {
                HoistReads(copy, context);
            }

            // The chain of blocks each inlined call leaves, merged, as the
            // passes after look at a block at a time: an element read for
            // the closure is then read in place (BorrowLoads' kin).
            module.Add(copy);
            new Simplify().Run(copy);

            // The closures with no context it passes on, to another function
            // or to itself, are given to copies of those too: found by name
            // once made, so that a recursion calls its own copy.
            var passedOn = new Dictionary<SilValue, PartialApplyInst>();
            foreach (var (index, path, closure, _) in known) {
                if (path.Length == 0 && closure.Context is null) {
                    passedOn[copy.Entry.Arguments[index]] = closure;
                }
            }

            if (passedOn.Count > 0) {
                var changed = false;
                foreach (var inner in copy.Blocks.SelectMany(static b => b.Instructions).Where(static i => i is ApplyInst or TryApplyInst).ToList()) {
                    changed |= Specialise(copy, module, inner, passedOn);
                }

                if (changed) {
                    new Simplify().Run(copy);
                }
            }
        }

        var specialised = module.Find(name)!;
        var target = new FunctionRefInst(specialised.Name, specialised.Type) { Block = call.Block, Location = call.Location };
        call.Block.Instructions.Insert(call.Block.Instructions.IndexOf(call), target);
        call.SetOperand(0, target);
        return true;
    }

    /// <summary>The code of a closure, with a context or none, not async, that the module has.</summary>
    static SilFunction? CodeOf(PartialApplyInst closure, SilModule module) =>
        closure is { Function: FunctionRefInst code, ThickType.Signature.IsAsync: false }
        && module.Find(code.Function) is { Blocks.Count: > 0, IsUnspecialised: false } found
            ? found
            : null;

    /// <summary>The closures an argument is, or holds in the structs it is made of, each with the path of fields to it.</summary>
    static IEnumerable<(int[] Path, PartialApplyInst Closure)> Closures(Tracer tracer, SilValue argument, SilInstruction at, int[] path, int depth, IReadOnlyDictionary<SilValue, PartialApplyInst>? passed = null) {
        if (depth > 4 || tracer.Trace(argument, [], at) is not ({ } value, [])) {
            yield break;
        }

        switch (value) {
            case PartialApplyInst closure:
                yield return (path, closure);
                break;

            // A parameter of a copy, given a closure with no context.
            case var parameter when path.Length == 0 && passed is not null && passed.TryGetValue(parameter, out var given):
                yield return (path, given);
                break;

            case StructInst structure:
                for (var field = 0; field < structure.Operands.Count; field++) {
                    if (structure.Operands[field].Type is ThickFunctionType or StructType) {
                        foreach (var found in Closures(tracer, structure.Operands[field], at, [..path, field], depth + 1)) {
                            yield return found;
                        }
                    }
                }

                break;
        }
    }

    /// <summary>The calls, as the callee, of the closure at a path of fields of a parameter.</summary>
    static List<SilInstruction> Called(SilFunction function, Tracer tracer, int index, int[] path) {
        var parameter = function.Entry.Arguments[index];
        var calls = new List<SilInstruction>();
        foreach (var call in function.Blocks.SelectMany(static b => b.Instructions)) {
            if (call is ApplyInst or TryApplyInst && call.Operands[0].Type is ThickFunctionType && !call.Operands.Skip(1).Contains(call.Operands[0])
                && tracer.Trace(call.Operands[0], [], call) is ({ } found, var at) && ReferenceEquals(found, parameter) && at.SequenceEqual(path)) {
                calls.Add(call);
            }
        }

        return calls;
    }

    /// <summary>
    ///     Whether a function passes a closure with no context, a parameter of
    ///     its own, to a function it calls, itself included: what a copy of it
    ///     then passes to a copy of that one.
    /// </summary>
    static bool PassesOn(SilFunction function, Tracer tracer, (int Index, int[] Path, PartialApplyInst Closure, SilFunction Code) known) {
        if (known.Path.Length > 0 || known.Closure.Context is not null) {
            return false;
        }

        var parameter = function.Entry.Arguments[known.Index];
        foreach (var call in function.Blocks.SelectMany(static b => b.Instructions)) {
            if (call is ApplyInst or TryApplyInst && call.Operands[0] is FunctionRefInst
                && call.Operands.Skip(1).Any(o => tracer.Trace(o, [], call) is ({ } found, []) && ReferenceEquals(found, parameter))) {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     The context of the closure at a path of fields of a parameter,
    ///     taken as the function starts: borrowed, as the parameter is for
    ///     the call; or, of a parameter the function owns, a copy, destroyed
    ///     wherever it ends.
    /// </summary>
    static SilValue Context(SilFunction copy, int index, int[] path) {
        var entry = copy.Entry;
        var at = 0;
        SilValue value = entry.Arguments[index];
        foreach (var field in path) {
            var extract = new StructExtractInst(value, field) { Block = entry };
            entry.Instructions.Insert(at++, extract);
            value = extract;
        }

        var owned = copy.Type.IsOwned(index);
        var context = new BuiltinInst(owned ? "closure_context" : "closure_context_borrowed", SilType.Object, value) { Block = entry };
        entry.Instructions.Insert(at, context);
        foreach (var block in owned ? copy.Blocks : []) {
            if (block.Instructions[^1] is ReturnInst or ThrowInst) {
                var destroy = new DestroyValueInst(context) { Block = block, Location = block.Instructions[^1].Location };
                block.Instructions.Insert(block.Instructions.Count - 1, destroy);
            }
        }

        return context;
    }

    /// <summary>A closure borrowed only to be called, no longer called: the borrow goes.</summary>
    static void Unborrow(SilFunction function, SilValue callee) {
        if (callee is LoadBorrowInst borrow && new Uses(function).Of(borrow) is var uses && uses.All(static u => u is EndBorrowInst)) {
            foreach (var gone in uses.Append(borrow).ToList()) {
                gone.Block.Instructions.Remove(gone);
            }
        }
    }

    /// <summary>
    ///     The trivial fields of a closure's context that its inlined code
    ///     reads, read once, as the function starts: nothing writes a field
    ///     of a context once it is made, and the function holds the context
    ///     the while. A loop that divides by what its closure captured then
    ///     divides by what it does not change (<see cref="VersionLoops" />).
    /// </summary>
    static void HoistReads(SilFunction copy, SilValue context) {
        var uses = new Uses(copy);
        var reads = new List<SilInstruction>();
        foreach (var cast in uses.Of(context).OfType<UncheckedRefCastInst>()) {
            foreach (var field in uses.Of(cast).OfType<RefElementAddrInst>()) {
                var accesses = uses.Of(field);
                // A read's dynamic exclusivity check goes with it, first: nothing writes the field to conflict.
                if (accesses.Any(static a => a is not (LoadInst { Kind: LoadKind.Trivial } or BuiltinInst { Name: "access_check_read" }))) {
                    return;
                }

                reads.AddRange([cast, field, ..accesses.OrderBy(static a => a is LoadInst)]);
            }
        }

        var entry = copy.Entry;
        var at = entry.Instructions.IndexOf((SilInstruction)context) + 1;
        foreach (var read in reads.Distinct()) {
            read.Block.Instructions.Remove(read);
            read.Block = entry;
            entry.Instructions.Insert(at++, read);
        }
    }

    /// <summary>
    ///     What a value is made from, and the path of fields within it:
    ///     seen through copies, fields of structs, and local slots whose
    ///     part read is stored once, before the read, and otherwise only
    ///     read.
    /// </summary>
    sealed class Tracer(SilFunction function) {
        readonly Uses _uses = new(function);
        Dictionary<SilBlock, HashSet<SilBlock>>? _dominators;

        public (SilValue Value, int[] Path)? Trace(SilValue value, int[] path, SilInstruction at, int depth = 0) =>
            depth > 16 ? null
            : value switch {
                CopyValueInst copy => Trace(copy.Operands[0], path, at, depth + 1),
                StructExtractInst extract => Trace(extract.Value, [extract.Field, ..path], at, depth + 1),
                StructInst structure when path.Length > 0 => Trace(structure.Operands[path[0]], path[1..], at, depth + 1),
                LoadBorrowInst load => Address(load.Address, path, at, depth + 1),
                LoadInst { Kind: not LoadKind.Take } load => Address(load.Address, path, at, depth + 1),
                _ => (value, path),
            };

        (SilValue Value, int[] Path)? Address(SilValue address, int[] path, SilInstruction at, int depth) {
            switch (address) {
                case StructElementAddrInst field:
                    return Address(field.Address, [field.Field, ..path], at, depth + 1);

                case AllocStackInst slot when Stored(slot, path) is ({ } store, var length): {
                    var before = store.Block == at.Block
                        ? store.Block.Instructions.IndexOf(store) < at.Block.Instructions.IndexOf(at)
                        : (_dominators ??= SilVerifier.Dominators(function)).TryGetValue(at.Block, out var set) && set.Contains(store.Block);
                    return before ? Trace(store.Value, path[length..], at, depth + 1) : null;
                }

                default:
                    return null;
            }
        }

        /// <summary>The one store to a slot that reaches the part of it at a path, and the length of the path it stores to: none if anything else may write that part.</summary>
        (StoreInst Store, int Length)? Stored(AllocStackInst slot, int[] path) {
            StoreInst? only = null;
            var length = 0;
            var pending = new Stack<(SilValue Address, int[] Path)>([(slot, [])]);
            while (pending.TryPop(out var item)) {
                var (address, at) = item;
                var within = at.Length <= path.Length && path.AsSpan(0, at.Length).SequenceEqual(at);
                var overlaps = within || path.Length < at.Length && at.AsSpan(0, path.Length).SequenceEqual(path);
                foreach (var user in _uses.Of(address)) {
                    switch (user) {
                        case StructElementAddrInst field:
                            pending.Push((field, [..at, field.Field]));
                            break;
                        case LoadBorrowInst or LoadInst { Kind: not LoadKind.Take } or DestroyAddrInst or DeallocStackInst:
                            break;
                        case StoreInst store when ReferenceEquals(store.Address, address) && within && only is null:
                            only = store;
                            length = at.Length;
                            break;
                        default:
                            if (overlaps) {
                                return null;
                            }

                            break;
                    }
                }
            }

            return only is null ? null : (only, length);
        }
    }

    /// <summary>Whether a callee is one to copy: nothing that makes it unlike any other function.</summary>
    static bool Copyable(SilFunction callee) =>
        callee.Blocks.Count > 0 && callee.Inline != SilInline.Never && !callee.Vectorised && !callee.IsUnspecialised
        && !callee.Type.IsAsync && callee.HiddenFrame is null && callee.TrampolineTarget is null;

    /// <summary>A call through a closure made a call of its code in its place, given the context, or none.</summary>
    static SilInstruction CallDirectly(SilFunction function, SilInstruction call, FunctionRefInst code, ThickFunctionType type, SilValue? context = null) {
        var block = call.Block;
        var at = block.Instructions.IndexOf(call);
        var target = new FunctionRefInst(code.Function, type.Implementation) { Block = block, Location = call.Location };
        var none = context is null ? new BuiltinInst("no_context", SilType.Object, []) { Block = block, Location = call.Location } : null;
        SilValue[] arguments = [..call.Operands.Skip(1), context ?? none!];
        SilInstruction direct = call switch {
            ApplyInst apply => new ApplyInst(target, apply.Type, arguments),
            TryApplyInst tryApply => new TryApplyInst(target, tryApply.ResultType, arguments, tryApply.Normal, tryApply.Error),
            _ => throw new InvalidOperationException(),
        };

        direct.Block = block;
        direct.Location = call.Location;
        direct.InlinedSite = call.InlinedSite;
        block.Instructions[at] = direct;
        if (none is not null) {
            block.Instructions.Insert(at, none);
        }

        block.Instructions.Insert(at, target);
        Uses.Replace(function, call, direct);
        return direct;
    }

    /// <summary>A copy of a function, under another name: its blocks, instructions and what a debugger is told of it.</summary>
    internal static SilFunction Copy(SilFunction original, string name) {
        var copy = new SilFunction(name, original.Type) {
            DisplayName = original.DisplayName,
            Inline = original.Inline,
            SourceFile = original.SourceFile,
            Line = original.Line,
            ResultRoots = original.ResultRoots,
        };
        copy.ParameterNames.AddRange(original.ParameterNames);
        copy.Scopes.AddRange(original.Scopes);

        var blocks = new Dictionary<SilBlock, SilBlock>();
        var values = new Dictionary<SilValue, SilValue>();
        foreach (var block in original.Blocks) {
            var into = copy.AddBlock();
            blocks[block] = into;
            foreach (var argument in block.Arguments) {
                values[argument] = into.AddArgument(argument.Type, argument.IsGuaranteed);
            }
        }

        var copied = new List<SilInstruction>();
        foreach (var block in original.Blocks) {
            foreach (var instruction in block.Instructions) {
                var made = instruction.Clone(static v => v, b => blocks[b]);
                made.InlinedSite = instruction.InlinedSite;
                values[instruction] = made;
                blocks[block].Append(made);
                copied.Add(made);
            }
        }

        foreach (var instruction in copied) {
            for (var i = 0; i < instruction.Operands.Count; i++) {
                if (values.TryGetValue(instruction.Operands[i], out var replacement)) {
                    instruction.SetOperand(i, replacement);
                }
            }
        }

        return copy;
    }
}
