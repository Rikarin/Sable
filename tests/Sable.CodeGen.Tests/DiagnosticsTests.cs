using System.Diagnostics;
using System.Text.Json;
using Sable.Driver;
using Sable.Driver.Commands;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The runtime's diagnostics (#244): a watch of the heap and the cycles it
///     finds, native and interpreted alike; and a running program's endpoint,
///     which <c>sable diag</c> reads counters, events and the heap from.
/// </summary>
[Native]
public sealed class DiagnosticsTests {
    /// <summary>
    ///     A deliberate cycle is reported with its types and the fields that
    ///     make it, the reference back to the first object made suggested to
    ///     be weak; the program with that reference weak reports none.
    /// </summary>
    [Fact]
    public void AWatchReportsTheCycleItsBodyLeftAndTheFixedProgramNone() {
        const string Program = """
            module Test

            import Sable.Diagnostics

            class Document {
                var pages: Page[>..] = []
            }

            class Page {
                var document: Document? = none
            }

            class FixedDocument {
                var pages: FixedPage[>..] = []
            }

            class FixedPage {
                weak var document: FixedDocument? = none
            }

            @main
            fn main() {
                var kept: Document? = none
                let leaky = Heap.watch {
                    let document = Document()
                    let page = Page()
                    document.pages.append(page)
                    page.document = document
                    kept = document
                }

                for type in leaky.types {
                    print("\(type.count) \(type.name)")
                }

                for cycle in leaky.cycles {
                    print(cycle.description())
                    print(cycle.suggested!.description())
                }

                kept!.pages = []
                let fixed = Heap.watch {
                    let document = FixedDocument()
                    let page = FixedPage()
                    document.pages.append(page)
                    page.document = document
                }

                print(fixed.description())
            }
            """;
        Assert.Equal(
            """
            1 Test.Document
            1 Test.Page
            1 [Test.Page]
            Test.Document.pages -> [Test.Page] -> Test.Page.document -> Test.Document
            Test.Page.document
            nothing outlived what was watched

            """,
            AssertAgree(Program).Stdout
        );
    }

    /// <summary>
    ///     A program run with SABLE_DIAGNOSTICS listens for the tool: its
    ///     counters, the events written while it is traced, and its objects
    ///     by type. The test opens each gate in turn — the program waits on
    ///     its input — so nothing depends on how long anything takes.
    /// </summary>
    [Fact]
    public async Task TheEndpointAnswersCountersEventsAndTheHeap() {
        if (!CanBuild) {
            return;
        }

        const string Program = """
            module Server

            import Sable.Diagnostics

            let source = EventSource("Test.Server")

            class Session {
                var id: Int = 0
            }

            @main
            fn main() {
                var sessions: Session[>..] = []
                print("ready")
                while let line = Runtime.readLine() {
                    if line == "quit" {
                        break
                    }

                    source.write("Request", [KeyValue("line", line), KeyValue("length", line.count), KeyValue("ratio", 0.5), KeyValue("ok", true)])
                    sessions.append(Session())
                    print("served \(line)")
                }
            }
            """;
        var result = Pipeline.Compile(new SourceText(Program, "test.sb"));
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var executable = Platform.Executable(Path.Combine(Path.GetTempPath(), $"sable-test-{Guid.NewGuid():N}"));
        var trace = Path.Combine(Path.GetTempPath(), $"sable-trace-{Guid.NewGuid():N}.json");
        try {
            var build = NativeBuild.Build(result.LlvmIr!, executable, optimise: false);
            Assert.True(build.Succeeded, build.Output);
            var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true }.Utf8();
            start.Environment["SABLE_DIAGNOSTICS"] = "1";
            start.Environment["SABLE_CHECK_LEAKS"] = "1";
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            try {
                Assert.Equal("ready", process.StandardOutput.ReadLine());
                var pid = (long)process.Id;

                var counters = DiagnosticsClient.ParseCounters(DiagnosticsClient.Ask(pid, "counters")).ToDictionary(static c => c.Name, static c => c.Value);
                Assert.True(counters["memory.allocations"] > 0, string.Join(", ", counters));
                Assert.True(counters["memory.live_objects"] > 0);
                Assert.True(counters["memory.resident_bytes"] > 0);
                Assert.True(counters["memory.peak_resident_bytes"] > 0);
                Assert.True(counters.ContainsKey("tasks.spawned") && counters.ContainsKey("tasks.queued") && counters.ContainsKey("clock.microseconds"));

                // Nothing is kept before the trace starts, and each event after.
                Serve(process, "before");
                Assert.Equal("ok\n", DiagnosticsClient.Ask(pid, "trace-start"));
                Serve(process, "one");
                Serve(process, "a \"quoted\"\tline");
                var events = DiagnosticsClient.Ask(pid, "trace-stop").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(2, events.Length);
                using (var first = JsonDocument.Parse(events[0])) {
                    var root = first.RootElement;
                    Assert.Equal("i", root.GetProperty("ph").GetString());
                    Assert.Equal("Test.Server", root.GetProperty("cat").GetString());
                    Assert.Equal("Request", root.GetProperty("name").GetString());
                    Assert.Equal(pid, root.GetProperty("pid").GetInt64());
                    Assert.Equal("one", root.GetProperty("args").GetProperty("line").GetString());
                    Assert.Equal(3, root.GetProperty("args").GetProperty("length").GetInt64());
                    Assert.Equal(0.5, root.GetProperty("args").GetProperty("ratio").GetDouble());
                    Assert.True(root.GetProperty("args").GetProperty("ok").GetBoolean());
                }

                using (var second = JsonDocument.Parse(events[1])) {
                    Assert.Equal("a \"quoted\"\tline", second.RootElement.GetProperty("args").GetProperty("line").GetString());
                }

                // After the trace stops, nothing more is kept.
                Serve(process, "after");
                Assert.Equal("", DiagnosticsClient.Ask(pid, "trace-stop"));

                var heap = DiagnosticsClient.Ask(pid, "heap").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Contains("type\t4\tServer.Session", heap);
                Assert.Contains(heap, static l => l.StartsWith("bytes\tServer.Session\t", StringComparison.Ordinal));
                Assert.DoesNotContain(heap, static l => l.StartsWith("retainer\t", StringComparison.Ordinal));
                // The array of sessions keeps them: the way to it ends at it.
                var retained = DiagnosticsClient.Ask(pid, "heap-retained").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Contains(retained, static l => l.StartsWith("retainer\t", StringComparison.Ordinal) && l.EndsWith("\t[Server.Session]\t", StringComparison.Ordinal));
                Assert.Equal("unknown command\n", DiagnosticsClient.Ask(pid, "nonsense"));

                // The command: a trace of no time is one sample of the counters, in a Chrome trace file.
                Assert.Equal(0, new DiagCommand().Run(["trace", pid.ToString(), "--duration", "0", "-o", trace]));
                using (var file = JsonDocument.Parse(File.ReadAllText(trace))) {
                    var samples = file.RootElement.GetProperty("traceEvents").EnumerateArray().ToList();
                    var memory = Assert.Single(samples, static e => e.GetProperty("ph").GetString() == "C" && e.GetProperty("name").GetString() == "memory");
                    Assert.True(memory.GetProperty("args").GetProperty("live_objects").GetInt64() > 0);
                }

                Assert.Equal(0, new DiagCommand().Run(["counters", pid.ToString()]));
                Assert.Equal(0, new DiagCommand().Run(["heap", pid.ToString()]));
                Assert.Equal(0, new DiagCommand().Run(["heap", pid.ToString(), "--retained"]));
                Assert.Equal(2, new DiagCommand().Run(["counters", pid.ToString(), "--retained"]));
                Assert.Equal(2, new DiagCommand().Run(["counters", pid.ToString(), "--duration", "1"]));
            } finally {
                process.StandardInput.WriteLine("quit");
                process.StandardInput.Close();
                Assert.True(process.WaitForExit(ChildProcess.ProgramLimit), "the program did not end");
            }

            Assert.Equal(0, process.ExitCode);
            Assert.Equal("", await errors);

            // Gone, it listens no more.
            Assert.Throws<DiagnosticsUnavailableException>(() => DiagnosticsClient.Ask(process.Id, "counters", timeoutMilliseconds: 100));
            Assert.Equal(1, new DiagCommand().Run(["counters", process.Id.ToString()]));
        } finally {
            Platform.DeleteExecutable(executable);
            File.Delete(trace);
        }
    }

    /// <summary>
    ///     The tasks of a running program, as a tree: a task waiting on a
    ///     gate, with the call it waits in, under the main task, and one it
    ///     spawned that waits for a sleeper. The test asks again a bounded
    ///     number of times until the tasks have reached their awaits, which
    ///     the pool's threads do in their own time.
    /// </summary>
    [Fact]
    public async Task TheEndpointListsTheTasksAndWhatEachAwaits() {
        if (!CanBuild) {
            return;
        }

        const string Program = """
            module Tasks

            import Sable.Concurrency

            fn waitFor(_ gate: Oneshot<Int>) async -> Int {
                return (await gate.receive()) ?? 0
            }

            @main
            fn main() async {
                let gate = Oneshot<Int>()
                let waiting = Task.spawn {
                    let inner = Task.spawn { await waitFor(gate) }
                    return await inner.value
                }

                print("ready")
                _ = Runtime.readLine()
                _ = gate.send(7)
                print(await waiting.value)
            }
            """;
        var result = Pipeline.Compile(new SourceText(Program, "test.sb"));
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var executable = Platform.Executable(Path.Combine(Path.GetTempPath(), $"sable-test-{Guid.NewGuid():N}"));
        try {
            Assert.True(NativeBuild.Build(result.LlvmIr!, executable, optimise: false) is { Succeeded: true });
            var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true }.Utf8();
            start.Environment["SABLE_DIAGNOSTICS"] = "1";
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            try {
                Assert.Equal("ready", process.StandardOutput.ReadLine());
                List<DiagCommand.TaskLine> tasks = [];
                for (var attempt = 0; attempt < 200; attempt++) {
                    tasks = DiagCommand.ParseTasks(DiagnosticsClient.Ask(process.Id, "tasks"));
                    if (tasks.Count(static t => t.State.StartsWith("waiting", StringComparison.Ordinal)) == 2) {
                        break;
                    }

                    await Task.Delay(50);
                }

                var main = Assert.Single(tasks, static t => t.Number == -1);
                Assert.Equal(-2, main.Parent);
                var outer = Assert.Single(tasks, static t => t.Parent == -1);
                Assert.Equal("waiting for a task", outer.State);
                var inner = Assert.Single(tasks, t => t.Parent == outer.Number);
                Assert.Equal(inner.Number, outer.WaitsFor);
                Assert.Equal("waiting to be woken", inner.State);
                Assert.Contains(inner.Calls, static c => c.Function.StartsWith("Tasks.waitFor", StringComparison.Ordinal) && c.Await > 0);
                Assert.Equal(0, new DiagCommand().Run(["tasks", process.Id.ToString()]));

                // A dump holds it all, and is read again.
                var dump = Path.Combine(Path.GetTempPath(), $"sable-{Guid.NewGuid():N}.sabledump");
                try {
                    Assert.Equal(0, new DiagCommand().Run(["dump", process.Id.ToString(), "-o", dump]));
                    var sections = DiagCommand.ParseDump(File.ReadAllText(dump));
                    Assert.Equal(process.Id.ToString(), sections[".pid"]);
                    Assert.Contains("memory.allocations ", sections["counters"], StringComparison.Ordinal);
                    Assert.Contains("thread\t0\nframe\t", sections["threads"], StringComparison.Ordinal);
                    Assert.Equal(3, DiagCommand.ParseTasks(sections["tasks"]).Count);
                    Assert.StartsWith("unavailable", sections["heap-retained"], StringComparison.Ordinal);
                    Assert.Equal(0, new DiagCommand().Run(["analyze", dump]));
                } finally {
                    File.Delete(dump);
                }

                Assert.Equal(1, new DiagCommand().Run(["analyze", dump]));
            } finally {
                process.StandardInput.WriteLine();
                process.StandardInput.Close();
                Assert.True(process.WaitForExit(ChildProcess.ProgramLimit), "the program did not end");
            }

            Assert.Equal("7", (await process.StandardOutput.ReadToEndAsync()).Trim());
            Assert.Equal("", await errors);
        } finally {
            Platform.DeleteExecutable(executable);
        }
    }

    /// <summary>
    ///     A trace with samples finds where a busy program spends its time: the
    ///     function it spins in is at the top of its thread's stack. The
    ///     samples are taken by the program's own clock; the test asks again,
    ///     a bounded number of times, until one has landed there.
    /// </summary>
    [Fact]
    public async Task ATraceSamplesWhereTheProgramSpendsItsTime() {
        if (!CanBuild) {
            return;
        }

        const string Program = """
            module Busy

            import Sable.Concurrency

            @inline(never)
            fn churn(_ seed: Int) -> Int {
                var x = seed
                for i in 0..<10_000 {
                    x = (x &* 6364136223846793005 &+ i) ^ (x >> 7)
                }

                return x
            }

            @main
            fn main() {
                let stop = Atomic<Bool>(false)
                let reader = Thread.spawn {
                    _ = Runtime.readLine()
                    stop.store(true)
                }

                print("ready")
                var total = 0
                var round = 0
                while !stop.load() {
                    total = total ^ churn(round)
                    round += 1
                }

                reader.join()
                print(round > 0)
            }
            """;
        var result = Pipeline.Compile(new SourceText(Program, "test.sb"));
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var executable = Platform.Executable(Path.Combine(Path.GetTempPath(), $"sable-test-{Guid.NewGuid():N}"));
        var output = Path.Combine(Path.GetTempPath(), $"sable-trace-{Guid.NewGuid():N}");
        try {
            Assert.True(NativeBuild.Build(result.LlvmIr!, executable, optimise: false, debug: true) is { Succeeded: true });
            var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true }.Utf8();
            start.Environment["SABLE_DIAGNOSTICS"] = "1";
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            try {
                Assert.Equal("ready", process.StandardOutput.ReadLine());
                TraceSamples samples = new(new Dictionary<string, string>(), []);
                for (var attempt = 0; attempt < 20; attempt++) {
                    Assert.Equal("ok\n", DiagnosticsClient.Ask(process.Id, "trace-start 1000"));
                    await Task.Delay(200);
                    samples = TraceSamples.Parse(DiagnosticsClient.Ask(process.Id, "trace-stop"));
                    if (samples.Samples.Any(s => s.Frames.Count > 0 && samples.Frames.GetValueOrDefault(s.Frames[0], "").Contains("churn", StringComparison.Ordinal))) {
                        break;
                    }
                }

                Assert.True(samples.Samples.Count > 0, "no samples");
                Assert.Contains(samples.Samples, s => s.Frames.Count > 0 && samples.Frames.GetValueOrDefault(s.Frames[0], "").Contains("churn", StringComparison.Ordinal));

                // The command writes them as speedscope's file, every frame named.
                Assert.Equal(0, new DiagCommand().Run(["trace", process.Id.ToString(), "--duration", "0", "--sample-every", "1", "-o", output + ".json", "--samples", output + ".speedscope.json"]));
                using var file = JsonDocument.Parse(File.ReadAllText(output + ".speedscope.json"));
                Assert.Equal("sampled", file.RootElement.GetProperty("profiles")[0].GetProperty("type").GetString());
            } finally {
                process.StandardInput.WriteLine();
                process.StandardInput.Close();
                Assert.True(process.WaitForExit(ChildProcess.ProgramLimit), "the program did not end");
            }

            Assert.Equal("true", (await process.StandardOutput.ReadToEndAsync()).Trim());
            Assert.Equal("", await errors);
        } finally {
            Platform.DeleteExecutable(executable);
            File.Delete(output + ".json");
            File.Delete(output + ".speedscope.json");
        }
    }

    /// <summary>A speedscope file of samples: each stack from its outermost frame, named, weighing the interval.</summary>
    [Fact]
    public void SamplesAreWrittenForSpeedscope() {
        var samples = TraceSamples.Parse("frame\ta\tmain\nframe\tb\tchurn\nsample\t10\tb\ta\nsample\t20\ta\n");
        using var file = JsonDocument.Parse(samples.Speedscope(7, 1000));
        var frames = file.RootElement.GetProperty("shared").GetProperty("frames").EnumerateArray().Select(static f => f.GetProperty("name").GetString()).ToList();
        var profile = file.RootElement.GetProperty("profiles")[0];
        var stacks = profile.GetProperty("samples").EnumerateArray().Select(s => s.EnumerateArray().Select(i => frames[i.GetInt32()]).ToList()).ToList();
        Assert.Equal([["main", "churn"], ["main"]], stacks);
        Assert.Equal([1000, 1000], profile.GetProperty("weights").EnumerateArray().Select(static w => w.GetInt64()));
        Assert.Equal(10, profile.GetProperty("startValue").GetInt64());
        Assert.Equal(20, profile.GetProperty("endValue").GetInt64());

        // A thread waiting is left out, unless asked for.
        var waiting = TraceSamples.Parse("frame\ta\tworker_main + 12\nframe\tc\tpthread_cond_wait + 529\nframe\td\t0x7f42\nsample\t10\td\tc\ta\nsample\t11\ta\n");
        Assert.True(waiting.IsWaiting(waiting.Samples[0]));
        Assert.False(waiting.IsWaiting(waiting.Samples[1]));
        using var some = JsonDocument.Parse(waiting.Speedscope(7, 1000));
        Assert.Equal(1, some.RootElement.GetProperty("profiles")[0].GetProperty("samples").GetArrayLength());
        using var all = JsonDocument.Parse(waiting.Speedscope(7, 1000, waiting: true));
        Assert.Equal(2, all.RootElement.GetProperty("profiles")[0].GetProperty("samples").GetArrayLength());
    }

    // A line served: written to the program, and its answer read.
    static void Serve(Process process, string line) {
        process.StandardInput.WriteLine(line);
        process.StandardInput.Flush();
        Assert.Equal($"served {line}", process.StandardOutput.ReadLine());
    }

    /// <summary>The trace file holds the events as they came, and each sample of the counters as counter events grouped by what they count.</summary>
    [Fact]
    public void ATraceFileIsChromesFormat() {
        var events = """
            {"ph":"i","s":"t","ts":10.5,"pid":7,"tid":0,"cat":"S","name":"E","args":{}}

            """;
        IReadOnlyList<(string, long)> counters = [("memory.allocations", 3), ("memory.live_objects", 2), ("tasks.spawned", 1)];
        using var file = JsonDocument.Parse(DiagnosticsClient.TraceFile(7, events, [(20, counters)]));
        var all = file.RootElement.GetProperty("traceEvents").EnumerateArray().ToList();
        Assert.Equal(3, all.Count);
        Assert.Equal("E", all[0].GetProperty("name").GetString());
        Assert.Equal("memory", all[1].GetProperty("name").GetString());
        Assert.Equal(2, all[1].GetProperty("args").GetProperty("live_objects").GetInt64());
        Assert.Equal(20, all[2].GetProperty("ts").GetDouble());
        Assert.Equal(1, all[2].GetProperty("args").GetProperty("spawned").GetInt64());
        Assert.Equal("ms", file.RootElement.GetProperty("displayTimeUnit").GetString());
    }
}
