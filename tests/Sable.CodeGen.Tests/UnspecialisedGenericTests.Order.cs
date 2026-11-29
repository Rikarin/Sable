using System.Diagnostics;

namespace Sable.CodeGen.Tests;

/// <summary>
///     A type's witnesses whatever order a program's files are compiled in
///     (#393): a file that uses a type generically, compiled before the file
///     that declares the type's own members, sees those members.
/// </summary>
public sealed partial class UnspecialisedGenericTests {
    const string UsesTheError = """
        module Uses

        import Declares

        fn isAnError<T>(_ value: T) -> Bool where T: Error {
            return true
        }

        fn said<T: Error>(_ error: T) -> String {
            return error.description()
        }

        @main
        fn main() {
            print(isAnError(Oops.Bad(code: 3)))
            print(said(Oops.Bad(code: 4)))
            let error: any Error = Oops.Worse(reason: "none")
            print(error.description())
            do {
                try fail()
            } catch {
                print(error.description())
            }
            do {
                try failAny()
            } catch {
                print(error.description())
            }
        }
        """;

    const string DeclaresTheError = """
        module Declares

        public union Oops: Error {
            Bad(code: Int)
            Worse(reason: String)

            public fn description() -> String {
                return match self {
                    case .Bad(let code) => "bad \(code)"
                    case .Worse(let reason) => "worse: \(reason)"
                }
            }
        }

        public fn fail() throws(Oops) {
            throw Oops.Bad(code: 5)
        }

        public fn failAny() throws {
            throw Oops.Worse(reason: "any")
        }
        """;

    [Fact]
    public void AUnionsOwnDescriptionIsItsErrorWitnessWhicheverFileComesFirst() {
        const string expected = "true\nbad 4\nworse: none\nbad 5\nworse: any\n";
        foreach (var mode in new[] { GenericsMode.Unspecialised, GenericsMode.Specialised }) {
            using var _ = SilGen.UseGenerics(mode);
            var usesFirst = AgreeInFiles([("uses.sb", UsesTheError), ("declares.sb", DeclaresTheError)]);
            var declaresFirst = AgreeInFiles([("declares.sb", DeclaresTheError), ("uses.sb", UsesTheError)]);
            Assert.Equal(expected, declaresFirst);
            Assert.Equal(expected, usesFirst);
        }
    }

    /// <summary>The program of these files, in this order, interpreted and (where wanted) built and run natively: what both print.</summary>
    static string AgreeInFiles((string Name, string Text)[] files) {
        var result = Pipeline.Compile([..files.Select(static f => SyntaxTree.Parse(new SourceText(f.Text, f.Name)))]);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var interpreter = new SilInterpreter(result.Sil!);
        interpreter.Run(result.Sil!.EntryPoint!);
        Assert.Equal(0, interpreter.LiveObjects);
        var output = interpreter.Output.ToString();
        if (!Programs.CanBuild || !NativeMode.Wanted) {
            return output;
        }

        var executable = Platform.Executable(Path.Combine(Path.GetTempPath(), $"sable-test-{Guid.NewGuid():N}"));
        try {
            var build = NativeBuild.Build(result.LlvmIr!, executable);
            Assert.True(build.Succeeded, build.Output);
            var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true }.Utf8();
            start.Environment["SABLE_CHECK_LEAKS"] = "1";
            var run = ChildProcess.Run(start, ChildProcess.ProgramLimit, "");
            Assert.Equal(0, run.ExitCode);
            Assert.Equal(output, run.Stdout);
            return run.Stdout;
        } finally {
            Platform.DeleteExecutable(executable);
        }
    }
}
