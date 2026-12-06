using System.Text;
using System.Text.RegularExpressions;

namespace Sable.CodeGen;

/// <summary>
///     Lifetime markers for a function's stack slots (#516): where each is
///     live, said with <c>llvm.lifetime.start</c> and <c>llvm.lifetime.end</c>,
///     so that LLVM's stack colouring gives slots never live at once the same
///     memory. Every slot is allocated where the function starts, and without
///     markers each is live for the whole function: the frame was the sum of
///     every local's, inlined callees' included, rather than the most live at
///     once.
/// </summary>
/// <remarks>
///     <para>
///         Worked out from the function as written, so that what is folded
///         into a later instruction or written in an edge block of its own is
///         where it is used. A slot's uses are the lines naming it or an
///         address made from it (a <c>getelementptr</c>, or what a call that
///         was given it returns, or what is loaded from a slot it is written
///         to whole when that slot is only loaded from and written to: an
///         object in the frame that a variable holds). One whose address goes
///         anywhere else — is stored elsewhere, passed through a <c>phi</c>,
///         made an integer — gets no markers: it stays live throughout, as
///         before. The slots marked are the SIL stack slots, the frame's
///         scratch (objects, arrays and blocks in the frame) and the storage
///         of values in memory (a struct a call returns, or one passed by
///         value).
///     </para>
///     <para>
///         Over the blocks, a slot is live into a block reachable from a use
///         that can reach a use. It starts before the first use of a block it
///         is not live into, and at the end of a block it was never touched in
///         that leads to one it is live into; it ends after the last use of a
///         block it is not live out of, and where a block it is live out of
///         goes to one it is dead in. What a slot holds where it starts is
///         undefined, so a slot that is to start empty (one that holds
///         references) is cleared there, rather than where the function starts:
///         wherever it starts it has never been touched, so is still empty.
///     </para>
/// </remarks>
static partial class LlvmLifetimes {
    /// <summary>
    ///     The function's blocks, as written, with markers for the slots
    ///     named: each the name of an <c>alloca</c> in the entry block. A slot
    ///     in <paramref name="cleared" /> is cleared where it starts, by the
    ///     line given (without its indent).
    /// </summary>
    public static string Mark(string body, IReadOnlyCollection<string> slots, IReadOnlyDictionary<string, string> cleared) {
        if (slots.Count == 0) {
            return body;
        }

        var lines = body.Split('\n');
        var count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;

        // The blocks: where each starts (its label) and ends, and where it goes.
        var starts = new List<int>();
        var labels = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++) {
            if (lines[i].Length > 0 && lines[i][0] != ' ' && LabelLine().Match(lines[i]) is { Success: true } label) {
                labels[label.Groups[1].Value] = starts.Count;
                starts.Add(i);
            }
        }

        if (starts.Count == 0 || starts[0] != 0) {
            return body;
        }

        var blocks = starts.Count;
        var blockOf = new int[count];
        var successors = new List<int>[blocks];
        var predecessors = new List<int>[blocks];
        for (var b = 0; b < blocks; b++) {
            (successors[b], predecessors[b]) = ([], []);
        }

        for (var b = 0; b < blocks; b++) {
            var end = b + 1 < blocks ? starts[b + 1] : count;
            for (var i = starts[b]; i < end; i++) {
                blockOf[i] = b;
                if (i == starts[b] || !lines[i].Contains("label %", StringComparison.Ordinal)) {
                    continue;
                }

                foreach (Match target in TargetName().Matches(lines[i])) {
                    if (labels.TryGetValue(target.Groups[1].Value, out var s) && !successors[b].Contains(s)) {
                        successors[b].Add(s);
                        predecessors[s].Add(b);
                    }
                }
            }
        }

        // Where each value is named, and which line defines it.
        var users = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var defined = new string?[count];
        for (var i = 0; i < count; i++) {
            var line = lines[i];
            if (line.Length == 0 || line[0] != ' ' || line.Contains("@llvm.dbg.", StringComparison.Ordinal)) {
                continue;
            }

            if (Definition().Match(line) is { Success: true } definition) {
                defined[i] = definition.Groups[1].Value;
            }

            foreach (Match name in ValueName().Matches(line)) {
                var value = name.Groups[1].Value;
                if (value == defined[i] && name.Index < line.IndexOf('=')) {
                    continue;
                }

                if (!users.TryGetValue(value, out var list)) {
                    users[value] = list = [];
                }

                if (list.Count == 0 || list[^1] != i) {
                    list.Add(i);
                }
            }
        }

        var before = new SortedDictionary<int, StringBuilder>();
        var after = new SortedDictionary<int, StringBuilder>();
        foreach (var slot in slots) {
            var bare = slot.TrimStart('%');
            var uses = Uses(bare, lines, users, defined);
            if (uses is null || uses.Count == 0) {
                // Escaped, or never used: live throughout, cleared where the function starts.
                if (cleared.TryGetValue(slot, out var clear) && AllocaLine(lines, blocks > 1 ? starts[1] : count, count, slot) is { } at) {
                    Add(after, at, $"  {clear}\n");
                }

                continue;
            }

            // The first and last use in each block that has one.
            var first = new int[blocks];
            var last = new int[blocks];
            Array.Fill(first, -1);
            foreach (var use in uses) {
                var b = blockOf[use];
                if (first[b] < 0 || use < first[b]) {
                    first[b] = use;
                }

                last[b] = Math.Max(last[b], use);
            }

            // Reachable from a use (by at least one edge), and reaching a use (or holding one).
            var fromUse = new bool[blocks];
            var toUse = new bool[blocks];
            var pending = new Stack<int>();
            for (var b = 0; b < blocks; b++) {
                if (first[b] >= 0) {
                    pending.Push(b);
                    toUse[b] = true;
                }
            }

            while (pending.TryPop(out var b)) {
                foreach (var p in predecessors[b]) {
                    if (!toUse[p]) {
                        toUse[p] = true;
                        pending.Push(p);
                    }
                }
            }

            for (var b = 0; b < blocks; b++) {
                if (first[b] >= 0) {
                    pending.Push(b);
                }
            }

            var seen = new bool[blocks];
            while (pending.TryPop(out var b)) {
                if (seen[b]) {
                    continue;
                }

                seen[b] = true;
                foreach (var s in successors[b]) {
                    if (!fromUse[s]) {
                        fromUse[s] = true;
                        pending.Push(s);
                    }
                }
            }

            var start = $"  call void @llvm.lifetime.start.p0(i64 -1, ptr {slot})\n" + (cleared.TryGetValue(slot, out var empty) ? $"  {empty}\n" : "");
            var finish = $"  call void @llvm.lifetime.end.p0(i64 -1, ptr {slot})\n";
            for (var b = 0; b < blocks; b++) {
                var liveIn = fromUse[b] && toUse[b];
                var touched = first[b] >= 0 || fromUse[b];
                var liveOut = touched && successors[b].Exists(s => toUse[s]);
                if (first[b] >= 0 && !liveIn) {
                    Add(before, first[b], start);
                }

                if (!touched && successors[b].Exists(s => fromUse[s] && toUse[s])) {
                    Add(before, Terminator(lines, starts[b], blockOf, count), start);
                }

                if (first[b] >= 0 && !liveOut && successors[b].Count > 0) {
                    Add(after, last[b], finish);
                }

                if (liveOut) {
                    foreach (var s in successors[b]) {
                        if (!toUse[s]) {
                            Add(before, FirstAfterPhis(lines, starts[s], blockOf, count), finish);
                        }
                    }
                }
            }
        }

        if (before.Count == 0 && after.Count == 0) {
            return body;
        }

        var text = new StringBuilder(body.Length + 64 * (before.Count + after.Count));
        for (var i = 0; i < count; i++) {
            if (before.TryGetValue(i, out var ahead)) {
                text.Append(ahead);
            }

            text.Append(lines[i]).Append('\n');
            if (after.TryGetValue(i, out var behind)) {
                text.Append(behind);
            }
        }

        return text.ToString();
    }

    static void Add(SortedDictionary<int, StringBuilder> at, int line, string text) {
        if (!at.TryGetValue(line, out var builder)) {
            at[line] = builder = new StringBuilder();
        }

        // A block that two edges end the slot at needs saying so once.
        if (!builder.ToString().Contains(text, StringComparison.Ordinal)) {
            builder.Append(text);
        }
    }

    /// <summary>
    ///     The lines that use a slot — its own, and those of addresses made
    ///     from it — or null when its address goes somewhere it cannot be
    ///     followed.
    /// </summary>
    static List<int>? Uses(string slot, string[] lines, Dictionary<string, List<int>> users, string?[] defined) {
        var uses = new List<int>();
        var followed = new HashSet<string>(StringComparer.Ordinal) { slot };
        var holders = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(slot);
        while (pending.TryPop(out var value)) {
            if (!users.TryGetValue(value, out var lineNumbers)) {
                continue;
            }

            foreach (var i in lineNumbers) {
                var line = lines[i];
                var operation = Operation(line);
                switch (operation) {
                    case "alloca" when defined[i] == value:
                        continue;

                    // What a slot that holds the address gives back is the address.
                    case "load" when holders.Contains(value):
                        if (defined[i] is { } loaded && followed.Add(loaded)) {
                            pending.Push(loaded);
                        }

                        break;

                    case "load":
                    case "icmp":
                        break;

                    // Only as where it is written, or written whole to a slot
                    // that is only loaded from and written to (a variable that
                    // holds an object in the frame): the address goes where it
                    // is loaded from there.
                    case "store":
                    case "atomicrmw":
                    case "cmpxchg":
                        if (OnlyAsPointer(line, value, operation)) {
                            break;
                        }

                        if (operation != "store" || holders.Contains(value) || StoredInto(line, value) is not { } holder
                            || !OnlyLoadedAndWritten(holder, lines, users)) {
                            return null;
                        }

                        if (followed.Add(holder)) {
                            holders.Add(holder);
                            pending.Push(holder);
                        }

                        break;

                    case "getelementptr":
                        if (defined[i] is not { } element) {
                            return null;
                        }

                        if (followed.Add(element)) {
                            pending.Push(element);
                        }

                        break;

                    // A call is given it for as long as it runs; an address it
                    // gives back may be inside it, and an aggregate may hold one.
                    case "call":
                        if (defined[i] is { } result) {
                            if (CallResult().Match(line) is not { Success: true } called) {
                                return null;
                            }

                            var type = called.Groups[1].Value.Trim();
                            var word = type[(type.LastIndexOf(' ') + 1)..];
                            if (word == "ptr") {
                                if (followed.Add(result)) {
                                    pending.Push(result);
                                }
                            } else if (word.StartsWith('%') || type.IndexOfAny(['{', '[', '<']) >= 0) {
                                return null;
                            }
                        }

                        break;

                    default:
                        return null;
                }

                uses.Add(i);
            }
        }

        uses.Sort();
        return uses;
    }

    /// <summary>The slot a store writes the value to, whole, as a pointer: <c>store ptr %value, ptr %slot</c>.</summary>
    static string? StoredInto(string line, string value) =>
        StoreOfPointer().Match(line) is { Success: true } store && store.Groups[1].Value == value ? store.Groups[2].Value : null;

    /// <summary>
    ///     True when a slot made where the function starts is only loaded
    ///     from and written to, so what is written to it goes nowhere but
    ///     where it is loaded.
    /// </summary>
    static bool OnlyLoadedAndWritten(string holder, string[] lines, Dictionary<string, List<int>> users) {
        if (!users.TryGetValue(holder, out var lineNumbers)) {
            return false;
        }

        foreach (var i in lineNumbers) {
            var operation = Operation(lines[i]);
            if (!(operation == "load" || (operation == "store" && OnlyAsPointer(lines[i], holder, operation)))) {
                return false;
            }
        }

        return Array.Exists(lines, l => l.StartsWith($"  %{holder} = alloca ", StringComparison.Ordinal));
    }

    /// <summary>The instruction's operation, past a name it defines and words that qualify it.</summary>
    static string Operation(string line) {
        var text = line.AsSpan().Trim();
        var equals = text.IndexOf(" = ", StringComparison.Ordinal);
        if (text.Length > 0 && text[0] == '%' && equals > 0) {
            text = text[(equals + 3)..];
        }

        foreach (var qualifier in (ReadOnlySpan<string>)["tail ", "musttail ", "notail "]) {
            if (text.StartsWith(qualifier, StringComparison.Ordinal)) {
                text = text[qualifier.Length..];
            }
        }

        var space = text.IndexOf(' ');
        return (space < 0 ? text : text[..space]).ToString();
    }

    /// <summary>True when the value is named once in a write, as the address written to.</summary>
    static bool OnlyAsPointer(string line, string value, string operation) {
        var named = $"%{value}";
        var (at, times) = (-1, 0);
        for (var i = line.IndexOf(named, StringComparison.Ordinal); i >= 0; i = line.IndexOf(named, i + 1, StringComparison.Ordinal)) {
            if (i + named.Length < line.Length && NamePart(line[i + named.Length])) {
                continue;
            }

            (at, times) = (i, times + 1);
        }

        // A store's address follows the value; an atomic operation's comes first.
        var comma = line.IndexOf(',');
        return times == 1
               && line.AsSpan(0, at).EndsWith(" ptr ", StringComparison.Ordinal)
               && (operation == "store" ? line.AsSpan(0, at).EndsWith(", ptr ", StringComparison.Ordinal) : comma < 0 || at < comma);
    }

    static bool NamePart(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '$' or '-';

    /// <summary>The line a block's terminator starts on.</summary>
    static int Terminator(string[] lines, int start, int[] blockOf, int count) {
        var found = start + 1;
        for (var i = start + 1; i < count && blockOf[i] == blockOf[start]; i++) {
            var text = lines[i].AsSpan().TrimStart();
            if (text.StartsWith("br ", StringComparison.Ordinal) || text.StartsWith("switch ", StringComparison.Ordinal)
                || text.StartsWith("ret", StringComparison.Ordinal) || text.StartsWith("unreachable", StringComparison.Ordinal)
                || text.StartsWith("indirectbr ", StringComparison.Ordinal)) {
                found = i;
            }
        }

        return found;
    }

    /// <summary>The first line of a block after its label and its phis.</summary>
    static int FirstAfterPhis(string[] lines, int start, int[] blockOf, int count) {
        var i = start + 1;
        while (i < count && blockOf[i] == blockOf[start] && PhiLine().IsMatch(lines[i])) {
            i++;
        }

        return i;
    }

    /// <summary>The line that makes the slot, in the entry block.</summary>
    static int? AllocaLine(string[] lines, int end, int count, string slot) {
        var prefix = $"  {slot} = alloca ";
        for (var i = 0; i < end && i < count; i++) {
            if (lines[i].StartsWith(prefix, StringComparison.Ordinal)) {
                return i;
            }
        }

        return null;
    }

    [GeneratedRegex("""^("[^"]*"|[-a-zA-Z$._0-9]+):""")]
    private static partial Regex LabelLine();

    [GeneratedRegex("""label %("[^"]*"|[-a-zA-Z$._0-9]+)""")]
    private static partial Regex TargetName();

    [GeneratedRegex("""%("[^"]*"|[-a-zA-Z$._0-9]+)""")]
    private static partial Regex ValueName();

    [GeneratedRegex("""^\s+%("[^"]*"|[-a-zA-Z$._0-9]+) = """)]
    private static partial Regex Definition();

    [GeneratedRegex("""\bcall\s+(.+?)\s+[@%](?:"[^"]*"|[-a-zA-Z$._0-9]+)\(""")]
    private static partial Regex CallResult();

    [GeneratedRegex("""^\s+store ptr %("[^"]*"|[-a-zA-Z$._0-9]+), ptr %("[^"]*"|[-a-zA-Z$._0-9]+)(?:,|$)""")]
    private static partial Regex StoreOfPointer();

    [GeneratedRegex("""^\s+%\S+ = phi """)]
    private static partial Regex PhiLine();
}
