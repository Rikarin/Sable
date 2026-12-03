namespace Sable.SIL;

/// <summary>
///     Which fields of objects each function may write: <see cref="BorrowFields.Summarise" />'s
///     answer, field by field. A function that may write no object's field
///     writes none; one that may writes the fields it stores to, takes from
///     or hands a builtin the address of, with those of what it calls — or
///     anything, where what it writes cannot be named: storage reached other
///     than through an object's field, a release that could run a deinit, a
///     call of what is not known.
/// </summary>
/// <remarks>
///     A field is named by the class that declares it, so that a subclass's
///     write of an inherited field is the base's. Writing an element of an
///     array is writing the field the array is in, and so is writing a field
///     of a struct held there. What is borrowed from one field stays put
///     across a call that writes others (#526): <c>let style = tree.styles[i]</c>
///     held while <c>measure(tree, i)</c> writes <c>tree.sizes</c>.
/// </remarks>
sealed class ObjectWrites {
    /// <summary>A field of a class: the class that declares it, and its index there.</summary>
    internal readonly record struct Field(string Class, int Index);

    readonly SilModule _module;
    readonly Dictionary<string, bool> _writes;

    // Per function: the fields it may write, or null for anything.
    readonly Dictionary<string, HashSet<Field>?> _fields = new(StringComparer.Ordinal);

    ObjectWrites(SilModule module, Dictionary<string, bool> writes) {
        _module = module;
        _writes = writes;
    }

    /// <summary>The fields every function of a module may write, to a fixed point over the calls.</summary>
    internal static ObjectWrites Summarise(SilModule module, Dictionary<string, bool> writes) {
        var summary = new ObjectWrites(module, writes);
        var writing = new List<SilFunction>();
        foreach (var function in module.Functions) {
            if (!writes.GetValueOrDefault(function.Name, true)) {
                summary._fields[function.Name] = [];
            } else if (function.Blocks.Count == 0) {
                summary._fields[function.Name] = null;
            } else {
                summary._fields[function.Name] = [];
                writing.Add(function);
            }
        }

        for (var changed = true; changed;) {
            changed = false;
            foreach (var function in writing) {
                if (summary._fields[function.Name] is not { } known) {
                    continue;
                }

                var fields = new HashSet<Field>(known);
                var any = function.Blocks.SelectMany(static b => b.Instructions).Any(i => !summary.Add(i, fields));
                if (any) {
                    summary._fields[function.Name] = null;
                    changed = true;
                } else if (fields.Count > known.Count) {
                    summary._fields[function.Name] = fields;
                    changed = true;
                }
            }
        }

        return summary;
    }

    /// <summary>
    ///     False when the instruction may write the field — or what it
    ///     writes cannot be named — and true when it writes only others.
    /// </summary>
    internal bool Spares(SilInstruction instruction, Field field) {
        var fields = new HashSet<Field>();
        return Add(instruction, fields) && !fields.Contains(field);
    }

    /// <summary>
    ///     Adds the fields an instruction may write to <paramref name="fields" />;
    ///     false when what it may write cannot be named. Of an instruction
    ///     <see cref="BorrowFields.MayWrite(SilModule, IEnumerable{SilInstruction}, Dictionary{string, bool}, IReadOnlySet{AllocStackInst}?)" />
    ///     says writes no field, none.
    /// </summary>
    bool Add(SilInstruction instruction, HashSet<Field> fields) {
        if (!BorrowFields.MayWrite(_module, [instruction], _writes, ignoring: null)) {
            return true;
        }

        switch (instruction) {
            // What it releases runs no deinit; what it writes is a field.
            case StoreInst { Kind: StoreKind.Assign } assigned when _module.MayRunDeinit(assigned.Value.Type):
                return false;
            case StoreInst store:
                return Named(store.Address, fields);
            case LoadInst { Kind: LoadKind.Take } take:
                return Named(take.Address, fields);

            case BuiltinInst builtin when !SilBuiltins.RunsWork(builtin.Name)
                && !SilVerifier.Consumed(builtin).Any(i => _module.MayRunDeinit(builtin.Operands[i].Type)): {
                foreach (var operand in builtin.Operands) {
                    if (operand.Type is AddressType { Pointee: var pointee } && !BorrowFields.LocalSlot(operand)
                        && (_module.MayRunDeinit(pointee) || !Named(operand, fields))) {
                        return false;
                    }
                }

                return true;
            }

            case ApplyInst { Callee: FunctionRefInst { Function: var callee } }:
            case TryApplyInst { Callee: FunctionRefInst { Function: var thrower } } when (callee = thrower) is not null:
                if (_fields.GetValueOrDefault(callee) is not { } written) {
                    return false;
                }

                fields.UnionWith(written);
                return true;

            default:
                return false;
        }
    }

    /// <summary>Adds the field an address is in; false when it is in none.</summary>
    static bool Named(SilValue address, HashSet<Field> fields) {
        if (FieldOf(address) is not { } field) {
            return false;
        }

        fields.Add(field);
        return true;
    }

    /// <summary>
    ///     The field of an object an address is in — itself, a field of the
    ///     struct it holds, an element of the array it holds — or null when
    ///     it is not one.
    /// </summary>
    internal static Field? FieldOf(SilValue address) =>
        address switch {
            RefElementAddrInst element => Declared((ClassType)element.Reference.Type, element.Field),
            StructElementAddrInst element => FieldOf(element.Address),
            TupleElementAddrInst element => FieldOf(element.Address),
            EnumPayloadAddrInst element => FieldOf(element.Address),
            BuiltinInst { Name: "array_element_addr" or "array_element_addr_unique", Operands: [{ Type: AddressType } array, ..] } => FieldOf(array),
            _ => null,
        };

    /// <summary>A field named by the class that declares it: a superclass's, where it is inherited.</summary>
    static Field Declared(ClassType type, int index) {
        while (type.Superclass is { } parent && index < parent.Fields.Count) {
            type = parent;
        }

        return new Field(type.Name, index);
    }
}
