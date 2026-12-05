using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Port of web-server-telemetry.sb: web-server's plaintext test against
// Kestrel, "off" with nothing listening, "traced" with what an
// OpenTelemetry SDK hooks into: an ActivityListener sampling ASP.NET Core's
// request activities, each stopped activity queued as a batch processor
// queues it and the batch given to nothing, and a MeterListener measuring
// ASP.NET Core's http.server.request.duration and active requests;
// "unsampled" the same sampling none (as OpenTelemetry .NET's parent-based
// sampler of ratio 0 does: the activity propagates, nothing is recorded). The
// OpenTelemetry packages themselves are not used: the ports use .NET's own
// libraries only.
[Benchmark("library/web-server-telemetry", "off", 4096)]
[Benchmark("library/web-server-telemetry", "traced", 4096)]
[Benchmark("library/web-server-telemetry", "unsampled", 4096)]
static class LibraryWebServerTelemetry {
    static readonly object Gate = new();
    static readonly List<Activity> Queue = new(2048);

    public static Func<string> Setup(string mode, int requests) {
        if (mode != "off") {
            var result = mode == "traced" ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.PropagationData;
            var activities = new ActivityListener {
                ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => result,
                ActivityStopped = activity => {
                    // The SDK's processors take only what was recorded.
                    if (!activity.Recorded) {
                        return;
                    }

                    lock (Gate) {
                        Queue.Add(activity);
                        if (Queue.Count >= 512) {
                            Queue.Clear();
                        }
                    }
                },
            };
            ActivitySource.AddActivityListener(activities);
            var meters = new MeterListener {
                InstrumentPublished = (instrument, listener) => {
                    if (instrument.Meter.Name.StartsWith("Microsoft.AspNetCore")) {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };
            meters.SetMeasurementEventCallback<double>((_, _, _, _) => { });
            meters.SetMeasurementEventCallback<long>((_, _, _, _) => { });
            meters.Start();
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/plaintext", () => Results.Text("Hello, World!", "text/plain; charset=utf-8"));
        app.StartAsync().GetAwaiter().GetResult();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(address).Port;
        return () => RunAsync(port, requests).GetAwaiter().GetResult();
    }

    static async Task<string> RunAsync(int port, int requests) {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port));
        var one = Encoding.ASCII.GetBytes("GET /plaintext HTTP/1.1\r\nHost: localhost\r\nAccept: */*\r\n\r\n");
        var batch = new byte[one.Length * 16];
        for (var i = 0; i < 16; i++) {
            one.CopyTo(batch, i * one.Length);
        }

        var buffer = new byte[65536];
        var held = 0;
        var total = 0;
        var sent = 0;
        while (sent < requests) {
            var count = Math.Min(16, requests - sent);
            await socket.SendAsync(batch.AsMemory(0, one.Length * count));
            for (var i = 0; i < count; i++) {
                int end;
                while ((end = buffer.AsSpan(0, held).IndexOf("\r\n\r\n"u8)) < 0) {
                    held += await socket.ReceiveAsync(buffer.AsMemory(held));
                }

                var head = Encoding.ASCII.GetString(buffer, 0, end);
                var at = head.IndexOf("Content-Length:", StringComparison.OrdinalIgnoreCase);
                var lineEnd = head.IndexOf('\r', at);
                var length = int.Parse(head.AsSpan(at + 15, (lineEnd < 0 ? head.Length : lineEnd) - at - 15).Trim());
                while (held < end + 4 + length) {
                    held += await socket.ReceiveAsync(buffer.AsMemory(held));
                }

                total += length;
                held -= end + 4 + length;
                buffer.AsSpan(end + 4 + length, held).CopyTo(buffer);
            }

            sent += count;
        }

        return total.ToString();
    }
}
