using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Port of web-pipeline.sb: what the pipeline costs a request that it has
// nothing to do for, its request delegate given a DefaultHttpContext, no
// server. "routes" has the endpoint alone, "filters" has it in two groups of
// two filters that only go on, and "middleware" puts CORS, rate limiting,
// request timeouts and the output cache before it.
[Benchmark("library/web-pipeline", "routes", 1024)]
[Benchmark("library/web-pipeline", "filters", 1024)]
[Benchmark("library/web-pipeline", "middleware", 1024)]
static class LibraryWebPipeline {
    public static Func<string> Setup(string mode, int requests) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddCors();
        builder.Services.AddRateLimiter(static _ => { });
        builder.Services.AddRequestTimeouts();
        builder.Services.AddOutputCache();
        var app = builder.Build();
        // The host adds routing to the pipeline it runs; built here, it is said.
        app.UseRouting();
        if (mode == "routes") {
            app.MapGet("/api/v1/things/{id}", static (string id) => id);
        } else {
            var outer = app.MapGroup("/api").WithMetadata("api");
            var inner = outer.MapGroup("/v1").WithMetadata("1");
            if (mode == "filters") {
                foreach (var group in new[] { outer, inner }) {
                    group.AddEndpointFilter(static (context, next) => next(context));
                    group.AddEndpointFilter(static (context, next) => next(context));
                }
            } else {
                app.UseCors();
                app.UseRateLimiter();
                app.UseRequestTimeouts();
                app.UseOutputCache();
            }

            inner.MapGet("/things/{id}", static (string id) => id).WithMetadata("things", "all");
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
            context.Request.Path = $"/api/v1/things/{i % 16}";
            var body = new MemoryStream();
            context.Response.Body = body;
            await pipeline(context);
            total += body.Length;
        }

        return total.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
