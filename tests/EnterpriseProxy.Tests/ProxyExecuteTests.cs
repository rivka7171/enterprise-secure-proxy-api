using System.Net;
using System.Text;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Tests.Support;

namespace EnterpriseProxy.Tests;

/// <summary>Request envelope and pre-forwarding checks through the real HTTP pipeline. Every rejection must leave the destination untouched.</summary>
public class ProxyExecuteTests : IDisposable
{
    private readonly ProxyFactory _factory = new(new() { ["Proxy:MaxEnvelopeBytes"] = "1024" });

    public void Dispose() => _factory.Dispose();

    private void Seed(Operation operation) => _factory.Seed(db => db.Operations.Add(operation));

    private async Task AssertRejected(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await response.ErrorCodeAsync());
        Assert.Equal("proxy", response.ProxySource());
        Assert.Empty(_factory.Destination.Requests);
    }

    [Fact]
    public async Task UnknownOperation_IsRejected_AndNotForwarded()
    {
        Seed(TestData.Operation(TestData.Destination()));

        var response = await _factory.CreateProxyClient().ExecuteAsync("nope.get", new { urlId = "1" });

        await AssertRejected(response, HttpStatusCode.NotFound, "operation_not_found");
    }

    [Fact]
    public async Task DisabledOperation_IsRejected_AndNotForwarded()
    {
        var operation = TestData.Operation(TestData.Destination());
        operation.IsEnabled = false;
        Seed(operation);

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        await AssertRejected(response, HttpStatusCode.Forbidden, "operation_disabled");
    }

    [Fact]
    public async Task DisabledDestination_IsRejected_AndNotForwarded()
    {
        var destination = TestData.Destination();
        destination.IsEnabled = false;
        Seed(TestData.Operation(destination));

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        await AssertRejected(response, HttpStatusCode.ServiceUnavailable, "destination_unavailable");
    }

    [Fact]
    public async Task OversizedRequest_IsRejected_AndNotForwarded()
    {
        var operation = TestData.Operation(TestData.Destination());
        operation.MaxRequestBytes = 120;
        Seed(operation);

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = new string('a', 300) });

        await AssertRejected(response, HttpStatusCode.RequestEntityTooLarge, "request_too_large");
    }

    [Fact]
    public async Task MissingRequiredParameter_IsRejected_AndNotForwarded()
    {
        Seed(TestData.Operation(TestData.Destination(), rules:
            [TestData.Rule("urlId", ParameterLocation.Path), TestData.Rule("region", ParameterLocation.Query)]));

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        await AssertRejected(response, HttpStatusCode.BadRequest, "invalid_parameters");
    }

    [Fact]
    public async Task UnknownParameter_FollowsOperationPolicy()
    {
        Seed(TestData.Operation(TestData.Destination()));

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1", extra = "x" });

        await AssertRejected(response, HttpStatusCode.BadRequest, "invalid_parameters");
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("%252e%252e")]                // double-encoded traversal
    [InlineData("http://evil.example/")]      // urlId is never a URL
    public async Task PathTraversalAttempts_AreRejected_AndNotForwarded(string urlId)
    {
        Seed(TestData.Operation(TestData.Destination()));

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId });

        await AssertRejected(response, HttpStatusCode.BadRequest, "invalid_parameters");
    }

    [Theory]
    [InlineData("url")]
    public async Task CallerSuppliedDestinationUrlInJson_IsRejected_AndNotForwarded(string key)
    {
        Seed(TestData.Operation(TestData.Destination()));
        var json = new Dictionary<string, object> { ["urlId"] = "1", [key] = "http://evil.example/" };

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", json);

        await AssertRejected(response, HttpStatusCode.BadRequest, "invalid_parameters");
    }

    [Theory]
    [InlineData("GET")]
    public async Task DisallowedHttpMethod_IsRejected_AndNotForwarded(string method)
    {
        var client = _factory.CreateProxyClient();

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/api/proxy/execute"));

        await AssertRejected(response, HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        Assert.Equal("POST", response.Content.Headers.Allow.Concat(response.Headers.TryGetValues("Allow", out var v) ? v : []).First());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"clientId\":\"customer.get\\n\",\"json\":{}}")]                             // trailing newline
    [InlineData("{\"clientId\":\"customer.get\",\"json\":{\"urlId\":\"1\",\"urlId\":\"2\"}}")]  // duplicate parameter
    public async Task InvalidEnvelope_IsRejected_AndNotForwarded(string body)
    {
        var response = await _factory.CreateProxyClient().PostRawAsync(body);

        await AssertRejected(response, HttpStatusCode.BadRequest, "invalid_envelope");
    }

}
