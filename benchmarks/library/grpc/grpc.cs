using System.Net;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using P = Bench.Grpc;

// Port of grpc.sb: Grpc.AspNetCore on Kestrel (HTTP/2 without TLS) and a
// Grpc.Net.Client channel in one process, over loopback: so many unary
// calls one after another, or one server-streaming call of so many
// messages, from grpc.proto.
[Benchmark("library/grpc", "unary", 1000)]
[Benchmark("library/grpc", "stream", 10000)]
static class LibraryGrpc {
    sealed class Served : P.Points.PointsBase {
        public override Task<P.Point> Echo(P.Point request, ServerCallContext context) => Task.FromResult(request);

        public override async Task Stream(P.Count request, IServerStreamWriter<P.Point> responses, ServerCallContext context) {
            for (var i = 0; i < request.N; i++) {
                await responses.WriteAsync(Point(i));
            }
        }
    }

    static P.Point Point(long i) => new P.Point { Id = i, Name = "point", Value = i + 0.5 };

    public static Func<string> Setup(string mode, int count) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        var app = builder.Build();
        app.MapGrpcService<Served>();
        app.StartAsync().GetAwaiter().GetResult();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var port = new Uri(address).Port;
        var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{port}", new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler { UseProxy = false } });
        var client = new P.Points.PointsClient(channel);
        return () => RunAsync(client, mode, count).GetAwaiter().GetResult();
    }

    static async Task<string> RunAsync(P.Points.PointsClient client, string mode, int count) {
        long sum = 0;
        if (mode == "unary") {
            for (var i = 0; i < count; i++) {
                sum += (await client.EchoAsync(Point(i))).Id;
            }
        } else {
            using var call = client.Stream(new P.Count { N = count });
            await foreach (var got in call.ResponseStream.ReadAllAsync()) {
                sum += got.Id;
            }
        }

        return sum.ToString();
    }
}
