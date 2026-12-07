using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     Warns of classes that hold one another strongly (docs/02 §2.2): a
///     type-level strong-reference graph, whose cycles through two or more
///     classes are reported, each once, with the way round printed; a kind
///     of class that holds its own kind two ways; and a closure stored in a
///     field of the object it captures.
/// </summary>
/// <remarks>
///     <para>
///         An edge runs from a class to each class one of its stored fields
///         holds strongly — directly, or inside an optional, a tuple, an array,
///         a struct (field by field) or a union's payload — and to each
///         subclass of it the compilation declares, which the field can hold
///         as well. A <c>weak</c> or <c>unowned</c> field is no edge, which is
///         how such a cycle is broken. The graph is of constructions: a
///         generic class's fields hold what its type arguments make of them,
///         starting from its own parameters, and a way round counts only when
///         it comes back to that same construction — <c>Box&lt;T&gt;</c>
///         holding a <c>Holder&lt;T&gt;</c> that holds a <c>Box&lt;T&gt;</c> is a
///         cycle; a chain that reaches <c>Box&lt;[T]&gt;</c> instead is not. A
///         construction nested deeper than <see cref="DeepestConstruction" />
///         levels is no edge, so that recursive generics end. A protocol, a closure or a type
///         parameter could hold anything, and is no edge either: the check is
///         not sound — the shape objects are linked in at run time is what
///         decides — but it catches the parent that holds its children and the
///         child that holds its parent strongly every time.
///     </para>
///     <para>
///         A field of a class's own kind — of the class or a superclass of it,
///         a list's <c>next</c>, a tree's children, or a generic class's
///         object of them — is no edge: such a link alone runs one way, and
///         the objects it makes form no cycle. Two of them in a kind and its
///         subclasses, one a single reference, are a way down and a way back
///         up — a parent and its children, a <c>prev</c> and a <c>next</c> —
///         and are reported at the kind; several arrays alone are a tree's
///         children.
///     </para>
///     <para>
///         A closure that captures <c>self</c> strongly, stored in a field of
///         <c>self</c> by one of the class's own methods, keeps the object
///         alive as the object keeps it: it is reported where it is written.
///     </para>
/// </remarks>
internal sealed class CycleChecker {
    /// <summary>The classes declared, in the order they were: the subclasses a field can hold.</summary>
    readonly List<NamedTypeSymbol> _declared = [];

    Dictionary<NamedTypeSymbol, List<NamedTypeSymbol>>? _subclasses;

    // By construction: a NamedTypeSymbol equals another of the same definition and arguments.
    readonly Dictionary<NamedTypeSymbol, List<(FieldSymbol Field, NamedTypeSymbol Target)>> _edges = [];
    readonly Dictionary<NamedTypeSymbol, HashSet<NamedTypeSymbol>> _reachable = [];

    /// <summary>How deeply a construction's arguments may nest before it is no edge: <c>Node&lt;[[[[T]]]]&gt;</c> is past it.</summary>
    const int DeepestConstruction = 4;

    /// <summary>Notes a class declared; what was worked out from the ones before is worked out again.</summary>
    public void Declare(NamedTypeSymbol type) {
        if (!IsClass(type)) {
            return;
        }

        _declared.Add(type);
        _subclasses = null;
        _edges.Clear();
        _reachable.Clear();
    }

    public void Check(NamedTypeSymbol type, DiagnosticBag diagnostics) {
        if (!IsClass(type) || !ReferenceEquals(type, type.OriginalDefinition)) {
            return;
        }

        if ((WayRound(type) ?? OwnKindBothWays(type)) is { } cycle) {
            Report(cycle, diagnostics);
        }
    }

    static void Report(List<(NamedTypeSymbol From, FieldSymbol Field)> cycle, DiagnosticBag diagnostics) {
        var type = cycle[0].From.OriginalDefinition;
        var path = string.Join(" → ", cycle.Select(static step => $"{step.From.Name}.{step.Field.Name}")) + $" → {type.Name}";
        // At the field, unless the class inherits it: then at the class.
        var at = ReferenceEquals(cycle[0].Field.ContainingSymbol, type) && cycle[0].Field.Location is not null ? cycle[0].Field : (Symbol)type;
        diagnostics.Add(Diagnostic.Warning(
            ErrorCode.WRN_StrongReferenceCycle,
            at.Location ?? default,
            $"'{type.Name}' is in a strong reference cycle ({path}): objects linked this way keep one another alive "
            + "and are never freed; make one of these references 'weak' or 'unowned'"
        ).AnchoredAt(at.DeclaringSyntax.FirstOrDefault()));
    }

    /// <summary>The way round the classes a class is in a cycle with, when it is the first of them; null for any other.</summary>
    List<(NamedTypeSymbol From, FieldSymbol Field)>? WayRound(NamedTypeSymbol type) {
        // The classes that reach this one and that it reaches: the strongly
        // connected set it is in, which is reported once, by its first member.
        var start = TypeBinder.OwnConstruction(type);
        var reached = Reachable(start);
        if (!reached.Contains(start)) {
            return null;
        }

        var members = reached.Where(other => !other.Equals(start) && Reachable(other).Contains(start)).ToList();
        if (members.Count == 0 || members.Any(other => Order(other.OriginalDefinition, type) < 0)) {
            return null;
        }

        return ShortestWayRound(start);
    }

    /// <summary>
    ///     A way down and a way back up among the fields of a kind and its
    ///     subclasses that hold the kind: the first that holds an array of it
    ///     (or the first single one), then the first single one other than
    ///     that, as a way round. Null when there is no such pair — a tree with
    ///     several arrays of children has none.
    /// </summary>
    List<(NamedTypeSymbol From, FieldSymbol Field)>? OwnKindBothWays(NamedTypeSymbol kind) {
        var fields = new List<(NamedTypeSymbol From, FieldSymbol Field, bool Many)>();
        foreach (var holder in (IEnumerable<NamedTypeSymbol>)[kind, ..Subclasses(kind)]) {
            foreach (var field in StoredFields(holder).Where(static f => f.ReferenceKind == ReferenceKind.Strong)) {
                var held = new Dictionary<NamedTypeSymbol, bool>();
                Held(field.Type, held, [], false);
                // Held itself, or in a generic class's object, which holds it as an array does.
                var ofKind = held.Where(h => ReferenceEquals(h.Key.OriginalDefinition, kind)).ToList();
                var contained = held.Keys.Any(h => h.TypeArguments.Any(argument => Mentions(argument, other => ReferenceEquals(other, kind))));
                if (ofKind.Count > 0 || contained) {
                    fields.Add((holder, field, contained || ofKind.Any(static h => h.Value)));
                }
            }
        }

        // The way back up is a single reference; arrays alone are children.
        var up = fields.FindIndex(static f => !f.Many);
        if (fields.Count < 2 || up < 0) {
            return null;
        }

        var down = fields.FindIndex(static f => f.Many);
        if (down < 0) {
            down = up;
            up = fields.FindIndex(down + 1, static f => !f.Many);
        }

        return [(fields[down].From, fields[down].Field), (fields[up].From, fields[up].Field)];
    }

    static bool IsClass(TypeSymbol type) => type.TypeKind is TypeKind.Class or TypeKind.Actor;

    static NamedTypeSymbol? Superclass(NamedTypeSymbol type) =>
        type.BaseTypes.OfType<NamedTypeSymbol>().FirstOrDefault(IsClass);

    /// <summary>The superclass of a construction, with its arguments: <c>Rule&lt;Int&gt;</c> of a <c>FieldRules&lt;Int, String&gt;</c> declared <c>FieldRules&lt;T, V&gt;: Rule&lt;T&gt;</c>.</summary>
    static NamedTypeSymbol? SuperclassOf(NamedTypeSymbol type) =>
        Superclass(type) is { } superclass ? TypeSubstitution.For(type).Apply(superclass) as NamedTypeSymbol : null;

    /// <summary>Whether a type is, or has among its arguments at any depth, a class whose definition passes a test.</summary>
    static bool Mentions(TypeSymbol type, Func<NamedTypeSymbol, bool> test) =>
        type switch {
            NamedTypeSymbol named => (IsClass(named) && test(named.OriginalDefinition)) || named.TypeArguments.Any(argument => Mentions(argument, test)),
            ArrayTypeSymbol array => Mentions(array.ElementType, test),
            OptionalTypeSymbol optional => Mentions(optional.UnderlyingType, test),
            TupleTypeSymbol tuple => tuple.ElementTypes.Any(element => Mentions(element, test)),
            _ => false,
        };

    /// <summary>How deeply a type's arguments nest: 0 for a type with none, 1 for <c>Box&lt;T&gt;</c> or <c>[T]</c>.</summary>
    static int Depth(TypeSymbol type) =>
        type switch {
            NamedTypeSymbol { TypeArguments.IsEmpty: false } named => 1 + named.TypeArguments.Max(Depth),
            ArrayTypeSymbol array => 1 + Depth(array.ElementType),
            OptionalTypeSymbol optional => 1 + Depth(optional.UnderlyingType),
            TupleTypeSymbol { ElementTypes.IsEmpty: false } tuple => 1 + tuple.ElementTypes.Max(Depth),
            _ => 0,
        };

    /// <summary>
    ///     The constructions of the subclasses declared of a class's that it
    ///     can hold: each subclass with the arguments its superclass's are
    ///     given, its own parameters where they say nothing; none of one that
    ///     gives the superclass other arguments.
    /// </summary>
    List<NamedTypeSymbol> SubclassesHeld(NamedTypeSymbol held) {
        var found = new List<NamedTypeSymbol>();
        foreach (var subclass in Subclasses(held.OriginalDefinition)) {
            var at = TypeBinder.OwnConstruction(subclass);
            var seen = new HashSet<NamedTypeSymbol>(ReferenceEqualityComparer.Instance);
            while (at is not null && !ReferenceEquals(at.OriginalDefinition, held.OriginalDefinition) && seen.Add(at.OriginalDefinition)) {
                at = SuperclassOf(at);
            }

            if (at is null || !ReferenceEquals(at.OriginalDefinition, held.OriginalDefinition)) {
                continue;
            }

            var bound = new Dictionary<TypeParameterSymbol, TypeSymbol>(ReferenceEqualityComparer.Instance);
            var fits = true;
            for (var i = 0; i < at.TypeArguments.Length && i < held.TypeArguments.Length; i++) {
                if (at.TypeArguments[i] is TypeParameterSymbol parameter && subclass.TypeParameters.Contains(parameter)) {
                    bound.TryAdd(parameter, held.TypeArguments[i]);
                } else if (at.TypeArguments[i] is not TypeParameterSymbol && held.TypeArguments[i] is not TypeParameterSymbol
                           && !at.TypeArguments[i].Equals(held.TypeArguments[i])) {
                    fits = false;
                }
            }

            if (fits) {
                found.Add(subclass.Construct([..subclass.TypeParameters.Select(p => bound.GetValueOrDefault(p) ?? p)]));
            }
        }

        return found;
    }

    /// <summary>True when a class is another or a subclass of it.</summary>
    static bool IsKindOf(NamedTypeSymbol type, NamedTypeSymbol kind) {
        var seen = new HashSet<NamedTypeSymbol>(ReferenceEqualityComparer.Instance);
        for (NamedTypeSymbol? at = type.OriginalDefinition; at is not null && seen.Add(at); at = Superclass(at)?.OriginalDefinition) {
            if (ReferenceEquals(at, kind)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>The classes declared that are subclasses of a class, at any depth, in the order they were declared.</summary>
    List<NamedTypeSymbol> Subclasses(NamedTypeSymbol type) {
        if (_subclasses is null) {
            _subclasses = new(ReferenceEqualityComparer.Instance);
            foreach (var declared in _declared) {
                var seen = new HashSet<NamedTypeSymbol>(ReferenceEqualityComparer.Instance) { declared };
                for (var at = Superclass(declared)?.OriginalDefinition; at is not null && seen.Add(at); at = Superclass(at)?.OriginalDefinition) {
                    if (!_subclasses.TryGetValue(at, out var below)) {
                        _subclasses[at] = below = [];
                    }

                    below.Add(declared);
                }
            }
        }

        return _subclasses.GetValueOrDefault(type) ?? [];
    }

    /// <summary>Which of two classes a cycle is reported at: the one declared first (in a file of their own, the place is all a symbol knows), then by name.</summary>
    static int Order(NamedTypeSymbol a, NamedTypeSymbol b) {
        var byPlace = (a.Location?.Start ?? 0).CompareTo(b.Location?.Start ?? 0);
        return byPlace != 0 ? byPlace : string.CompareOrdinal($"{a.ContainingSymbol?.Name}.{a.Name}", $"{b.ContainingSymbol?.Name}.{b.Name}");
    }

    /// <summary>The classes a class's objects hold strongly, step by step: every class reachable, itself included only by a way through another.</summary>
    HashSet<NamedTypeSymbol> Reachable(NamedTypeSymbol start) {
        if (_reachable.TryGetValue(start, out var known)) {
            return known;
        }

        var reached = new HashSet<NamedTypeSymbol>();
        var pending = new Queue<NamedTypeSymbol>();
        foreach (var (_, target) in Edges(start).Where(edge => !edge.Target.Equals(start))) {
            if (reached.Add(target)) {
                pending.Enqueue(target);
            }
        }

        while (pending.TryDequeue(out var next)) {
            foreach (var (_, target) in Edges(next)) {
                if (reached.Add(target)) {
                    pending.Enqueue(target);
                }
            }
        }

        _reachable[start] = reached;
        return reached;
    }

    /// <summary>The fewest fields that lead from a class back to itself through another class; null when none do.</summary>
    List<(NamedTypeSymbol From, FieldSymbol Field)>? ShortestWayRound(NamedTypeSymbol start) {
        var cameFrom = new Dictionary<NamedTypeSymbol, (NamedTypeSymbol From, FieldSymbol Field)>();
        var pending = new Queue<NamedTypeSymbol>();
        foreach (var (field, target) in Edges(start)) {
            if (!target.Equals(start) && cameFrom.TryAdd(target, (start, field))) {
                pending.Enqueue(target);
            }
        }

        while (pending.TryDequeue(out var next)) {
            foreach (var (field, target) in Edges(next)) {
                if (target.Equals(start)) {
                    var cycle = new List<(NamedTypeSymbol From, FieldSymbol Field)> { (next, field) };
                    for (var at = next; !at.Equals(start);) {
                        var step = cameFrom[at];
                        cycle.Insert(0, step);
                        at = step.From;
                    }

                    return cycle;
                }

                if (cameFrom.TryAdd(target, (next, field))) {
                    pending.Enqueue(target);
                }
            }
        }

        return null;
    }

    /// <summary>
    ///     The classes a class's stored fields, its superclasses' included,
    ///     hold strongly, each with the field: each construction a field
    ///     holds and those of the subclasses of it declared, but not the
    ///     class's own kind, nor one nested too deeply.
    /// </summary>
    List<(FieldSymbol Field, NamedTypeSymbol Target)> Edges(NamedTypeSymbol type) {
        if (_edges.TryGetValue(type, out var known)) {
            return known;
        }

        var found = new List<(FieldSymbol Field, NamedTypeSymbol Target)>();
        var seen = new HashSet<NamedTypeSymbol>(ReferenceEqualityComparer.Instance);
        var current = type;
        while (current is not null && seen.Add(current.OriginalDefinition)) {
            var named = current;
            current = SuperclassOf(named);
            var substitution = TypeSubstitution.For(named);
            foreach (var field in StoredFields(named.OriginalDefinition)) {
                if (field.ReferenceKind != ReferenceKind.Strong) {
                    continue;
                }

                var held = new Dictionary<NamedTypeSymbol, bool>();
                Held(substitution.Apply(field.Type), held, [], false);
                var targets = new HashSet<NamedTypeSymbol>();
                foreach (var target in held.Keys) {
                    // A generic class's object holding the class's own kind, a
                    // list of its children, is as an array of them.
                    if (IsKindOf(type, target.OriginalDefinition) || Depth(target) > DeepestConstruction
                        || target.TypeArguments.Any(argument => Mentions(argument, kind => IsKindOf(type, kind)))) {
                        continue;
                    }

                    foreach (var reached in (IEnumerable<NamedTypeSymbol>)[target, ..SubclassesHeld(target)]) {
                        if (Depth(reached) <= DeepestConstruction && targets.Add(reached)) {
                            found.Add((field, reached));
                        }
                    }
                }
            }
        }

        _edges[type] = found;
        return found;
    }

    static IEnumerable<FieldSymbol> StoredFields(NamedTypeSymbol type) =>
        type.Members.OfType<FieldSymbol>().Where(static f => f is { IsStatic: false, IsComputed: false });

    /// <summary>The classes a value of a type holds strongly, without going through another object, each with whether it is held in an array.</summary>
    static void Held(TypeSymbol type, Dictionary<NamedTypeSymbol, bool> classes, HashSet<NamedTypeSymbol> visiting, bool many) {
        switch (type) {
            case OptionalTypeSymbol optional:
                Held(optional.UnderlyingType, classes, visiting, many);
                break;

            case TupleTypeSymbol tuple:
                foreach (var element in tuple.ElementTypes) {
                    Held(element, classes, visiting, many);
                }

                break;

            case ArrayTypeSymbol array:
                Held(array.ElementType, classes, visiting, true);
                break;

            case StructuralUnionTypeSymbol union:
                foreach (var @case in union.Cases) {
                    Held(@case, classes, visiting, many);
                }

                break;

            case NamedTypeSymbol named when IsClass(named):
                classes[named] = many || classes.GetValueOrDefault(named);
                break;

            case NamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Union } named when visiting.Add(named.OriginalDefinition): {
                var substitution = TypeSubstitution.For(named);
                foreach (var field in StoredFields(named.OriginalDefinition).Where(static f => f.ReferenceKind == ReferenceKind.Strong)) {
                    Held(substitution.Apply(field.Type), classes, visiting, many);
                }

                foreach (var @case in named.OriginalDefinition.Members.OfType<UnionCaseSymbol>()) {
                    foreach (var payload in @case.Payload) {
                        Held(substitution.Apply(payload.Type), classes, visiting, many);
                    }
                }

                visiting.Remove(named.OriginalDefinition);
                break;
            }
        }
    }

    // -----------------------------------------------------------------------
    // Closures stored in a field of the object they capture
    // -----------------------------------------------------------------------

    /// <summary>
    ///     Closures a function's body stores in a stored field of <c>self</c>,
    ///     a class's object, that capture <c>self</c> strongly: assigned to the
    ///     field or a part of it, or passed to a method called on it for a
    ///     parameter that may keep it.
    /// </summary>
    public static void CheckClosures(BoundNode body, DiagnosticBag diagnostics) => VisitStores(body, diagnostics);

    static void VisitStores(BoundNode node, DiagnosticBag diagnostics) {
        switch (node) {
            case BoundAssignment assignment when StoredClosureField(assignment.Target) is var (owner, field):
                ReportStored(assignment.Value, owner, field, diagnostics);
                break;

            case BoundCall { Receiver: { } receiver } call when StoredClosureField(receiver) is var (owner, field):
                for (var i = 0; i < call.Arguments.Length && i < call.Function.Parameters.Length; i++) {
                    // A closure parameter that does not escape only calls it.
                    var parameter = call.Function.Parameters[i];
                    if (parameter is { IsVariadic: false, IsEscaping: false, Type: FunctionTypeSymbol, IsDeclared: true }) {
                        continue;
                    }

                    ReportStored(call.Arguments[i], owner, field, diagnostics);
                }

                break;
        }

        foreach (var child in node.Children) {
            VisitStores(child, diagnostics);
        }
    }

    static void ReportStored(BoundExpression value, NamedTypeSymbol owner, FieldSymbol field, DiagnosticBag diagnostics) {
        while (value is BoundConversion conversion) {
            value = conversion.Operand;
        }

        if (value is BoundClosure closure && CapturesSelf(closure)) {
            diagnostics.Add(Diagnostic.Warning(
                ErrorCode.WRN_StrongReferenceCycle,
                closure.Syntax.Span,
                $"'{owner.Name}' is in a strong reference cycle ({owner.Name}.{field.Name} → closure → {owner.Name}): the closure captures 'self', "
                + $"and the two keep one another alive and are never freed; capture '[weak self]' or '[unowned self]', or empty '{field.Name}' once it has run"
            ));
        }
    }

    /// <summary>
    ///     The stored field of a class's <c>self</c> a place is, or is a part
    ///     of — an element, or a field of a struct in it — when the field can
    ///     hold a closure.
    /// </summary>
    static (NamedTypeSymbol Owner, FieldSymbol Field)? StoredClosureField(BoundExpression place) {
        while (true) {
            switch (place) {
                case BoundConversion conversion:
                    place = conversion.Operand;
                    continue;

                case BoundIndexAccess index:
                    place = index.Receiver;
                    continue;

                case BoundFieldAccess { Receiver: BoundSelfAccess { Type: NamedTypeSymbol owner }, Field: var field }:
                    return IsClass(owner) && field is { IsStatic: false, IsComputed: false, ReferenceKind: ReferenceKind.Strong } && HoldsClosure(field.Type, [])
                        ? (owner, field)
                        : null;

                case BoundFieldAccess { Receiver: { Type.IsReferenceType: false } receiver, Field: { IsStatic: false, IsComputed: false } }:
                    place = receiver;
                    continue;

                default:
                    return null;
            }
        }
    }

    /// <summary>Whether a value of a type can hold a closure: is one, or holds one in an optional, a tuple, an array, a struct, a union or a type argument.</summary>
    static bool HoldsClosure(TypeSymbol type, HashSet<NamedTypeSymbol> visiting) {
        switch (type) {
            case FunctionTypeSymbol:
                return true;

            case OptionalTypeSymbol optional:
                return HoldsClosure(optional.UnderlyingType, visiting);

            case TupleTypeSymbol tuple:
                return tuple.ElementTypes.Any(element => HoldsClosure(element, visiting));

            case ArrayTypeSymbol array:
                return HoldsClosure(array.ElementType, visiting);

            case StructuralUnionTypeSymbol union:
                return union.Cases.Any(@case => HoldsClosure(@case, visiting));

            case NamedTypeSymbol named: {
                if (named.TypeArguments.Any(argument => HoldsClosure(argument, visiting))) {
                    return true;
                }

                if (named.TypeKind is not (TypeKind.Struct or TypeKind.Union) || !visiting.Add(named.OriginalDefinition)) {
                    return false;
                }

                var substitution = TypeSubstitution.For(named);
                var holds = StoredFields(named.OriginalDefinition).Any(field => HoldsClosure(substitution.Apply(field.Type), visiting))
                    || named.OriginalDefinition.Members.OfType<UnionCaseSymbol>()
                        .Any(@case => @case.Payload.Any(payload => HoldsClosure(substitution.Apply(payload.Type), visiting)));
                visiting.Remove(named.OriginalDefinition);
                return holds;
            }

            default:
                return false;
        }
    }

    /// <summary>Whether a closure holds <c>self</c> strongly: uses it, its own or through a closure inside, and not by a <c>weak</c> or <c>unowned</c> capture.</summary>
    static bool CapturesSelf(BoundClosure closure) =>
        closure.Captures.Any(static capture => capture.CaptureKind is CaptureKind.Default or CaptureKind.ByValue && capture.Initializer is { } value && UsesSelf(value))
        || UsesSelf(closure.Body);

    /// <summary>Whether code uses <c>self</c>: a closure inside it does, to hold it or to take a weak reference to it.</summary>
    static bool UsesSelf(BoundNode node) =>
        node switch {
            BoundSelfAccess or BoundSuperAccess => true,
            // 'describe()' with self left implicit.
            BoundCall { Receiver: null, Function: { IsStatic: false, FunctionKind: FunctionKind.Ordinary, ContainingSymbol: NamedTypeSymbol or ExtensionSymbol } } => true,
            _ => node.Children.Any(UsesSelf),
        };
}
