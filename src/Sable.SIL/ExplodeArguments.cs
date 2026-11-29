namespace Sable.SIL;

/// <summary>
///     Passes a struct parameter that a function only reads fields of as
///     those fields (Swift's argument explosion): a call then gives the
///     callee the fields it reads, not the whole struct.
/// </summary>
/// <remarks>
///     <para>
///         A struct is passed as its fields, each a register or a slot on the
///         stack, and a callee keeps what it is given: a <c>Font</c> of forty
///         words, passed to a method that reads four of them, is forty words
///         stored by each caller and loaded and spilled by the callee, for
///         every glyph looked up (#250's text-shape). Where the parameter's
///         every use is a <c>struct_extract</c>, the function takes the
///         fields extracted instead, in the order of the struct's fields, and
///         each call extracts them from what it passed: free, where the
///         caller holds the struct as values, and fewer loads where it reads
///         it from memory.
///     </para>
///     <para>
///         A parameter is guaranteed, the caller keeping it alive for the
///         call, and so are the fields it passes in its place: nothing of
///         what is owned changes. Only a function every reference to which is
///         the callee of a call is changed — not one a closure, a vtable, a
///         witness table, an export or the runtime may call — in a program
///         compiled whole; and not one that is async, unspecialised,
///         vectorised, or whose result may refer into a parameter. A callee
///         is changed before its callers: a struct a caller only passes on
///         to fields of is then only read fields of too, and goes in turn.
///     </para>
/// </remarks>
public sealed class ExplodeArguments : ISilPass {
    /// <summary>The most rounds made: each one may change the callers of what the last changed.</summary>
    const int Rounds = 8;

    public string Name => "explode-arguments";

    public void Run(SilFunction function) {
        if (function.Module is { } module) {
            Run(module);
        }
    }

    public void Run(SilModule module) {
        if (module.Unit is not null || module.IsLibrary || module.EntryPoint is null) {
            return;
        }

        var named = NamedElsewhere(module);
        for (var round = 0; round < Rounds; round++) {
            var references = References(module);
            var changed = false;
            foreach (var function in module.Functions) {
                if (Candidate(function, named, references)) {
                    changed |= Explode(function, references[function.Name]);
                }
            }

            if (!changed) {
                break;
            }
        }
    }

    /// <summary>The functions named other than by a <c>function_ref</c>: what the runtime, C, a table or a class calls.</summary>
    static HashSet<string> NamedElsewhere(SilModule module) {
        var named = new HashSet<string>(StringComparer.Ordinal) { "$globals.init", "$globals.deinit" };
        if (module.EntryPoint is { } entry) {
            named.Add(entry);
        }

        named.UnionWith(module.Exports.Keys);
        named.UnionWith(module.SuperclassAccessors.Values);
        named.UnionWith(module.GenericDeinits.Values);
        foreach (var registry in new[] { module.Describers, module.DebugDescribers, module.ErrorErasers, module.Boxers, module.Callables, module.Casters }) {
            named.UnionWith(registry.Values.Select(static v => v.Function));
        }

        foreach (var table in module.WitnessTables) {
            named.UnionWith(table.Entries.Select(static e => e.Function).OfType<string>());
            named.UnionWith(table.Accessors);
        }

        foreach (var type in module.Types) {
            switch (type) {
                case StructType { Deinit: { } deinit }:
                    named.Add(deinit);
                    break;
                case ClassType @class:
                    if (@class.Deinit is { } classDeinit) {
                        named.Add(classDeinit);
                    }

                    named.UnionWith(@class.VTable.Select(static m => m.Function).OfType<string>());
                    break;
            }
        }

        foreach (var function in module.Functions) {
            if (function.TrampolineTarget is { } target) {
                named.Add(target);
            }
        }

        return named;
    }

    /// <summary>
    ///     Each function's references, by its name, and the calls they are
    ///     the callee of; a null among the calls for a use that is not one.
    /// </summary>
    static Dictionary<string, (List<FunctionRefInst> References, List<SilInstruction?> Calls)> References(SilModule module) {
        var references = new Dictionary<string, (List<FunctionRefInst>, List<SilInstruction?>)>(StringComparer.Ordinal);
        foreach (var function in module.Functions) {
            var uses = new Uses(function);
            foreach (var reference in function.Blocks.SelectMany(static b => b.Instructions).OfType<FunctionRefInst>()) {
                if (!references.TryGetValue(reference.Function, out var found)) {
                    references[reference.Function] = found = ([], []);
                }

                found.Item1.Add(reference);
                foreach (var user in uses.Of(reference)) {
                    var direct = user is ApplyInst { Lent.IsEmpty: true } or TryApplyInst { Lent.IsEmpty: true }
                                 && ReferenceEquals(user.Operands[0], reference) && !user.Operands.Skip(1).Contains(reference);
                    found.Item2.Add(direct ? user : null);
                }
            }
        }

        return references;
    }

    static bool Candidate(SilFunction function, HashSet<string> named, Dictionary<string, (List<FunctionRefInst> References, List<SilInstruction?> Calls)> references) =>
        function.Blocks.Count > 0 && !function.IsUnspecialised && !function.Vectorised && !function.Type.IsAsync
        && function.ResultRoots is not { Count: > 0 } && !named.Contains(function.Name)
        && references.TryGetValue(function.Name, out var found) && found.Calls.Count > 0 && found.Calls.TrueForAll(static c => c is not null)
        && function.Entry.Arguments.Count == function.Type.Parameters.Length;

    /// <summary>A struct whose values are SSA values made of its fields: not one held in memory, opaque, or with a deinit.</summary>
    static bool Explodable(SilType type) =>
        type is StructType { IsInline: false, IsNoncopyable: false, Deinit: null, Fields.Count: > 0 } && !SilType.IsInMemory(type) && !SilType.IsIndirect(type);

    /// <summary>About how many registers a value of the type takes.</summary>
    static int Words(SilType type, int depth = 0) =>
        depth > 8 ? 1
        : type switch {
            StructType { IsInline: false } structure => Math.Max(1, structure.Fields.Sum(f => Words(f.Type, depth + 1))),
            TupleType tuple => Math.Max(1, tuple.Elements.Sum(e => Words(e, depth + 1))),
            EnumType enumeration => 1 + enumeration.Cases.Select(c => c.Payload is null ? 0 : Words(c.Payload, depth + 1)).DefaultIfEmpty(0).Max(),
            _ => 1,
        };

    /// <summary>Each struct parameter only read fields of, those fields passed in its place; whether any was.</summary>
    static bool Explode(SilFunction function, (List<FunctionRefInst> References, List<SilInstruction?> Calls) references) {
        var entry = function.Entry;
        var uses = new Uses(function);
        var type = function.Type;
        // For each parameter, the fields passed in its place, or null where it is passed as it is.
        var plan = new List<int[]?>();
        var any = false;
        for (var i = 0; i < entry.Arguments.Count; i++) {
            var parameter = entry.Arguments[i];
            int[]? fields = null;
            if (!type.IsOwned(i) && Explodable(parameter.Type) && uses.Of(parameter) is var users && users.All(u => u is StructExtractInst)) {
                var structure = (StructType)parameter.Type;
                var read = users.Cast<StructExtractInst>().Select(static e => e.Field).Distinct().Order().ToArray();
                if (read.Sum(f => Words(structure.Fields[f].Type)) < Words(structure)) {
                    fields = read;
                    any = true;
                }
            }

            plan.Add(fields);
        }

        if (!any) {
            return false;
        }

        // The callee: its parameters, the extracts' uses moved to them.
        var parameters = new List<SilType>();
        var owned = new List<bool>();
        var names = function.ParameterNames.Count == entry.Arguments.Count ? new List<string>() : null;
        var arguments = new List<SilArgument>();
        var replaced = new Dictionary<SilValue, SilValue>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < entry.Arguments.Count; i++) {
            var parameter = entry.Arguments[i];
            if (plan[i] is not { } fields) {
                parameters.Add(parameter.Type);
                owned.Add(type.IsOwned(i));
                names?.Add(function.ParameterNames[i]);
                arguments.Add(parameter);
                continue;
            }

            var structure = (StructType)parameter.Type;
            var made = fields.ToDictionary(static f => f, f => new SilArgument(entry, structure.Fields[f].Type));
            foreach (var field in fields) {
                parameters.Add(structure.Fields[field].Type);
                owned.Add(false);
                names?.Add($"{function.ParameterNames[i]}.{structure.Fields[field].Name}");
                arguments.Add(made[field]);
            }

            foreach (var extract in uses.Of(parameter).Cast<StructExtractInst>()) {
                replaced[extract] = made[extract.Field];
            }
        }

        foreach (var block in function.Blocks) {
            block.Instructions.RemoveAll(i => replaced.ContainsKey(i));
            foreach (var instruction in block.Instructions) {
                for (var k = 0; k < instruction.Operands.Count; k++) {
                    if (replaced.TryGetValue(instruction.Operands[k], out var to)) {
                        instruction.SetOperand(k, to);
                    }
                }
            }
        }

        entry.Arguments.Clear();
        entry.Arguments.AddRange(arguments);
        if (names is not null) {
            function.ParameterNames.Clear();
            function.ParameterNames.AddRange(names);
        }

        var exploded = new FunctionType([..parameters], type.Result, type.Thrown, [..owned], type.IsAsync);
        function.Type = exploded;

        // Each call: the fields extracted from what it passed, just before it.
        foreach (var reference in references.References) {
            reference.Retype(exploded);
        }

        foreach (var call in references.Calls) {
            var block = call!.Block;
            var given = new List<SilValue> { call.Operands[0] };
            for (var i = 0; i < plan.Count; i++) {
                var argument = call.Operands[i + 1];
                if (plan[i] is not { } fields) {
                    given.Add(argument);
                    continue;
                }

                var at = block.Instructions.IndexOf(call);
                foreach (var field in fields) {
                    var extract = new StructExtractInst(argument, field) { Block = block, Location = call.Location };
                    block.Instructions.Insert(at++, extract);
                    given.Add(extract);
                }
            }

            call.ReplaceOperands([..given]);
        }

        return true;
    }
}
