namespace Sable.SIL;

/// <summary>
///     Loops that go through a sequence with an iterator — generic code over a
///     Sequence, <c>for element in self</c>, given an array — brought to the
///     shape of a counted loop (<see cref="VersionLoops" />), and an array
///     such a loop appends one element to every turn made with its count
///     up front and written by index: <c>map</c> over an array vectorises.
/// </summary>
/// <remarks>
///     <para>
///         An inlined <c>next()</c> makes an Optional on each of its two
///         paths, and they meet at a block whose argument a <c>switch_enum</c>
///         decides at once (<see cref="ThreadSwitches" />): each path branches
///         straight to its case instead, the case blocks taking what the
///         block took besides — only an array iterator's, its payload an
///         element, in a loop it decides the end of, and in a loop through an
///         array any other's too (a lazy filter's and a map's, inlined round
///         the array's): others, threaded, moved what LLVM inlined to no gain. A loop header's <c>i &gt;= n</c> leaving the loop
///         when true becomes <c>i &lt; n</c> entering it. Where threading leaves a reduce's header that only
///         branches on to the filter's test, the two are one (<see cref="OneHeader" />), and the turns going round
///         from the filter and from the reduce go round through one block (<see cref="OneLatch" />).
///     </para>
///     <para>
///         A loop of one block after its header, from 0 while the index is
///         below an array's count, that appends to an array of trivial
///         elements empty before it, once every turn, and has no way out but
///         its test (<see cref="CountAppends" />), gives the array its count of
///         holes before the loop and writes each turn's element at the index:
///         the same elements, in the same order, with no call each turn and
///         one allocation. Should the loop trap or throw part way, nothing
///         sees the array again. A loop known to be short (a branch on the
///         count, <c>items.count &lt;= 1</c>, before it) is left as written.
///     </para>
/// </remarks>
public sealed class CanonicalLoops : ISilPass {
    public string Name => "canonical-loops";

    public void Run(SilFunction function) {
        if (function.Blocks.Count == 0) {
            return;
        }

        var threaded = false;
        while (ThreadSwitches(function)) {
            threaded = true;
        }

        if (threaded) {
            new Simplify().Run(function);
        }

        TestBelow(function);
        if (threaded) {
            while (OneHeader(function)) {
            }

            OneLatch(function);
        }

        CountAppends(function);
    }

    /// <summary>The blocks that branch to each block, once per edge.</summary>
    static Dictionary<SilBlock, List<SilBlock>> Predecessors(SilFunction function) {
        var predecessors = function.Blocks.ToDictionary(static b => b, static _ => new List<SilBlock>());
        foreach (var block in function.Blocks) {
            foreach (var successor in block.Successors) {
                if (predecessors.TryGetValue(successor, out var list)) {
                    list.Add(block);
                }
            }
        }

        return predecessors;
    }

    /// <summary>
    ///     A block that only switches on its own argument, which every branch
    ///     to it makes there and then (<c>enum</c>): each branch goes to its
    ///     case's block instead, passing the payload, and the block's other
    ///     arguments, which each case block now takes.
    /// </summary>
    static bool ThreadSwitches(SilFunction function) {
        var predecessors = Predecessors(function);
        var dominators = SilVerifier.Dominators(function);
        foreach (var block in function.Blocks) {
            if (block == function.Entry || block.Instructions is not [SwitchEnumInst { Value: SilArgument switched } switchEnum]
                || switched.Block != block || !(switched.Type.IsTrivial || switchEnum.Takes) || block.Arguments.Count < 2) {
                continue;
            }

            // In a loop, where it stands between the loop and a counted shape: an iterator's next() inlined, its
            // Optional switched on and its position handed on with it. Others are left to LLVM.
            // The switch decides whether the loop goes on: one case goes round again, the rest leave.
            var round = Reaching(block, predecessors);
            if (block.Successors.Count(round.Contains) != 1 || block.Successors.All(round.Contains)) {
                continue;
            }

            // Not a 'try?' — an Optional made of what a call gave or threw, which is no iterator's.
            if (predecessors[block].Any(p => predecessors[p].Any(static q => q.Terminator is TryApplyInst))) {
                continue;
            }

            // A loop through an array: an array iterator's Optional made in it. Then an adaptor's Optional too
            // (a filter's, a map's, inlined round the array's) is threaded, as the loop is the array's, counted.
            var overArray = OverArray(block, round);

            var position = block.Arguments.IndexOf(switched);
            var incoming = predecessors[block];
            if (incoming.Count == 0 || incoming.Any(p => p.Terminator is not BranchInst branch || branch.Operands[position] is not EnumInst)) {
                continue;
            }

            // Each case's block is reached from the switch alone, by one edge.
            var targets = block.Successors.ToList();
            if (targets.Distinct().Count() != targets.Count || targets.Any(t => t == block || predecessors[t].Count != 1)) {
                continue;
            }

            // Where each branch goes: the payload passed on as the case's block takes it.
            var uses = new Uses(function);
            var routes = new List<(BranchInst Branch, EnumInst Made, SilBlock Target, bool Payload)>();
            foreach (var predecessor in incoming) {
                var branch = (BranchInst)predecessor.Terminator!;
                var made = (EnumInst)branch.Operands[position];
                if (uses.Of(made) is not [var only] || only != branch) {
                    break;
                }

                var target = switchEnum.Cases.FirstOrDefault(c => c.Case == made.Case).Target ?? switchEnum.Default;
                var payload = target != switchEnum.Default && target is { Arguments.Count: 1 };
                if (target is null
                    || payload && made.Payload is null
                    || !payload && target!.Arguments.Count != 0
                    || !payload && made.Payload is { Type.IsTrivial: false }
                    // An array's element: the iterator is an array's, whose loop can be counted; or any, in a loop
                    // through an array.
                    || !overArray && made.Payload is not (null or BuiltinInst { Name: "array_get" or "array_get_borrowed" })) {
                    break;
                }

                routes.Add((branch, made, target!, payload));
            }

            if (routes.Count != incoming.Count) {
                continue;
            }

            // The switched value is used by the switch alone; the block's other arguments only where one case's block dominates.
            if (uses.Of(switched) is not [var switch_] || switch_ != switchEnum) {
                continue;
            }

            var others = block.Arguments.Where(a => a != switched).ToList();
            if (others.Any(o => uses.Of(o).Any(u => !targets.Any(t => dominators.TryGetValue(u.Block, out var d) && d.Contains(t))))) {
                continue;
            }

            // Each case's block takes the other arguments after its payload, and its blocks use those.
            foreach (var target in targets) {
                foreach (var other in others) {
                    var taken = target.AddArgument(other.Type, other.IsGuaranteed);
                    foreach (var user in uses.Of(other)) {
                        if (dominators[user.Block].Contains(target)) {
                            for (var i = 0; i < user.Operands.Count; i++) {
                                if (ReferenceEquals(user.Operands[i], other)) {
                                    user.SetOperand(i, taken);
                                }
                            }
                        }
                    }
                }
            }

            foreach (var (branch, made, target, payload) in routes) {
                var passed = branch.Operands.Where((_, i) => i != position).ToList();
                var replacement = new BranchInst(target, payload ? [made.Payload!, ..passed] : [..passed]) { Location = branch.Location, Block = branch.Block };
                branch.Block.Instructions[^1] = replacement;
                made.Block.Instructions.Remove(made);
            }

            function.Blocks.Remove(block);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     The two headers threading leaves a filter's loop inside a reduce's
    ///     made one: a block that only branches on to a loop's test, from
    ///     before the loop and from the turns its test let in, passing on
    ///     some of what it takes (<c>bb1(%total, %i): br bb2(%i)</c>). The
    ///     test's block takes the rest too, which the turns that go round to
    ///     it hand on unchanged, and the block goes.
    /// </summary>
    static bool OneHeader(SilFunction function) {
        var predecessors = Predecessors(function);
        var dominators = SilVerifier.Dominators(function);
        foreach (var block in function.Blocks) {
            if (block == function.Entry || block.Instructions is not [BranchInst { Target: var header } forward] || header == block
                || block.Arguments.Count == 0 || block.Arguments.Any(static a => !a.Type.IsTrivial)
                || Test(header) is not { } test || predecessors[block].Any(p => p.Terminator is not BranchInst)) {
                continue;
            }

            // The block's turns come round from those the test lets in; the header's other ways in, from the turns
            // it let in too.
            var turns = predecessors[block].Where(p => dominators[p].Contains(block)).ToList();
            var others = predecessors[header].Where(p => p != block).ToList();
            if (turns.Count == 0 || others.Count == 0 || predecessors[header].Count(p => p == block) != 1 || predecessors[test.WhenTrue] is not [_]
                || turns.Concat(others).Any(p => !dominators[p].Contains(test.WhenTrue))
                || others.Any(p => p.Terminator is not (BranchInst or CondBranchInst) || p.Terminator is CondBranchInst c && c.WhenTrue == c.WhenFalse)) {
                continue;
            }

            // Each of the block's arguments used past it, taken by the header after its own and handed round
            // unchanged; one only passed on to the header is what the header takes already.
            var uses = new Uses(function);
            var kept = block.Arguments.Where(a => uses.Of(a).Any(u => u != forward)).ToList();
            var taken = kept.Select(a => header.AddArgument(a.Type, a.IsGuaranteed)).ToList();
            for (var i = 0; i < kept.Count; i++) {
                foreach (var user in uses.Of(kept[i]).Where(u => u != forward)) {
                    for (var o = 0; o < user.Operands.Count; o++) {
                        if (ReferenceEquals(user.Operands[o], kept[i])) {
                            user.SetOperand(o, taken[i]);
                        }
                    }
                }
            }

            foreach (var other in others) {
                Retarget(other, header, header, passed => [..passed, ..taken]);
            }

            // What branched to the block branches to the header, passing what the block would have.
            SilValue[] onward = [..forward.Operands, ..kept];
            foreach (var predecessor in predecessors[block].Distinct().ToList()) {
                Retarget(predecessor, block, header, passed => [..onward.Select(v => v is SilArgument a && a.Block == block ? passed[block.Arguments.IndexOf(a)] : v)]);
            }

            function.Blocks.Remove(block);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     The turns of a counted loop that go round to its header from more
    ///     than one block, each with the same next index — a filter's that
    ///     lets an element by, and the reduce's after it adds one — made to go
    ///     round through one block, which takes what they hand round
    ///     differently: the block that goes round of a loop whose body is a
    ///     choice (<see cref="VersionLoops" />).
    /// </summary>
    static void OneLatch(SilFunction function) {
        var predecessors = Predecessors(function);
        var dominators = SilVerifier.Dominators(function);
        foreach (var header in function.Blocks.ToList()) {
            if (Test(header) is not { Condition: BuiltinInst { Operands: [SilArgument index, _] } } test || index.Block != header || test.WhenTrue == header) {
                continue;
            }

            var turns = predecessors[header].Where(p => dominators[p].Contains(header)).ToList();
            if (turns.Count < 2 || turns.Distinct().Count() != turns.Count || predecessors[header].Count - turns.Count != 1
                || turns.Any(p => !dominators[p].Contains(test.WhenTrue) || p.Terminator is not (BranchInst or CondBranchInst) || p.Terminator is CondBranchInst { WhenTrue: var t, WhenFalse: var f } && t == f)) {
                continue;
            }

            var passed = turns.Select(p => Passed(p.Terminator!, header)).ToList();
            var position = header.Arguments.IndexOf(index);
            if (passed.Any(p => !ReferenceEquals(p[position], passed[0][position]))) {
                continue;
            }

            // The latch takes what the turns hand round differently, and passes the rest as they all do.
            var latch = function.AddBlock();
            var differing = Enumerable.Range(0, header.Arguments.Count).Where(i => passed.Any(p => !ReferenceEquals(p[i], passed[0][i]))).ToList();
            var arguments = differing.ToDictionary(i => i, i => latch.AddArgument(header.Arguments[i].Type, header.Arguments[i].IsGuaranteed));
            latch.Append(new BranchInst(header, [..Enumerable.Range(0, header.Arguments.Count).Select(i => arguments.TryGetValue(i, out var a) ? a : passed[0][i])]) {
                Location = turns[0].Terminator!.Location,
            });
            foreach (var turn in turns) {
                Retarget(turn, header, latch, values => [..differing.Select(i => values[i])]);
            }
        }
    }

    /// <summary>A loop header's test, <c>i &lt; n</c>, of its own argument against a bound, that stays in the loop when true.</summary>
    static CondBranchInst? Test(SilBlock header) =>
        header.Terminator is CondBranchInst { Condition: BuiltinInst { Name: "cmp_lt_Int", Operands: [SilArgument index, _] } less, TrueArgumentCount: 0 } test
        && less.Block == header && index.Block == header && test.WhenTrue != test.WhenFalse
            ? test
            : null;

    /// <summary>What a terminator passes to a block it branches to (on one edge alone).</summary>
    static List<SilValue> Passed(SilInstruction terminator, SilBlock to) =>
        terminator switch {
            BranchInst branch => [..branch.Operands],
            CondBranchInst c when c.WhenTrue == to => [..c.TrueArguments],
            CondBranchInst c => [..c.FalseArguments],
            _ => throw new InvalidOperationException(),
        };

    /// <summary>A block's branch to one block made a branch to another, passing what <paramref name="arguments" /> makes of what it passed.</summary>
    static void Retarget(SilBlock from, SilBlock to, SilBlock target, Func<List<SilValue>, SilValue[]> arguments) {
        var terminator = from.Terminator!;
        SilInstruction replacement = terminator switch {
            BranchInst branch => new BranchInst(target, arguments([..branch.Operands])),
            CondBranchInst c when c.WhenTrue == to => new CondBranchInst(c.Condition, target, arguments([..c.TrueArguments]), c.WhenFalse, [..c.FalseArguments]),
            CondBranchInst c => new CondBranchInst(c.Condition, c.WhenTrue, [..c.TrueArguments], target, arguments([..c.FalseArguments])),
            _ => throw new InvalidOperationException(),
        };

        replacement.Block = from;
        replacement.Location = terminator.Location;
        from.Instructions[^1] = replacement;
    }

    /// <summary>A loop header's <c>i &gt;= n</c> that leaves when true, as <c>i &lt; n</c> that stays.</summary>
    static void TestBelow(SilFunction function) {
        var dominators = SilVerifier.Dominators(function);
        var uses = new Uses(function);
        foreach (var header in function.Blocks) {
            if (header.Terminator is not CondBranchInst { Condition: BuiltinInst { Name: "cmp_ge_Int" } atLeast } test
                || atLeast.Block != header || uses.Of(atLeast) is not [_]
                || !function.Blocks.Any(b => b.Successors.Contains(header) && dominators.TryGetValue(b, out var d) && d.Contains(header))) {
                continue;
            }

            var below = new BuiltinInst("cmp_lt_Int", atLeast.Type, atLeast.Operands[0], atLeast.Operands[1]) { Block = header, Location = atLeast.Location };
            header.Instructions[header.Instructions.IndexOf(atLeast)] = below;
            header.Instructions[^1] = new CondBranchInst(below, test.WhenFalse, [..test.FalseArguments], test.WhenTrue, [..test.TrueArguments]) {
                Block = header,
                Location = test.Location,
            };
        }
    }

    /// <summary>An array a counted loop appends to every turn, given its count first and written by index.</summary>
    static void CountAppends(SilFunction function) {
        var predecessors = Predecessors(function);
        var dominators = SilVerifier.Dominators(function);
        var uses = new Uses(function);
        var scopes = function.Blocks.SelectMany(static b => b.Instructions).OfType<BuiltinInst>().Select(static b => b.AliasScope).DefaultIfEmpty().Max();
        foreach (var header in function.Blocks.ToList()) {
            if (header.Terminator is not CondBranchInst { Condition: BuiltinInst { Name: "cmp_lt_Int" } less, TrueArgumentCount: 0 } test
                || less.Block != header || less.Operands[0] is not SilArgument index || index.Block != header
                || test.WhenTrue is not { } body || body == header || predecessors[body] is not [_]
                || body.Terminator is not BranchInst { Target: var back } latch || back != header
                || predecessors[header] is not [var entry, var other] || entry != body && other != body
                || (entry == body ? other : entry) is not { Terminator: BranchInst start } preheader || preheader == body) {
                continue;
            }

            // From 0, one more every turn.
            var position = header.Arguments.IndexOf(index);
            if (start.Operands[position] is not IntegerLiteralInst { WideValue: var zero } || zero != 0
                || latch.Operands[position] is not BuiltinInst { Name: "add_Int" } step || !ReferenceEquals(step.Operands[0], index)
                || step.Operands[1] is not IntegerLiteralInst { WideValue: var one } || one != 1) {
                continue;
            }

            // The header only works out its test: what it reads is read again before the loop.
            var loop = new HashSet<SilBlock> { header, body };
            if (header.Instructions.Any(i => i != test && i is not (LoadBorrowInst or EndBorrowInst or BuiltinInst { Name: "array_count" } or IntegerLiteralInst)
                    && !(i is BuiltinInst pure && Simplify.Pure(pure.Name)))) {
                continue;
            }

            // The bound: an array's count, of a value from before the loop or of a slot the loop only reads.
            if (less.Operands[1] is not BuiltinInst { Name: "array_count" } count) {
                continue;
            }

            var counted = count.Operands[0];
            var borrowedFrom = counted is LoadBorrowInst { Address: var address } borrow && borrow.Block == header && OnlyRead(address, loop, uses) ? address : null;
            if (borrowedFrom is null && Inside(counted, loop)) {
                continue;
            }

            // A loop known to be short is left as it is: holes and a check before it cost more than it saves.
            var reaching = Reaching(header, predecessors);
            if (KnownShort(borrowedFrom is null ? counted : Stored(borrowedFrom, preheader, reaching, dominators, uses), preheader, dominators, uses)) {
                continue;
            }

            // The one append, every turn, to an array of trivial elements nothing else in the loop touches.
            var appends = body.Instructions.OfType<BuiltinInst>().Where(static b => b.Name == "array_append").ToList();
            if (appends is not [var append] || append.Operands[0] is not AllocStackInst { Unmanaged: false, ElementType: ArrayType { Element.IsTrivial: true } } slot
                || uses.Of(slot).Count(u => loop.Contains(u.Block)) != 1 || ReferenceEquals(append.Operands[1], slot)) {
                continue;
            }

            // Empty before the loop: stored once, from 'array_empty', where every way to the loop passes; used
            // otherwise only where the loop is never reached again.
            var stores = uses.Of(slot).OfType<StoreInst>().ToList();
            if (stores is not [{ Value: BuiltinInst { Name: "array_empty" } } made] || !ReferenceEquals(made.Address, slot)
                || !dominators[preheader].Contains(made.Block)
                || uses.Of(slot).Any(u => u != made && u != append && reaching.Contains(u.Block))) {
                continue;
            }

            // Holes before the loop, as many as it turns.
            var at = preheader.Instructions.Count - 1;
            SilValue turns = count;
            if (borrowedFrom is not null) {
                var reborrow = new LoadBorrowInst(borrowedFrom) { Block = preheader, Location = count.Location };
                var recount = new BuiltinInst("array_count", count.Type, reborrow) { Block = preheader, Location = count.Location };
                preheader.Instructions.Insert(at++, reborrow);
                preheader.Instructions.Insert(at++, recount);
                preheader.Instructions.Insert(at++, new EndBorrowInst(reborrow) { Block = preheader, Location = count.Location });
                turns = recount;
            }

            preheader.Instructions.Insert(at, new BuiltinInst("array_append_holes", SilType.Unit, slot, turns) { Block = preheader, Location = append.Location });
            var scope = ++scopes;
            body.Instructions[body.Instructions.IndexOf(append)] = new BuiltinInst("array_set_unique", SilType.Unit, slot, index, append.Operands[1]) {
                Block = body,
                Location = append.Location,
                InlinedSite = append.InlinedSite,
                AliasScope = scope,
            };

            // What the loop reads is in another array: the one written is new, and nothing in the loop has it but the write.
            foreach (var read in loop.SelectMany(static b => b.Instructions).OfType<BuiltinInst>().Where(static b => b.Name is "array_get" or "array_get_borrowed")) {
                read.AliasScope = scope;
            }
        }
    }

    /// <summary>The fewest turns for which an append is worth making a write by index: VersionLoops' short loop.</summary>
    const long ShortLoop = 16;

    /// <summary>
    ///     The array a slot holds as the loop starts, when one store on the way to it puts it there, and no other store
    ///     can come before the loop: the array, a copy of it or a slice of all of it. Else the slot.
    /// </summary>
    static SilValue Stored(SilValue slot, SilBlock preheader, HashSet<SilBlock> reaching, Dictionary<SilBlock, HashSet<SilBlock>> dominators, Uses uses) {
        var stores = uses.Of(slot).OfType<StoreInst>().Where(s => ReferenceEquals(s.Address, slot) && reaching.Contains(s.Block)).ToList();
        if (stores is not [var store] || !dominators[preheader].Contains(store.Block)) {
            return slot;
        }

        return store.Value switch {
            BuiltinInst { Name: "slice_of" or "slice_of_borrowed" } slice => slice.Operands[0],
            CopyValueInst copied => copied.Value,
            var value => value,
        };
    }

    /// <summary>
    ///     Whether the array's count is known to be below <see cref="ShortLoop" /> where the loop starts: a branch
    ///     on its count against a literal (<c>items.count &lt;= 1</c>) that the loop is reached from only one way of.
    /// </summary>
    static bool KnownShort(SilValue array, SilBlock preheader, Dictionary<SilBlock, HashSet<SilBlock>> dominators, Uses uses) {
        foreach (var counted in uses.Of(array).OfType<BuiltinInst>().Where(static b => b.Name == "array_count")) {
            foreach (var test in uses.Of(counted).OfType<BuiltinInst>()) {
                if (test.Operands is not [var left, var right] || uses.Of(test).OfType<CondBranchInst>().FirstOrDefault() is not { } branch
                    || !ReferenceEquals(branch.Condition, test)) {
                    continue;
                }

                // The count below the literal on the way taken: 'c <= k' or 'c < k' true, 'c > k' or 'c >= k' false (and the same mirrored).
                var countLeft = ReferenceEquals(left, counted);
                if ((countLeft ? right : left) is not IntegerLiteralInst { WideValue: var limit } || limit >= ShortLoop) {
                    continue;
                }

                bool? below = (test.Name, countLeft) switch {
                    ("cmp_le_Int" or "cmp_lt_Int", true) or ("cmp_ge_Int" or "cmp_gt_Int", false) => true,
                    ("cmp_gt_Int" or "cmp_ge_Int", true) or ("cmp_lt_Int" or "cmp_le_Int", false) => false,
                    _ => null,
                };

                if (below is not { } whenTrue) {
                    continue;
                }

                var taken = whenTrue ? branch.WhenTrue : branch.WhenFalse;
                var other = whenTrue ? branch.WhenFalse : branch.WhenTrue;
                if (taken != other && dominators.TryGetValue(preheader, out var above) && above.Contains(taken)
                    && taken.Function.Blocks.Count(b => b.Successors.Contains(taken)) == 1) {
                    return true;
                }
            }
        }

        return false;
    }

    static bool Inside(SilValue value, HashSet<SilBlock> loop) =>
        value switch {
            SilInstruction instruction => loop.Contains(instruction.Block),
            SilArgument argument => loop.Contains(argument.Block),
            _ => false,
        };

    /// <summary>A local slot or inout parameter that, in the loop, is only borrowed to be read and counted.</summary>
    static bool OnlyRead(SilValue address, HashSet<SilBlock> loop, Uses uses) {
        if (Inside(address, loop) || address is not (AllocStackInst or SilArgument { Type: AddressType })) {
            return false;
        }

        foreach (var user in uses.Of(address).Where(u => loop.Contains(u.Block))) {
            if (user is not LoadBorrowInst borrowed
                || uses.Of(borrowed).Any(r => r is not (EndBorrowInst or BuiltinInst { Name: "array_get" or "array_get_borrowed" or "array_count" }) || !ReferenceEquals(r.Operands[0], borrowed))) {
                return false;
            }
        }

        return true;
    }

    /// <summary>The blocks from which the header can be reached, the header among them.</summary>
    /// <summary>
    ///     Whether the loop through a block makes an Optional of an array's element: the blocks it reaches that
    ///     reach it again, one of which makes <c>.Some</c> of an <c>array_get</c>.
    /// </summary>
    static bool OverArray(SilBlock block, HashSet<SilBlock> reaching) {
        var seen = new HashSet<SilBlock>();
        var pending = new Stack<SilBlock>([block]);
        while (pending.Count > 0) {
            var next = pending.Pop();
            if (!reaching.Contains(next) || !seen.Add(next)) {
                continue;
            }

            if (next.Instructions.Any(static i => i is EnumInst { Payload: BuiltinInst { Name: "array_get" or "array_get_borrowed" } })) {
                return true;
            }

            foreach (var successor in next.Successors) {
                pending.Push(successor);
            }
        }

        return false;
    }

    static HashSet<SilBlock> Reaching(SilBlock header, Dictionary<SilBlock, List<SilBlock>> predecessors) {
        var reaching = new HashSet<SilBlock>();
        var pending = new Stack<SilBlock>([header]);
        while (pending.Count > 0) {
            var next = pending.Pop();
            if (reaching.Add(next)) {
                foreach (var predecessor in predecessors[next]) {
                    pending.Push(predecessor);
                }
            }
        }

        return reaching;
    }
}
