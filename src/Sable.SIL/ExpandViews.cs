namespace Sable.SIL;

/// <summary>
///     A call of a function that only views what it is lent — a getter such
///     as <c>String.utf8</c>, <c>Utf8View { text: self }</c>: a copy of a
///     parameter, or of a field of one, put in a struct or a tuple with
///     trivial values beside it — is the view made where it is called, with
///     no inliner to do it (-O1, -Oz). Its result is then the caller's copy
///     of what the caller holds, which the ARC passes after borrow where
///     that stays put: <c>let bytes = text.utf8</c> retains nothing (#477).
/// </summary>
/// <remarks>
///     The callee is one block of such instructions ending in a return, every
///     parameter lent: what it makes from them is all it does, so making it
///     at the call changes nothing a program sees but the call.
/// </remarks>
public sealed class ExpandViews : ISilPass {
    public string Name => "expand-views";

    public void Run(SilFunction function) {
        var module = function.Module;
        if (module is null) {
            return;
        }

        foreach (var block in function.Blocks) {
            for (var i = 0; i < block.Instructions.Count; i++) {
                if (block.Instructions[i] is not ApplyInst { Callee: FunctionRefInst reference } call
                    || module.Find(reference.Function) is not { } callee || callee == function || !Views(callee)) {
                    continue;
                }

                var map = new Dictionary<SilValue, SilValue>(ReferenceEqualityComparer.Instance);
                var arguments = call.Arguments.ToList();
                for (var k = 0; k < arguments.Count; k++) {
                    map[callee.Entry.Arguments[k]] = arguments[k];
                }

                var body = callee.Entry.Instructions;
                foreach (var instruction in body.Take(body.Count - 1)) {
                    var copy = instruction.Clone(v => map.GetValueOrDefault(v, v), static b => b);
                    copy.Block = block;
                    copy.Location = call.Location;
                    block.Instructions.Insert(i++, copy);
                    map[instruction] = copy;
                }

                var result = ((ReturnInst)body[^1]).Operands[0];
                Uses.Replace(function, call, map.GetValueOrDefault(result, result));
                block.Instructions.RemoveAt(i);
                i--;
                if (!function.Blocks.Any(b => b.Instructions.Any(x => x.Operands.Any(o => ReferenceEquals(o, reference))))) {
                    reference.Block.Instructions.Remove(reference);
                }
            }
        }
    }

    /// <summary>True for a function of one block that makes a view of what it is lent, and returns it.</summary>
    static bool Views(SilFunction callee) {
        if (callee.Inline == SilInline.Never || callee.Type.IsAsync || callee.Vectorised || callee.IsUnspecialised || callee.Blocks.Count != 1
            || callee.Entry.Instructions is not [.., ReturnInst { Operands: [StructInst or TupleInst or CopyValueInst] }]) {
            return false;
        }

        for (var k = 0; k < callee.Entry.Arguments.Count; k++) {
            if (callee.Type.IsOwned(k) || callee.Entry.Arguments[k].Type is AddressType) {
                return false;
            }
        }

        var body = callee.Entry.Instructions;
        var copies = 0;
        foreach (var instruction in body.Take(body.Count - 1)) {
            switch (instruction) {
                case CopyValueInst { Value: var copied } when Lent(copied, callee):
                    copies++;
                    break;
                case StructExtractInst { Value: var whole } when Lent(whole, callee):
                case TupleExtractInst { Value: var part } when Lent(part, callee):
                case StructInst or TupleInst or IntegerLiteralInst:
                    break;
                default:
                    return false;
            }
        }

        // One copy: a view of one thing, as BorrowLets takes it apart.
        return copies == 1;
    }

    /// <summary>A parameter, or a field of one.</summary>
    static bool Lent(SilValue value, SilFunction callee) =>
        value switch {
            SilArgument argument => argument.Block == callee.Entry,
            StructExtractInst extract => Lent(extract.Value, callee),
            TupleExtractInst extract => Lent(extract.Value, callee),
            _ => false,
        };
}
