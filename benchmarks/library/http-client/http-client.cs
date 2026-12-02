using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

// Port of http-client.sb: HttpClient (SocketsHttpHandler) over loopback
// HTTP/1.1, against a server of raw sockets in the same process that reads
// each request's head and answers it with bytes made once.
[Benchmark("library/http-client", "requests", 200)]
[Benchmark("library/http-client", "download", 4_194_304)]
static class LibraryHttpClient {
    public static Func<string> Setup(string mode, int count) {
        var requests = mode == "requests" ? count : 1;
        var bodySize = mode == "requests" ? 64 : count;
        return () => RunAsync(requests, bodySize).GetAwaiter().GetResult();
    }

    static async Task Serve(Socket listener, int requests, int bodySize) {
        using var socket = await listener.AcceptAsync();
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {bodySize}\r\n\r\n");
        var response = new byte[head.Length + bodySize];
        head.CopyTo(response, 0);
        Array.Fill(response, (byte)120, head.Length, bodySize);
        var buffer = new byte[16384];
        var held = 0;
        for (var i = 0; i <= requests; i++) {
            // A request's head, to its empty line.
            int end;
            while ((end = buffer.AsSpan(0, held).IndexOf("\r\n\r\n"u8)) < 0) {
                var read = await socket.ReceiveAsync(buffer.AsMemory(held));
                if (read == 0) {
                    return;
                }

                held += read;
            }

            held -= end + 4;
            buffer.AsSpan(end + 4, held).CopyTo(buffer);
            if (i < requests) {
                await socket.SendAsync(response);
            }
        }
    }

    static async Task<string> RunAsync(int requests, int bodySize) {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(16);
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndPoint!).Port}/data";
        var server = Task.Run(() => Serve(listener, requests, bodySize));
        var total = 0;
        using (var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AutomaticDecompression = DecompressionMethods.None })) {
            for (var i = 0; i < requests; i++) {
                total += (await client.GetByteArrayAsync(url)).Length;
            }
        }

        await server;
        return total.ToString();
    }
}
