using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Proxy;
using EnterpriseProxy.Tests.Support;

namespace EnterpriseProxy.Tests;

/// <summary>Requests that pass every check and reach the mock destination: forwarding, timeouts, cancellation, upstream failures, size limits, and the connection guard.</summary>
public class UpstreamTests : IDisposable
{
    private readonly ProxyFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private Destination SeedCustomerGet(Action<Destination>? configure = null, Action<Operation>? configureOperation = null)
    {
        var destination = TestData.Destination();
        configure?.Invoke(destination);
        var operation = TestData.Operation(destination);
        configureOperation?.Invoke(operation);
        _factory.Seed(db => db.Operations.Add(operation));
        return destination;
    }

    [Fact]
    public async Task ValidOperation_IsForwardedToConfiguredDestination()
    {
        SeedCustomerGet();

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "123" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"ok\":true}", await response.Content.ReadAsStringAsync());
        Assert.Equal("upstream", response.ProxySource());
        var forwarded = Assert.Single(_factory.Destination.Requests);
        Assert.Equal(HttpMethod.Get, forwarded.Method);
        Assert.Equal("https://mock.internal/api/customers/123", forwarded.Uri.ToString());
        Assert.Null(forwarded.Body);
    }

    [Fact]
    public async Task UnknownParameter_IsForwardedInBodyOnly_WhenPolicyAllowsIt()
    {
        SeedCustomerGet(configureOperation: o =>
        {
            o.HttpMethod = "POST";
            o.UnknownParameterPolicy = UnknownParameterPolicy.AllowInBody;
        });

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1", extra = new { a = 1 } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(_factory.Destination.Requests);
        Assert.Equal("{\"extra\":{\"a\":1}}", forwarded.Body);
        Assert.Equal("", forwarded.Uri.Query);
        Assert.Equal("/api/customers/1", forwarded.Uri.AbsolutePath);
    }

    [Fact]
    public async Task DisallowedHeaders_AreNotForwarded()
    {
        // Authorization and Cookie are even allowlisted here: the hard deny list still wins.
        SeedCustomerGet(configureOperation: o =>
        {
            o.HeaderRules.Add(new HeaderRule { HeaderName = "Authorization" });
            o.HeaderRules.Add(new HeaderRule { HeaderName = "Cookie" });
        });

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" }, r =>
        {
            r.Headers.TryAddWithoutValidation("X-Tenant", "acme");
            r.Headers.TryAddWithoutValidation("Authorization", "Bearer caller-token");
            r.Headers.TryAddWithoutValidation("Cookie", "session=abc");
            r.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic xyz");
            r.Headers.TryAddWithoutValidation("X-Forwarded-For", "6.6.6.6");
            r.Headers.TryAddWithoutValidation("X-Other", "nope");
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var headers = Assert.Single(_factory.Destination.Requests).Headers;
        Assert.Equal("acme", headers["X-Tenant"].Single());
        foreach (var denied in new[] { "Authorization", "Cookie", "Proxy-Authorization", "X-Forwarded-For", "X-Other" })
        {
            Assert.DoesNotContain(denied, headers.Keys, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task EncryptedOperation_ValidPayload_IsDecryptedAndForwarded()
    {
        SeedCustomerGet(configureOperation: o =>
        {
            o.RequiresEncryption = true;
            o.EncryptionProfile = new EncryptionProfile { Name = "p", KeyReference = ProxyFactory.KeyReference };
        });
        var payload = PayloadEncryptor.EncryptToBase64(_factory.EncryptionKey, "customer.get", "{\"urlId\":\"77\"}");

        var response = await _factory.CreateProxyClient().PostRawAsync(
            JsonSerializer.Serialize(new { clientId = "customer.get", encryptedPayload = payload }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/api/customers/77", Assert.Single(_factory.Destination.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task UpstreamTimeout_Returns504()
    {
        SeedCustomerGet(d => d.TimeoutSeconds = 1);
        _factory.Destination.Responder = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null!;
        };

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("upstream_timeout", await response.ErrorCodeAsync());
        Assert.Equal("proxy", response.ProxySource());
        Assert.Equal(1, _factory.Destination.Cancellations); // the upstream call was actually cancelled
    }

    [Fact]
    public async Task CallerCancellation_IsPropagatedToUpstream()
    {
        SeedCustomerGet();
        var reached = new TaskCompletionSource();
        _factory.Destination.Responder = async (_, ct) =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null!;
        };
        using var cts = new CancellationTokenSource();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/proxy/execute")
        {
            Content = new StringContent("{\"clientId\":\"customer.get\",\"json\":{\"urlId\":\"1\"}}", System.Text.Encoding.UTF8, "application/json"),
        };

        var pending = _factory.CreateProxyClient().SendAsync(request, cts.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_factory.Destination.Cancellations == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.Equal(1, _factory.Destination.Cancellations);
        Assert.Single(_factory.Destination.Requests);
    }

    [Fact]
    public async Task UpstreamClientError_PassesThroughStatusAndBody()
    {
        SeedCustomerGet();
        _factory.Destination.Responder = (_, _) => Task.FromResult(
            RecordingHandler.Json(HttpStatusCode.NotFound, "{\"error\":\"no such customer\"}"));

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("{\"error\":\"no such customer\"}", await response.Content.ReadAsStringAsync());
        Assert.Equal("upstream", response.ProxySource());
    }

    [Fact]
    public async Task UpstreamServerError_BecomesProxyGatewayError_WithoutUpstreamBody()
    {
        SeedCustomerGet();
        _factory.Destination.Responder = (_, _) => Task.FromResult(RecordingHandler.Json(
            HttpStatusCode.InternalServerError, "{\"stack\":\"at Secret.Internal.Service.Method() in db-host-7\"}"));

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("upstream_error", await response.ErrorCodeAsync());
        Assert.Equal("proxy", response.ProxySource());
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"upstreamStatus\":500", body);
        Assert.DoesNotContain("Secret.Internal", body);
        Assert.DoesNotContain("db-host-7", body);
    }

    [Fact]
    public async Task UpstreamConnectionFailure_Returns502_WithoutHostDetails()
    {
        SeedCustomerGet();
        _factory.Destination.Responder = (_, _) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made to mock.internal:443 (10.9.8.7)");

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("upstream_connection_failed", await response.ErrorCodeAsync());
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("10.9.8.7", body);
        Assert.DoesNotContain("mock.internal", body);
    }

    [Fact]
    public async Task OversizedResponse_ByContentLength_IsNotPassedThrough()
    {
        SeedCustomerGet(d => d.MaxResponseBytes = 100);
        _factory.Destination.Responder = (_, _) => Task.FromResult(
            RecordingHandler.Json(HttpStatusCode.OK, new string('x', 500)));

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("response_too_large", await response.ErrorCodeAsync());
        Assert.DoesNotContain("xxxxx", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OversizedResponse_WithoutContentLength_IsAbortedMidStream_AndNeverExceedsTheLimit()
    {
        SeedCustomerGet(d => d.MaxResponseBytes = 100);
        _factory.Destination.Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnknownLengthStream(new string('x', 5000), chunk: 60)),
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/proxy/execute")
        {
            Content = new StringContent("{\"clientId\":\"customer.get\",\"json\":{\"urlId\":\"1\"}}", System.Text.Encoding.UTF8, "application/json"),
        };

        long received = 0;
        await Record.ExceptionAsync(async () =>
        {
            using var response = await _factory.CreateProxyClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            await using var body = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[1024];
            int read;
            while ((read = await body.ReadAsync(buffer)) > 0)
            {
                received += read;
            }
        });

        Assert.True(received <= 100, $"relayed {received} bytes, limit is 100");
        Assert.Single(_factory.Destination.Requests);
    }

    private static async Task<(Exception? Failure, bool Connected)> TryReach(string host, bool allowPrivate)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var handler = UpstreamClient.CreateHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}:{port}/");
        request.Options.Set(UpstreamClient.AllowPrivateKey, allowPrivate);

        var failure = await Record.ExceptionAsync(() => client.SendAsync(request));
        await Task.Delay(100);
        return (failure, listener.Pending());
    }

    [Theory]
    [InlineData("127.0.0.1", true)] // loopback is blocked even when private ranges are allowed
    public async Task LoopbackDestination_IsNeverConnected(string host, bool allowPrivate)
    {
        var (failure, connected) = await TryReach(host, allowPrivate);

        Assert.IsType<HttpRequestException>(failure);
        Assert.False(connected, "the proxy opened a connection to a blocked address");
    }

    /// <summary>A stream that reports no length (so the content is sent chunked) and returns at most <paramref name="chunk"/> bytes per read.</summary>
    private sealed class UnknownLengthStream(string content, int chunk) : Stream
    {
        private readonly MemoryStream _inner = new(System.Text.Encoding.UTF8.GetBytes(content));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, chunk));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
