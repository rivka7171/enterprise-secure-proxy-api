using System.Net;
using System.Text.Json;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Middleware;
using EnterpriseProxy.Api.Proxy;
using EnterpriseProxy.Api.Security;
using EnterpriseProxy.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseProxy.Tests;

/// <summary>Address guard (SSRF), configuration sanity, and leakage: no error body may reveal internals, and correlation IDs cannot carry injected text.</summary>
public class SecurityTests : IDisposable
{
    private const string InternalHost = "billing-db-7.corp.internal";
    private readonly ProxyFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("::ffff:127.0.0.1", true)]     // IPv4-mapped
    [InlineData("8.8.8.8", false)]
    public void AlwaysBlockedAndPublicAddresses(string address, bool blocked)
    {
        Assert.Equal(blocked, AddressGuard.IsBlocked(IPAddress.Parse(address), allowPrivate: true));
        Assert.Equal(blocked, AddressGuard.IsBlocked(IPAddress.Parse(address), allowPrivate: false));
    }

    private static OperationConfig Config(Action<Operation>? change = null)
    {
        var operation = TestData.Operation(TestData.Destination());
        change?.Invoke(operation);
        return OperationConfig.From(operation);
    }

    [Theory]
    [InlineData("/customers/../{urlId}")]
    [InlineData("/customers/{other}")]       // no rule for it
    public void BadPathTemplate_IsInvalid(string template) =>
        Assert.NotNull(ConfigValidator.Check(Config(o => o.PathTemplate = template)));

    private static readonly string[] Forbidden =
    [
        InternalHost, "10.9.8.7", "Exception", "at EnterpriseProxy", "StackTrace", ".cs:line", "System.", "Microsoft.",
        "Password", "KeyReference", "test-key", "SELECT ", "sqlite", "billing-secret",
    ];

    private async Task<List<(string Scenario, HttpResponseMessage Response)>> RunScenarios()
    {
        var destination = TestData.Destination("billing", $"https://{InternalHost}/api");
        var secure = TestData.Operation(destination, "billing.secure");
        secure.RequiresEncryption = true;
        secure.EncryptionProfile = new EncryptionProfile { Name = "p", KeyReference = ProxyFactory.KeyReference };
        var disabled = TestData.Operation(destination, "billing.off");
        disabled.IsEnabled = false;
        _factory.Seed(db => db.Operations.AddRange(TestData.Operation(destination, "billing.get"), secure, disabled));
        var client = _factory.CreateProxyClient();
        var results = new List<(string, HttpResponseMessage)>();

        results.Add(("unknown operation", await client.ExecuteAsync("billing.nope", new { urlId = "1" })));
        results.Add(("disabled operation", await client.ExecuteAsync("billing.off", new { urlId = "1" })));
        results.Add(("bad envelope", await client.PostRawAsync("{\"clientId\":\"billing.get\",\"url\":\"http://x\"}")));
        results.Add(("bad content type", await client.PostRawAsync("{}", "text/plain")));
        results.Add(("invalid parameter", await client.ExecuteAsync("billing.get", new { urlId = "1", extra = "x" })));
        results.Add(("path traversal", await client.ExecuteAsync("billing.get", new { urlId = "../etc" })));
        results.Add(("bad encrypted payload", await client.PostRawAsync(
            JsonSerializer.Serialize(new { clientId = "billing.secure", encryptedPayload = "AAAA" }))));

        _factory.Destination.Responder = (_, _) => Task.FromResult(RecordingHandler.Json(
            HttpStatusCode.InternalServerError, $"{{\"error\":\"at Billing.Db.Query() on {InternalHost}\"}}"));
        results.Add(("upstream 500", await client.ExecuteAsync("billing.get", new { urlId = "1" })));

        _factory.Destination.Responder = (_, _) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, $"No connection could be made to {InternalHost}:443 (10.9.8.7)");
        results.Add(("connection failure", await client.ExecuteAsync("billing.get", new { urlId = "1" })));

        _factory.Destination.Responder = (_, _) => throw new InvalidOperationException($"billing-secret failure at {InternalHost}");
        results.Add(("unexpected failure in the destination handler", await client.ExecuteAsync("billing.get", new { urlId = "1" })));
        return results;
    }

    [Fact]
    public async Task ErrorResponses_DoNotLeakInternalDetails()
    {
        var results = await RunScenarios();

        foreach (var (scenario, response) in results)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("proxy", response.ProxySource());
            using var json = JsonDocument.Parse(body);
            Assert.True(json.RootElement.TryGetProperty("code", out _), $"{scenario}: no error code");
            Assert.True(json.RootElement.TryGetProperty("correlationId", out _), $"{scenario}: no correlation id");
            foreach (var forbidden in Forbidden)
            {
                Assert.False(body.Contains(forbidden, StringComparison.OrdinalIgnoreCase), $"{scenario}: body contains '{forbidden}'");
            }
        }
    }

    private static DefaultHttpContext NewContext()
    {
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        return http;
    }

    [Theory]
    [InlineData("")]
    [InlineData("abcdefgh\n")] // trailing newline: the regression behind the `$` anchor defect
    public async Task CorrelationId_InvalidOrMissingHeaderIsReplaced(string supplied)
    {
        var http = NewContext();
        if (supplied.Length > 0)
        {
            http.Request.Headers[CorrelationIdMiddleware.HeaderName] = supplied;
        }
        var middleware = new CorrelationIdMiddleware(_ => Task.CompletedTask, NullLogger<CorrelationIdMiddleware>.Instance);

        await middleware.InvokeAsync(http);

        Assert.NotEqual(supplied, http.TraceIdentifier);
        Assert.Matches("^[a-f0-9]{32}$", http.TraceIdentifier);
    }
}
