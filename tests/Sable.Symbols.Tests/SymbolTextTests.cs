namespace Sable.Symbols.Tests;

/// <summary>
///     <see cref="SymbolInterface.WriteText" />: the symbol table as text, which
///     <c>sable dump symbols</c> writes and the compiler written in Sable is
///     held to (#496).
/// </summary>
public sealed class SymbolTextTests {
    static string TextOf(string source) {
        var compilation = Compilation.Create(source);
        return SymbolInterface.WriteText([compilation.GetModule("Main")!], compilation.Modules);
    }

    [Fact]
    public void EachDeclarationIsALineOfItsHeaderAndItsBody() {
        var lines = TextOf("module Main\n\npublic struct Point {\n    public var x: Int\n}\n").TrimEnd('\n').Split('\n');
        Assert.StartsWith("#0 ", lines[0]);
        Assert.Contains(" \"Main\" ", lines[0]);
        Assert.StartsWith("#1 ", lines[1]);
        Assert.Contains(" \"Point\" ", lines[1]);
        Assert.Contains(" \"x\" ", lines[2]);
        // A type from another module is named by its module and its name.
        Assert.EndsWith(" | 17 \"Sable.Core\" \"Int\" 0 0 -1 -1", lines[2]);
        Assert.All(lines, static line => Assert.Contains(" |", line));
    }

    [Fact]
    public void TheTextIsTheSameEachTime() {
        const string source = "module Main\n\nenum E { case a, b }\n\nextension Int { fn twice() -> Int { return self * 2 } }\n";
        Assert.Equal(TextOf(source), TextOf(source));
    }

    [Fact]
    public void ItHasALineForEachDeclarationTheBytesHold() {
        var compilation = Compilation.Create("module Main\n\npublic fn f(_ x: Int) -> Int { return x }\n\npublic struct S { var a: Int }\n");
        var module = compilation.GetModule("Main")!;
        var text = SymbolInterface.WriteText([module], compilation.Modules);
        var bytes = SymbolInterface.Write([module], compilation.Modules);
        // The bytes start with the version and the table's length.
        Assert.Equal(BitConverter.ToInt32(bytes, 4), text.Count(static c => c == '\n'));
    }
}
