using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A web server on the loopback address that answers every connection with whatever the test writes, byte by byte, and
/// keeps the connection open until the test is over: a download that goes silent, not one that ends.
/// </summary>
internal sealed class LoopbackServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, Stream, CancellationToken, Task> _answer;
    private readonly X509Certificate2? _certificate;
    private readonly List<string> _requests = [];

    /// <param name="answer">Gets the path that was asked for, writes the whole answer (<see cref="HeadersAsync"/> first).</param>
    /// <param name="https">Serve https with a certificate made for the test, which nobody trusts.</param>
    public LoopbackServer(Func<string, Stream, CancellationToken, Task> answer, bool https = false)
    {
        _answer = answer;
        if (https) _certificate = SelfSigned();
        _listener.Start();
        Url = $"{(https ? "https" : "http")}://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = AcceptAsync();
    }

    public string Url { get; }

    /// <summary>The paths asked for so far.</summary>
    public string[] Requests { get { lock (_requests) return [.. _requests]; } }

    public static Task HeadersAsync(Stream stream, string status, long length, CancellationToken ct, string extra = "") =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {length}\r\n{extra}\r\n"), ct).AsTask();

    /// <summary>The headers of a large file and its first bytes, then nothing.</summary>
    public static async Task StallAsync(Stream stream, CancellationToken ct)
    {
        await HeadersAsync(stream, "200 OK", 1_000_000, ct);
        await stream.WriteAsync(new byte[1000], ct);
        await stream.FlushAsync(ct);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (_certificate is not null)
                {
                    var tls = new SslStream(stream);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.None }, _stop.Token);
                    stream = tls;
                }
                var request = new StringBuilder();
                var buffer = new byte[4096];
                while (!request.ToString().Contains("\r\n\r\n"))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0) return;
                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                var path = request.ToString().Split(' ')[1];
                lock (_requests) _requests.Add(path);
                await _answer(path, stream, _stop.Token);
                await stream.FlushAsync(_stop.Token);
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or AuthenticationException) { }
        }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel cannot serve with a key that exists in memory only.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate?.Dispose();
    }
}
