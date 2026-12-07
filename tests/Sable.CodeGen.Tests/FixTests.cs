using Sable.Driver.Commands;
using Sable.Driver.Packages;
using Sable.Symbols;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable fix</c>, which applies the fixes the lints carry.
/// </summary>
[Collection("Console")]
public sealed class FixTests {
    const string Library = """
        module Shapes

        import Sable.Text

        public fn area(_ side: Int) -> Int {
            var result = side * side
            result = result
            return result
        }

        """;

    [Fact]
    public void FixAppliesTheFixesUntilNothingIsLeft() {
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "", ("src/lib.sb", Library));

        Assert.Equal(0, PackageBuilder.Fix(fixture.Load("shapes"), fixture.Environment, new BuildRequest(), checkOnly: false));

        // The import goes, the assignment goes, and then the 'var' that no
        // longer changes is a 'let' — a second round's fix.
        var text = File.ReadAllText(Path.Combine(fixture.Root, "shapes", "src", "lib.sb"));
        Assert.Equal("module Shapes\n\npublic fn area(_ side: Int) -> Int {\n    let result = side * side\n    return result\n}\n", text);
        Assert.Contains("Fixed 3", fixture.Errors.ToString(), StringComparison.Ordinal);

        fixture.Errors.GetStringBuilder().Clear();
        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.DoesNotContain("warning", fixture.Errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FixCheckChangesNothingAndFails() {
        using var fixture = new PackageFixture();
        var file = Path.Combine(fixture.Package("shapes", "shapes", "0.1.0", "", ("src/lib.sb", Library)), "src", "lib.sb");

        Assert.Equal(1, PackageBuilder.Fix(fixture.Load("shapes"), fixture.Environment, new BuildRequest(), checkOnly: true));
        Assert.Equal(Library, File.ReadAllText(file));
        Assert.Contains("Remove the import", fixture.Errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FixRespectsTheLintsTable() {
        using var fixture = new PackageFixture();
        var file = Path.Combine(fixture.Package("shapes", "shapes", "0.1.0", "[lints]\nunused_import = \"allow\"\n", ("src/lib.sb", Library)), "src", "lib.sb");

        Assert.Equal(0, PackageBuilder.Fix(fixture.Load("shapes"), fixture.Environment, new BuildRequest(), checkOnly: false));
        Assert.Contains("import Sable.Text", File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Fact]
    public void FixLeavesAProgramWithErrorsAlone() {
        using var fixture = new PackageFixture();
        const string broken = "module Shapes\n\npublic fn area(_ side: Int) -> Int {\n    var unused = 1\n    return true\n}\n";
        var file = Path.Combine(fixture.Package("shapes", "shapes", "0.1.0", "", ("src/lib.sb", broken)), "src", "lib.sb");

        Assert.Equal(1, PackageBuilder.Fix(fixture.Load("shapes"), fixture.Environment, new BuildRequest(), checkOnly: false));
        Assert.Equal(broken, File.ReadAllText(file));
        Assert.Contains("does not compile", fixture.Errors.ToString(), StringComparison.Ordinal);
    }
}
