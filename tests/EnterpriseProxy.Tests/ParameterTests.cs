using System.Text.Json;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Errors;
using EnterpriseProxy.Api.Proxy;
using EnterpriseProxy.Tests.Support;
using Microsoft.AspNetCore.Http;

namespace EnterpriseProxy.Tests;

/// <summary>Parameter rules, the urlId contract, and the construction of the upstream URL (path safety, SSRF at configuration level).</summary>
public class ParameterTests
{
    private static OperationConfig Config(string method = "GET", string template = "/customers/{urlId}",
        UnknownParameterPolicy policy = UnknownParameterPolicy.Reject, params ParameterRule[] extra)
    {
        var operation = TestData.Operation(TestData.Destination(), method: method, template: template,
            rules: [TestData.Rule("urlId", ParameterLocation.Path), .. extra]);
        operation.UnknownParameterPolicy = policy;
        return OperationConfig.From(operation);
    }

    private static IReadOnlyDictionary<string, JsonElement> Json(string json) =>
        JsonObjectReader.Parse(System.Text.Encoding.UTF8.GetBytes(json), ProxyError.InvalidEnvelope);

    private static ProxyException Rejected(OperationConfig op, string json)
    {
        var ex = Assert.Throws<ProxyException>(() => ParameterValidator.Validate(op, Json(json)));
        Assert.Equal(ProxyError.InvalidParameters, ex.Error);
        return ex;
    }

    [Theory]
    [InlineData("http://evil.example/")]
    [InlineData("abc\n")] // trailing newline: the regression behind the `$` anchor defect
    public void UrlIdWithoutDeclaredRule_MustBeAnOpaqueIdentifier(string urlId)
    {
        var operation = TestData.Operation(TestData.Destination(), template: "/customers/{urlId}", rules: []);
        // TestData adds the default urlId path rule when none is given, so build the config without it.
        var config = OperationConfig.From(operation) with { Rules = [] };

        Rejected(config, JsonSerializer.Serialize(new { urlId }));
    }

    [Theory]
    [InlineData(ParameterLocation.Path, "/customers/{urlId}", "evil.example.com")]
    [InlineData(ParameterLocation.Query, "/customers", "http://evil.example/")]
    [InlineData(ParameterLocation.Body, "/customers", "a b")]
    public void DeclaredUrlIdRule_DoesNotLoosenTheOpaqueIdentifierConstraint(ParameterLocation location, string template, string urlId)
    {
        // A valid configuration: the declared rule has no pattern of its own.
        var operation = TestData.Operation(TestData.Destination(), method: location == ParameterLocation.Body ? "POST" : "GET",
            template: template, rules: [TestData.Rule("urlId", location)]);
        Assert.Null(ConfigValidator.Check(OperationConfig.From(operation)));

        Rejected(OperationConfig.From(operation), JsonSerializer.Serialize(new { urlId }));
        Assert.NotNull(ParameterValidator.Validate(OperationConfig.From(operation), Json("{\"urlId\":\"abc-1\"}")));
    }

    private static Uri Build(
        string urlId = "123",
        string baseUrl = "https://mock.internal/api",
        string template = "/customers/{urlId}",
        bool allowPrivate = true,
        params (string Key, string Value)[] query)
    {
        var destination = TestData.Destination(baseUrl: baseUrl);
        destination.AllowPrivateAddress = allowPrivate;
        var operation = TestData.Operation(destination, template: template);
        var parameters = new ValidatedParameters(
            new Dictionary<string, string> { ["urlId"] = urlId },
            query.Select(q => new KeyValuePair<string, string>(q.Key, q.Value)).ToList(),
            []);
        return UpstreamUrlBuilder.Build(OperationConfig.From(operation), DestinationConfig.From(destination), parameters);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("%252e%252e")] // double-encoded traversal
    [InlineData("a\n")]
    public void UnsafePathValue_IsRejected(string value)
    {
        var ex = Assert.Throws<ProxyException>(() => Build(urlId: value));

        Assert.Equal(ProxyError.InvalidParameters, ex.Error);
    }

}

/// <summary>Request header allowlist with its hard deny list, and the response header allowlist.</summary>
public class HeaderTests
{
    private static HeaderDictionary Incoming(params (string Name, string Value)[] headers)
    {
        var dictionary = new HeaderDictionary();
        foreach (var (name, value) in headers)
        {
            dictionary.Append(name, value);
        }
        return dictionary;
    }

    private static IReadOnlySet<string> Allowed(params string[] names) =>
        new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("Authorization")]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-HTTP-Method-Override")] // the caller must not choose the method or path upstream
    [InlineData("X-Original-URL")]
    public void HardDeniedHeaders_AreNeverForwarded_EvenIfAllowlisted(string name)
    {
        var selected = HeaderFilter.SelectRequestHeaders(Incoming((name, "value")), Allowed(name));

        Assert.Empty(selected);
        Assert.True(HeaderFilter.IsHardDenied(name));
    }

}
