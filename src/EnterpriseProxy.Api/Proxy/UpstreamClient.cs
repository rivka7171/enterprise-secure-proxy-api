using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using EnterpriseProxy.Api.Errors;
using EnterpriseProxy.Api.Security;

namespace EnterpriseProxy.Api.Proxy;

public sealed record UpstreamCall(
    HttpMethod Method,
    Uri Url,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    byte[]? Body,
    string CorrelationId,
    TimeSpan Timeout,
    bool AllowPrivateAddress);

/// <summary>
/// A response whose headers have arrived. The body is still unread, so the linked token (caller
/// cancellation plus timeout) must stay alive until the body has been relayed. Dispose when done.
/// </summary>
public sealed class UpstreamResponse(HttpResponseMessage message, CancellationTokenSource lifetime) : IDisposable
{
    public HttpResponseMessage Message { get; } = message;
    public CancellationToken Token => lifetime.Token;

    public void Dispose()
    {
        Message.Dispose();
        lifetime.Dispose();
    }
}

public sealed class UpstreamClient(IHttpClientFactory httpClientFactory)
{
    public const string ClientName = "upstream";
    public static readonly HttpRequestOptionsKey<bool> AllowPrivateKey = new("proxy.allowPrivateAddress");

    /// <summary>
    /// Sends the call, exactly once, with the destination timeout and the caller's cancellation token.
    /// Caller cancellation surfaces as OperationCanceledException; a timeout as <see cref="ProxyError.UpstreamTimeout"/>.
    /// </summary>
    public async Task<UpstreamResponse> SendAsync(UpstreamCall call, CancellationToken callerToken)
    {
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        lifetime.CancelAfter(call.Timeout);
        try
        {
            using var request = CreateRequest(call);
            var client = httpClientFactory.CreateClient(ClientName);
            var message = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lifetime.Token);
            return new UpstreamResponse(message, lifetime);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            lifetime.Dispose();
            throw;
        }
        catch (OperationCanceledException)
        {
            lifetime.Dispose();
            throw new ProxyException(ProxyError.UpstreamTimeout);
        }
        catch (HttpRequestException ex)
        {
            lifetime.Dispose();
            // The exception text can hold host names: keep only its category for the audit reason.
            throw new ProxyException(ProxyError.UpstreamConnectionFailed, $"http_request_{ex.HttpRequestError}");
        }
    }

    private static HttpRequestMessage CreateRequest(UpstreamCall call)
    {
        var request = new HttpRequestMessage(call.Method, call.Url);
        request.Options.Set(AllowPrivateKey, call.AllowPrivateAddress);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "EnterpriseProxy/1.0");
        request.Headers.TryAddWithoutValidation(Middleware.CorrelationIdMiddleware.HeaderName, call.CorrelationId);
        foreach (var (name, value) in call.Headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (call.Body is not null)
        {
            request.Content = new ByteArrayContent(call.Body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        return request;
    }

    /// <summary>
    /// The only handler used for upstream calls. No redirects, no cookie jar (a shared jar would
    /// carry one caller's upstream cookies to another), no system proxy, no decompression, and a
    /// connect step that refuses blocked addresses after DNS resolution.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxResponseHeadersLength = 32,
        ConnectCallback = ConnectAsync,
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var allowPrivate = context.InitialRequestMessage.Options.TryGetValue(AllowPrivateKey, out var allow) && allow;
        var host = context.DnsEndPoint.Host;

        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct);

        // Refuse if any resolved address is blocked, so a mixed DNS answer cannot be used to pick one.
        if (addresses.Length == 0 || AddressGuard.IsLocalName(host) || addresses.Any(a => AddressGuard.IsBlocked(a, allowPrivate)))
        {
            throw new HttpRequestException(HttpRequestError.Unknown, "Destination address is not permitted.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
