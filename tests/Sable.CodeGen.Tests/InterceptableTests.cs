using Sable.Driver;
using Sable.Syntax;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Sable.DependencyInjection's <c>@interceptable</c> generator: what it
///     says of a protocol it cannot make a proxy of, and the protocols it can.
///     What a proxy does is tests/lib/Sable.DependencyInjection/InterceptorTests.sb's
///     to test.
/// </summary>
public sealed class InterceptableTests {
    /// <summary>The errors of one file with the library's generators' output, the first line of each with its place: <c>7:10 …</c>.</summary>
    static string Errors(string source) {
        var errors = Pipeline.Check([SyntaxTree.Parse(new SourceText("module App\n\nimport Sable.DependencyInjection\n\n" + source, "app.sb"))]);
        return string.Join("\n", errors.Select(static e => {
            var lines = e.Split('\n');
            var place = lines[1].Trim().Replace("--> app.sb:", "", StringComparison.Ordinal);
            return $"{place} {lines[0][(lines[0].IndexOf(": ", StringComparison.Ordinal) + 2)..]}";
        }));
    }

    [Fact]
    public void AProtocolOfMethodsIsIntercepted() =>
        Assert.Equal("", Errors("""
            public struct Declined: Error {
                public fn description() -> String { return "declined" }
                public fn debugDescription() -> String { return "declined" }
            }

            @interceptable
            public protocol Gateway: Sendable {
                fn charge(amount: Int, _ card: String) throws -> Int?
                async fn refund(_ id: Int) throws(Declined)
                async fn total() -> Int
                fn each(_ body: @escaping (Int) -> Void)
                fn note(_ text: @autoclosure () -> String)
            }

            fn use(_ inner: any Gateway) -> any Gateway {
                var services = ServiceCollection()
                services.intercept((any Gateway).self, by: InterceptedGateway.self, with: [])
                return InterceptedGateway.intercepting(inner, by: [])
            }
            """));

    [Theory]
    [InlineData("@interceptable\nstruct S { }", "6:8 interceptable: '@interceptable' makes a proxy of a protocol; 'S' is a struct")]
    [InlineData("@interceptable\nprotocol P<T> { fn f() -> T }", "'@interceptable' makes a proxy of a protocol with no generic parameters; 'P' has them")]
    [InlineData("@interceptable\nprotocol P { static fn make() -> Int }", "'P' cannot be intercepted: 'make' is static")]
    [InlineData("@interceptable\nprotocol P { mutating fn reset() }", "'P' cannot be intercepted: 'reset' is mutating")]
    [InlineData("@interceptable\nprotocol P { fn pick<T>(_ x: T) -> T }", "'P' cannot be intercepted: 'pick' is generic")]
    [InlineData("@interceptable\nprotocol P { fn add(_ x: inout Int) }", "'P' cannot be intercepted: the parameter 'x' of 'add' is 'inout'")]
    [InlineData("@interceptable\nprotocol P { fn sum(_ xs: Int...) -> Int }", "'P' cannot be intercepted: the parameter 'xs' of 'sum' is variadic")]
    [InlineData("@interceptable\nprotocol P { fn each(_ body: (Int) -> Void) }", "'P' cannot be intercepted: the parameter 'body' of 'each' is a closure that does not escape")]
    [InlineData("@interceptable\nprotocol P { var name: String { get } }", "'P' cannot be intercepted: it requires the property 'name'")]
    [InlineData("@interceptable\nprotocol P { associatedtype Item\n fn first() -> Item }", "'P' cannot be intercepted: it requires the associated type 'Item'")]
    [InlineData("@interceptable\nprotocol P { init(x: Int) }", "'P' cannot be intercepted: it requires an initialiser")]
    public void WhatCannotBeInterceptedIsSaid(string source, string message) => Assert.Contains(message, Errors(source));
}
