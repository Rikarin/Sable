using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Port of http3.sb: HttpClient (SocketsHttpHandler) over loopback HTTP/3,
// against the same bare server, of System.Net.Quic (MsQuic: in Windows
// itself, libmsquic on Linux, none on macOS), the server's certificate of
// P-256, self-signed and pinned by the client. Where QuicListener.IsSupported
// is false the port throws, and is left out. It listens on IPv6 loopback:
// on IPv4 loopback, MsQuic on Windows 11 refused HttpClient's connection (an
// ALPN error by "localhost", a timeout by 127.0.0.1).
#pragma warning disable CA1416 // QuicListener.IsSupported is checked.
[Benchmark("library/http3", "requests", 200)]
[Benchmark("library/http3", "download", 4_194_304)]
static class LibraryHttp3 {
    static readonly List<SslApplicationProtocol> Protocols = [SslApplicationProtocol.Http3];

    public static Func<string> Setup(string mode, int count) {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported) {
            throw new PlatformNotSupportedException("System.Net.Quic: no MsQuic here");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        var requests = mode == "requests" ? count : 1;
        var bodySize = mode == "requests" ? 64 : count;
        return () => RunAsync(certificate, requests, bodySize).GetAwaiter().GetResult();
    }

    static async Task Answer(QuicStream stream, byte[] response) {
        await using (stream) {
            var buffer = new byte[4096];
            while (await stream.ReadAsync(buffer) > 0) {
            }

            await stream.WriteAsync(response, completeWrites: true);
        }
    }

    static async Task Serve(QuicListener listener, int requests, int bodySize) {
        await using var connection = await listener.AcceptConnectionAsync();
        // The control stream: its type, and SETTINGS of nothing.
        await using var control = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional);
        await control.WriteAsync(new byte[] { 0x00, 0x04, 0x00 });
        var response = new List<byte> { 0x01, 0x03, 0x00, 0x00, 0xD9, 0x00 };
        AppendVarint(response, bodySize);
        response.AddRange(Enumerable.Repeat((byte)120, bodySize));
        var bytes = response.ToArray();
        var answered = 0;
        var answers = new List<Task>();
        // The client's control and QPACK streams, kept: one let go is
        // stopped, and the client takes that as the connection's end.
        var kept = new List<QuicStream>();
        try {
            while (answered < requests) {
                var stream = await connection.AcceptInboundStreamAsync();
                if (stream.Type != QuicStreamType.Bidirectional) {
                    kept.Add(stream);
                    continue;
                }

                answers.Add(Answer(stream, bytes));
                answered++;
            }

            await Task.WhenAll(answers);
            // Until the client closes: its streams that come after are let be.
            while (true) {
                kept.Add(await connection.AcceptInboundStreamAsync());
            }
        } catch (QuicException) {
        }
    }

    static void AppendVarint(List<byte> bytes, long value) {
        if (value < 64) {
            bytes.Add((byte)value);
        } else if (value < 16384) {
            bytes.Add((byte)(0x40 | (value >> 8)));
            bytes.Add((byte)value);
        } else if (value < 1 << 30) {
            bytes.Add((byte)(0x80 | (value >> 24)));
            bytes.Add((byte)(value >> 16));
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)value);
        } else {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
    }

    static async Task<string> RunAsync(X509Certificate2 certificate, int requests, int bodySize) {
        await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions {
            ListenEndPoint = new IPEndPoint(IPAddress.IPv6Loopback, 0),
            ApplicationProtocols = Protocols,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions {
                DefaultStreamErrorCode = 0x10C,
                DefaultCloseErrorCode = 0x100,
                MaxInboundUnidirectionalStreams = 10,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions {
                    ServerCertificate = certificate,
                    ApplicationProtocols = Protocols,
                },
            }),
        });
        var url = $"https://[::1]:{listener.LocalEndPoint.Port}/data";
        var server = Task.Run(() => Serve(listener, requests, bodySize));
        var total = 0;
        var handler = new SocketsHttpHandler {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            SslOptions = new SslClientAuthenticationOptions {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, got, _, _) => got is not null && got.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData),
            },
        };
        using (var client = new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version30, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact }) {
            for (var i = 0; i < requests; i++) {
                total += (await client.GetByteArrayAsync(url)).Length;
            }
        }

        await server;
        return total.ToString();
    }
}
