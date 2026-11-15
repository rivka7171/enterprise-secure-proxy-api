using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Errors;
using Microsoft.AspNetCore.Mvc.Filters;

namespace EnterpriseProxy.Api.Controllers.Admin;

public static class ConfigChange
{
    public const string ChangedBy = "admin-api";

    private static readonly JsonSerializerOptions HistoryJson = new() { Converters = { new JsonStringEnumConverter() } };

    public static byte[] ReadIfMatch(HttpRequest request)
    {
        var header = request.Headers.IfMatch.ToString().Trim().Trim('"');
        if (header.Length == 0)
        {
            throw new ProxyException(ProxyError.PreconditionRequired);
        }

        try
        {
            return Convert.FromBase64String(header);
        }
        catch (FormatException)
        {
            throw new ProxyException(ProxyError.InvalidRequest, "bad_if_match");
        }
    }

    public static void SetETag(HttpResponse response, byte[] rowVersion) =>
        response.Headers.ETag = $"\"{Convert.ToBase64String(rowVersion)}\"";

    public static void EnsureCurrent(byte[] stored, byte[] supplied)
    {
        if (!stored.AsSpan().SequenceEqual(supplied))
        {
            throw new ProxyException(ProxyError.ConcurrencyConflict, "stale_rowversion");
        }
    }

    public static ConfigurationHistory? Record(
        string entityType, Guid entityId, DateTime nowUtc,
        IReadOnlyDictionary<string, object?> before, IReadOnlyDictionary<string, object?> after)
    {
        var changed = after.Where(a => !Equals(a.Value, before[a.Key]))
            .ToDictionary(a => a.Key, a => new { old = before[a.Key], @new = a.Value });
        if (changed.Count == 0)
        {
            return null;
        }

        return new ConfigurationHistory
        {
            EntityType = entityType,
            EntityId = entityId,
            ChangeType = "Updated",
            ChangedAtUtc = nowUtc,
            ChangedBy = ChangedBy,
            ChangedFields = JsonSerializer.Serialize(changed, HistoryJson),
        };
    }
}

/// <summary>
/// Admin endpoints need the X-Admin-Key header to equal Admin:ApiKey. With no key configured
/// the endpoints are closed. This is a stand-in for real caller authentication (see DESIGN-NOTES).
/// </summary>
public sealed class AdminKeyFilter(IConfiguration configuration) : IAsyncActionFilter
{
    public const string HeaderName = "X-Admin-Key";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var expected = configuration["Admin:ApiKey"];
        var supplied = context.HttpContext.Request.Headers[HeaderName].ToString();

        if (string.IsNullOrEmpty(expected) || !Matches(expected, supplied))
        {
            context.Result = new ProxyErrorResult(ProxyError.AdminForbidden);
            return;
        }

        await next();
    }

    /// <summary>Compares fixed-length digests so the comparison time does not depend on the content.</summary>
    private static bool Matches(string expected, string supplied) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));
}
