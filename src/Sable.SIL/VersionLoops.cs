namespace Sable.SIL;

/// <summary>
///     A counted loop over arrays checks its indices once, before it starts,
///     rather than at every element: the loop is versioned, a copy that
///     checks nothing run when the one check passes, the loop as written
///     otherwise.
/// </summary>
/// <remarks>
///     <para>
///         Every <c>a[i]</c> checks <c>i</c> against <c>a</c>'s count, and a
///         check that can trap in the middle of a loop is a second way out of
///         it, which stops LLVM vectorising it. In a loop
///         <c>while i &lt; n { …a[i]…; i = i + 1 }</c> — the header tests the
///         induction variable against a bound the loop does not change, every
///         way round adds one to it, and the test is the only way out — the
///         indices an access sees are <c>start</c>, <c>start + 1</c>, …,
///         <c>n - 1</c>: all in range exactly when <c>start &gt;= 0</c> and
///         <c>n &lt;= a.count</c>. An array the loop indexes must keep its
///         count the while: a value, a local or inout parameter the loop
///         only reads and writes elements of, or a field of an object from
///         outside the loop where the loop writes no field and calls nothing
///         that may.
///     </para>
///     <para>
///         An index may also be at an offset the loop does not change,
///         <c>a[from + j]</c> or <c>a[i - 1]</c>, checked or wrapping
///         (<c>&amp;+</c>, <c>&amp;-</c>): the check before then takes in the
///         offset, and in the copy the index is worked out without an
///         overflow check, as it lies in range. The check puts every such
///         index between 0 and the count with nothing wrapping, so there a
///         wrapping index is the checked one. An index may also be a U8 or
///         U16 made an Int, whatever it is, as a palette is indexed by a
///         pixel's byte (<c>colours[Int(indices[i])]</c>): every such index
///         is in range when the count is at least 2^8, or 2^16. The loop may
///         have other ways out than its test (a search's <c>return</c>),
///         which only stop it sooner. Such loops, and any found only once values merely handed
///         round them are gone, are versioned when that leaves no access in
///         the copy checked: otherwise the copy saves one comparison a time
///         round, which a loop of a few turns pays for with the check before.
///     </para>
///     <para>
///         So the loop is copied, and in the copy those accesses are
///         <c>[in_bounds]</c>, unchecked; before the loop, one test of the
///         start and of each array's count picks the copy or the original.
///         The original, still checking, is what runs when the test fails,
///         so a program that indexes out of range traps where, and with
///         what, it always did — after whatever the loop did first.
///     </para>
///     <para>
///         Integer overflow is the other way out of a loop. In the copy of a
///         loop whose body is one block, or a choice of arms meeting in the
///         block that goes round, it is checked after the loop instead
///         (DeferOverflow), so that sums, differences and element-wise
///         arithmetic over Int arrays vectorise too, and a total of the
///         elements a test lets through. A division or remainder by what the
///         loop does not change checks its divisor once before it too,
///         neither 0 nor, if signed, -1: in the copy it cannot trap
///         (<c>[in_bounds]</c>), and the loop as written runs otherwise, to
///         trap where it did.
///     </para>
///     <para>
///         Values the loop works out and the code after it uses (a sum, an
///         index found) leave either version through a block that takes them
///         as arguments; only trivial ones are allowed, so that nothing owned
///         has two ways out.
///     </para>
/// </remarks>
public sealed class VersionLoops : ISilPass {
    public string Name => "version-loops";

    /// <summary>The most instructions a loop may have to be copied: a copy is all code size, and a big body gains little from vectorising.</summary>
    const int Limit = 200;

    /// <summary>The fewest turns for which a loop whose overflow is checked after it runs as the copy rather than as written.</summary>
    const long ShortLoop = 16;

    readonly System.Runtime.CompilerServices.ConditionalWeakTable<SilModule, Dictionary<string, bool>> _writes = new();

    public void Run(SilFunction function) {
        if (function.Blocks.Count == 0) {
            return;
        }

        // Whether a loop's body may write an object's field: the summaries of what each function may write, made once a module.
        Dictionary<string, bool>? writes = null;
        bool MayWrite(HashSet<SilBlock> body) =>
            function.Module is not { } module
            || BorrowFields.MayWrite(module, body.SelectMany(static b => b.Instructions), writes ??= _writes.GetValue(module, BorrowFields.Summarise), ignoring: null);

        // One loop at a time, the analysis made again after each, as each copy changes the function.
        var done = new HashSet<SilBlock>();
        var versioned = new HashSet<SilBlock>();
        while (Find(function, done, MayWrite, strict: false) is { } loop) {
            versioned.Add(loop.Header);
            versioned.Add(Version(function, loop));
        }

        // A value an inlined loop only hands round (the caller's, passed in and back unchanged) is that value; with
        // such values gone, the code after a loop may no longer seem to use what the loop works out. Those loops are
        // looked at again: those read at an offset or from a field, or with another way out, are versioned when
        // that leaves no access in them checked.
        var simplified = false;
        while (Simplify.SimplifyArguments(function)) {
            simplified = true;
        }

        if (simplified) {
            while (Find(function, versioned, MayWrite, strict: true) is { } loop) {
                versioned.Add(Version(function, loop));
            }
        }
    }

    /// <summary>The accesses that check their index unless they are <c>[in_bounds]</c>.</summary>
    static bool Checked(SilInstruction instruction) =>
        instruction is BuiltinInst {
            InBounds: false,
            Name: "array_get" or "array_get_borrowed" or "array_set" or "array_set_unique" or "array_element_addr" or "array_element_addr_unique",
        };

    /// <summary>A counted loop to version: what was found about it.</summary>
    sealed record Loop(
        SilBlock Header,
        HashSet<SilBlock> Body,
        SilBlock Preheader,
        CondBranchInst Test,
        SilArgument Index,
        SilValue Bound,
        List<BuiltinInst> Accesses,
        List<(SilValue Array, SilValue? Offset, bool Below, long Scale, long Span)> Arrays,
        List<BuiltinInst> Offsets,
        List<SilValue> LiveOut);

    static Loop? Find(SilFunction function, HashSet<SilBlock> done, Func<HashSet<SilBlock>, bool> mayWrite, bool strict) {
        var dominators = SilVerifier.Dominators(function);
        var predecessors = function.Blocks.ToDictionary(static b => b, static _ => new List<SilBlock>());
        foreach (var block in function.Blocks) {
            foreach (var successor in block.Successors) {
                if (predecessors.TryGetValue(successor, out var list)) {
                    list.Add(block);
                }
            }
        }

        // Natural loops, innermost (smallest) first: a header, and every
        // block that reaches a back edge into it without passing it.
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

        foreach (var (header, body) in loops.OrderBy(static l => l.Value.Count)) {
            if (done.Add(header) && Counted(header, body, predecessors, dominators, mayWrite, strict) is { } loop) {
                return loop;
            }
        }

        return null;
    }

    /// <summary>
    ///     The loop, if it has the shape this pass versions and an access to
    ///     check once; null otherwise. A loop with another way out, an array
    ///     read from a field or an access at an offset — or any, when
    ///     <paramref name="strict" /> — is versioned only when that leaves it no
    ///     access that checks: else its copy saves a comparison a time round,
    ///     which a short loop pays for with the check before it.
    /// </summary>
    static Loop? Counted(
        SilBlock header,
        HashSet<SilBlock> body,
        Dictionary<SilBlock, List<SilBlock>> predecessors,
        Dictionary<SilBlock, HashSet<SilBlock>> dominators,
        Func<HashSet<SilBlock>, bool> mayWrite,
        bool strict
    ) {
        if (body.Sum(static b => b.Instructions.Count) > Limit) {
            return null;
        }

        // One way in, a plain branch from outside.
        if (predecessors[header].Where(p => !body.Contains(p)).ToList() is not [var preheader] || preheader.Terminator is not BranchInst) {
            return null;
        }

        // The header tests 'i < n'; what it leads into is reached from it
        // alone, and leads to all the rest. Other ways out (a search's
        // 'return' when it finds) only stop the loop sooner.
        if (header.Terminator is not CondBranchInst { Condition: BuiltinInst { Name: "cmp_lt_Int" } less } test || less.Block != header
            || less.Operands[0] is not SilArgument index || index.Block != header
            || !body.Contains(test.WhenTrue) || body.Contains(test.WhenFalse) || test.TrueArgumentCount != 0
            || predecessors[test.WhenTrue].Count != 1
            || body.Any(b => b != header && !dominators[b].Contains(test.WhenTrue))) {
            return null;
        }

        // Such a way out is taken from either copy into the same block, so nothing
        // the body owns or borrows may be live across it: every value that is not
        // trivial ends in the block that makes it, and none is handed out.
        var exits = body.Where(b => b != header).SelectMany(b => b.Successors.Where(s => !body.Contains(s))).ToList();
        if (exits.Count > 0) {
            var crossing = header.Function.Blocks
                .SelectMany(static b => b.Instructions)
                .SelectMany(static u => u.Operands.OfType<SilInstruction>().Where(o => o.Block != u.Block))
                .ToHashSet();
            if (exits.Any(static e => e.Arguments.Any(static a => !a.Type.IsTrivial))
                || body.Any(b => b.Arguments.Any(static a => !a.Type.IsTrivial)
                    || b.Instructions.Any(i => i.HasResult && !i.Type.IsTrivial && i.Type is not AddressType && crossing.Contains(i)))) {
                return null;
            }
        }

        // What leaves the loop as an argument of the exit is left alone when it is not trivial.
        if (test.WhenFalse.Arguments.Any(static a => !a.Type.IsTrivial)) {
            return null;
        }

        // The induction variable: one more every way round.
        var position = header.Arguments.IndexOf(index);
        foreach (var latch in predecessors[header].Where(body.Contains)) {
            if (latch.Terminator is not BranchInst back
                || back.Operands[position] is not BuiltinInst { Name: "add_Int" } step
                || !ReferenceEquals(step.Operands[0], index)
                || step.Operands[1] is not IntegerLiteralInst { WideValue: var one } || one != 1) {
                return null;
            }
        }

        // Whether the body may write a field, asked once, and only of a loop that reads one.
        bool? writes = null;
        bool Writes() => writes ??= mayWrite(body);

        // The bound: from outside the loop, or the count of an array the loop does not resize.
        var bound = less.Operands[1];
        if (Inside(bound, body)) {
            if (bound is not BuiltinInst { Name: "array_count" } count || ArrayOf(count.Operands[0], body, Writes) is null) {
                return null;
            }
        }

        // The accesses at the index, or at an offset from it the loop does not change ('a[from + j]', 'a[i - 1]').
        var accesses = new List<BuiltinInst>();
        var arrays = new List<(SilValue Array, SilValue? Offset, bool Below, long Scale, long Span)>();
        var offsets = new List<BuiltinInst>();
        var extended = exits.Count > 0;
        foreach (var block in body.Where(b => b != header)) {
            foreach (var instruction in block.Instructions) {
                if (instruction is not BuiltinInst { InBounds: false } access || access.Operands.Count < 2) {
                    continue;
                }

                SilValue? offset = null;
                var below = false;
                long scale = 1;
                long span = 0;
                // Scaled: 'a[i * m]' or 'a[i * m + k]', m a literal and 0 <= k < m (a pixel's channels).
                if (Scaled(access.Operands[1], index) is { } scaled) {
                    scale = scaled.Scale;
                    foreach (var part in scaled.Parts.Where(part => !offsets.Contains(part))) {
                        offsets.Add(part);
                    }
                } else if (access.Operands[1] is BuiltinInst { Name: "add_Int" or "wrapping_add_Int" } sum
                    && (ReferenceEquals(sum.Operands[0], index) || ReferenceEquals(sum.Operands[1], index))
                    && sum.Operands[ReferenceEquals(sum.Operands[0], index) ? 1 : 0] is var other && !Inside(other, body)) {
                    offset = other;
                } else if (access.Operands[1] is BuiltinInst { Name: "sub_Int" or "wrapping_sub_Int" } difference
                    && ReferenceEquals(difference.Operands[0], index) && !Inside(difference.Operands[1], body)) {
                    offset = difference.Operands[1];
                    below = true;
                } else if (access.Operands[1] is BuiltinInst { Name: "convert_U8_Int" or "convert_U16_Int" } narrow) {
                    // A U8 or U16 made an index, whatever it is ('colours[Int(indices[i])]'): below 2^8 or 2^16.
                    span = narrow.Name == "convert_U8_Int" ? 1L << 8 : 1L << 16;
                } else if (!ReferenceEquals(access.Operands[1], index)) {
                    continue;
                }

                var array = access.Name switch {
                    "array_get" or "array_get_borrowed" => ArrayOf(access.Operands[0], body, Writes),
                    "array_set_unique" => Unresized(access.Operands[0], body) ? access.Operands[0] : null,
                    _ => null,
                };

                if (array is null) {
                    continue;
                }

                accesses.Add(access);
                if (scale == 1 && offset is not null && !offsets.Contains((BuiltinInst)access.Operands[1])) {
                    offsets.Add((BuiltinInst)access.Operands[1]);
                }

                extended |= offset is not null || scale != 1 || span != 0 || array is RefElementAddrInst;
                if (!arrays.Any(a => Same(a.Array, array) && ReferenceEquals(a.Offset, offset) && a.Below == below && a.Scale == scale && a.Span == span)) {
                    arrays.Add((array, offset, below, scale, span));
                }
            }
        }

        // Found only once handed-round values are gone, a loop of the shape versioned before (none of the
        // above) or one that calls is left as it is: a short tail after a vector loop would pay more for the
        // check before than it saves, and a call costs more than a comparison.
        // Of such a loop, one whose overflow would be checked after it is versioned all the same, as its copy can
        // vectorise; and one that divides by what it does not change, as its copy checks the divisor once.
        if (accesses.Count == 0
            || strict && !extended && !Divides(body) && Plan(header, body, test.WhenTrue, index, accesses.Contains) is not { Sites.Count: > 0 }
            || (strict || extended) && body.SelectMany(static b => b.Instructions).Any(i => Checked(i) && !accesses.Contains((BuiltinInst)i))
            || strict && body.SelectMany(static b => b.Instructions).Any(static i => i is ApplyInst or TryApplyInst)) {
            return null;
        }

        // What the code after the loop uses of what the loop works out.
        var liveOut = new List<SilValue>();
        var outside = header.Function.Blocks.Where(b => !body.Contains(b)).SelectMany(static b => b.Instructions).ToList();
        foreach (var block in body) {
            foreach (var value in block.Arguments.Cast<SilValue>().Concat(block.Instructions.Where(static i => i.HasResult))) {
                if (outside.Any(user => user.Operands.Any(o => ReferenceEquals(o, value)))) {
                    if (!value.Type.IsTrivial) {
                        return null;
                    }

                    liveOut.Add(value);
                }
            }
        }

        // What the loop works out leaves it by the header alone.
        if (liveOut.Count > 0 && exits.Count > 0) {
            return null;
        }

        return new(header, body, preheader, test, index, bound, accesses, arrays, offsets, liveOut);
    }

    static bool Inside(SilValue value, HashSet<SilBlock> body) =>
        value switch {
            SilInstruction instruction => body.Contains(instruction.Block),
            SilArgument argument => body.Contains(argument.Block),
            _ => false,
        };

    /// <summary>
    ///     What an array value read in the loop is, as something whose count
    ///     can be read before it: the value itself when it is made outside the
    ///     loop; the address it is borrowed from when that is a local or an
    ///     inout parameter the loop does not resize, or a field of an object
    ///     from outside the loop when the loop writes no field and calls
    ///     nothing that may (BorrowFields.MayWrite). Null for anything else.
    /// </summary>
    static SilValue? ArrayOf(SilValue array, HashSet<SilBlock> body, Func<bool> writes) =>
        !Inside(array, body) ? array
        : array is LoadBorrowInst { Address: var address } && Unresized(address, body) ? address
        : array is LoadBorrowInst { Address: RefElementAddrInst field } && !Inside(field.Reference, body) && !writes() ? field
        : null;

    /// <summary>
    ///     An index <c>i * m</c> or <c>i * m + k</c>, checked or wrapping, of
    ///     the induction variable and literals with <c>m &gt; 1</c> and
    ///     <c>0 &lt;= k &lt; m</c>: <c>m</c>, and the multiplication and
    ///     addition, which cannot overflow in the copy. Every such index lies
    ///     in <c>[i * m, i * m + m)</c>, so all of them are in range exactly
    ///     when <c>start &gt;= 0</c> and <c>n &lt;= count / m</c>.
    /// </summary>
    static (long Scale, List<BuiltinInst> Parts)? Scaled(SilValue index, SilArgument induction) {
        static long? Literal(SilValue value) => value is IntegerLiteralInst { WideValue: var v } && v >= long.MinValue && v <= long.MaxValue ? (long)v : null;

        (long, BuiltinInst)? Product(SilValue value) {
            if (value is not BuiltinInst { Name: "mul_Int" or "wrapping_mul_Int" } product || product.Operands.Count != 2) {
                return null;
            }

            var which = ReferenceEquals(product.Operands[0], induction) ? 1 : ReferenceEquals(product.Operands[1], induction) ? 0 : -1;
            return which >= 0 && Literal(product.Operands[which]) is { } m && m > 1 && m <= 1 << 20 ? (m, product) : null;
        }

        if (Product(index) is { } alone) {
            return (alone.Item1, [alone.Item2]);
        }

        if (index is BuiltinInst { Name: "add_Int" or "wrapping_add_Int" } sum && sum.Operands.Count == 2) {
            for (var side = 0; side < 2; side++) {
                if (Product(sum.Operands[side]) is { } product && Literal(sum.Operands[1 - side]) is { } k && k >= 0 && k < product.Item1) {
                    return (product.Item1, [product.Item2, sum]);
                }
            }
        }

        return null;
    }

    /// <summary>Whether two arrays <see cref="ArrayOf" /> found are one: the same value, or the same field of the same object.</summary>
    static bool Same(SilValue a, SilValue b) =>
        ReferenceEquals(a, b)
        || a is RefElementAddrInst left && b is RefElementAddrInst right && left.Field == right.Field && ReferenceEquals(left.Reference, right.Reference);

    /// <summary>
    ///     A local slot or inout parameter that, inside the loop, is only
    ///     borrowed to be read and counted, and has elements written: nothing
    ///     there can change its count.
    /// </summary>
    static bool Unresized(SilValue address, HashSet<SilBlock> body) {
        if (Inside(address, body) || address is not (AllocStackInst or SilArgument { Type: AddressType })) {
            return false;
        }

        foreach (var block in body) {
            foreach (var user in block.Instructions) {
                if (!user.Operands.Any(o => ReferenceEquals(o, address))) {
                    continue;
                }

                switch (user) {
                    case BuiltinInst { Name: "array_set" or "array_set_unique" } write when ReferenceEquals(write.Operands[0], address)
                        && !write.Operands.Skip(1).Any(o => ReferenceEquals(o, address)):
                    case BuiltinInst marker when SharedStorage.IsMarker(marker.Name):
                        break;

                    case LoadBorrowInst borrowed:
                        foreach (var reader in body.SelectMany(static b => b.Instructions).Where(i => i.Operands.Any(o => ReferenceEquals(o, borrowed)))) {
                            if (reader is not (EndBorrowInst or BuiltinInst { Name: "array_get" or "array_get_borrowed" or "array_count" })
                                || !ReferenceEquals(reader.Operands[0], borrowed)) {
                                return false;
                            }
                        }

                        break;

                    default:
                        return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    ///     In the checked-once copy of a loop whose body after its header is
    ///     one block, or a choice of one or two arms that meet in the block
    ///     going round (<c>if x % m != 0 { total = total + x * 2 }</c>), the
    ///     additions, subtractions and multiplications of Ints and of the
    ///     other signed integers up to 64 bits (<see cref="Deferrable" />) check for
    ///     overflow after the loop rather than in it, so that their traps are
    ///     no way out of it either. Each wraps instead, and what the loop as
    ///     written would have done is worked out on the way out.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An operation on values of one iteration keeps whether it
    ///         overflowed: a running <c>or</c>, in its own width, of the bits
    ///         that say so (a sum's or a difference's sign, a product's high
    ///         half xor its low half's sign). Where there are several and
    ///         the loop cannot run again, as it writes an array it may read,
    ///         it keeps the first iteration it overflowed in instead, a
    ///         running minimum of the 64-bit iteration; a loop that writes
    ///         only an array made for it runs again as written when any
    ///         overflowed, and finds the first. Both
    ///         vectorise, but an I32's 64-bit lanes cost SSE2 enough that the
    ///         copy of an I32 product is not worth widening on x86-64; nor
    ///         are a Bool's, of which LLVM packs so many to a vector (128)
    ///         that a loop spills. A product of two variables that is a
    ///         running total's term keeps instead whether either operand was
    ///         outside 2^(n/2-1) either way, within which it fits: the loop
    ///         runs again as written whenever one was, as it would for the
    ///         term but where the other was 0.
    ///         On the way out the earliest traps, an earlier operation in the
    ///         body first where two overflowed in one iteration: the trap the
    ///         loop as written would have stopped at, with its message and
    ///         place. What the copy did after it (stores of wrapped values)
    ///         nothing can see, as the program stops; so the body may do
    ///         nothing else that is seen, or that traps: no call, no other
    ///         store, no unchecked index, and no division: no vector unit
    ///         divides integers, so a copy that divides would not vectorise,
    ///         and its checks after cost more than the traps they replace
    ///         (Linq's loop, 1.48G to 1.88G instructions). An arm starts from
    ///         nothing, and hands what it found to the block the arms meet in,
    ///         which combines it with the turn's value from before the choice.
    ///     </para>
    ///     <para>
    ///         A running total, <c>sum = sum + x</c>, overflows on a partial
    ///         sum, which a vectorised loop does not have. In a loop that reads
    ///         and writes nothing, the copy instead notes any term of 2^30 or
    ///         more, or below -2^30 (a running <c>or</c> of each term plus
    ///         2^30, in the total's own width: a bit at 2^31 or the sign says
    ///         one was); when there is none, the loop ran fewer than
    ///         2^31 times and the total started below 2^62, no partial sum can
    ///         have overflowed. Of a total of n bits the same holds with
    ///         2^(n/2-2), 2^(n/2-1) and 2^(n-2): 2^14, 2^15 and 2^30 of an I32.
    ///         A total added to in an arm is one too, the arms meeting with it
    ///         added to one way and as it was the other: a filter's total,
    ///         written out. Otherwise, or when anything overflowed, the
    ///         loop as written runs again from its start: it has done nothing
    ///         to undo, and finds the overflow, if there is one, as it always did.
    ///     </para>
    /// </remarks>
    /// <returns>What the preheader passes the header's new arguments; empty when nothing changed.</returns>
    static List<SilValue> DeferOverflow(
        SilFunction function,
        SilBlock header,
        HashSet<SilBlock> body,
        SilBlock first,
        SilArgument index,
        SilBlock original,
        IReadOnlyList<SilValue> entry,
        SilValue start,
        SilValue limit,
        Func<SilInstruction, SilValue> before
    ) {
        if (Plan(header, body, first, index, static b => b.InBounds) is not { Sites.Count: > 0 } plan) {
            return [];
        }

        var (arms, latch, back, sites, totals) = plan;

        var initial = new List<SilValue>();

        // What the copy keeps from one turn to the next, a running minimum or a running 'or': a new argument of
        // the header. An arm starts from nothing (the operation's identity) and hands what it found to where the
        // arms meet, which combines it with what the turn had before the choice: a reduction LLVM sees whole, not
        // one made in one arm and not the other ("could not be identified as reduction").
        var carried = new List<Kept>();
        Kept Carry(SilType type, long identity, string combine) {
            var kept = new Kept(header.AddArgument(type), []);
            if (latch != first) {
                kept.Identity = new IntegerLiteralInst(type, identity) { Block = first };
                first.Instructions.Insert(0, kept.Identity);
                kept.Joined = latch.AddArgument(type);
                kept.Combined = new BuiltinInst(combine, type, kept.Head, kept.Joined) { Block = latch, Location = back.Location };
                latch.Instructions.Insert(0, kept.Combined);
            }

            carried.Add(kept);
            initial.Add(before(new IntegerLiteralInst(type, identity)));
            return kept;
        }

        SilValue EntryOf(Kept kept, SilBlock block) =>
            block == first ? kept.Head : arms.Contains(block) ? kept.Identity! : (SilValue?)kept.Combined ?? kept.Head;

        SilValue ExitOf(Kept kept, SilBlock block) =>
            kept.Out.GetValueOrDefault(block) ?? EntryOf(kept, block);

        // Per operation of one iteration, the first iteration it overflowed in, carried round the loop; or, where
        // which overflowed first does not matter (one operation, or the loop run again), whether it did: a running
        // 'or' of its overflow bits in the operation's own width (overflowed_), as a 64-bit minimum of the
        // iteration costs an I32's lanes too much on x86-64's SSE2 for the copy to vectorise there.
        // A loop whose only writes are to an array made for it, which it does not read (CountAppends' scope: a map's
        // result), can run again from its start as written: it finds the first overflow as it always did. Its
        // copy then keeps a running 'or' of each operation, not a running minimum of 64-bit iterations, which
        // SSE2 has no comparison for (map-array, 4.8 times C on x86-64 so).
        var runsAgain = totals.Count > 0 || body.SelectMany(static b => b.Instructions).OfType<BuiltinInst>().All(static b => b.Name != "array_set_unique" || b.AliasScope > 0);
        var firsts = new List<(BuiltinInst Site, SilArgument First)>();
        var ofOneTurn = sites.Where(s => !totals.ContainsKey(s)).ToList();
        var byTurn = !runsAgain && ofOneTurn.Count > 1;
        // A product of two variables that is a running total's term (a dot product) keeps whether either operand is
        // 2^(n/2-1) or more, or below -2^(n/2-1): a running 'or' of each plus that bound, in its own width, as a
        // large term's is. Within it the product fits; outside it, the loop as written runs again, as it would for
        // its term in all but a product by 0. Its high half made in twice the width is, for an I32, 64-bit lanes
        // multiplied, which SSE2 takes apart into three multiplications and their signs' corrections (dot-i32,
        // 1.28 times C on x86-64 so).
        var bounded = new HashSet<BuiltinInst>(ofOneTurn.Where(s =>
            Deferrable(s.Name)!.Value.Op == "mul" && s.Operands.All(static o => o is not IntegerLiteralInst)
            && totals.Any(t => t.Key.Operands.Any(o => ReferenceEquals(o, s)))));
        foreach (var site in ofOneTurn) {
            var type = site.Operands[0].Type;
            var kept = byTurn ? Carry(SilType.Int, long.MaxValue, "min_Int") : Carry(type, 0, $"or_{type}");
            firsts.Add((site, kept.Head));
            var block = site.Block!;
            if (bounded.Contains(site)) {
                var bound = new IntegerLiteralInst(type, 1L << (Bits(type) / 2 - 1)) { Block = block, Location = site.Location };
                var left = new BuiltinInst($"{SilBuiltins.WrappingPrefix}add_{type}", type, site.Operands[0], bound) { Block = block, Location = site.Location };
                var right = new BuiltinInst($"{SilBuiltins.WrappingPrefix}add_{type}", type, site.Operands[1], bound) { Block = block, Location = site.Location };
                var either = new BuiltinInst($"or_{type}", type, left, right) { Block = block, Location = site.Location };
                var any = new BuiltinInst($"or_{type}", type, EntryOf(kept, block), either) { Block = block, Location = site.Location };
                block.Instructions.InsertRange(block.Instructions.IndexOf(site), [bound, left, right, either, any]);
                kept.Out[block] = any;
                continue;
            }

            var overflow = byTurn
                ? new BuiltinInst($"overflow_at_{site.Name}", SilType.Int, site.Operands[0], site.Operands[1], index, EntryOf(kept, block)) {
                    Block = block, Location = site.Location, InlinedSite = site.InlinedSite,
                }
                : new BuiltinInst($"overflowed_{site.Name}", type, site.Operands[0], site.Operands[1], EntryOf(kept, block)) {
                    Block = block, Location = site.Location, InlinedSite = site.InlinedSite,
                };
            block.Instructions.Insert(block.Instructions.IndexOf(site), overflow);
            kept.Out[block] = overflow;
        }

        // For the running totals, whether any term was large: of each type of total, a running 'or' in its own
        // width of each term plus its bound, 2^30 of an Int, 2^14 of an I32. A term within the bound either way
        // leaves no bit at or above twice the bound, nor the sign.
        // An addition and an 'or' of the total's own type, which every vector unit has: two comparisons either
        // way are of 64-bit lanes for an Int, which x86-64's baseline (SSE2) has not, and LLVM 18 to 20's cost
        // model then kept the loop scalar.
        var large = new List<(SilType Type, SilArgument Bits)>();
        foreach (var type in totals.Values.Select(static t => t.Type).Distinct()) {
            var kept = Carry(type, 0, $"or_{type}");
            large.Add((type, kept.Head));
            var bound = new IntegerLiteralInst(type, 1L << (Bits(type) / 2 - 2)) { Block = first };
            first.Instructions.Insert(0, bound);
            foreach (var (site, total) in totals.Where(t => t.Value.Type == type)) {
                var block = site.Block!;
                var term = ReferenceEquals(site.Operands[0], total) ? site.Operands[1] : site.Operands[0];
                var at = block.Instructions.IndexOf(site);
                var biased = new BuiltinInst($"{SilBuiltins.WrappingPrefix}add_{type}", type, term, bound) { Block = block, Location = site.Location };
                var anyNext = new BuiltinInst($"or_{type}", type, ExitOf(kept, block), biased) { Block = block, Location = site.Location };
                // After the addition, not before: the vectorised body then adds
                // each register in before testing it, and keeps fewer live at once
                // (arm64's Int sum spilled four registers the other way).
                block.Instructions.InsertRange(at + 1, [biased, anyNext]);
                kept.Out[block] = anyNext;
            }
        }

        foreach (var site in sites) {
            site.Rename(SilBuiltins.WrappingPrefix + site.Name);
        }

        // Where the arms meet, each way in hands on what its way found: the choice's own way, nothing.
        if (latch != first) {
            foreach (var kept in carried) {
                kept.Combined!.SetOperand(0, ExitOf(kept, first));
            }

            foreach (var from in arms.Prepend(first)) {
                var extra = carried.Select(k => from == first ? k.Identity! : ExitOf(k, from)).ToArray();
                from.Instructions[^1] = from.Terminator switch {
                    BranchInst branch => new BranchInst(latch, [..branch.Operands, ..extra]) { Block = from, Location = branch.Location },
                    CondBranchInst choice => new CondBranchInst(
                        choice.Condition,
                        choice.WhenTrue,
                        choice.WhenTrue == latch ? [..choice.TrueArguments, ..extra] : [..choice.TrueArguments],
                        choice.WhenFalse,
                        choice.WhenFalse == latch ? [..choice.FalseArguments, ..extra] : [..choice.FalseArguments]
                    ) { Block = from, Location = choice.Location },
                    var other => other!,
                };
            }
        }

        latch.Instructions[^1] = new BranchInst(header, [..back.Operands, ..carried.Select(k => ExitOf(k, latch))]) { Block = latch, Location = back.Location };

        // On the way out, before anything else, what the loop as written would have done.
        var test = (CondBranchInst)header.Terminator!;
        var check = function.AddBlock();
        T Add<T>(T instruction) where T : SilInstruction {
            instruction.Location ??= test.Location;
            return check.Append(instruction);
        }

        // Whether an operation overflowed, from its running 'or': an addition's or a subtraction's sign, a
        // multiplication's bits at all. The site wraps by now.
        SilValue Overflowed(BuiltinInst site, SilValue bits) {
            var type = site.Operands[0].Type;
            var zero = Add(new IntegerLiteralInst(type, 0));
            if (bounded.Contains(site)) {
                // An operand outside the bound either way: a bit at or above twice the bound.
                var outside = Add(new IntegerLiteralInst(type, -(1L << (Bits(type) / 2))));
                return Add(new BuiltinInst($"cmp_ne_{type}", SilType.Bool, Add(new BuiltinInst($"and_{type}", type, bits, outside)), zero) {
                    Location = site.Location,
                });
            }

            var product = site.Name == $"{SilBuiltins.WrappingPrefix}mul_{type}";
            return Add(new BuiltinInst(product ? $"cmp_ne_{type}" : $"cmp_lt_{type}", SilType.Bool, bits, zero) {
                Location = site.Location,
            });
        }

        if (large.Count == 0 && firsts.Count == 1) {
            // One operation: it traps if it ever overflowed.
            var (site, bits) = firsts[0];
            Add(new CondFailInst(Overflowed(site, bits), "integer overflow") { Location = site.Location, InlinedSite = site.InlinedSite });
            Add(new BranchInst(test.WhenFalse, [..test.FalseArguments]));
        } else if (byTurn) {
            var none = Add(new IntegerLiteralInst(SilType.Int, long.MaxValue));
            // Every overflow of one iteration: the earliest traps.
            SilValue earliest = firsts[0].First;
            foreach (var (_, first2) in firsts.Skip(1)) {
                earliest = Add(new BuiltinInst("min_Int", SilType.Int, earliest, first2));
            }

            var overflowed = Add(new BuiltinInst("cmp_ne_Int", SilType.Bool, earliest, none));
            foreach (var (site, at) in firsts) {
                var here = Add(new BuiltinInst("cmp_eq_Int", SilType.Bool, at, earliest) { Location = site.Location });
                var fails = Add(new BuiltinInst("and_Bool", SilType.Bool, overflowed, here) { Location = site.Location });
                Add(new CondFailInst(fails, "integer overflow") { Location = site.Location, InlinedSite = site.InlinedSite });
            }

            Add(new BranchInst(test.WhenFalse, [..test.FalseArguments]));
        } else {
            // Anything that might have overflowed: the loop as written, again.
            SilValue? again = null;
            SilValue Or(SilValue value) => again = again is null ? value : Add(new BuiltinInst("or_Bool", SilType.Bool, again, value));
            foreach (var (type, bits) in large) {
                var outside = Add(new IntegerLiteralInst(type, -(1L << (Bits(type) / 2 - 1))));
                var zero = Add(new IntegerLiteralInst(type, 0));
                Or(Add(new BuiltinInst($"cmp_ne_{type}", SilType.Bool, Add(new BuiltinInst($"and_{type}", type, bits, outside)), zero)));
            }

            foreach (var (site, bits) in firsts) {
                Or(Overflowed(site, bits));
            }

            // Fewer turns than 2^31 for an Int total, 2^15 for an I32, and a start within 2^62 or 2^30 either way.
            if (totals.Count > 0) {
                var trips = Add(new BuiltinInst("wrapping_sub_Int", SilType.Int, limit, start));
                var turns = 1L << (totals.Values.Min(static t => Bits(t.Type)) / 2 - 1);
                var many = Add(new BuiltinInst("cmp_ge_Int", SilType.Bool, trips, Add(new IntegerLiteralInst(SilType.Int, turns))));
                Or(many);
            }

            foreach (var total in totals.Values) {
                var from = entry[header.Arguments.IndexOf(total)];
                var reach = 1L << (Bits(total.Type) - 2);
                var high = Add(new IntegerLiteralInst(total.Type, reach));
                var low = Add(new IntegerLiteralInst(total.Type, -reach));
                var above = Add(new BuiltinInst($"cmp_ge_{total.Type}", SilType.Bool, from, high));
                var below = Add(new BuiltinInst($"cmp_le_{total.Type}", SilType.Bool, from, low));
                Or(Add(new BuiltinInst("or_Bool", SilType.Bool, above, below)));
            }

            Add(new CondBranchInst(again!, original, [..entry], test.WhenFalse, [..test.FalseArguments]));
        }

        header.Instructions[^1] = new CondBranchInst(test.Condition, test.WhenTrue, [..test.TrueArguments], check, []) { Block = header, Location = test.Location };
        return initial;
    }

    /// <summary>A value <see cref="DeferOverflow" /> carries round the copy: the header's argument, and where arms meet, what they found and its combination with it.</summary>
    sealed class Kept(SilArgument head, Dictionary<SilBlock, SilValue> @out) {
        public SilArgument Head { get; } = head;
        public Dictionary<SilBlock, SilValue> Out { get; } = @out;
        public IntegerLiteralInst? Identity { get; set; }
        public SilArgument? Joined { get; set; }
        public BuiltinInst? Combined { get; set; }
    }

    /// <summary>
    ///     What <see cref="DeferOverflow" /> would do to a loop: the arms of its
    ///     body, the block going round and its branch back, the operations whose
    ///     overflow it would check after the loop, and of those the running
    ///     totals, each with the header's argument it adds to. Null when the
    ///     body is not of that shape or does what the copy may not.
    /// </summary>
    /// <param name="unchecked">Whether an access cannot trap: in the copy, one marked so; asked of the loop before it is copied, one that will be.</param>
    static (List<SilBlock> Arms, SilBlock Latch, BranchInst Back, List<BuiltinInst> Sites, Dictionary<BuiltinInst, SilArgument> Totals)? Plan(
        SilBlock header,
        HashSet<SilBlock> body,
        SilBlock first,
        SilArgument index,
        Func<BuiltinInst, bool> @unchecked
    ) {
        // One block going round, or a choice of one or two arms, of no arguments, meeting in the block that does.
        static SilBlock? Through(SilBlock arm) => arm.Terminator is BranchInst { Target: var to } && arm.Arguments.Count == 0 ? to : null;
        List<SilBlock> arms = [];
        SilBlock latch;
        switch (first.Terminator) {
            case BranchInst { Target: var target } when target == header:
                latch = first;
                break;
            case CondBranchInst { WhenTrue: var a, WhenFalse: var b } choice when a != b && a != header && b != header && choice.TrueArgumentCount == 0:
                if (Through(a) == b) {
                    (arms, latch) = ([a], b);
                } else if (Through(b) == a && !choice.FalseArguments.Any()) {
                    (arms, latch) = ([b], a);
                } else if (Through(a) is { } meet && meet == Through(b) && !choice.FalseArguments.Any() && meet != header) {
                    (arms, latch) = ([a, b], meet);
                } else {
                    return null;
                }

                break;
            default:
                return null;
        }

        if (latch.Terminator is not BranchInst { Target: var back } latchBranch || back != header
            || body.Count != 2 + arms.Count + (latch == first ? 0 : 1) || arms.Any(a => !body.Contains(a)) || !body.Contains(latch)) {
            return null;
        }

        var blocks = new List<SilBlock> { first };
        blocks.AddRange(arms);
        if (latch != first) {
            blocks.Add(latch);
        }

        var sites = new List<BuiltinInst>();
        var writes = false;
        foreach (var instruction in header.Instructions.Concat(blocks.SelectMany(static b => b.Instructions))) {
            switch (instruction) {
                // The induction step: one more than an index below the bound, which cannot overflow.
                case BuiltinInst { Name: "add_Int" } step when ReferenceEquals(step.Operands[0], index) && step.Operands[1] is IntegerLiteralInst:
                    break;
                case BuiltinInst site when instruction.Block != header && Deferrable(site.Name) is not null:
                    sites.Add(site);
                    break;
                // An exclusivity check is left out too: it can trap, and must not after an overflow.
                case BuiltinInst { Name: "array_set_unique" } write when @unchecked(write) && ArrayType.ElementOf(((AddressType)write.Operands[0].Type).Pointee)!.IsTrivial:
                    writes = true;
                    break;
                case BuiltinInst { Name: "array_get" or "array_get_borrowed" } read when @unchecked(read) && read.Type.IsTrivial:
                case BuiltinInst { Name: "array_count" }:
                case BuiltinInst builtin when Simplify.Pure(builtin.Name):
                case IntegerLiteralInst or FloatLiteralInst or StructExtractInst or TupleExtractInst or LoadBorrowInst or EndBorrowInst:
                case LoadInst { Kind: LoadKind.Trivial }:
                case BranchInst or CondBranchInst:
                    break;
                default:
                    return null;
            }
        }

        // Each way into the block the arms meet in, and what it hands that block's argument.
        List<(SilBlock From, SilValue Value)> Incoming(SilArgument joined) {
            var at = latch.Arguments.IndexOf(joined);
            var edges = new List<(SilBlock, SilValue)>();
            foreach (var from in arms.Prepend(first)) {
                switch (from.Terminator) {
                    case BranchInst branch when branch.Target == latch:
                        edges.Add((from, branch.Operands[at]));
                        break;
                    case CondBranchInst choice:
                        if (choice.WhenTrue == latch) {
                            edges.Add((from, choice.TrueArguments.ElementAt(at)));
                        }

                        if (choice.WhenFalse == latch) {
                            edges.Add((from, choice.FalseArguments.ElementAt(at)));
                        }

                        break;
                }
            }

            return edges;
        }

        // Running totals: an addition or subtraction of a header argument
        // that only it uses in the loop, handed round as that argument's next
        // value — or, made in an arm, handed to where the arms meet, the
        // total as it was the other way; the header may hand it on out of the loop.
        var totals = new Dictionary<BuiltinInst, SilArgument>();
        if (!writes && header.Arguments.All(static a => a.Type.IsTrivial)) {
            var instructions = header.Instructions.SkipLast(1).Concat(blocks.SelectMany(static b => b.Instructions)).ToList();
            int Uses(SilValue value) => instructions.Sum(i => i.Operands.Count(o => ReferenceEquals(o, value)));
            foreach (var site in sites.Where(static s => Deferrable(s.Name)!.Value.Op is "add" or "sub")) {
                foreach (var side in Deferrable(site.Name)!.Value.Op == "add" ? [0, 1] : new[] { 0 }) {
                    if (site.Operands[side] is not SilArgument total || total.Block != header || ReferenceEquals(total, index)) {
                        continue;
                    }

                    var next = latchBranch.Operands[header.Arguments.IndexOf(total)];
                    var handed = false;
                    if (ReferenceEquals(next, site)) {
                        handed = (site.Block == first || site.Block == latch) && Uses(total) == 1;
                    } else if (next is SilArgument joined && joined.Block == latch && latch != first && arms.Contains(site.Block!) && Uses(joined) == 1) {
                        var edges = Incoming(joined);
                        handed = edges.All(e => e.From == site.Block ? ReferenceEquals(e.Value, site) : ReferenceEquals(e.Value, total))
                            && Uses(total) == 1 + edges.Count(e => e.From != site.Block);
                    }

                    if (handed) {
                        totals[site] = total;
                        break;
                    }
                }
            }
        }

        return (arms, latch, latchBranch, sites, totals);
    }

    /// <summary>Whether a loop divides by what it does not change: a divisor its copy checks once, before it.</summary>
    static bool Divides(HashSet<SilBlock> body) =>
        body.SelectMany(static b => b.Instructions).Any(i => i is BuiltinInst division && Division(division.Name) is not null && !Inside(division.Operands[1], body));

    /// <summary>A division or remainder of an integer, and whether it is signed: what traps on a divisor of 0, or of -1 for a signed one.</summary>
    internal static bool? Division(string name) {
        if (name.Length < 5 || name[3] != '_' || name[..3] is not ("div" or "rem")) {
            return null;
        }

        var type = SilType.Integers.FirstOrDefault(t => t.ToString() == name[4..]);
        return type is not null && SilType.IntegerInfo(type) is (<= 64, var signed) ? signed : null;
    }

    /// <summary>
    ///     The checked additions, subtractions and multiplications whose
    ///     overflow can be checked after the loop: of a signed integer of up
    ///     to 64 bits, Int's or I32's.
    /// </summary>
    internal static (string Op, SilType Type)? Deferrable(string name) {
        if (name.Length < 5 || name[3] != '_' || name[..3] is not ("add" or "sub" or "mul")) {
            return null;
        }

        var type = SilType.Integers.FirstOrDefault(t => t.ToString() == name[4..]);
        return type is not null && SilType.IntegerInfo(type) is (<= 64, true) ? (name[..3], type) : null;
    }

    static int Bits(SilType type) => SilType.IntegerInfo(type)!.Value.Bits;

    /// <returns>The copy's header.</returns>
    static SilBlock Version(SilFunction function, Loop loop) {
        var (header, body, preheader, test, index, bound, accesses, arrays, offsets, liveOut) = loop;

        // The copy, block by block, in the order of the function.
        var blocks = new Dictionary<SilBlock, SilBlock>();
        var values = new Dictionary<SilValue, SilValue>();
        var originals = function.Blocks.Where(body.Contains).ToList();
        foreach (var original in originals) {
            var copy = function.AddBlock();
            blocks[original] = copy;
            foreach (var argument in original.Arguments) {
                values[argument] = copy.AddArgument(argument.Type, argument.IsGuaranteed);
            }
        }

        var copied = new List<SilInstruction>();
        var divisions = new List<BuiltinInst>();
        foreach (var original in originals) {
            foreach (var instruction in original.Instructions) {
                var copy = instruction.Clone(static v => v, b => blocks.GetValueOrDefault(b) ?? b);
                copy.InlinedSite = instruction.InlinedSite;
                if (copy is BuiltinInst builtin && instruction is BuiltinInst access && accesses.Contains(access)) {
                    builtin.InBounds = true;
                }

                // A division by what the loop does not change, its divisor checked before the loop.
                if (copy is BuiltinInst divided && Division(divided.Name) is not null && !Inside(instruction.Operands[1], body)) {
                    divided.InBounds = true;
                    if (!divisions.Any(d => ReferenceEquals(d.Operands[1], instruction.Operands[1]) && d.Name[4..] == divided.Name[4..])) {
                        divisions.Add((BuiltinInst)instruction);
                    }
                }

                // An index at an offset is in range there, so cannot have overflowed.
                if (copy is BuiltinInst added && instruction is BuiltinInst offset && offsets.Contains(offset)) {
                    added.Rename(offset.Name switch {
                        "add_Int" or "wrapping_add_Int" => "wrapping_add_Int",
                        "mul_Int" or "wrapping_mul_Int" => "wrapping_mul_Int",
                        _ => "wrapping_sub_Int",
                    });
                }

                values[instruction] = copy;
                blocks[original].Append(copy);
                copied.Add(copy);
            }
        }

        foreach (var instruction in copied) {
            for (var i = 0; i < instruction.Operands.Count; i++) {
                if (values.TryGetValue(instruction.Operands[i], out var replacement)) {
                    instruction.SetOperand(i, replacement);
                }
            }
        }

        // Both ways out meet in a block that takes, besides the exit's own
        // arguments, what the code after uses of the loop's work.
        if (liveOut.Count > 0) {
            var exit = test.WhenFalse;
            var join = function.AddBlock();
            var passed = exit.Arguments.Select(a => (SilValue)join.AddArgument(a.Type, a.IsGuaranteed)).ToList();
            var results = liveOut.Select(v => (SilValue)join.AddArgument(v.Type)).ToList();
            join.Append(new BranchInst(exit, [..passed]) { Location = test.Location });

            var users = function.Blocks.Where(b => !body.Contains(b) && !blocks.ContainsValue(b) && b != join).SelectMany(static b => b.Instructions).ToList();
            foreach (var user in users) {
                for (var i = 0; i < user.Operands.Count; i++) {
                    if (liveOut.IndexOf(user.Operands[i]) is >= 0 and var which) {
                        user.SetOperand(i, results[which]);
                    }
                }
            }

            foreach (var (from, map) in new[] { (header, (Func<SilValue, SilValue>)(static v => v)), (blocks[header], v => values.GetValueOrDefault(v) ?? v) }) {
                var branch = (CondBranchInst)from.Terminator!;
                var rebuilt = new CondBranchInst(
                    branch.Condition,
                    branch.WhenTrue,
                    [..branch.TrueArguments],
                    join,
                    [..branch.FalseArguments, ..liveOut.Select(map)]
                ) { Block = from, Location = branch.Location };
                from.Instructions[^1] = rebuilt;
            }
        }

        // Before the loop: the one check that picks the copy.
        var entry = (BranchInst)preheader.Terminator!;
        var start = entry.Operands[header.Arguments.IndexOf(index)];
        var at = entry.Location;
        var checks = new List<SilInstruction>();
        var zero = Add(new IntegerLiteralInst(SilType.Int, 0));
        SilValue ok = Add(new BuiltinInst("cmp_ge_Int", SilType.Bool, start, zero));
        var counts = new List<(SilValue Array, SilValue Count)>();
        var limit = bound;
        if (Inside(bound, body)) {
            var counted = ArrayOf(((BuiltinInst)bound).Operands[0], body, static () => false)!;
            limit = CountOf(counted);
            counts.Add((counted, limit));
        }

        foreach (var (array, offset, below, scale, span) in arrays) {
            if (counts.FirstOrDefault(c => Same(c.Array, array)).Count is not { } count) {
                count = CountOf(array);
                counts.Add((array, count));
            }

            // A U8 or U16 at any index: 'span <= count', the span being 2^8 or 2^16.
            if (span != 0) {
                var least = Add(new IntegerLiteralInst(SilType.Int, span));
                ok = Add(new BuiltinInst("and_Bool", SilType.Bool, ok, Add(new BuiltinInst("cmp_le_Int", SilType.Bool, least, count))));
                continue;
            }

            // At an offset above: 'offset >= 0' and 'n <= count - offset', which with 'start >= 0' puts every
            // index in range, and leaves no room for 'i + offset' to overflow. Below: 'offset >= 0',
            // 'start >= offset' and 'n <= count', and 'i - offset' lies between 0 and 'i'.
            if (offset is not null) {
                ok = Add(new BuiltinInst("and_Bool", SilType.Bool, ok, Add(new BuiltinInst("cmp_ge_Int", SilType.Bool, offset, zero))));
                if (below) {
                    ok = Add(new BuiltinInst("and_Bool", SilType.Bool, ok, Add(new BuiltinInst("cmp_ge_Int", SilType.Bool, start, offset))));
                } else {
                    count = Add(new BuiltinInst("wrapping_sub_Int", SilType.Int, count, offset));
                }
            }

            // Scaled by m: 'n <= count / m', as every index is below 'n * m'.
            if (scale > 1) {
                count = Add(new BuiltinInst("div_Int", SilType.Int, count, Add(new IntegerLiteralInst(SilType.Int, scale))));
            }

            var fits = Add(new BuiltinInst("cmp_le_Int", SilType.Bool, limit, count));
            ok = Add(new BuiltinInst("and_Bool", SilType.Bool, ok, fits));
        }

        // A division by what the loop does not change is checked once too: in the copy it cannot trap.
        foreach (var division in divisions) {
            var divisor = division.Operands[1];
            var type = divisor.Type;
            ok = Add(new BuiltinInst("and_Bool", SilType.Bool, ok, Add(new BuiltinInst($"cmp_ne_{type}", SilType.Bool, divisor, Add(new IntegerLiteralInst(type, 0))))));
            if (Division(division.Name) == true) {
                ok = Add(new BuiltinInst("and_Bool", SilType.Bool, ok, Add(new BuiltinInst($"cmp_ne_{type}", SilType.Bool, divisor, Add(new IntegerLiteralInst(type, -1))))));
            }
        }

        var deferred = DeferOverflow(function, blocks[header], [..body.Select(b => blocks[b])], blocks[test.WhenTrue], (SilArgument)values[index], header, entry.Operands, start, limit, i => Add(i));

        // A loop of a few turns runs as written: the copy whose overflow is
        // checked after it pays for that check on the way out however few
        // turns it makes, and a short one has nothing to vectorise (narrowSum's
        // tail, of fewer than 16 I32s and often none, 200,000 times a run).
        if (deferred.Count > 0) {
            var trips = Add(new BuiltinInst("wrapping_sub_Int", SilType.Int, limit, start));
            var many = Add(new BuiltinInst("cmp_ge_Int", SilType.Bool, trips, Add(new IntegerLiteralInst(SilType.Int, ShortLoop))));
            ok = Add(new BuiltinInst("and_Bool", SilType.Bool, ok, many));
        }

        preheader.Instructions.InsertRange(preheader.Instructions.Count - 1, checks);
        preheader.Instructions[^1] = new CondBranchInst(
            ok,
            blocks[header],
            [..entry.Operands, ..deferred],
            header,
            [..entry.Operands]
        ) { Block = preheader, Location = at };
        return blocks[header];

        SilValue CountOf(SilValue array) {
            // A field read in the loop is read again before it, of the same object.
            if (array is RefElementAddrInst field && Inside(field, body)) {
                array = Add(new RefElementAddrInst(field.Reference, field.Field));
            }

            if (array.Type is not AddressType) {
                return Add(new BuiltinInst("array_count", SilType.Int, array));
            }

            var borrowed = Add(new LoadBorrowInst(array));
            var count = Add(new BuiltinInst("array_count", SilType.Int, borrowed));
            Add(new EndBorrowInst(borrowed));
            return count;
        }

        T Add<T>(T instruction) where T : SilInstruction {
            instruction.Block = preheader;
            instruction.Location = at;
            checks.Add(instruction);
            return instruction;
        }
    }
}
