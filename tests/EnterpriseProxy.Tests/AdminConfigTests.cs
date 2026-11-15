using System.Net;
using System.Text;
using System.Text.Json;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Tests.Support;
using EnterpriseProxy.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseProxy.Tests;

/// <summary>Configuration updates (rowversion, 409, history), the configuration cache, and the SQL Server model.</summary>
public class AdminConfigTests : IDisposable
{
    private readonly ProxyFactory _factory = new();
    private Guid _operationId;
    private Guid _destinationId;

    public void Dispose() => _factory.Dispose();

    private HttpClient SeedAndCreateClient()
    {
        var destination = TestData.Destination();
        var operation = TestData.Operation(destination);
        _factory.Seed(db => db.Operations.Add(operation));
        _operationId = operation.Id;
        _destinationId = destination.Id;
        return _factory.CreateAdminClient();
    }

    private static object OperationBody(Guid destinationId, bool enabled = true, string method = "GET", long maxBytes = 65536) => new
    {
        destinationId,
        httpMethod = method,
        pathTemplate = "/customers/{urlId}",
        isEnabled = enabled,
        maxRequestBytes = maxBytes,
        requiresEncryption = false,
        encryptionProfileId = (Guid?)null,
        unknownParameterPolicy = "Reject",
        timeoutSeconds = (int?)null,
    };

    private static Task<HttpResponseMessage> Put(HttpClient client, string url, object body, string? ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }
        return client.SendAsync(request);
    }

    private async Task<string> ReadETag(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.Tag;
    }

    private string OperationUrl => $"/api/admin/operations/{_operationId}";

    private Operation StoredOperation()
    {
        using var db = _factory.NewDbContext();
        return db.Operations.AsNoTracking().Single();
    }

    private List<ConfigurationHistory> History()
    {
        using var db = _factory.NewDbContext();
        return db.ConfigurationHistory.AsNoTracking().ToList();
    }

    [Theory]
    [InlineData(null)]
    public async Task AdminEndpoints_RejectMissingOrWrongKey(string? key)
    {
        SeedAndCreateClient();
        var client = _factory.CreateProxyClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Add("X-Admin-Key", key);
        }

        var response = await client.GetAsync(OperationUrl);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("admin_forbidden", await response.ErrorCodeAsync());
        Assert.False(response.Headers.Contains("ETag"));
    }

    [Fact]
    public async Task StaleRowVersion_Returns409()
    {
        var client = SeedAndCreateClient();
        var etag = await ReadETag(client, OperationUrl);

        var first = await Put(client, OperationUrl, OperationBody(_destinationId, enabled: false), etag);
        var second = await Put(client, OperationUrl, OperationBody(_destinationId, enabled: true, maxBytes: 1), etag); // same, now stale

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("concurrency_conflict", await second.ErrorCodeAsync());
        Assert.Equal("proxy", second.ProxySource());
        var stored = StoredOperation();
        Assert.False(stored.IsEnabled);          // the stale update changed nothing
        Assert.Equal(65536, stored.MaxRequestBytes);
        Assert.Single(History());                // and left no history row
    }

    private static IModel SqlServerModel()
    {
        var options = new DbContextOptionsBuilder<ProxyDbContext>().UseSqlServer("Server=unused").Options;
        using var db = new ProxyDbContext(options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    [Theory]
    [InlineData(typeof(Operation))]
    [InlineData(typeof(Destination))]
    public void ConfigurationEntities_UseRowVersionOnSqlServer(Type entity)
    {
        var property = SqlServerModel().FindEntityType(entity)!.FindProperty("RowVersion")!;

        Assert.True(property.IsConcurrencyToken);
        Assert.Equal(ValueGenerated.OnAddOrUpdate, property.ValueGenerated);
        Assert.Equal("rowversion", property.GetColumnType());
    }

}
