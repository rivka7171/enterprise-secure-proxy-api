using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseProxy.Api.Errors;
using Microsoft.Net.Http.Headers;

namespace EnterpriseProxy.Api.Proxy;

public sealed record Envelope(
    string ClientId,
    IReadOnlyDictionary<string, JsonElement>? Json,
    string? EncryptedPayload,
    long BodyBytes);

public static partial class EnvelopeReader
{
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex ValidClientId();

    public static async Task<Envelope> ReadAsync(HttpRequest request, long maxBytes, CancellationToken ct)
    {
        RequireJsonContentType(request);

        if (request.ContentLength > maxBytes)
        {
            throw new ProxyException(ProxyError.RequestTooLarge, "content_length_over_limit");
        }

        var body = await ReadBoundedAsync(request.Body, maxBytes, ct);
        return Parse(body);
    }

    private static void RequireJsonContentType(HttpRequest request)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || (contentType.Charset.HasValue && !contentType.Charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ProxyException(ProxyError.UnsupportedMediaType);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream body, long maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new ProxyException(ProxyError.RequestTooLarge, "body_over_limit");
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static Envelope Parse(byte[] body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, JsonObjectReader.Options);
        }
        catch (JsonException)
        {
            throw new ProxyException(ProxyError.InvalidEnvelope, "malformed_json");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ProxyException(ProxyError.InvalidEnvelope, "not_an_object");
            }

            string? clientId = null;
            IReadOnlyDictionary<string, JsonElement>? json = null;
            string? encrypted = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    throw new ProxyException(ProxyError.InvalidEnvelope, "duplicate_field");
                }

                switch (property.Name)
                {
                    case "clientId" when property.Value.ValueKind == JsonValueKind.String:
                        clientId = property.Value.GetString();
                        break;
                    case "json" when property.Value.ValueKind == JsonValueKind.Object:
                        json = JsonObjectReader.ToDictionary(property.Value, ProxyError.InvalidEnvelope);
                        break;
                    case "encryptedPayload" when property.Value.ValueKind == JsonValueKind.String:
                        encrypted = property.Value.GetString();
                        break;
                    default:
                        // Unknown field, or a known field with the wrong type.
                        throw new ProxyException(ProxyError.InvalidEnvelope, "unknown_or_mistyped_field");
                }
            }

            if (clientId is null || !ValidClientId().IsMatch(clientId))
            {
                throw new ProxyException(ProxyError.InvalidEnvelope, "invalid_client_id");
            }

            if ((json is null) == (encrypted is null))
            {
                throw new ProxyException(ProxyError.InvalidEnvelope, "need_exactly_one_of_json_or_encryptedPayload");
            }

            return new Envelope(clientId, json, encrypted, body.Length);
        }
    }
}

public static class JsonObjectReader
{
    public static readonly JsonDocumentOptions Options = new() { MaxDepth = 16 };

    public static IReadOnlyDictionary<string, JsonElement> ToDictionary(JsonElement obj, ProxyError error)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!result.TryAdd(property.Name, property.Value.Clone()))
            {
                throw new ProxyException(error, "duplicate_key");
            }
        }
        return result;
    }

    public static IReadOnlyDictionary<string, JsonElement> Parse(ReadOnlySpan<byte> utf8, ProxyError error)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8.ToArray(), Options);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ProxyException(error, "not_an_object");
            }
            return ToDictionary(document.RootElement, error);
        }
        catch (JsonException)
        {
            throw new ProxyException(error, "malformed_json");
        }
    }
}
