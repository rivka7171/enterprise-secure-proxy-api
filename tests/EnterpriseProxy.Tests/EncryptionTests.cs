using System.Net;
using System.Text.Json;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Tests.Support;

namespace EnterpriseProxy.Tests;

public class EncryptionTests : IDisposable
{
    private const string ClientId = "customer.get";
    private readonly ProxyFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private void SeedEncryptedOperation(string keyReference = ProxyFactory.KeyReference) =>
        _factory.Seed(db =>
        {
            var operation = TestData.Operation(TestData.Destination());
            operation.RequiresEncryption = true;
            operation.EncryptionProfile = new EncryptionProfile { Name = "p", KeyReference = keyReference };
            db.Operations.Add(operation);
        });

    private async Task<HttpResponseMessage> SendEncrypted(string plaintext, string clientId = ClientId, Func<byte[], byte[]>? tamper = null)
    {
        var bytes = PayloadEncryptor.Encrypt(_factory.EncryptionKey, ClientId, plaintext);
        var payload = Convert.ToBase64String(tamper is null ? bytes : tamper(bytes));
        return await _factory.CreateProxyClient().PostRawAsync(
            JsonSerializer.Serialize(new { clientId, encryptedPayload = payload }));
    }

    private async Task AssertInvalidPayload(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_encrypted_payload", await response.ErrorCodeAsync());
        Assert.Empty(_factory.Destination.Requests);
    }

    [Fact]
    public async Task InvalidGcmTag_IsRejected_AndNotForwarded()
    {
        SeedEncryptedOperation();

        var response = await SendEncrypted("{\"urlId\":\"1\"}", tamper: b => { b[^1] ^= 0x01; return b; });

        await AssertInvalidPayload(response);
    }

    [Theory]
    [InlineData("ciphertext")]
    [InlineData("truncated")]
    public async Task InvalidEncryptedPayload_IsNeverForwarded(string damage)
    {
        SeedEncryptedOperation();

        var response = await SendEncrypted("{\"urlId\":\"1\"}", tamper: b => damage switch
        {
            "ciphertext" => Flip(b, 14),
            "truncated" => b[..20],
            _ => [],
        });

        await AssertInvalidPayload(response);
    }

    private static byte[] Flip(byte[] bytes, int index)
    {
        bytes[index] ^= 0xFF;
        return bytes;
    }

}
