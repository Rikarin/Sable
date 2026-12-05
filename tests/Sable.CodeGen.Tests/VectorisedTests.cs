using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>@vectorised</c>: a function compiled for AVX2 and AVX-512 too on
///     x86-64, unless it gives another function a vector, and what it gives
///     the same interpreted, natively, and natively told that the processor has
///     no more than AVX2 or than the baseline. (The AVX-512 build is chosen,
///     and so run, only on a processor that has it.)
/// </summary>
[Native]
public sealed class VectorisedTests {
    const string Source = """
        module V

        @vectorised
        fn least(_ xs: I32[:]) -> I32 {
            var lanes = SIMD<I32, 8>(repeating: I32.max)
            var i = 0
            while i + 8 <= xs.count {
                lanes = lanes.min(SIMD<I32, 8>.load(from: xs, at: i))
                i += 8
            }
            var found = lanes.reduceMin()
            while i < xs.count {
                found = found < xs[i] ? found : xs[i]
                i += 1
            }
            return found
        }

        @vectorised
        fn fill(_ xs: inout I32[>..], _ value: I32) {
            for i in 0..<xs.count { xs[i] = xs[i] &+ value }
        }

        @vectorised
        fn failing(_ x: Int) throws(Failure) -> Int {
            if x < 0 { throw Failure.Negative }
            return x * 2
        }

        enum Failure: Error { Negative }

        @inline(never)
        fn doubled(_ v: SIMD<I32, 8>) -> SIMD<I32, 8> => v &+ v

        @vectorised
        fn passing(_ xs: I32[:]) -> I32 => doubled(SIMD<I32, 8>.load(from: xs, at: 0)).reduceMax()

        @main
        fn main() {
            var xs: I32[>..] = []
            var x = 12345
            for i in 0..<100 {
                x = (x * 1103515245 + 12345) % 2147483648
                xs.append(I32(x % 20001) - 10000)
                print(least(xs))
                if i >= 8 { print(passing(xs)) }
            }
            fill(&xs, 5)
            print(least(xs))
            print(((try? failing(21)) ?? 0) + ((try? failing(-1)) ?? 100))
        }
        """;

    [Fact]
    public void OneThatPassesNoVectorIsCompiledForAvx2Too() {
        var ir = LlvmFor("x86_64-unknown-linux-gnu");
        Assert.Contains("sable.V.least$avx2\"", Simplified(ir));
        Assert.Contains("sable.V.fill$avx2\"", Simplified(ir));
        Assert.Contains("sable.V.failing$avx2\"", Simplified(ir));
        Assert.DoesNotContain("sable.V.passing$avx2\"", Simplified(ir));
        Assert.Contains("\"target-features\"=\"+avx2", ir);
        Assert.DoesNotContain("$avx2\"", LlvmFor("aarch64-unknown-linux-gnu"));
        // Under link-time optimisation the target's own features are kept, each once.
        var linked = NativeBuild.WithHostAttributes(ir, "\"target-cpu\"=\"x86-64\" \"target-features\"=\"+cx8,+sse2\"");
        Assert.Contains("attributes #9001 = { \"target-cpu\"=\"x86-64\" \"target-features\"=\"+avx2,+bmi,+bmi2,+popcnt,+cx8,+sse2\" }", linked);
        Assert.Contains("#9001 nounwind noinline", linked);
    }

    /// <summary>
    ///     The function of the plain name asks for AVX-512 (the runtime's bit 2)
    ///     before AVX2 (bit 1), and the baseline is what is left; the build for
    ///     AVX-512 has its features, and under link-time optimisation a group
    ///     of its own.
    /// </summary>
    [Fact]
    public void TheWidestBuildTheProcessorCanRunIsChosen() {
        var ir = LlvmFor("x86_64-unknown-linux-gnu");
        Assert.Contains("sable.V.least$avx512\"", Simplified(ir));
        Assert.Contains("\"target-features\"=\"+avx2,+bmi,+bmi2,+popcnt,+avx512f,+avx512vl,+avx512bw,+avx512dq\"", ir);
        var chooser = System.Text.RegularExpressions.Regex.Match(ir, @"^define [^\n]*@""sable\.V\.least[^$""]*""\([^\n]*\{\n(?:.*\n)*?\}", System.Text.RegularExpressions.RegexOptions.Multiline).Value;
        var widest = chooser.IndexOf("and i32 %features, 2", StringComparison.Ordinal);
        var wide = chooser.IndexOf("and i32 %features, 1", StringComparison.Ordinal);
        Assert.True(widest > 0 && wide > widest, chooser);
        Assert.Matches(@"br i1 %widest, label %avx512, label %narrower", chooser);
        Assert.Matches(@"br i1 %wide, label %avx2, label %baseline", chooser);
        Assert.DoesNotContain("$avx512\"", LlvmFor("aarch64-unknown-linux-gnu"));
        var linked = NativeBuild.WithHostAttributes(ir, "\"target-cpu\"=\"x86-64\" \"target-features\"=\"+cx8,+sse2\"");
        Assert.Contains("attributes #9002 = { \"target-cpu\"=\"x86-64\" \"target-features\"=\"+avx2,+bmi,+bmi2,+popcnt,+avx512f,+avx512vl,+avx512bw,+avx512dq,+cx8,+sse2\" }", linked);
        Assert.Contains("#9002 nounwind noinline", linked);
    }

    /// <summary>
    ///     <c>vector_bytes</c> is each build's own: 64 in the build for
    ///     AVX-512, 32 in AVX2's and 16 in the baseline's, by which the
    ///     library's array searches choose their steps.
    /// </summary>
    [Fact]
    public void EachBuildHasItsOwnVectorBytes() {
        const string source = """
            module W

            @main
            fn main() {
                var xs: I32[>..] = []
                for i in 0..<100 { xs.append(I32(i)) }
                print(xs.firstIndex(of: 99) ?? -1)
            }
            """;
        var target = NativeTarget.Of("x86_64-unknown-linux-gnu");
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"), Pipeline.ParseOptionsFor(true, target))], optimised: true, target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        string Body(string suffix) =>
            System.Text.RegularExpressions.Regex.Match(result.LlvmIr!, @"^define [^\n]*firstEqual[^\n]*\" + suffix + @"""\([^\n]*\{\n(?:.*\n)*?\}", System.Text.RegularExpressions.RegexOptions.Multiline).Value;
        Assert.Contains("add i64 0, 64", Body("$avx512"));
        Assert.Contains("add i64 0, 32", Body("$avx2"));
        Assert.Contains("add i64 0, 16", Body("$baseline"));
    }

    /// <summary>
    ///     With debug information, each variant has a subprogram of its own:
    ///     LLVM takes one attached to two functions for invalid and drops the
    ///     whole module's debug information, which a library's archive had
    ///     lost on x86-64 that way (#183).
    /// </summary>
    [Fact]
    public void EachVariantHasASubprogramOfItsOwn() {
        var directory = Directory.CreateTempSubdirectory("sable-vectorised-debug-");
        try {
            var target = NativeTarget.Of("x86_64-unknown-linux-gnu");
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(Source, "test.sb"), Pipeline.ParseOptionsFor(true, target))], directory.FullName, optimised: true, target: target);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var ir = result.LlvmIr!;
            var attached = System.Text.RegularExpressions.Regex.Matches(ir, @"^define [^\n]*@""sable\.V\.least[^""]*""\([^\n]*!dbg (![0-9]+) \{$", System.Text.RegularExpressions.RegexOptions.Multiline)
                .Select(static m => m.Groups[1].Value).ToList();
            Assert.Equal(3, attached.Count);
            Assert.Equal(attached.Count, attached.Distinct().Count());

            if (!CanBuild) {
                return;
            }

            // What clang says of debug information it cannot use, it says as a warning.
            var objectPath = Path.Combine(directory.FullName, "test.o");
            var compiled = NativeObjects.CompileIr(ir, objectPath, NativeOptions.Of(true, true) with { Target = target, Lto = LtoMode.Off });
            Assert.True(compiled.Succeeded, compiled.Output);
            Assert.DoesNotContain("invalid debug info", compiled.Output, StringComparison.Ordinal);
            Assert.True(File.ReadAllBytes(objectPath).AsSpan().IndexOf(".debug_info"u8) >= 0, "the object has no DWARF");
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     A build for AVX2 or AVX-512 never calls a function compiled without
    ///     its features whose signature carries a vector of more than sixteen
    ///     bytes (or a mask), directly or through a function LLVM inlines into
    ///     it (<c>alwaysinline</c>): such a vector is in other registers on the
    ///     two sides of the call. It calls its own copies of those, optimised
    ///     or not (a debug build inlines the library's <c>@inline(always)</c>
    ///     functions only in LLVM, where they once passed 32-byte vectors from
    ///     AVX2 code to code without it, and LLVM 18 and 19 got Adler-32 wrong).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoBuildPassesAWideVectorToAFunctionWithoutItsFeatures(bool optimised) {
        const string source = """
            module C

            @inline(never)
            fn doubled(_ v: SIMD<I32, 8>) -> SIMD<I32, 8> => v &+ v

            @inline(never)
            fn masked(_ m: SIMDMask<4>, _ v: SIMD<I32, 4>, _ w: SIMD<I32, 4>) -> SIMD<I32, 4> => SIMD<I32, 4>.select(m, v, w)

            @inline(always)
            fn largest(_ xs: I32[:], _ at: Int) -> I32 => doubled(SIMD<I32, 8>.load(from: xs, at: at)).reduceMax()

            @inline(always)
            fn least(_ xs: I32[:]) -> I32 {
                let v = SIMD<I32, 4>.load(from: xs, at: 0)
                let w = SIMD<I32, 4>.load(from: xs, at: 4)
                return masked(v.lanesLess(than: w), v, w).reduceMin()
            }

            @vectorised
            fn summary(_ xs: I32[:]) -> I32 => largest(xs, 0) &+ largest(xs, 8) &+ least(xs)

            @main
            fn main() {
                var xs: I32[>..] = []
                for i in 0..<16 { xs.append(I32(i * 7 % 13)) }
                print(summary(xs))
            }
            """;
        var target = NativeTarget.Of("x86_64-unknown-linux-gnu");
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"), Pipeline.ParseOptionsFor(true, target))], optimised: optimised, target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var ir = result.LlvmIr!;
        // Optimised, the calls are summary's own, which gives a vector: it is built once.
        Assert.Equal(!optimised, ir.Contains("C.summary$avx2", StringComparison.Ordinal));
        var functions = Defined(ir);
        var crossings = new List<string>();
        foreach (var (name, function) in functions.Where(static f => f.Value.Features is not null)) {
            var seen = new HashSet<string> { name };
            var work = new Stack<string>([name]);
            while (work.TryPop(out var caller)) {
                foreach (var callee in functions[caller].Calls.Where(functions.ContainsKey)) {
                    var called = functions[callee];
                    if (called.Features != function.Features && called.WideSignature) {
                        crossings.Add($"{name} -> {caller} -> {callee}");
                    }

                    if (called.AlwaysInline && seen.Add(callee)) {
                        work.Push(callee);
                    }
                }
            }
        }

        Assert.Empty(crossings);
        if (CanBuild) {
            var expected = AssertAgree(source).Stdout;
            Assert.Equal(expected, BuildAndRun(source).Stdout);
            Assert.Equal(expected, BuildAndRun(source, environment: new Dictionary<string, string> { ["SABLE_PORTABLE"] = "avx2" }).Stdout);
        }
    }

    /// <summary>
    ///     Adler-32's builds for AVX2 and AVX-512 take a step of one 32-byte
    ///     register, its bytes multiplied by their weights without being widened
    ///     first (pmaddubsw), in a debug build as in an optimised one: the
    ///     functions they inline are their own copies, in which
    ///     <c>vector_bytes</c> is the build's. The build for the baseline widens.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdlerTakesAStepOfOneRegisterWithAvx2(bool optimised) {
        const string source = """
            module A

            import Sable.IO.Hashing

            @main
            fn main() {
                let bytes = U8[>..](repeating: 7, count: 1000)
                print(Adler32.hash(bytes))
            }
            """;
        var target = NativeTarget.Of("x86_64-unknown-linux-gnu");
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"), Pipeline.ParseOptionsFor(true, target))], optimised: optimised, target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var functions = Defined(result.LlvmIr!);
        string Reached(string root) {
            var start = functions.Keys.Single(k => k.Contains("adlerUpdate", StringComparison.Ordinal) && k.EndsWith(root, StringComparison.Ordinal));
            var seen = new HashSet<string> { start };
            var work = new Stack<string>([start]);
            var bodies = new System.Text.StringBuilder();
            while (work.TryPop(out var caller)) {
                bodies.Append(functions[caller].Body);
                foreach (var callee in functions[caller].Calls.Where(c => functions.ContainsKey(c) && functions[c].AlwaysInline && seen.Add(c))) {
                    work.Push(callee);
                }
            }

            return bodies.ToString();
        }

        Assert.Contains("@llvm.x86.avx2.pmadd.ub.sw", Reached("$avx2"));
        Assert.Contains("@llvm.x86.avx2.pmadd.ub.sw", Reached("$avx512"));
        Assert.DoesNotContain("@llvm.x86.avx2.", Reached("$baseline"));
    }

    /// <summary>A function the IR defines: its features, whether it is always inlined, whether its signature has a vector of more than 16 bytes or a mask, whom it calls, its text.</summary>
    sealed record DefinedFunction(string? Features, bool AlwaysInline, bool WideSignature, List<string> Calls, string Body);

    static Dictionary<string, DefinedFunction> Defined(string ir) {
        var functions = new Dictionary<string, DefinedFunction>();
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(ir, @"^define ([^\n]*?)@(""[^""]+""|[\w.$]+)\(([^\n]*)\{\n((?:.*\n)*?)\}", System.Text.RegularExpressions.RegexOptions.Multiline)) {
            var name = match.Groups[2].Value.Trim('"');
            var rest = match.Groups[3].Value;
            var features = System.Text.RegularExpressions.Regex.Match(rest, @"""target-features""=""([^""]*)""") is { Success: true } f ? f.Groups[1].Value : null;
            var signature = match.Groups[1].Value + rest[..Math.Max(0, rest.LastIndexOf(')'))];
            var wide = System.Text.RegularExpressions.Regex.Matches(signature, @"<(\d+) x (i1|i8|i16|i32|i64|half|bfloat|float|double)>")
                .Any(static v => v.Groups[2].Value == "i1" || int.Parse(v.Groups[1].Value) * v.Groups[2].Value switch {
                    "i8" => 1, "i16" or "half" or "bfloat" => 2, "i32" or "float" => 4, _ => 8,
                } > 16);
            var calls = System.Text.RegularExpressions.Regex.Matches(match.Groups[4].Value, @"call [^@\n]*@(""[^""]+""|[\w.$]+)\(")
                .Select(static c => c.Groups[1].Value.Trim('"')).ToList();
            functions[name] = new DefinedFunction(features, System.Text.RegularExpressions.Regex.IsMatch(rest, @"\balwaysinline\b"), wide, calls, match.Groups[4].Value);
        }

        return functions;
    }

    [Fact]
    public void EachGivesTheSameHoweverItRuns() {
        var expected = AssertAgree(Source).Stdout;
        if (CanBuild) {
            Assert.Equal(expected, BuildAndRun(Source).Stdout);
            Assert.Equal(expected, BuildAndRun(Source, environment: new Dictionary<string, string> { ["SABLE_PORTABLE"] = "avx2" }).Stdout);
            Assert.Equal(expected, BuildAndRun(Source, environment: new Dictionary<string, string> { ["SABLE_PORTABLE"] = "1" }).Stdout);
        }
    }

    // A name without the mangled signature between it and the suffix.
    static string Simplified(string ir) => System.Text.RegularExpressions.Regex.Replace(ir, @"(sable\.V\.\w+)\$[^""]*?(\$avx2""|\$avx512"")", "$1$2");

    static string LlvmFor(string triple) {
        var target = NativeTarget.Of(triple);
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(Source, "test.sb"), Pipeline.ParseOptionsFor(true, target))], optimised: true, target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        return result.LlvmIr!;
    }
}
