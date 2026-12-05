using System.Text;

namespace Sable.SIL;

/// <summary>
///     A watch of the heap, as the runtime keeps one (runtime/leaks.c,
///     Sable.Diagnostics' <c>Heap</c>): each object numbered as it is made
///     while a watch is open, and asked for, those still alive that the
///     innermost watch saw made — by type, and the reference cycles among
///     them, written as the runtime writes them so that both agree.
/// </summary>
public sealed partial class SilInterpreter {
    /// <summary>The number each object made while a watch was open was made with.</summary>
    readonly Dictionary<Counted, long> _born = new(ReferenceEqualityComparer.Instance);

    /// <summary>The number of the last object made before each open watch opened, innermost last.</summary>
    readonly List<long> _watchStarts = [];

    long _births;

    /// <summary>An object made: numbered, while a watch is open.</summary>
    void Born(Counted value) {
        if (_watchStarts.Count > 0) {
            _born[value] = ++_births;
        }
    }

    void HeapWatch(bool open) {
        if (open) {
            if (_watchStarts.Count == 16) {
                throw new SilTrap("more than 16 heap watches open at once");
            }

            _watchStarts.Add(_births);
        } else if (_watchStarts.Count > 0) {
            _watchStarts.RemoveAt(_watchStarts.Count - 1);
            if (_watchStarts.Count == 0) {
                _born.Clear();
            }
        }
    }

    /// <summary>
    ///     The heap as <c>sable_heap_report</c> writes it: 0 what the innermost
    ///     watch saw made and still alive, with its cycles and the bytes they
    ///     take (<see cref="BytesOf" />); 1 every object
    ///     alive by type, which the runtime keeps only under
    ///     SABLE_CHECK_LEAKS — nor does the interpreter keep it.
    /// </summary>
    string HeapReport(long which) {
        if (which == 1) {
            return Environment.GetEnvironmentVariable("SABLE_CHECK_LEAKS") is null ? "unavailable\n" : LiveTypes();
        }

        if (which != 0 || _watchStarts.Count == 0) {
            return "";
        }

        var start = _watchStarts[^1];
        var objects = _born.Where(p => p.Value > start && !p.Key.Freed && _live.Contains(p.Key)).OrderBy(static p => p.Value).Select(static p => p.Key).ToList();
        var text = new StringBuilder();
        WriteTypes(text, objects);
        var index = new Dictionary<Counted, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < objects.Count; i++) {
            index[objects[i]] = i;
        }

        // The references among them, each with the field it is held by.
        var edges = new List<(int To, string? Field)>[objects.Count];
        for (var i = 0; i < objects.Count; i++) {
            edges[i] = [];
            var from = i;
            switch (objects[i]) {
                case HeapObject instance when !instance.Deinited:
                    for (var f = 0; f < instance.Fields.Length; f++) {
                        var field = instance.Type.Fields[f].Name;
                        HeldDirectly(instance.Type.Fields[f].Type, instance.Fields[f], c => {
                            if (index.TryGetValue(c, out var to)) {
                                edges[from].Add((to, field));
                            }
                        });
                    }

                    break;

                case HeapArray array:
                    foreach (var element in array.Elements) {
                        HeldDirectly(array.Type.Element, element, c => {
                            if (index.TryGetValue(c, out var to)) {
                                edges[from].Add((to, null));
                            }
                        });
                    }

                    break;
            }
        }

        // The objects are in the order they were made: a component's first
        // is its first made, and the components are taken in that order.
        var component = Components(edges);
        var written = new HashSet<int>();
        for (var i = 0; i < objects.Count; i++) {
            if (!written.Add(component[i]) || !edges.Where((_, v) => component[v] == component[i]).Any(e => e.Any(t => component[t.To] == component[i]))) {
                continue;
            }

            WriteCycle(text, objects, edges, component, i);
        }

        text.Append("total\t").Append(objects.Sum(BytesOf)).Append('\n');
        return text.ToString();
    }

    /// <summary>
    ///     The bytes an object takes, as the runtime's <c>object_bytes</c>
    ///     counts them on a 64-bit target: a header of 16, then a class's
    ///     fields a word each, an array's elements so, a string's UTF-8; an
    ///     estimate, as the interpreter's values have no layout.
    /// </summary>
    static long BytesOf(Counted counted) =>
        counted switch {
            HeapObject instance => 16 + 8L * instance.Fields.Length,
            HeapArray array => 32 + 8L * array.Elements.Count,
            HeapString text => 32 + Encoding.UTF8.GetByteCount(text.Value),
            _ => 16,
        };

    string LiveTypes() {
        var text = new StringBuilder();
        WriteTypes(text, [.._live.Where(static c => !c.Freed && c is HeapObject or HeapArray)]);
        return text.ToString();
    }

    static void WriteTypes(StringBuilder text, List<Counted> objects) {
        foreach (var (name, count) in objects.GroupBy(TypeName).Select(static g => (g.Key, g.Count())).OrderByDescending(static t => t.Item2).ThenBy(static t => t.Key, StringComparer.Ordinal)) {
            text.Append("type\t").Append(count).Append('\t').Append(name).Append('\n');
        }
    }

    static string TypeName(Counted counted) =>
        counted switch {
            HeapObject instance => instance.Type.ToString(),
            HeapArray array => array.Type.ToString(),
            HeapString => "String",
            _ => "?",
        };

    /// <summary>Each counted object a value holds itself, strongly: not those they hold in turn.</summary>
    static void HeldDirectly(SilType type, object? value, Action<Counted> found) {
        if (value is null || type.IsTrivial) {
            return;
        }

        switch (type, value) {
            case (WeakStorageType or UnownedStorageType, _):
                return;

            case (ThickFunctionType, ClosureValue closure):
                if (closure.Context is Counted context) {
                    found(context);
                }

                return;

            case (_, Counted counted):
                found(counted);
                return;

            case (_, SliceValue slice):
                if (slice.Buffer is { } buffer) {
                    found(buffer);
                }

                return;

            case (StructType structType, object?[] fields):
                for (var i = 0; i < fields.Length; i++) {
                    HeldDirectly(structType.Fields[i].Type, fields[i], found);
                }

                return;

            case (TupleType tuple, object?[] elements):
                for (var i = 0; i < elements.Length; i++) {
                    HeldDirectly(tuple.Elements[i], elements[i], found);
                }

                return;

            case (EnumType enumType, EnumValue enumValue):
                if (enumType.Cases[enumValue.Case].Payload is { } payload) {
                    HeldDirectly(payload, enumValue.Payload, found);
                }

                return;
        }
    }

    /// <summary>The strongly connected components of the references, by Tarjan's algorithm.</summary>
    static int[] Components(List<(int To, string? Field)>[] edges) {
        var n = edges.Length;
        var index = Enumerable.Repeat(-1, n).ToArray();
        var low = new int[n];
        var onStack = new bool[n];
        var stack = new Stack<int>();
        var component = new int[n];
        int counter = 0, components = 0;
        for (var root = 0; root < n; root++) {
            if (index[root] >= 0) {
                continue;
            }

            var calls = new Stack<(int Node, int Next)>();
            calls.Push((root, 0));
            index[root] = low[root] = counter++;
            stack.Push(root);
            onStack[root] = true;
            while (calls.Count > 0) {
                var (v, next) = calls.Pop();
                if (next < edges[v].Count) {
                    calls.Push((v, next + 1));
                    var w = edges[v][next].To;
                    if (index[w] < 0) {
                        index[w] = low[w] = counter++;
                        stack.Push(w);
                        onStack[w] = true;
                        calls.Push((w, 0));
                    } else if (onStack[w] && index[w] < low[v]) {
                        low[v] = index[w];
                    }

                    continue;
                }

                if (calls.Count > 0 && low[v] < low[calls.Peek().Node]) {
                    low[calls.Peek().Node] = low[v];
                }

                if (low[v] == index[v]) {
                    int w;
                    do {
                        w = stack.Pop();
                        onStack[w] = false;
                        component[w] = components;
                    } while (w != v);

                    components++;
                }
            }
        }

        return component;
    }

    /// <summary>
    ///     The shortest cycle through <paramref name="start" /> in its
    ///     component, found breadth first as the runtime finds it: "cycle",
    ///     the step suggested to be weak — the last with a field's name — and
    ///     each step's type and field.
    /// </summary>
    static void WriteCycle(StringBuilder text, List<Counted> objects, List<(int To, string? Field)>[] edges, int[] component, int start) {
        var parent = Enumerable.Repeat(-1, objects.Count).ToArray();
        var queue = new Queue<int>();
        queue.Enqueue(start);
        var back = -1;
        while (queue.Count > 0 && back < 0) {
            var v = queue.Dequeue();
            foreach (var (w, _) in edges[v]) {
                if (component[w] != component[start]) {
                    continue;
                }

                if (w == start) {
                    back = v;
                    break;
                }

                if (parent[w] < 0) {
                    parent[w] = v;
                    queue.Enqueue(w);
                }
            }
        }

        var path = new List<int>();
        for (var v = back; v >= 0 && v != start; v = parent[v]) {
            path.Add(v);
        }

        path.Add(start);
        path.Reverse();
        var fields = path.Select((v, i) => edges[v].First(e => e.To == path[(i + 1) % path.Count]).Field).ToList();
        var suggested = fields.FindLastIndex(static f => f is not null);
        text.Append("cycle\t").Append(suggested);
        for (var i = 0; i < path.Count; i++) {
            text.Append('\t').Append(TypeName(objects[path[i]])).Append('\t').Append(fields[i] ?? "");
        }

        text.Append('\n');
    }
}
