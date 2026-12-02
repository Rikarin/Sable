using Sable.Driver;
using Sable.Syntax;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Sable.Diagnostics' <c>@events</c> generator (#473): a protocol of
///     methods made an event source, each call an event; and what it says of
///     a protocol it cannot make one of.
/// </summary>
public sealed class EventsGeneratorTests {
    /// <summary>The errors of one file with the library's generators' output, the first line of each.</summary>
    static string Errors(string source) {
        var errors = Pipeline.Check([SyntaxTree.Parse(new SourceText("module App\n\nimport Sable.Diagnostics\n\n" + source, "app.sb"))]);
        return string.Join("\n", errors.Select(static e => e.Split('\n')[0]));
    }

    [Fact]
    public void EachCallIsAnEventWithItsParametersAsAttributes() =>
        Assert.Equal(
            """
            true
            Shop.Checkout/OrderPlaced items=3 currency=EUR
            Shop.Checkout/paymentFailed reason=declined retry=true ratio=0.5
            1

            """,
            AssertAgree("""
                module App

                import Sable.Diagnostics

                @events("Shop.Checkout")
                protocol CheckoutEvents {
                    @event("OrderPlaced")
                    fn orderPlaced(items: Int, currency: String)

                    fn paymentFailed(_ reason: String, retry: Bool, ratio: F64)
                }

                @main
                fn main() {
                    let events: any CheckoutEvents = CheckoutEventsSource()
                    let listener = InMemoryEventListener()
                    let listening = Events.addListener(listener)
                    events.orderPlaced(items: 3, currency: "EUR")
                    events.paymentFailed("declined", retry: true, ratio: 0.5)
                    let source = CheckoutEventsSource()
                    print(source.isEnabled)
                    listening.cancel()
                    events.orderPlaced(items: 4, currency: "USD")
                    for event in listener.events {
                        print(event.description())
                    }

                    print(listener.events.count / 2)
                }
                """).Stdout
        );

    [Fact]
    public void APublicProtocolHasAPublicSource() =>
        Assert.Equal("", Errors("""
            @events("App.Jobs")
            public protocol JobEvents {
                fn started(_ id: Int)
                fn finished(id: Int, ok: Bool)
            }

            public fn use() -> JobEventsSource {
                let events = JobEventsSource()
                events.started(1)
                events.finished(id: 1, ok: true)
                return events
            }
            """));

    [Theory]
    [InlineData("@events(\"S\")\nstruct S { }", "'@events' writes the events of a protocol's methods; 'S' is a struct")]
    [InlineData("@events\nprotocol P { fn a() }", "'@events' is given the source's name as a string")]
    [InlineData("@events(\"S\")\nprotocol P { var x: Int { get } }", "'P' cannot be an event source: 'x' is a property")]
    [InlineData("@events(\"S\")\nprotocol P { fn a() -> Int }", "'P' cannot be an event source: 'a' returns a value")]
    [InlineData("@events(\"S\")\nprotocol P { fn a() async }", "'P' cannot be an event source: 'a' is async")]
    [InlineData("@events(\"S\")\nprotocol P { fn a() throws }", "'P' cannot be an event source: 'a' is throwing")]
    [InlineData("@events(\"S\")\nprotocol P { static fn a() }", "'P' cannot be an event source: 'a' is static")]
    [InlineData("@events(\"S\")\nprotocol P { fn a<T>(_ x: T) }", "'P' cannot be an event source: 'a' is generic")]
    [InlineData("@events(\"S\")\nprotocol P { fn a(_ xs: Int[>..]) }", "the parameter 'xs' of 'a' is a Int[>..]: an event's attributes are Int, F64, String and Bool")]
    [InlineData("@events(\"S\")\nprotocol P { fn a(_ x: inout Int) }", "the parameter 'x' of 'a' is 'inout'")]
    public void WhatCannotBeAnEventSourceIsSaid(string source, string message) => Assert.Contains(message, Errors(source));
}
