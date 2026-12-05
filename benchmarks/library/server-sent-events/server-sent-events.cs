using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Port of server-sent-events.sb: ASP.NET Core's TypedResults.ServerSentEvents
// on Kestrel, and an HttpClient in the same process over loopback whose GET
// reads so many events, each with an id, through SseParser.
[Benchmark("library/server-sent-events", 10000)]
static class LibraryServerSentEvents {
    static async IAsyncEnumerable<SseItem<string>> Ticks(int count, [EnumeratorCancellation] CancellationToken cancellation = default) {
        for (var i = 0; i < count; i++) {
            yield return new SseItem<string>($"tick number {i}") { EventId = i.ToString() };
        }

        await Task.CompletedTask;
    }

    public static Func<string> Setup(int count) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/events", () => TypedResults.ServerSentEvents(Ticks(count)));
        app.StartAsync().GetAwaiter().GetResult();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(address).Port;
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var url = $"http://127.0.0.1:{port}/events";
        return () => RunAsync(client, url).GetAwaiter().GetResult();
    }

    static async Task<string> RunAsync(HttpClient client, string url) {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        long events = 0;
        long bytes = 0;
        await foreach (var item in SseParser.Create(stream).EnumerateAsync()) {
            events++;
            bytes += Encoding.UTF8.GetByteCount(item.Data);
        }

        return $"{events} {bytes}";
    }
}
