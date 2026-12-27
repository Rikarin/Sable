using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// Port of quic.sb: System.Net.Quic (MsQuic: in Windows itself, libmsquic
// on Linux, none on macOS) over loopback, the server's certificate of
// P-256, self-signed and pinned by the client, AES-128-GCM where MsQuic
// lets it be chosen. Where QuicListener.IsSupported is false the port
// throws, and is left out.
#pragma warning disable CA1416 // QuicListener.IsSupported is checked.
[Benchmark("library/quic", "handshakes", 20)]
[Benchmark("library/quic", "bulk", 4_194_304)]
static class LibraryQuic {
    static readonly List<SslApplicationProtocol> Protocols = [new SslApplicationProtocol("bench")];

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
        var connections = mode == "handshakes" ? count : 1;
        var bytes = mode == "handshakes" ? 1 : count;
        return () => RunAsync(certificate, connections, bytes).GetAwaiter().GetResult();
    }

    static async Task<int> Serve(QuicListener listener, int connections) {
        var total = 0;
        var buffer = new byte[65536];
        for (var i = 0; i < connections; i++) {
            await using var connection = await listener.AcceptConnectionAsync();
            await using var stream = await connection.AcceptInboundStreamAsync();
            var got = 0;
            while (true) {
                var read = await stream.ReadAsync(buffer);
                if (read == 0) {
                    break;
                }

                got = checked(got + read);
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes(got.ToString()), completeWrites: true);
            await stream.WritesClosed;
            total = checked(total + got);
        }

        return total;
    }

    static async Task<int> Ask(IPEndPoint address, X509Certificate2 pinned, int count) {
        await using var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions {
            RemoteEndPoint = address,
            DefaultStreamErrorCode = 0,
            DefaultCloseErrorCode = 0,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions {
                TargetHost = "localhost",
                ApplicationProtocols = Protocols,
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && certificate.GetRawCertData().AsSpan().SequenceEqual(pinned.RawData),
            },
        });
        await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        var chunk = new byte[16384];
        Array.Fill(chunk, (byte)1);
        var sent = 0;
        while (sent < count) {
            var n = Math.Min(count - sent, chunk.Length);
            await stream.WriteAsync(chunk.AsMemory(0, n), completeWrites: sent + n == count);
            sent += n;
        }

        var answer = new MemoryStream();
        var buffer = new byte[64];
        while (true) {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) {
                break;
            }

            answer.Write(buffer, 0, read);
        }

        await connection.CloseAsync(0);
        return int.Parse(Encoding.ASCII.GetString(answer.ToArray()));
    }

    static async Task<string> RunAsync(X509Certificate2 certificate, int connections, int bytes) {
        await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApplicationProtocols = Protocols,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions {
                DefaultStreamErrorCode = 0,
                DefaultCloseErrorCode = 0,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions {
                    ServerCertificate = certificate,
                    ApplicationProtocols = Protocols,
                },
            }),
        });
        var address = listener.LocalEndPoint;
        var server = Task.Run(() => Serve(listener, connections));
        var answered = 0;
        for (var i = 0; i < connections; i++) {
            answered = checked(answered + await Ask(address, certificate, bytes));
        }

        var read = await server;
        return (read + answered).ToString();
    }
}
