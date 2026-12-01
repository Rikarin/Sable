using Sable.Driver;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>@derive(BitPackable)</c> (docs/06 §6.5): a struct packed field by
///     field, each at the precision its <c>@bits</c> gives, native and
///     interpreted alike, and every wrong <c>@bits</c> reported where it is
///     written.
/// </summary>
public sealed class BitPackableTests {
    static IReadOnlyList<string> Errors(string declarations, string imports = "import Sable.Serialize") =>
        Pipeline.Compile(new SourceText($"module M\n{imports}\n\n{declarations}\n\n@main\nfn main() {{ }}\n", "test.sb")).Errors;

    static string SingleError(string declarations, string imports = "import Sable.Serialize") {
        var errors = Errors(declarations, imports);
        Assert.True(errors.Count == 1, string.Join("\n", errors));
        return errors[0];
    }

    [Fact]
    [Native]
    public void FieldsArePackedAtTheirPrecisionAlikeEverywhere() =>
        Assert.Equal(
            """
            36 bits: [203, 130, 127, 11, 4]
            75 -3 true 0.7497556 [1, 2]
            against itself: 7 bits
            moved: 75 -3 true 0.24926686 [1, 2]

            """.ReplaceLineEndings("\n"),
            AssertAgree("""
                module P

                import Sable.Serialize

                @derive(BitPackable)
                struct Stats {
                    @bits(.Ranged(0...100))
                    var health: Int
                    @bits(.VarInt)
                    var score: I32
                    var alive: Bool
                }

                @derive(BitPackable)
                struct Unit<T> {
                    var stats: Stats
                    @bits(.Quantized(-1...1, bits: 10))
                    var x: F32
                    var tags: T[>..]
                }

                @main
                fn main() {
                    let unit = Unit(stats: Stats(health: 75, score: -3, alive: true), x: 0.75, tags: [true, false])
                    var writer = BitWriter()
                    unit.pack(into: &writer)
                    let bits = writer.bitCount
                    let bytes = writer.takeBytes()
                    print("\(bits) bits: \(bytes)")
                    var reader = BitReader(bytes)
                    let back = try! Unit<Bool>.unpack(from: &reader)
                    print("\(back.stats.health) \(back.stats.score) \(back.stats.alive) \(back.x) [\(back.tags[0] ? 1 : 0), \(back.tags[1] ? 1 : 2)]")

                    var same = BitWriter()
                    back.pack(into: &same, against: back)
                    print("against itself: \(same.bitCount) bits")

                    var moved = back
                    moved.x = 0.25
                    var delta = BitWriter()
                    moved.pack(into: &delta, against: back)
                    var deltaReader = BitReader(delta.takeBytes())
                    let after = try! Unit<Bool>.unpack(from: &deltaReader, against: back)
                    print("moved: \(after.stats.health) \(after.stats.score) \(after.stats.alive) \(after.x) [\(after.tags[0] ? 1 : 0), \(after.tags[1] ? 1 : 2)]")
                }
                """).Stdout
        );

    [Fact]
    public void BitsOnAFieldOfAStructThatDoesNotDeriveIsReported() {
        var error = SingleError("struct S {\n    @bits(.VarInt)\n    var x: Int\n}");
        Assert.Contains("'@bits' applies to a property of a struct that derives BitPackable", error);
        Assert.Contains("test.sb:5:5", error);
    }

    [Fact]
    public void BitsTakesAPrecision() =>
        Assert.Contains("'@bits' takes the precision", SingleError("@derive(BitPackable)\nstruct S {\n    @bits\n    var x: Int\n}"));

    [Fact]
    public void APrecisionOfAnotherTypeIsReportedAtTheAttribute() {
        var error = SingleError("@derive(BitPackable)\nstruct S {\n    @bits(.Quantized(0...1, bits: 8))\n    var x: Int\n}");
        Assert.Contains("test.sb:6:", error);
    }

    [Fact]
    public void ATypeThatTakesNoPrecisionIsReported() =>
        Assert.Contains("'String' is packed in no precision but its own", SingleError("@derive(BitPackable)\nstruct S {\n    @bits(.Full)\n    var x: String\n}"));

    [Fact]
    public void AFieldThatDoesNotPackIsReported() =>
        Assert.Contains("which is not 'BitPackable'", SingleError("struct Other { var x: Int }\n\n@derive(BitPackable)\nstruct S {\n    var other: Other\n}"));

    [Fact]
    public void OnlyAStructDerives() =>
        Assert.Contains("S3071", SingleError("@derive(BitPackable)\nunion U {\n    A\n    B(Int)\n}"));

    [Fact]
    public void ItsModuleIsImported() =>
        Assert.Contains("'@derive(BitPackable)' needs Sable.Serialize", SingleError("@derive(BitPackable)\nstruct S {\n    var x: Int\n}", ""));

    [Fact]
    public void APackWrittenByHandIsNotDerived() =>
        Assert.Contains(
            "declares its own 'pack'",
            SingleError("@derive(BitPackable)\nstruct S {\n    var x: Int\n    fn pack(into writer: inout BitWriter) { }\n}")
        );
}
