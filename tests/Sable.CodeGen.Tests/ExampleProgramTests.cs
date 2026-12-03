using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The showcase programs in <c>examples/</c>, each with a <c>main</c>,
///     compiled and run — natively and in the interpreter, which must agree —
///     and held to what they print. None of them needs a network
///     but the loopback interface.
/// </summary>
[Native]
public sealed class ExampleProgramTests {
    [Fact]
    public void HelloGreetsEveryone() =>
        Assert.Equal(
            "hello, world\nhello, Sable\nhello, everyone\n",
            Run("01-hello.sb")
        );

    [Fact]
    public void ShapesMeasureThemselves() =>
        Assert.Equal(
            """
            Geometry: area 12.566370614359172
            Geometry: area 12.0
            Geometry: area 6.0
            Geometry: area 4.141592653589793
            total area 34.70796326794897
            total perimeter 48.84955592153876
            Square: area 4.0
            Geometry: area 3.141592653589793
            Square: area 1.0
            Square: area 2.25, perimeter 6.0
            Geometry: area 7.0, perimeter 11.0
            42 within 200 is 42.0
            42.5% of 200 is 85.0

            """,
            Run("02-shapes.sb")
        );

    [Fact]
    public void TheMemoryTiersWorkTogether() =>
        Assert.Equal(
            """
            order 7 is 38 bytes, total 4498
            loaded order 7 for Ann, total 4498
            rejected order: bytes after the value
            the corrupt copy was refused
            1+2*3+4*5 = 27.0
            frame 1: notes.md
            drew 1
            notes.md belongs to a workspace: true
            removed tiers-output.txt
            removed tiers-input.txt
            copied: tiers
            closing notes.md
            closing plan.md

            """,
            Run("03-memory-tiers.sb")
        );

    [Fact]
    public void TheServiceFetchesCachesAndFails() =>
        Assert.Equal(
            """
            1: Ada
            2: Grace
            5: user 5 has no name
            6: malformed user payload
            7: shard 0 is down
            8: no such user
            fetched 4 of 5
            worker 2: 3: Barbara
            worker 1: 8: no such user
            worker 2: 9: no such user
            worker 1: 14: shard 0 is down
            served 4

            """,
            Run("04-async-service.sb", OneThread)
        );

    [Fact]
    public void TheWorkerStartsShipsAndStops() =>
        Assert.Equal(
            """
            intake: open
            shipped 1: tea
            shipped 2: cups
            shipped 3: a kettle
            intake: closed
            shipper: done

            """,
            Run("05-worker.sb", OneThread)
        );

    [Fact]
    public void TheShopIsPutTogetherByItsContainer() =>
        Assert.Equal(
            """
            2 ordered
            1 ordered
              9 Examples.Shop.Transaction: begun
              9 Examples.Shop.MemoryRepository<Examples.Shop.Order>: 1 kept
              9 Examples.Shop.MemoryRepository<Examples.Shop.Receipt>: 1 kept
              9 Examples.Shop.Checkout: tea for 85 kr, thank you
              9 Examples.Shop.MemoryRepository<Examples.Shop.Order>: 2 kept
              9 Examples.Shop.MemoryRepository<Examples.Shop.Receipt>: 2 kept
              9 Examples.Shop.Checkout: cups for 85 kr, thank you
              9 Examples.Shop.Transaction: committed, 4 changed
              9 Examples.Shop.Transaction: begun
              9 Examples.Shop.MemoryRepository<Examples.Shop.Order>: 1 kept
              9 Examples.Shop.MemoryRepository<Examples.Shop.Receipt>: 1 kept
              9 Examples.Shop.Checkout: a kettle for 85 kr, thank you
              9 Examples.Shop.Transaction: committed, 2 changed
              23 Examples.Shop.Transaction: begun
              23 Examples.Shop.MemoryRepository<Examples.Shop.Order>: 1 kept
              23 Examples.Shop.MemoryRepository<Examples.Shop.Receipt>: 1 kept
              23 Examples.Shop.Checkout: a teapot for 175 kr, thank you
              23 Examples.Shop.Transaction: committed, 2 changed
            nothing provides any Examples.Shop.Clock: Examples.Shop.Transaction -> Examples.Shop.Logger<Examples.Shop.Transaction> -> any Examples.Shop.Clock

            """,
            Run("06-shop.sb")
        );

    [Fact]
    public void ThePluginsAreFoundAndCalledByName() =>
        Assert.Equal(
            "Examples.Plugins.Quote: init(_ mark: String)\n"
            + "Examples.Plugins.Quote: fn apply(_ text: String) -> String\n"
            + "Examples.Plugins.Quote: fn use(_ mark: String)\n"
            + "Examples.Plugins.Repeat: init(_ times: Int)\n"
            + "Examples.Plugins.Repeat: fn apply(_ text: String) throws -> String\n"
            + "Examples.Plugins.Upper: init()\n"
            + "Examples.Plugins.Upper: fn apply(_ text: String) -> String\n"
            + "Upper: SABLE \n"
            + "Repeat 2: SABLE SABLE \n"
            + "Quote *: *SABLE SABLE *\n"
            + "Repeat twice: no such filter\n"
            + "Missing: no such filter\n"
            + "\"hello\"\n"
            + "argument 0 is 'String', and was given 'Int'\n"
            + "nothing to repeat\n",
            Run("07-plugins.sb")
        );

    [Fact]
    public void ThePipelineHoldsABoundedNumberAndPassesAFaultOn() =>
        Assert.Equal(
            """
            while the store is stuck, the pipeline took 274 of 2000 lines
            bounded: true
            saved 2000 records in 80 batches
            batcher: BadLine(line: "garbage")
            store: BadLine(line: "garbage")
            some sends were refused: true

            """,
            Run("08-pipeline.sb")
        );

    [Fact]
    public void TheEchoServerTalksToItself() =>
        Assert.Equal("hello\n100 of 100 heard themselves\nechoed 995 bytes\n", Run("05-echo-server.sb"));

    [Fact]
    public void TheTodoApiAnswersItsOwnRequests() =>
        Assert.Equal(
            """
            201 {"id":1,"title":"write the server","done":false}
            201 {"id":2,"title":"route the requests","done":false}
            400 {"title":"Bad Request","status":400,"detail":"a todo has a title"}
            200 {"id":1,"title":"write the server","done":true}
            200 [{"id":1,"title":"write the server","done":true},{"id":2,"title":"route the requests","done":false}]
            404 {"title":"Not Found","status":404,"detail":"there is no todo 7"}
            405 {"title":"Method Not Allowed","status":405}

            """,
            Run("09-todo-api.sb")
        );

    [Fact]
    public void TheOrdersApiOfControllersAnswersItsOwnRequests() =>
        Assert.Equal(
            """
            201 orders.create {"id":1,"item":"tea","quantity":3}
            201 orders.create {"id":2,"item":"jam","quantity":2}
            400 - {"type":"https://www.rfc-editor.org/rfc/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"instance":"/api/orders","errors":{"item":["'Item' must not be empty."],"quantity":["'Quantity' must be between 1 and 100. You entered 0."]}}
            403 - {"title":"Forbidden","status":403}
            200 orders.get {"id":1,"item":"tea","quantity":3}
            404 orders.get {"title":"Not Found","status":404,"detail":"there is no order 7"}
            200 orders.list [{"id":1,"item":"tea","quantity":3},{"id":2,"item":"jam","quantity":2}]
            200 - 2 orders of 5 items
            400 - {"title":"Bad Request","status":400,"detail":"the API version '3.0' is not supported: one of '1.0', '2.0'"}

            """,
            Run("10-orders-controllers.sb")
        );

    [Fact]
    public void TheChatRoomTalksToItself() =>
        Assert.Equal(
            """
            ada hears: ada joined
            ada hears: bob joined
            bob hears: bob joined
            bob hears: ada: hello, bob
            ada hears: ada: hello, bob
            ada hears: bob: hi, ada
            bob hears: bob: hi, ada
            ada hears: bob left
            feed 3: ada: hello, bob
            feed 4: bob: hi, ada
            feed 5: bob left
            feed 6: ada: bye
            feed 7: ada left

            """,
            Run("10-chat.sb")
        );

    /// <summary>Run with no pool, for the service: which of its workers serves which request depends on how they interleave.</summary>
    static string Run(string example, IReadOnlyDictionary<string, string>? environment = null) =>
        AssertAgree(File.ReadAllText(Path.Combine(Root, "examples", example)), stepLimit: 50_000_000, environment: environment).Stdout;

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
