using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Port of web-controllers.sb: an MVC controller's action against the
// minimal-API handler of the same route, each answering so many requests
// in process — the application's request delegate given a DefaultHttpContext
// with a scope of its services, no server — GET /orders/{id:int}, the order
// found in a singleton and written as JSON.
[Benchmark("library/web-controllers", "minimal", 1024)]
[Benchmark("library/web-controllers", "controller", 1024)]
static class LibraryWebControllers {
    public static Func<string> Setup(string mode, int requests) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<WebControllersOrderStore>();
        if (mode == "controller") {
            builder.Services.AddControllers().AddApplicationPart(typeof(WebControllersOrdersController).Assembly);
        }

        var app = builder.Build();
        // The host adds routing to the pipeline it runs; built here, it is said.
        app.UseRouting();
        if (mode == "controller") {
            app.MapControllers();
        } else {
            app.MapGet("/orders/{id:int}", Results<Ok<WebControllersOrder>, NotFound> (int id, WebControllersOrderStore store) =>
                store.Find(id) is { } order ? TypedResults.Ok(order) : TypedResults.NotFound());
        }

        app.UseEndpoints(static _ => { });
        var pipeline = ((IApplicationBuilder)app).Build();
        var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
        return () => RunAsync(pipeline, scopes, requests).GetAwaiter().GetResult();
    }

    static async Task<string> RunAsync(RequestDelegate pipeline, IServiceScopeFactory scopes, int requests) {
        long total = 0;
        for (var i = 0; i < requests; i++) {
            await using var scope = scopes.CreateAsyncScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Method = "GET";
            context.Request.Path = $"/orders/{i % 16}";
            var body = new MemoryStream();
            context.Response.Body = body;
            await pipeline(context);
            total += body.Length;
        }

        return total.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

public sealed record WebControllersOrder(int Id, string Item, int Quantity);

public sealed class WebControllersOrderStore {
    readonly WebControllersOrder[] _orders = [..Enumerable.Range(0, 16).Select(static i => new WebControllersOrder(i, $"item {i}", i * 3))];

    public WebControllersOrder? Find(int id) => id >= 0 && id < _orders.Length ? _orders[id] : null;
}

[ApiController]
[Route("orders")]
public sealed class WebControllersOrdersController(WebControllersOrderStore store) : ControllerBase {
    [HttpGet("{id:int}")]
    public ActionResult<WebControllersOrder> Get(int id) => store.Find(id) is { } order ? order : NotFound();
}
