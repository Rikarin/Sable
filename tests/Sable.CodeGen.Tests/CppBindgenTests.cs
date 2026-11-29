using System.Diagnostics;
using Sable.CodeGen;
using Sable.Driver;
using Sable.Syntax;
using Xunit;

namespace Sable.CodeGen.Tests;

/// <summary>A fact that needs a C++ compiler, skipped with why where the runner has none.</summary>
public sealed class CppFactAttribute : FactAttribute {
    public CppFactAttribute() {
        if (!Programs.CanBuild || !CppBindgen.IsAvailable()) {
            Skip = $"No C++ compiler: '{CppBindgen.CompilerPath}' does not run (set CXX to a clang++)";
        }
    }
}

/// <summary>
///     <c>sable bindgen --cpp</c> on tests/cpp/shelf, a C++ library of the
///     repository's: what it writes compiles, with its shim, and calls the C++.
/// </summary>
public sealed class CppBindgenTests {
    static string Library => Path.Combine(DocExampleTests.RepositoryRoot, "tests", "cpp", "shelf");

    const string Program = """
                           module Main

                           import Sable.Interop
                           import ShelfCpp

                           fn run() throws(CppError) {
                               // Classes, constructors, overloads by type and by count, defaults.
                               let book = try Book("Dune", 412)
                               print(try book.title())
                               print(try book.pages())
                               try book.setPages(10)
                               print("\(try book.weight()) \(try book.weight(0.5)) \(try book.weight(0.5, 3.0))")
                               print(try book.describe())
                               print(try book.describe(6))
                               print(try book.describe("Title: "))
                               print(try Book().title())

                               // Enums, scoped and not.
                               print(try book.colour())
                               try book.paint(.Blue)
                               print(try book.colour())
                               print(Colour.Green as U8)

                               // std::vector at the edge.
                               try book.setChapterStarts([1, 4, 9])
                               print(try book.chapterStarts())

                               // A namespace within one, and static data.
                               print(try answer())
                               let shelf = try Shelf(.Large)
                               print(Shelf.made())
                               print(try shelf.size())
                               try shelf.add(book)
                               try shelf.add(try Book.thick(700))
                               print(try shelf.count())
                               print(try shelf.at(1).pages())
                               print(try shelf.find("thick")?.pages() ?? -1)
                               print(try shelf.find("none") == none)
                               print(try shelf.total([1.5, 2.5]))
                               print(try shelf.asCounted.count())

                               // What C++ throws is a CppError.
                               do {
                                   _ = try book.wordsOn(11)
                               } catch {
                                   print(error.message)
                               }
                               do {
                                   _ = try shelf.at(5)
                               } catch {
                                   print("at: \(error.message.isEmpty ? "" : "thrown")")
                               }
                               do {
                                   try shelf.fail("why")
                               } catch {
                                   print(error.message)
                               }
                               print(try book.wordsOn(2))
                           }

                           fn main() {
                               do {
                                   try run()
                               } catch {
                                   print("failed: \(error.message)")
                               }
                               // Their destructors ran: by the Sable objects' going, and the count's.
                               print(try! livingBooks())
                               print(try! shelvesAlive())
                           }
                           """;

    const string Expected = """
                            Dune
                            412
                            20.0 5.0 8.0
                            Dune......
                            Dune..
                            Title: Dune
                            untitled
                            Red
                            Blue
                            5
                            [1, 4, 9]
                            42
                            1
                            Large
                            2
                            700
                            700
                            true
                            4.0
                            2
                            no page 11 in Dune
                            at: thrown
                            a C++ exception that is not a std::exception
                            200
                            0
                            0

                            """;

    [CppFact]
    public void ClassesEnumsStringsVectorsAndExceptionsCross() {
        using var fixture = new PackageFixture();
        var shimPath = Path.Combine(fixture.Root, "shelf_shim.cpp");
        var bindings = CppBindgen.Generate([Path.Combine(Library, "shelf.h")], "ShelfCpp", [], shimPath, []);
        File.WriteAllText(shimPath, bindings.Shim);
        fixture.Write("ShelfCpp.sb", bindings.Sable);

        // What cannot cross is said, not left out silently; what can is bound.
        Assert.Contains("public final class Book {", bindings.Sable, StringComparison.Ordinal);
        Assert.Contains("public enum Colour: U8 {\n    Red = 0\n    Green = 5\n    Blue = 6\n}", bindings.Sable, StringComparison.Ordinal);
        Assert.Contains("public enum Size: I32 {", bindings.Sable, StringComparison.Ordinal);
        Assert.DoesNotContain("fn addRef", bindings.Sable, StringComparison.Ordinal);
        Assert.Contains("catch (const std::exception &e)", bindings.Shim, StringComparison.Ordinal);

        var result = Pipeline.Compile(
            [SyntaxTree.Parse(new SourceText(Program, "main.sb")), SyntaxTree.Parse(new SourceText(bindings.Sable, "ShelfCpp.sb"))], null, false);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors) + "\n" + bindings.Sable);

        var directory = fixture.Root;
        var objects = new List<string>();
        foreach (var source in (string[])[Path.Combine(Library, "shelf.cpp"), shimPath]) {
            var output = Path.Combine(directory, Path.GetFileNameWithoutExtension(source) + ".o");
            Compile(["-std=c++17", "-c", source, "-o", output]);
            objects.Add(output);
        }

        var objectFile = Path.Combine(directory, "main.o");
        Assert.True(NativeObjects.CompileIr(result.LlvmIr!, objectFile, false, false).Succeeded);
        var runtime = Path.Combine(directory, "runtime.o");
        Assert.True(NativeObjects.CompileRuntime(runtime, false, false).Succeeded);
        var executable = Path.Combine(directory, "main");
        var linked = NativeObjects.Link([objectFile, runtime, ..objects], executable, new NativeOptions { LinkArguments = CppBindgen.LinkArguments });
        Assert.True(linked.Succeeded, linked.Output);
        Assert.Equal(Expected, PackageFixture.Execute(executable).Output);
    }

    [CppFact]
    public void WithoutExceptionsNothingThrows() {
        var bindings = CppBindgen.Generate([Path.Combine(Library, "shelf.h")], "ShelfCpp", ["shelf::Book"], null, ["-fno-exceptions"]);
        Assert.DoesNotContain("throws(CppError)", bindings.Sable, StringComparison.Ordinal);
        Assert.DoesNotContain("try {", bindings.Shim, StringComparison.Ordinal);
        Assert.Contains("public final class Book {", bindings.Sable, StringComparison.Ordinal);
        // Only what was asked for is bound, and what it needs that is not is said.
        Assert.DoesNotContain("class Shelf", bindings.Sable, StringComparison.Ordinal);
        Assert.Contains("'shelf::Colour', which is not bound", bindings.Sable, StringComparison.Ordinal);
    }

    [CppFact]
    public void OnTheCommandLine() {
        using var fixture = new PackageFixture();
        var result = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "--cpp", Path.Combine(Library, "shelf.h"), "--module", "ShelfCpp",
            "--bind", "shelf::Book,shelf::Colour", "-o", "shelf.sb");
        Assert.True(result.ExitCode == 0, result.Errors);
        Assert.Contains("public final class Book", File.ReadAllText(Path.Combine(fixture.Root, "shelf.sb")), StringComparison.Ordinal);
        Assert.Contains("extern \"C\"", File.ReadAllText(Path.Combine(fixture.Root, "shelf.cpp")), StringComparison.Ordinal);

        var missing = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "--cpp", "nothing.h");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("clang could not read", missing.Errors, StringComparison.Ordinal);
    }

    static void Compile(IReadOnlyList<string> arguments) {
        using var process = Process.Start(new ProcessStartInfo(CppBindgen.CompilerPath, arguments) { RedirectStandardError = true })!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors);
    }
}
