using Sable.Symbols;

namespace Sable.Symbols.Tests;

/// <summary>
///     <c>sable dump bound</c>'s text (docs/selfhost.md, step 2): what the
///     compiler in Sable is compared with, so its shape is held here.
/// </summary>
public sealed class BoundDumpTests {
    static string Dump(string source) {
        var tree = SyntaxTree.Parse(new(source, "probe.sb"));
        var compilation = Compilation.Create([tree]);
        return BoundDump.Of(compilation.GetSemanticModel(tree), source);
    }

    [Fact]
    public void EachBodyIsWrittenInOrderANodeALine() {
        var dump = Dump("""
            module Probe

            struct Counter {
                var count = 1
                var twice: Int {
                    get { return count * 2 }
                }
            }

            fn pick(_ n: Int) throws -> Int {
                fn local(_ m: Int) -> Int { m + 1 }
                switch n {
                case 0, 1:
                    return local(n)
                default:
                    break
                }
                do {
                    let c = Counter()
                    return c.twice
                } catch {
                    return -1
                }
            }

            """);
        Assert.Equal("""
            initializer FieldDeclaration 35..48 Probe.Counter.count
              Literal 47..48 : Int integer 1
            body Accessor 78..102 Probe.Counter.twice.get() -> Int
              Block 82..102
                Return 84..100
                  BinaryOperator 91..100 : Int Multiply
                    FieldAccess 91..96 : Int Probe.Counter.count
                      SelfAccess 91..96 : Counter
                    Literal 99..100 : Int integer 2
            body FunctionDeclaration 112..370 Probe.pick(Int) -> Int
              Block 144..370
                LocalFunction 150..185 Probe.pick.local(Int) -> Int
                  Block 176..185
                    ExpressionStatement 178..183
                      BinaryOperator 178..183 : Int Add
                        ParameterAccess 178..179 : Int m
                        Literal 182..183 : Int integer 1
                Switch 190..272
                  ParameterAccess 197..198 : Int n
                  SwitchCase 205..239
                    Literal 210..211 : Int integer 0
                    Literal 213..214 : Int integer 1
                    Return 224..239
                      Call 231..239 : Int Probe.pick.local(Int) -> Int
                        ParameterAccess 237..238 : Int n
                  Default 244..266
                    Break 261..266
                Do 277..368
                  Block 280..336 c@290
                    LocalDeclaration 290..307 c@290
                      Call 298..307 : Counter Probe.Counter.init(Int) -> Counter
                        Literal 47..48 : Int integer 1
                    Return 316..330
                      FieldAccess 323..330 : Int Probe.Counter.twice
                        LocalAccess 323..324 : Counter c@290
                  Catch 337..368 error@337
                    Block 343..368
                      Return 353..362
                        Literal 360..362 : Int Int64 -1

            """, dump);
    }

    [Fact]
    public void ALocalIsNamedWithWhereItIsDeclaredInBytes() {
        // 'é' is two bytes: 'x' is declared at byte 41, character 40.
        var dump = Dump("module Probe\nfn f() {\n    let é = 1\n    let x = é\n    _ = x\n}\n");
        Assert.Contains("  Block 20..63 é@26 x@41\n", dump, StringComparison.Ordinal);
        Assert.Contains("      LocalAccess 49..51 : Int é@26\n", dump, StringComparison.Ordinal);
        Assert.Contains("        LocalAccess 60..61 : Int x@41\n", dump, StringComparison.Ordinal);
    }

    [Fact]
    public void ANodeFromAnotherFileIsPlacedInThatFilesBytes() {
        // The default is bound where it is declared: in 'other.sb', where
        // 'é' before it is two bytes, and not in the short file dumped.
        const string other = "module Probe\n// é\nfn f(_ n: Int = 12345) {\n}\n";
        const string probe = "module Probe\nfn g() {\n    f()\n}\n";
        var declaring = SyntaxTree.Parse(new(other, "other.sb"));
        var tree = SyntaxTree.Parse(new(probe, "probe.sb"));
        var compilation = Compilation.Create([declaring, tree]);
        var dump = BoundDump.Of(compilation.GetSemanticModel(tree), probe);
        Assert.Contains(" Literal 35..40 : Int integer 12345\n", dump, StringComparison.Ordinal);
    }
}
