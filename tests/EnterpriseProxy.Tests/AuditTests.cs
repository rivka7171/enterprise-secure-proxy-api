using System.Net;
using System.Text.Json;
using EnterpriseProxy.Api.Audit;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EnterpriseProxy.Tests;

/// <summary>Audit policy, structured logging, and the guarantee that no payloads, headers or keys are stored or logged.</summary>
public class AuditTests : IDisposable
{
    private ProxyFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private Destination SeedCustomerGet(Action<Destination>? configure = null)
    {
        var destination = TestData.Destination();
        configure?.Invoke(destination);
        _factory.Seed(db => db.Operations.Add(TestData.Operation(destination)));
        return destination;
    }

    private List<RequestLog> Rows()
    {
        using var db = _factory.NewDbContext();
        return db.RequestLogs.AsEnumerable().OrderBy(r => r.Id).ToList();
    }

    private async Task<List<RequestLog>> RowsWhen(Func<List<RequestLog>, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var rows = Rows();
        while (!condition(rows) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            rows = Rows();
        }
        return rows;
    }

    [Fact]
    public async Task AuditRecords_AreWritten_ForSuccessAndRejected()
    {
        var destination = SeedCustomerGet();
        var client = _factory.CreateProxyClient();

        var ok = await client.ExecuteAsync("customer.get", new { urlId = "1" },
            r => r.Headers.TryAddWithoutValidation("X-Correlation-Id", "audit-ok-0001"));
        var rejected = await client.ExecuteAsync("nope.get", new { urlId = "1" },
            r => r.Headers.TryAddWithoutValidation("X-Correlation-Id", "audit-no-0001"));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        var rows = Rows();
        Assert.Equal(2, rows.Count);

        var success = rows.Single(r => r.CorrelationId == "audit-ok-0001");
        Assert.Equal("customer.get", success.OperationKey);
        Assert.Equal(destination.Id, success.DestinationId);
        Assert.True(success.Forwarded);
        Assert.Equal(200, success.UpstreamStatusCode);
        Assert.Equal(200, success.ProxyStatusCode);
        Assert.Equal(AuditOutcome.Forwarded, success.Outcome);
        Assert.NotNull(success.CompletedAtUtc);
        Assert.NotNull(success.DurationMs);

        var rejection = rows.Single(r => r.CorrelationId == "audit-no-0001");
        Assert.Equal("nope.get", rejection.OperationKey);
        Assert.False(rejection.Forwarded);
        Assert.Null(rejection.UpstreamStatusCode);
        Assert.Equal(404, rejection.ProxyStatusCode);
        Assert.Equal(AuditOutcome.Rejected, rejection.Outcome);
        Assert.Equal("operation_not_found", rejection.Reason);
        Assert.Single(_factory.Destination.Requests); // only the success reached the destination
    }

    [Fact]
    public async Task CallerDisconnect_WhileTheBodyIsStreaming_IsAuditedAsCancelled_WithoutAnError()
    {
        SeedCustomerGet();
        _factory.Destination.Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream()),
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/proxy/execute")
        {
            Content = new StringContent("{\"clientId\":\"customer.get\",\"json\":{\"urlId\":\"1\"}}", System.Text.Encoding.UTF8, "application/json"),
        };

        var response = await _factory.CreateProxyClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStreamAsync();
        Assert.True(await body.ReadAsync(new byte[16]) > 0); // the first chunk has reached the caller
        response.Dispose(); // the caller goes away while the rest of the body is still pending

        var rows = await RowsWhen(r => r.Count == 1 && r[0].Outcome == AuditOutcome.Cancelled);
        Assert.Equal("caller_cancelled", Assert.Single(rows).Reason);
        await Task.Delay(300); // an unhandled exception would be logged after the audit row is completed
        Assert.DoesNotContain("Unhandled exception", _factory.Logs.AllText);
    }

    /// <summary>One chunk, then it waits for cancellation like a destination that stopped sending.</summary>
    private sealed class StallingStream : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sent)
            {
                _sent = true;
                "chunk"u8.CopyTo(buffer.Span);
                return 5;
            }

            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    [Fact]
    public async Task AuditUnavailable_BlocksForwarding()
    {
        _factory.Dispose();
        _factory = new ProxyFactory(configureServices: s =>
        {
            s.RemoveAll<IAuditWriter>();
            s.AddSingleton<IAuditWriter, FailingAuditWriter>();
        });
        SeedCustomerGet();

        var response = await _factory.CreateProxyClient().ExecuteAsync("customer.get", new { urlId = "1" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("audit_unavailable", await response.ErrorCodeAsync());
        Assert.Empty(_factory.Destination.Requests);
    }

    [Fact]
    public async Task Logs_DoNotContainSecretsOrBodies()
    {
        const string payloadSecret = "payload-secret-7c2d";
        const string headerSecret = "header-secret-5b9e";
        var destination = TestData.Destination();
        var plain = TestData.Operation(destination);
        plain.UnknownParameterPolicy = UnknownParameterPolicy.Reject;
        var encrypted = TestData.Operation(destination, "customer.secure");
        encrypted.RequiresEncryption = true;
        encrypted.EncryptionProfile = new EncryptionProfile { Name = "p", KeyReference = ProxyFactory.KeyReference };
        _factory.Seed(db => db.Operations.AddRange(plain, encrypted));
        _factory.Destination.Responder = (r, _) => Task.FromResult(
            r.Uri.AbsolutePath.EndsWith("/9")
                ? RecordingHandler.Json(HttpStatusCode.InternalServerError, "{\"trace\":\"upstream-body-secret\"}")
                : RecordingHandler.Json(HttpStatusCode.OK, "{\"answer\":\"upstream-body-secret\"}"));
        var client = _factory.CreateProxyClient();

        // success, rejection (unknown parameter carrying a secret), upstream failure, bad encrypted payload
        await client.ExecuteAsync("customer.get", new { urlId = "1" }, r => r.Headers.TryAddWithoutValidation("Authorization", "Bearer " + headerSecret));
        await client.ExecuteAsync("customer.get", new Dictionary<string, object> { ["urlId"] = "1", ["extra"] = payloadSecret });
        await client.ExecuteAsync("customer.get", new { urlId = "9" });
        await client.PostRawAsync(JsonSerializer.Serialize(new { clientId = "customer.secure", encryptedPayload = payloadSecret }));
        var good = PayloadEncryptor.EncryptToBase64(_factory.EncryptionKey, "customer.secure", "{\"urlId\":\"2\",\"note\":\"" + payloadSecret + "\"}");
        await client.PostRawAsync(JsonSerializer.Serialize(new { clientId = "customer.secure", encryptedPayload = good }));

        var logs = _factory.Logs.AllText;
        Assert.Contains("Proxy request", logs); // the audit line exists, so the assertions below mean something
        Assert.DoesNotContain(payloadSecret, logs);
        Assert.DoesNotContain(headerSecret, logs);
        Assert.DoesNotContain("upstream-body-secret", logs);
        Assert.DoesNotContain(Convert.ToBase64String(_factory.EncryptionKey), logs);
        Assert.DoesNotContain(good, logs);
    }

    [Fact]
    public async Task Logs_DoNotContainThePathOrQueryValuesSentUpstream()
    {
        const string queryValue = "query-secret-3f81";
        var destination = TestData.Destination();
        var secure = TestData.Operation(
            destination, "customer.secure", rules:
            [
                TestData.Rule("urlId", ParameterLocation.Path),
                TestData.Rule("ssn", ParameterLocation.Query),
            ]);
        secure.RequiresEncryption = true;
        secure.EncryptionProfile = new EncryptionProfile { Name = "p", KeyReference = ProxyFactory.KeyReference };
        _factory.Seed(db => db.Operations.Add(secure));
        var payload = PayloadEncryptor.EncryptToBase64(
            _factory.EncryptionKey, "customer.secure", "{\"urlId\":\"2\",\"ssn\":\"" + queryValue + "\"}");

        var response = await _factory.CreateProxyClient().PostRawAsync(
            JsonSerializer.Serialize(new { clientId = "customer.secure", encryptedPayload = payload }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(queryValue, Assert.Single(_factory.Destination.Requests).Uri.Query); // it did reach the destination
        var logs = _factory.Logs.AllText;
        Assert.Contains("Proxy request", logs);
        Assert.DoesNotContain(queryValue, logs);
        Assert.DoesNotContain(TestData.DestinationHost, logs);
    }

    private sealed class FailingAuditWriter : IAuditWriter
    {
        public Task InsertAsync(RequestLog record, CancellationToken ct) => throw new InvalidOperationException("sql server is down");

        public Task UpdateAsync(RequestLog record, CancellationToken ct) => throw new InvalidOperationException("sql server is down");
    }
}
