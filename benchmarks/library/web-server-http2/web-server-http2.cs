using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Port of web-server-http2.sb: Kestrel over HTTP/2 of prior knowledge on
// loopback, against a client of a raw socket in the same process that sends
// so many GETs, sixteen streams at a time, and reads every response's frames.
[Benchmark("library/web-server-http2", "small", 4096)]
[Benchmark("library/web-server-http2", "large", 256)]
static class LibraryWebServerHttp2 {
    public static Func<string> Setup(string mode, int requests) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        var large = Enumerable.Repeat((byte)0x78, 65536).ToArray();
        app.MapGet("/small", () => Results.Text("Hello, World!", "text/plain; charset=utf-8"));
        app.MapGet("/large", () => Results.Bytes(large, "application/octet-stream"));
        app.StartAsync().GetAwaiter().GetResult();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(address).Port;
        return () => RunAsync(port, "/" + mode, requests).GetAwaiter().GetResult();
    }

    static void Frame(List<byte> sink, int type, int flags, int stream, byte[] payload) {
        sink.AddRange([(byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length, (byte)type, (byte)flags]);
        sink.AddRange([(byte)(stream >> 24), (byte)(stream >> 16), (byte)(stream >> 8), (byte)stream]);
        sink.AddRange(payload);
    }

    static async Task<string> RunAsync(int port, string path, int requests) {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port));
        byte[] block = [0x82, 0x86, 0x04, (byte)path.Length, .. Encoding.ASCII.GetBytes(path), 0x01, 9, .. "localhost"u8];
        var batch = new List<byte>(Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"));
        Frame(batch, 4, 0, 0, [0, 4, 0x7F, 0xFF, 0xFF, 0xFF]);
        Frame(batch, 8, 0, 0, [0x7F, 0xFF, 0, 0]);
        var buffer = new byte[65536];
        var head = new byte[9];
        var (headHeld, toSkip, total, sent) = (0, 0, 0L, 0);
        while (sent < requests) {
            var count = Math.Min(16, requests - sent);
            for (var i = 0; i < count; i++) {
                Frame(batch, 1, 5, (sent + i) * 2 + 1, block);
            }

            await socket.SendAsync(batch.ToArray());
            batch.Clear();
            var ended = 0;
            while (ended < count) {
                var got = await socket.ReceiveAsync(buffer.AsMemory());
                if (got == 0) {
                    return "closed";
                }

                var at = 0;
                while (at < got) {
                    if (toSkip > 0) {
                        var skipped = Math.Min(got - at, toSkip);
                        at += skipped;
                        toSkip -= skipped;
                        continue;
                    }

                    head[headHeld++] = buffer[at++];
                    if (headHeld == 9) {
                        headHeld = 0;
                        toSkip = head[0] << 16 | head[1] << 8 | head[2];
                        if (head[3] == 0) {
                            total += toSkip;
                        }

                        if (head[3] <= 1 && (head[4] & 1) == 1) {
                            ended++;
                        } else if (head[3] == 4 && (head[4] & 1) == 0) {
                            Frame(batch, 4, 1, 0, []);
                        }
                    }
                }
            }

            sent += count;
        }

        return total.ToString();
    }
}
