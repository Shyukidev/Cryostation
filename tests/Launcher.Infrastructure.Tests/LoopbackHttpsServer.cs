using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Launcher.Infrastructure.Http;

namespace Launcher.Infrastructure.Tests;

internal enum LoopbackEnding
{
    Close,
    Reset,
    Stall
}

internal sealed record LoopbackRequest(string Method, string Target, IReadOnlyDictionary<string, string> Headers);

internal sealed record LoopbackResponse
{
    public int Status { get; init; } = 200;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; } = [];

    public byte[] Body { get; init; } = [];

    /// <summary>The <c>Content-Length</c> to declare; <see langword="null"/> declares the body length.</summary>
    public long? DeclaredLength { get; init; }

    /// <summary>Sends no <c>Content-Length</c>, so the body ends when the connection closes.</summary>
    public bool OmitContentLength { get; init; }

    /// <summary>Sends only this many body bytes; <see langword="null"/> sends all of them.</summary>
    public int? BodyBytesToSend { get; init; }

    public bool StallBeforeHeaders { get; init; }

    /// <summary>
    /// Sends the body one byte at a time with this pause after each byte: a slow-drip server that
    /// never trips the inactivity timeout. <see langword="null"/> sends the body at once.
    /// </summary>
    public TimeSpan? DripInterval { get; init; }

    public LoopbackEnding Ending { get; init; } = LoopbackEnding.Close;
}

/// <summary>
/// A minimal HTTPS/1.1 server on 127.0.0.1 for transport tests. Each connection serves one
/// scripted response and closes. Its self-signed certificate is trusted only by handlers
/// from <see cref="CreateTrustingHandler"/>, which pin the exact certificate.
/// </summary>
internal sealed class LoopbackHttpsServer : IAsyncDisposable
{
    private const int MaxRequestHeadBytes = 16 * 1024;

    private readonly Func<LoopbackRequest, LoopbackResponse> _respond;
    private readonly X509Certificate2 _certificate;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<LoopbackRequest> _requests = new();
    private readonly ConcurrentQueue<Task> _connections = new();
    private readonly Task _acceptLoop;
    private int _connectionCount;

    public LoopbackHttpsServer(Func<LoopbackRequest, LoopbackResponse> respond)
    {
        _respond = respond;
        _certificate = CreateCertificate();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUri = new Uri($"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public Uri BaseUri { get; }

    public int ConnectionCount => Volatile.Read(ref _connectionCount);

    public IReadOnlyList<LoopbackRequest> Requests => [.. _requests];

    /// <summary>The production handler, additionally trusting this server's certificate only.</summary>
    public SocketsHttpHandler CreateTrustingHandler(HttpTransferOptions options)
    {
        var handler = SecureHttpClient.CreateHandler(options);
        var pinned = _certificate.RawData;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null && certificate.GetRawCertData().AsSpan().SequenceEqual(pinned);
        return handler;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _acceptLoop;
        await Task.WhenAll(_connections);
        _stop.Dispose();
        _certificate.Dispose();
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));

        // Windows TLS cannot use an ephemeral key, so the certificate is reloaded with a
        // temporary key container that Dispose deletes.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), password: null);
    }

    private static async Task<LoopbackRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestHeadBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                return null;
            }

            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                return Parse(Encoding.ASCII.GetString(buffer, 0, end));
            }
        }

        throw new InvalidDataException("The request head is too large.");
    }

    private static LoopbackRequest Parse(string head)
    {
        var lines = head.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
        }

        return new LoopbackRequest(requestLine[0], requestLine[1], headers);
    }

    private static async Task WriteResponseAsync(
        TcpClient client,
        SslStream stream,
        LoopbackResponse response,
        CancellationToken cancellationToken)
    {
        if (response.StallBeforeHeaders)
        {
            await WaitForCloseAsync(stream, cancellationToken);
            return;
        }

        var head = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {response.Status} Test\r\n")
            .Append("Connection: close\r\n");
        foreach (var (name, value) in response.Headers)
        {
            head.Append(CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
        }

        if (!response.OmitContentLength)
        {
            head.Append(CultureInfo.InvariantCulture, $"Content-Length: {response.DeclaredLength ?? response.Body.Length}\r\n");
        }

        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellationToken);
        var count = Math.Min(response.BodyBytesToSend ?? response.Body.Length, response.Body.Length);
        if (response.DripInterval is { } interval)
        {
            for (var index = 0; index < count; index++)
            {
                await stream.WriteAsync(response.Body.AsMemory(index, 1), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                await Task.Delay(interval, cancellationToken);
            }
        }
        else
        {
            await stream.WriteAsync(response.Body.AsMemory(0, count), cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        switch (response.Ending)
        {
            case LoopbackEnding.Stall:
                await WaitForCloseAsync(stream, cancellationToken);
                break;
            case LoopbackEnding.Reset:
                client.Client.LingerState = new LingerOption(true, 0);
                client.Client.Close();
                break;
            default:
                await stream.ShutdownAsync();
                break;
        }
    }

    /// <summary>Holds the connection open until the client closes it or the server stops.</summary>
    private static async Task WaitForCloseAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[256];
        while (await stream.ReadAsync(buffer, cancellationToken) > 0)
        {
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            Interlocked.Increment(ref _connectionCount);
            _connections.Enqueue(Task.Run(() => ServeAsync(client)));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await using (stream)
                {
                    await stream.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions { ServerCertificate = _certificate },
                        _stop.Token);
                    var request = await ReadRequestAsync(stream, _stop.Token);
                    if (request is null)
                    {
                        return;
                    }

                    _requests.Enqueue(request);
                    await WriteResponseAsync(client, stream, _respond(request), _stop.Token);
                }
            }
            catch (Exception exception) when (exception is IOException
                                                  or AuthenticationException
                                                  or OperationCanceledException
                                                  or SocketException
                                                  or ObjectDisposedException)
            {
                // The client disconnected or rejected the certificate, or the server stopped.
            }
        }
    }
}
