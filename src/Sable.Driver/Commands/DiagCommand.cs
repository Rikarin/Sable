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
               sable diag heap <pid>

          counters   the program's counters: memory (allocations, objects alive, bytes, retains
                     and releases, the memory it holds) and tasks (spawned, alive, queued,
                     workers, stolen); once, or again every --refresh seconds until Ctrl+C
          trace      the events its EventSources write for --duration seconds (default 10),
                     with its counters every --interval seconds (default 1), into a Chrome
                     trace file (-o, default sable-trace-<pid>.json) that Perfetto,
                     chrome://tracing and speedscope open
          heap       the objects alive by type, the most first; the program must run with
                     SABLE_CHECK_LEAKS set too, which keeps them

        The program must run with SABLE_DIAGNOSTICS=1: it then listens on a local socket (a
        named pipe on Windows) named for its pid, which only its user can reach. Counting
        retains, releases and bytes starts with the first 'counters'. Not on WASI.
        """;

    public override int Run(IReadOnlyList<string> arguments) {
        if (arguments.Count < 2 || !long.TryParse(arguments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) {
            return BadUsage();
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < arguments.Count; i += 2) {
            if (i + 1 >= arguments.Count || arguments[i] is not ("--refresh" or "--duration" or "--interval" or "-o")) {
                return BadUsage();
            }

            options[arguments[i]] = arguments[i + 1];
        }

        double Seconds(string option, double otherwise) =>
            options.TryGetValue(option, out var text) ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) : otherwise;

        try {
            switch (arguments[0]) {
                case "counters" when options.Keys.All(static k => k == "--refresh"):
                    return Counters(pid, options.ContainsKey("--refresh") ? Seconds("--refresh", 1) : null);
                case "trace" when !options.ContainsKey("--refresh"):
                    return Trace(pid, Seconds("--duration", 10), Seconds("--interval", 1), options.GetValueOrDefault("-o") ?? $"sable-trace-{pid}.json");
                case "heap" when options.Count == 0:
                    return Heap(pid);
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

    static int Trace(long pid, double duration, double interval, string output) {
        _ = DiagnosticsClient.Ask(pid, "trace-start");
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

        var events = DiagnosticsClient.Ask(pid, "trace-stop");
        File.WriteAllText(output, DiagnosticsClient.TraceFile(pid, events, samples));
        Console.Error.WriteLine($"sable diag: {events.Count(static c => c == '\n')} event(s) and {samples.Count} sample(s) of the counters written to {output}");
        return 0;
    }

    static int Heap(long pid) {
        var answer = DiagnosticsClient.Ask(pid, "heap");
        if (answer.StartsWith("unavailable", StringComparison.Ordinal)) {
            Console.Error.WriteLine($"sable diag: program {pid} keeps no list of its objects: run it with SABLE_CHECK_LEAKS=1 too");
            return 1;
        }

        long total = 0;
        foreach (var line in answer.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            if (line.Split('\t') is ["type", var count, var name]) {
                Console.WriteLine($"{count,12}  {name}");
                total += long.Parse(count, CultureInfo.InvariantCulture);
            }
        }

        Console.WriteLine($"{total,12}  object(s) alive");
        return 0;
    }
}
