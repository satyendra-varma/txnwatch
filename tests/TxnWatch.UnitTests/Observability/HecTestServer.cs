using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// An HTTPS endpoint on 127.0.0.1 that answers every request the way HEC does (<c>200 {"text":"Success","code":0}</c>)
/// and keeps the request bodies. One request per connection. Failed TLS handshakes are counted, not thrown.
/// </summary>
internal sealed class HecTestServer : IDisposable
{
    private const string Answer = """{"text":"Success","code":0}""";

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 serverCertificate;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentQueue<string> bodies = new();
    private readonly Task acceptLoop;
    private int failedHandshakes;

    public HecTestServer(X509Certificate2 serverCertificate)
    {
        this.serverCertificate = serverCertificate;
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = AcceptAsync();
    }

    public int Port { get; }

    public Uri Url => new($"https://127.0.0.1:{Port}");

    /// <summary>Every request body received so far, in arrival order.</summary>
    public IReadOnlyList<string> Bodies => [.. bodies];

    public int FailedHandshakes => Volatile.Read(ref failedHandshakes);

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        try
        {
            acceptLoop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The listener was stopped under the pending accept.
        }

        stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(stop.Token);
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        await using (var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
        {
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = serverCertificate }, stop.Token);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                // The client refused the certificate (or hung up during the handshake).
                Interlocked.Increment(ref failedHandshakes);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                bodies.Enqueue(await ReadBodyAsync(tls, stop.Token));
                var response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Answer.Length}\r\nConnection: close\r\n\r\n{Answer}");
                await tls.WriteAsync(response, stop.Token);
                await tls.FlushAsync(stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The client went away, or the test ended.
            }
        }
    }

    /// <summary>Headers up to the blank line, then Content-Length bytes of body (HttpClient sends one for these requests).</summary>
    private static async Task<string> ReadBodyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var received = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int headerEnd;
        while ((headerEnd = IndexOfBlankLine(received.GetBuffer(), (int)received.Length)) < 0)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                throw new IOException("The connection closed inside the headers");
            }

            received.Write(buffer, 0, read);
        }

        var headers = Encoding.ASCII.GetString(received.GetBuffer(), 0, headerEnd);
        var length = headers.Split("\r\n")
            .Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(line => int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture))
            .Single();

        var bodyStart = headerEnd + 4;
        while (received.Length - bodyStart < length)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                throw new IOException("The connection closed inside the body");
            }

            received.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(received.GetBuffer(), bodyStart, length);
    }

    private static int IndexOfBlankLine(byte[] data, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }
}
