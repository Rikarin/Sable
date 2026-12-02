using System.Diagnostics;

namespace Sable.CodeGen.Tests;

/// <summary>
///     WebAssembly under WASI (runtime/platform_wasi.c): a program built for
///     <c>wasm32-wasi</c>, with wasi-libc's sysroot, and run by wasmtime —
///     one thread, so the executor runs every task on it and the blocking
///     pool's work runs where it is asked for; a trap ends the module as an
///     abort ends a process. And for <c>wasm32-wasip1-threads</c>, where the
///     executor's pool, the blocking pool and <c>Thread</c> are threads the
///     engine starts (wasi-threads), on the module's shared memory.
/// </summary>
/// <remarks>
///     Only where wasmtime is on the path and a WASI sysroot is found
///     (<see cref="NativeTarget.FindSysroot" />), as in CI's WASI job, which
///     sets <c>SABLE_WASI_TESTS=required</c> so that they cannot pass
///     vacuously there; elsewhere they do. Threads need a wasmtime that has
///     wasi-threads, which 47 took out: CI's is 46.
/// </remarks>
public sealed class WasiTests {
    const string Threads = "wasm32-wasip1-threads";
    const string Sockets = "wasm32-wasip2";

    static bool CanRun {
        get {
            var can = NativeBuild.IsAvailable() && NativeTarget.Of("wasm32-wasi").FindSysroot() is not null && DeviceRun.Wasmtime() is not null;
            // CI's WASI job sets it: there, not running is a failure.
            Assert.True(can || Environment.GetEnvironmentVariable("SABLE_WASI_TESTS") != "required", "SABLE_WASI_TESTS=required, but there is no clang, WASI sysroot or wasmtime");
            return can;
        }
    }

    [Theory]
    [InlineData("wasm32-wasi")]
    [InlineData(Threads)]
    [InlineData(Sockets)]
    public void AProgramRunsUnderWasmtime(string triple) {
        if (!CanRun) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(triple, """
            module Main

            class Box {
                var value: Int
                init(_ value: Int) { self.value = value }
            }

            fn main() {
                var numbers: Int[>..] = [3, 1, 4]
                numbers.append(1)
                let box = Box(numbers[0] + numbers.count)
                let words = ["pear", "plum"]
                print("\(box.value) \(words[1] == "plum") \(Platform.os) \(Platform.arch) \(Platform.pointerWidth)")
            }
            """);
        Assert.True(exitCode == 0, stderr);
        Assert.Equal("7 true wasi wasm32 32\n", stdout);
    }

    /// <summary>
    ///     A requirement past the first, called through an existential, and the
    ///     value in the existential's box: on wasm32 a witness table's entries
    ///     are 4 bytes apart and an object's header is 12 bytes, not 8 and 16
    ///     (#483, where SharedStoreTests called a witness from the wrong entry).
    /// </summary>
    [Theory]
    [InlineData("wasm32-wasi")]
    [InlineData(Threads)]
    public void AnExistentialCallsItsWitnessesAndReachesItsValue(string triple) {
        if (!CanRun) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(triple, """
            module Main

            final class Held {
                let n: Int
                init(_ n: Int) { self.n = n }
            }

            protocol Keeper {
                fn name() -> String
                mutating fn keep(_ held: Held)
                fn kept() -> Held?
            }

            struct Plain: Keeper {
                var held: Held?
                fn name() -> String { return "plain" }
                mutating fn keep(_ held: Held) { self.held = held }
                fn kept() -> Held? { return held }
            }

            final class Box {
                var keeper: any Keeper = Plain { held: none }
            }

            fn main() {
                var local: any Keeper = Plain { held: none }
                local.keep(Held(1))
                let box = Box()
                let empty = box.keeper.kept() == none
                box.keeper.keep(Held(2))
                print("\(local.name()) \(local.kept()!.n) \(empty) \(box.keeper.kept()!.n)")
            }
            """);
        Assert.True(exitCode == 0, stderr);
        Assert.Equal("plain 1 true 2\n", stdout);
    }

    /// <summary>Tasks, a sleep and blocking work: on the one thread, in the order a single executor runs them, or on WASI's threads.</summary>
    [Theory]
    [InlineData("wasm32-wasi")]
    [InlineData(Threads)]
    [InlineData(Sockets)]
    public void TasksRunOnTheOneThread(string triple) {
        if (!CanRun) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(triple, """
            module Main

            @main
            fn main() async {
                let slow = Task.spawn { () -> Int in
                    try? await Task.sleep(nanoseconds: 20_000_000)
                    return 2
                }
                let fast = Task.spawn { () -> Int in 1 }
                let blocked = await Task.blocking { () -> Int in 40 }
                print(await fast.value + await slow.value + blocked)
            }
            """);
        Assert.True(exitCode == 0, stderr);
        Assert.Equal("43\n", stdout);
    }

    [Theory]
    [InlineData("wasm32-wasi")]
    [InlineData(Threads)]
    [InlineData(Sockets)]
    public void ATrapEndsTheModuleAsAnAbortDoes(string triple) {
        if (!CanRun) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(triple, """
            module Main

            fn main() {
                let numbers = [1, 2, 3]
                print("before")
                print(numbers[numbers.count])
            }
            """);
        Assert.Equal("before\n", stdout);
        Assert.Contains("fatal error: array index out of range", stderr, StringComparison.Ordinal);
        // wasmtime exits as the system reports an abort: 134, and 3 on Windows.
        Assert.Equal(OperatingSystem.IsWindows() ? 3 : 134, exitCode);
    }

    /// <summary>
    ///     A thread of its own, the executor's pool (two workers, as the engine
    ///     tells wasi-libc of no processors) and the blocking pool: each on a
    ///     thread that is not the main one, all on the one memory.
    /// </summary>
    [Fact]
    public void ThreadsRunOnWasiThreads() {
        if (!CanRun) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(Threads, """
            module Main

            import Sable.Concurrency

            @main
            fn main() async {
                let main = Thread.current.id
                let spawned = Thread.spawn { () -> Int in Thread.current.id }.join()
                var tasks: Task<Int>[>..] = []
                for i in 0..<16 {
                    tasks.append(Task.spawn { () -> Int in i * i })
                }

                var sum = 0
                for task in tasks {
                    sum += await task.value
                }

                let blocked = await Task.blocking { () -> Int in Thread.current.id }
                print("\(sum) \(spawned != main) \(blocked != main)")
            }
            """, "SABLE_WORKERS=2");
        Assert.True(exitCode == 0, stderr);
        Assert.Equal("1240 true true\n", stdout);
    }

    /// <summary>
    ///     TCP over loopback on wasm32-wasip2 (wasi:sockets): a listener on a
    ///     port the engine's system chose, a client that connects to it on a
    ///     task of its own, and bytes both ways — each wait the reactor's,
    ///     on poll(). Preview 1 opens no socket, and says so.
    /// </summary>
    [Theory]
    [InlineData(Sockets, "2 3 4 | 127.0.0.1 true")]
    [InlineData("wasm32-wasi", "'127.0.0.1:0' is not supported here")]
    public void ATcpConnectionOverLoopback(string triple, string expected) {
        if (!CanRun) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(triple, """
            module Main

            import Sable.IO
            import Sable.Net

            fn echo(_ listener: TcpListener) async throws(IoError) {
                let connection = try await listener.accept()
                var reply: U8[>..] = []
                for b in try await connection.readAll() {
                    reply.append(b + 1)
                }

                try await connection.write(reply)
                connection.finishWriting()
            }

            @main
            fn main() async {
                do {
                    let listener = try TcpListener.bind(SocketAddress(.v4Loopback, port: 0))
                    let server = Task.spawn { try? await echo(listener) }
                    let stream = try await TcpStream.connect(SocketAddress(.v4Loopback, port: listener.port))
                    try await stream.write([1, 2, 3])
                    stream.finishWriting()
                    let got = try await stream.readAll()
                    _ = await server.value
                    print("\(got.map { $0.toString() }.joined(separator: " ")) | \(stream.peerAddress!.ip) \(stream.localAddress!.port > 0)")
                } catch {
                    print(error.description())
                }
            }
            """);
        Assert.True(exitCode == 0, stderr);
        Assert.Equal(expected + "\n", stdout);
    }

    /// <summary>
    ///     A datagram over loopback on wasm32-wasip2 (wasi:sockets' UDP),
    ///     received by a task that waited for it in the reactor, and cut to
    ///     what it asked for, which it is told. Preview 1 says Unsupported.
    /// </summary>
    [Theory]
    [InlineData(Sockets, "2 true true")]
    [InlineData("wasm32-wasi", "'127.0.0.1:0' is not supported here")]
    public void ADatagramOverLoopback(string triple, string expected) {
        if (!CanRun) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(triple, """
            module Main

            import Sable.IO
            import Sable.Net

            @main
            fn main() async {
                do {
                    let a = try UdpSocket.bind(SocketAddress(.v4Loopback, port: 0))
                    let b = try UdpSocket.bind(SocketAddress(.v4Loopback, port: 0))
                    let waiting = Task.spawn { try? await b.receive(upTo: 2) }
                    await Task.yield()
                    try await a.send([1, 2, 3], to: b.localAddress)
                    let got = (await waiting.value)!
                    print("\(got.bytes.count) \(got.isTruncated) \(got.source == a.localAddress)")
                } catch {
                    print(error.description())
                }
            }
            """);
        Assert.True(exitCode == 0, stderr);
        Assert.Equal(expected + "\n", stdout);
    }

    /// <summary>
    ///     What 'sable run' and 'sable test' tell wasmtime (DeviceRun): this
    ///     directory, the network, the variables, and threads only for the
    ///     target that has them. Checked without wasmtime.
    /// </summary>
    [Fact]
    public void WasmtimeIsGivenTheDirectoryTheNetworkAndThreadsWhereThereAreThem() {
        var plain = NativeTarget.Of("wasm32-wasi");
        Assert.True(plain.RunsOnDevice);
        Assert.Equal(
            ["run", "--dir=.", "-S", "inherit-network=y,allow-ip-name-lookup=y", "--env", "SABLE_WORKERS=2"],
            DeviceRun.WasmtimeArguments(plain, new Dictionary<string, string> { ["SABLE_WORKERS"] = "2" }));
        Assert.Equal(
            ["run", "--dir=.", "-S", "inherit-network=y,allow-ip-name-lookup=y", "-W", "threads=y,shared-memory=y", "-S", "threads=y"],
            DeviceRun.WasmtimeArguments(NativeTarget.Of(Threads), null));
    }

    static (string Stdout, string Stderr, int ExitCode) BuildAndRun(string triple, string source, params string[] environment) {
        var target = NativeTarget.Of(triple);
        var directory = Directory.CreateTempSubdirectory("sable-wasi-");
        try {
            var tree = SyntaxTree.Parse(new SourceText(source, "main.sb"), Pipeline.ParseOptionsFor(true, target));
            var result = Pipeline.Compile([tree], target: target);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));

            var module = Path.Combine(directory.FullName, "program.wasm");
            var build = NativeBuild.Build(result.LlvmIr!, module, NativeOptions.Of(true, false) with { Target = target });
            Assert.True(build.Succeeded, build.Output);

            // Threads are the engine's to start, on a shared memory, which wasmtime makes only when asked.
            var variables = environment.Select(static e => e.Split('=', 2)).ToDictionary(static e => e[0], static e => e[1]);
            var start = new ProcessStartInfo(DeviceRun.Wasmtime()!, [..DeviceRun.WasmtimeArguments(target, variables), module]) {
                RedirectStandardOutput = true, RedirectStandardError = true,
            }.Utf8();
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (stdout.Result, stderr, process.ExitCode);
        } finally {
            directory.Delete(true);
        }
    }
}
