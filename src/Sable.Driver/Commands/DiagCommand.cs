using System.Diagnostics;
using System.Globalization;

namespace Sable.Driver.Commands;

/// <summary>
///     <c>sable diag</c>: a running program's counters, events and heap, read
///     through its diagnostics endpoint (<see cref="DiagnosticsClient" />) —
///     <c>dotnet-counters</c>, <c>dotnet-trace</c> and <c>dotnet-gcdump</c>'s
///     work for a Sable program run with <c>SABLE_DIAGNOSTICS=1</c>.
/// </summary>
public sealed class DiagCommand : Command {
    public override string Name => "diag";
    public override string Summary => "read a running program's counters, events and heap";

    public override string Usage => """
        usage: sable diag counters <pid> [--refresh <seconds>]
               sable diag trace <pid> [--duration <seconds>] [--interval <seconds>] [-o <file>]
                                      [--sample-every <milliseconds>] [--samples <file>] [--all-threads]
               sable diag heap <pid> [--retained]
               sable diag tasks <pid>
               sable diag dump <pid> [-o <file>]
               sable diag analyze <file>

          counters   the program's counters: memory (allocations, objects alive, bytes, retains
                     and releases, the memory it holds) and tasks (spawned, alive, queued,
                     workers, stolen); once, or again every --refresh seconds until Ctrl+C
          trace      the events its EventSources write for --duration seconds (default 10),
                     with its counters every --interval seconds (default 1), into a Chrome
                     trace file (-o, default sable-trace-<pid>.json) that Perfetto,
                     chrome://tracing and speedscope open; and every thread's stack every
                     --sample-every milliseconds (default 10; 0 for none) into a speedscope
                     file (--samples, default sable-trace-<pid>.speedscope.json), whose
                     flame graph shows where the program spends its time: the samples of
                     threads blocked in a wait are left out, unless --all-threads
          heap       the objects alive by type, the most first, and the bytes they take; with
                     --retained, the objects that keep the most alive (their dominator trees)
                     and the way to each from a root. The program must run with
                     SABLE_CHECK_LEAKS set too, which keeps them
          tasks      every task alive as a tree, by who spawned it: what each is doing, the task
                     it waits for, and, for one that waits, its async calls and the await each
                     is at, like tokio-console's
          dump       the program as it is now, into one file (-o, default sable-<pid>.sabledump):
                     its counters, every thread's stack, its tasks, and its heap with the
                     objects that keep the most alive (under SABLE_CHECK_LEAKS)
          analyze    what a dump holds: the threads and their stacks, the task tree, the
                     heap by type and its largest retainers

        The program must run with SABLE_DIAGNOSTICS=1: it then listens on a local socket (a
        named pipe on Windows) named for its pid, which only its user can reach. Counting
        retains, releases and bytes starts with the first 'counters'. Not on WASI.
        """;

    public override int Run(IReadOnlyList<string> arguments) {
        if (arguments is ["analyze", var path]) {
            if (!File.Exists(path)) {
                Console.Error.WriteLine($"sable diag: there is no dump {path}");
                return 1;
            }

            return Analyze(File.ReadAllText(path));
        }

        if (arguments.Count < 2 || !long.TryParse(arguments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) {
            return BadUsage();
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var retained = arguments is [_, _, .., "--retained"];
        var allThreads = arguments is [_, _, .., "--all-threads"];
        for (var i = 2; i < arguments.Count - (retained || allThreads ? 1 : 0); i += 2) {
            if (i + 1 >= arguments.Count || arguments[i] is not ("--refresh" or "--duration" or "--interval" or "-o" or "--sample-every" or "--samples")) {
                return BadUsage();
            }

            options[arguments[i]] = arguments[i + 1];
        }

        double Seconds(string option, double otherwise) =>
            options.TryGetValue(option, out var text) ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) : otherwise;

        try {
            switch (arguments[0]) {
                case "counters" when !retained && !allThreads && options.Keys.All(static k => k == "--refresh"):
                    return Counters(pid, options.ContainsKey("--refresh") ? Seconds("--refresh", 1) : null);
                case "trace" when !retained && !options.ContainsKey("--refresh"):
                    return Trace(pid, Seconds("--duration", 10), Seconds("--interval", 1), options.GetValueOrDefault("-o") ?? $"sable-trace-{pid}.json",
                        Seconds("--sample-every", 10), options.GetValueOrDefault("--samples") ?? $"sable-trace-{pid}.speedscope.json", allThreads);
                case "heap" when options.Count == 0 && !allThreads:
                    return Heap(pid, retained);
                case "tasks" when options.Count == 0 && !retained && !allThreads:
                    return Tasks(pid);
                case "dump" when !retained && !allThreads && options.Keys.All(static k => k == "-o"):
                    return Dump(pid, options.GetValueOrDefault("-o") ?? $"sable-{pid}.sabledump");
                default:
                    return BadUsage();
            }
        } catch (DiagnosticsUnavailableException e) {
            Console.Error.WriteLine($"sable diag: {e.Message}");
            return 1;
        } catch (FormatException) {
            return BadUsage();
        }
    }

    static int Counters(long pid, double? refresh) {
        while (true) {
            var counters = DiagnosticsClient.ParseCounters(DiagnosticsClient.Ask(pid, "counters"));
            Console.WriteLine($"Sable program {pid}");
            foreach (var (name, value) in counters.Where(static c => !c.Name.StartsWith("clock.", StringComparison.Ordinal))) {
                Console.WriteLine($"    {name,-32} {value.ToString("N0", CultureInfo.InvariantCulture),20}");
            }

            if (refresh is not { } seconds) {
                return 0;
            }

            Console.WriteLine();
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }
    }

    static int Trace(long pid, double duration, double interval, string output, double sampleEvery, string samplesOutput, bool allThreads) {
        var microseconds = (long)Math.Round(sampleEvery * 1000);
        _ = DiagnosticsClient.Ask(pid, microseconds > 0 ? $"trace-start {microseconds}" : "trace-start");
        var samples = new List<(double, IReadOnlyList<(string, long)>)>();
        var clock = Stopwatch.StartNew();
        Console.Error.WriteLine($"sable diag: tracing {pid} for {duration.ToString(CultureInfo.InvariantCulture)}s");
        while (true) {
            var counters = DiagnosticsClient.ParseCounters(DiagnosticsClient.Ask(pid, "counters"));
            var time = counters.FirstOrDefault(static c => c.Name == "clock.microseconds").Value;
            samples.Add((time, [..counters.Where(static c => !c.Name.StartsWith("clock.", StringComparison.Ordinal))]));
            var left = duration - clock.Elapsed.TotalSeconds;
            if (left <= 0) {
                break;
            }

            Thread.Sleep(TimeSpan.FromSeconds(Math.Min(interval, left)));
        }

        var answer = DiagnosticsClient.Ask(pid, "trace-stop");
        File.WriteAllText(output, DiagnosticsClient.TraceFile(pid, answer, samples));
        var events = answer.Split('\n').Count(static l => l.StartsWith('{'));
        Console.Error.WriteLine($"sable diag: {events} event(s) and {samples.Count} sample(s) of the counters written to {output}");
        if (microseconds > 0) {
            var stacks = TraceSamples.Parse(answer);
            File.WriteAllText(samplesOutput, stacks.Speedscope(pid, microseconds, allThreads));
            var working = allThreads ? stacks.Samples.Count : stacks.Samples.Count(sample => !stacks.IsWaiting(sample));
            Console.Error.WriteLine($"sable diag: {working} sample(s) of the threads' stacks written to {samplesOutput}{(allThreads ? "" : $" ({stacks.Samples.Count - working} of threads waiting left out)")}");
        }

        return 0;
    }

    /// <summary>A task as the program says it: its number, its parent's, what it does, the task it waits for, whether cancelled, and its calls.</summary>
    public sealed record TaskLine(long Number, long Parent, string State, long WaitsFor, bool Cancelled, List<(string Function, long Await)> Calls);

    /// <summary>The endpoint's "tasks" answer (runtime/tasks.c's task_write), read.</summary>
    public static List<TaskLine> ParseTasks(string answer) {
        var tasks = new List<TaskLine>();
        foreach (var line in answer.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            switch (line.Split('\t')) {
                case ["task", var number, var parent, var state, var waits, var cancelled]:
                    tasks.Add(new(long.Parse(number, CultureInfo.InvariantCulture), long.Parse(parent, CultureInfo.InvariantCulture), state,
                        long.Parse(waits, CultureInfo.InvariantCulture), cancelled == "1", []));
                    break;
                case ["call", var number, var function, var at] when tasks.Count > 0 && tasks[^1].Number == long.Parse(number, CultureInfo.InvariantCulture):
                    tasks[^1].Calls.Add((function, long.Parse(at, CultureInfo.InvariantCulture)));
                    break;
            }
        }

        return tasks;
    }

    static int Tasks(long pid) {
        WriteTasks(ParseTasks(DiagnosticsClient.Ask(pid, "tasks")));
        return 0;
    }

    static void WriteTasks(List<TaskLine> tasks) {
        string Name(long number) => number == -1 ? "main" : $"task {number}";
        void Write(TaskLine task, int depth) {
            var indent = new string(' ', 2 * depth);
            var waits = task.WaitsFor == -2 ? "" : $" on {Name(task.WaitsFor)}";
            Console.WriteLine($"{indent}{Name(task.Number)}: {task.State}{waits}{(task.Cancelled ? ", cancelled" : "")}");
            foreach (var (function, at) in task.Calls) {
                Console.WriteLine($"{indent}    {function}{(at > 0 ? $", at await {at}" : "")}");
            }

            foreach (var child in tasks.Where(t => t.Parent == task.Number && t.Number != task.Number)) {
                Write(child, depth + 1);
            }
        }

        var numbers = tasks.Select(static t => t.Number).ToHashSet();
        foreach (var root in tasks.Where(t => t.Parent == -2 || !numbers.Contains(t.Parent))) {
            Write(root, 0);
        }

        Console.WriteLine($"{tasks.Count} task(s) alive");
    }

    /// <summary>The sections of a dump, in the order they are written: each the endpoint's answer to the command of its name.</summary>
    static readonly string[] DumpSections = ["counters", "threads", "tasks", "heap-retained"];

    /// <summary>
    ///     A dump: "sable-dump 1", the pid, and for each section a line
    ///     "== name" and the program's answer to that command, as it gave it.
    /// </summary>
    static int Dump(long pid, string output) {
        var text = new System.Text.StringBuilder();
        text.Append("sable-dump 1\n").Append(CultureInfo.InvariantCulture, $"pid {pid}\n").Append(CultureInfo.InvariantCulture, $"time {DateTimeOffset.UtcNow:O}\n");
        foreach (var section in DumpSections) {
            var answer = DiagnosticsClient.Ask(pid, section);
            text.Append("== ").Append(section).Append('\n').Append(answer);
            if (answer.Length > 0 && answer[^1] != '\n') {
                text.Append('\n');
            }
        }

        File.WriteAllText(output, text.ToString());
        Console.Error.WriteLine($"sable diag: program {pid} dumped to {output}; read it with 'sable diag analyze {output}'");
        return 0;
    }

    /// <summary>A dump's sections, by name.</summary>
    public static Dictionary<string, string> ParseDump(string dump) {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = dump.Split('\n');
        if (lines.Length == 0 || lines[0] != "sable-dump 1") {
            throw new FormatException("not a Sable dump: it does not start with 'sable-dump 1'");
        }

        string? current = null;
        var body = new System.Text.StringBuilder();
        foreach (var line in lines.Skip(1)) {
            if (line.StartsWith("== ", StringComparison.Ordinal)) {
                if (current is not null) {
                    sections[current] = body.ToString();
                }

                current = line[3..];
                body.Clear();
            } else if (current is null) {
                if (line.Split(' ', 2) is [var key, var value]) {
                    sections["." + key] = value;
                }
            } else {
                body.Append(line).Append('\n');
            }
        }

        if (current is not null) {
            sections[current] = body.ToString();
        }

        return sections;
    }

    static int Analyze(string dump) {
        Dictionary<string, string> sections;
        try {
            sections = ParseDump(dump);
        } catch (FormatException e) {
            Console.Error.WriteLine($"sable diag: {e.Message}");
            return 1;
        }

        Console.WriteLine($"Sable program {sections.GetValueOrDefault(".pid", "?")}, dumped {sections.GetValueOrDefault(".time", "?")}");
        Console.WriteLine();
        Console.WriteLine("Counters");
        foreach (var (name, value) in DiagnosticsClient.ParseCounters(sections.GetValueOrDefault("counters", "")).Where(static c => !c.Name.StartsWith("clock.", StringComparison.Ordinal))) {
            Console.WriteLine($"    {name,-32} {value.ToString("N0", CultureInfo.InvariantCulture),20}");
        }

        Console.WriteLine();
        Console.WriteLine("Threads");
        foreach (var line in sections.GetValueOrDefault("threads", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            switch (line.Split('\t', 2)) {
                case ["thread", var number]:
                    Console.WriteLine($"  thread {number}");
                    break;
                case ["frame", var frame]:
                    Console.WriteLine($"      {frame}");
                    break;
            }
        }

        Console.WriteLine();
        Console.WriteLine("Tasks");
        WriteTasks(ParseTasks(sections.GetValueOrDefault("tasks", "")));
        Console.WriteLine();
        Console.WriteLine("Heap");
        WriteHeap(sections.GetValueOrDefault("heap-retained", ""));
        return 0;
    }

    static int Heap(long pid, bool retained) {
        var answer = DiagnosticsClient.Ask(pid, retained ? "heap-retained" : "heap");
        if (answer.StartsWith("unavailable", StringComparison.Ordinal)) {
            Console.Error.WriteLine($"sable diag: program {pid} keeps no list of its objects: run it with SABLE_CHECK_LEAKS=1 too");
            return 1;
        }

        WriteHeap(answer);
        return 0;
    }

    static void WriteHeap(string answer) {
        if (answer.StartsWith("unavailable", StringComparison.Ordinal)) {
            Console.WriteLine("    no list of the objects: the program ran without SABLE_CHECK_LEAKS");
            return;
        }

        var lines = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static l => l.Split('\t')).ToList();
        var bytes = lines.Where(static p => p is ["bytes", _, _]).ToDictionary(static p => p[1], static p => long.Parse(p[2], CultureInfo.InvariantCulture), StringComparer.Ordinal);
        long total = 0, totalBytes = 0;
        Console.WriteLine($"{"objects",12}  {"bytes",14}  type");
        foreach (var parts in lines.Where(static p => p is ["type", _, _])) {
            var size = bytes.GetValueOrDefault(parts[2]);
            Console.WriteLine($"{parts[1],12}  {size.ToString("N0", CultureInfo.InvariantCulture),14}  {parts[2]}");
            total += long.Parse(parts[1], CultureInfo.InvariantCulture);
            totalBytes += size;
        }

        Console.WriteLine($"{total,12}  {totalBytes.ToString("N0", CultureInfo.InvariantCulture),14}  in all");
        var retainers = lines.Where(static p => p.Length >= 5 && p[0] == "retainer").ToList();
        if (retainers.Count > 0) {
            Console.WriteLine();
            Console.WriteLine($"{"retained",14}  {"own",10}  the objects that keep the most alive, and the way to each");
            foreach (var parts in retainers) {
                var path = string.Join(" -> ", parts.Skip(3).Chunk(2).Select(static step => step.Length == 2 && step[1].Length > 0 ? $"{step[0]}.{step[1]}" : step[0]));
                Console.WriteLine($"{long.Parse(parts[1], CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture),14}  {long.Parse(parts[2], CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture),10}  {path}");
            }
        }
    }
}
