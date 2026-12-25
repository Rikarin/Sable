using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Port of websocket.sb: ASP.NET Core's WebSockets on Kestrel echoing, and a
// ClientWebSocket in the same process over loopback, on one connection:
// so many binary messages of the size, each sent and its echo read before
// the next, compressed by permessage-deflate with no context kept where the
// mode says so.
[Benchmark("library/websocket", "small", 64, 10000)]
[Benchmark("library/websocket", "large", 16384, 1000)]
[Benchmark("library/websocket", "small-deflate", 64, 1000)]
[Benchmark("library/websocket", "large-deflate", 16384, 100)]
static class LibraryWebsocket {
    public static Func<string> Setup(string mode, int size, int count) {
        var deflate = mode.EndsWith("-deflate") ? new WebSocketDeflateOptions { ClientContextTakeover = false, ServerContextTakeover = false } : null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        app.Map("/echo", async (HttpContext context) => {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { DangerousEnableCompression = deflate != null, DisableServerContextTakeover = true });
            var buffer = new byte[65536];
            while (true) {
                var held = 0;
                ValueWebSocketReceiveResult got;
                do {
                    got = await socket.ReceiveAsync(buffer.AsMemory(held), default);
                    held += got.Count;
                } while (!got.EndOfMessage);

                if (got.MessageType == WebSocketMessageType.Close) {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
                    return;
                }

                await socket.SendAsync(buffer.AsMemory(0, held), got.MessageType, true, default);
            }
        });
        app.StartAsync().GetAwaiter().GetResult();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(address).Port;
        var client = new ClientWebSocket();
        client.Options.Proxy = null;
        client.Options.DangerousDeflateOptions = deflate;
        client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/echo"), default).GetAwaiter().GetResult();
        var message = new byte[size];
        for (var i = 0; i < size; i++) {
            message[i] = (byte)i;
        }

        var received = new byte[65536];
        return () => RunAsync(client, message, received, count).GetAwaiter().GetResult();
    }

    static async Task<string> RunAsync(ClientWebSocket socket, byte[] message, byte[] received, int count) {
        long total = 0;
        for (var n = 0; n < count; n++) {
            await socket.SendAsync(message, WebSocketMessageType.Binary, true, default);
            ValueWebSocketReceiveResult got;
            do {
                got = await socket.ReceiveAsync(received.AsMemory(), default);
                total += got.Count;
            } while (!got.EndOfMessage);
        }

        return total.ToString();
    }
}
