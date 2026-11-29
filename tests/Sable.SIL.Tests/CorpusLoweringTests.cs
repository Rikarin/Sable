namespace Sable.SIL.Tests;

/// <summary>
///     docs/04 §2.5: "SIL verifier is clean on the corpus". Every corpus file
///     lowers, whole, and verifies before and after the passes.
/// </summary>
public sealed class CorpusLoweringTests {
    public static TheoryData<string> Files {
        get {
            var data = new TheoryData<string>();
            foreach (var directory in new[] { "tests/corpus", "examples", "tests/programs" }) {
                foreach (var file in Directory.GetFiles(Path.Combine(Root, directory), "*.sb").Order(StringComparer.Ordinal)) {
                    data.Add(Path.GetRelativePath(Root, file));
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void WhatLowersVerifies(string file) {
        var tree = SyntaxTree.Parse(new SourceText(File.ReadAllText(Path.Combine(Root, file)), Path.GetFileName(file)));
        var compilation = Compilation.Create([tree]);
        var (module, diagnostics) = SilGen.Lower(compilation);

        // docs/04 §2.5: everything in the corpus lowers. The examples import
        // library modules this test does not bring (ExampleProgramTests builds
        // and runs them whole), so for them what lowers is all that is held.
        if (file.StartsWith("examples", StringComparison.Ordinal)) {
            Assert.All(diagnostics, static d => Assert.Equal(ErrorCode.ERR_NotLoweredYet, d.Code));
        } else {
            Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics.Select(static d => d.Message)));
        }
        Assert.Empty(SilVerifier.Verify(module));

        SilPassManager.Run(module, SilPassManager.Default);
        Assert.Empty(SilVerifier.Verify(module));
    }

    /// <summary>And what an optimised build makes of it: devirtualised, inlined, simplified.</summary>
    [Theory]
    [MemberData(nameof(Files))]
    public void WhatLowersVerifiesOptimised(string file) {
        var tree = SyntaxTree.Parse(new SourceText(File.ReadAllText(Path.Combine(Root, file)), Path.GetFileName(file)));
        var (module, _) = SilGen.Lower(Compilation.Create([tree]));
        SilPassManager.Run(module, SilPassManager.Optimising);
        Assert.Empty(SilVerifier.Verify(module));
    }

    /// <summary>
    ///     And what the other opt-levels make of it: <c>1</c> without inlining,
    ///     <c>s</c> without loop versioning, <c>z</c> without either
    ///     (<see cref="SilPassManager.ForLevel" />).
    /// </summary>
    [Theory]
    [MemberData(nameof(Files))]
    public void WhatLowersVerifiesAtEveryOptLevel(string file) {
        foreach (var level in new[] { "1", "s", "z" }) {
            var tree = SyntaxTree.Parse(new SourceText(File.ReadAllText(Path.Combine(Root, file)), Path.GetFileName(file)));
            var (module, _) = SilGen.Lower(Compilation.Create([tree]));
            SilPassManager.Run(module, SilPassManager.ForLevel(level));
            Assert.Empty(SilVerifier.Verify(module));
        }
    }

    /// <summary>
    ///     And what the fuzzers hold every input to (<see cref="FrontEndCheck" />),
    ///     which the corpus is the seeds of: through the passes, the printed SIL
    ///     reading back, async lowering and the optimising passes. A corpus
    ///     file reaches the end; an example, which imports library modules
    ///     this check does not bring, stops where it stops.
    /// </summary>
    [Theory]
    [MemberData(nameof(Files))]
    public void WhatTheFuzzersAskHolds(string file) {
        var features = FrontEndCheck.Compile(File.ReadAllText(Path.Combine(Root, file)));
        if (!file.StartsWith("examples", StringComparison.Ordinal)) {
            Assert.Contains("stage:optimised", features);
        }
    }

    /// <summary>
    ///     What the mutation fuzzer (<see cref="CompilerFuzzTests" />) found the
    ///     front end let through to lowering, made smaller: each is an error
    ///     now, said before lowering is reached.
    /// </summary>
    [Theory]
    // A record literal of a static field: lowering looked for its place in the value.
    [InlineData("module M\nstruct Circle {\n    static radius: F64\n}\nfn grow() -> Circle {\n    return Circle { radius: 2.0 }\n}\n", "S2002")]
    // An operator with no body: called, with no function to call.
    [InlineData("module M\nstruct Money {\n    var cents: I64\n    operator == (a: Money, b: Money) -> Bool\n}\nfn same(a: Money, b: Money) -> Bool {\n    return a == b\n}\n", "S3112")]
    public void WhatTheMutationFuzzerFoundIsAnError(string source, string code) {
        var features = FrontEndCheck.Compile(source);
        Assert.Contains(code, features);
        Assert.DoesNotContain("stage:lowered", features);
    }

    static string Root {
        get {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Sable.slnx"))) {
                directory = directory.Parent;
            }

            return directory!.FullName;
        }
    }
}
