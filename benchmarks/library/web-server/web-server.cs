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

// Port of web-server.sb: Kestrel (a slim WebApplication of two routes)
// over loopback, against a client of raw sockets in the same process that
// sends so many GETs sixteen at a time, pipelined, and reads every
// response.
[Benchmark("library/web-server", "plaintext", 4096)]
[Benchmark("library/web-server", "json", 4096)]
static class LibraryWebServer {
    public static Func<string> Setup(string mode, int requests) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/plaintext", () => Results.Text("Hello, World!", "text/plain; charset=utf-8"));
        app.MapGet("/json", () => Results.Text("{\"message\":\"Hello, World!\"}", "application/json"));
        app.StartAsync().GetAwaiter().GetResult();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(address).Port;
        return () => RunAsync(port, "/" + mode, requests).GetAwaiter().GetResult();
    }

    static async Task<string> RunAsync(int port, string path, int requests) {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port));
        var one = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\nAccept: */*\r\n\r\n");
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
                // A response's head, then its body of Content-Length bytes.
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
