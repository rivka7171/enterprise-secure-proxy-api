using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseProxy.Api.Errors;

public sealed record ProxyError(string Code, int Status, string Title)
{
    public const string SourceHeader = "X-Proxy-Source";

    public static readonly ProxyError InvalidEnvelope = new("invalid_envelope", 400, "The request envelope is invalid.");
    public static readonly ProxyError InvalidParameters = new("invalid_parameters", 400, "One or more parameters are invalid.");
    public static readonly ProxyError InvalidEncryptedPayload = new("invalid_encrypted_payload", 400, "The encrypted payload is invalid.");
    public static readonly ProxyError InvalidRequest = new("invalid_request", 400, "The request is invalid.");
    public static readonly ProxyError OperationDisabled = new("operation_disabled", 403, "The operation is disabled.");
    public static readonly ProxyError AdminForbidden = new("admin_forbidden", 403, "Access denied.");
    public static readonly ProxyError NotFound = new("not_found", 404, "The resource does not exist.");
    public static readonly ProxyError OperationNotFound = new("operation_not_found", 404, "The operation does not exist.");
    public static readonly ProxyError MethodNotAllowed = new("method_not_allowed", 405, "Only POST is allowed.");
    public static readonly ProxyError ConcurrencyConflict = new("concurrency_conflict", 409, "The configuration was changed by someone else.");
    public static readonly ProxyError RequestTooLarge = new("request_too_large", 413, "The request is too large.");
    public static readonly ProxyError UnsupportedMediaType = new("unsupported_media_type", 415, "Content type must be application/json.");
    public static readonly ProxyError PreconditionRequired = new("precondition_required", 428, "An If-Match header is required.");
    public static readonly ProxyError RateLimited = new("rate_limited", 429, "Too many requests.");
    public static readonly ProxyError DestinationBusy = new("destination_busy", 429, "The destination is busy.");
    public static readonly ProxyError UpstreamConnectionFailed = new("upstream_connection_failed", 502, "The destination could not be reached.");
    public static readonly ProxyError UpstreamError = new("upstream_error", 502, "The destination returned an error.");
    public static readonly ProxyError UpstreamRedirect = new("upstream_redirect", 502, "The destination returned a redirect.");
    public static readonly ProxyError ResponseTooLarge = new("response_too_large", 502, "The destination response is too large.");
    public static readonly ProxyError DestinationUnavailable = new("destination_unavailable", 503, "The destination is unavailable.");
    public static readonly ProxyError InvalidConfiguration = new("invalid_configuration", 503, "The operation is not available.");
    public static readonly ProxyError AuditUnavailable = new("audit_unavailable", 503, "The service is temporarily unavailable.");
    public static readonly ProxyError UpstreamTimeout = new("upstream_timeout", 504, "The destination did not respond in time.");
    public static readonly ProxyError InternalError = new("internal_error", 500, "An internal error occurred.");
}

public sealed class ProxyErrorResult(ProxyError error, IReadOnlyDictionary<string, object?>? extensions = null) : IActionResult
{
    public Task ExecuteResultAsync(ActionContext context) =>
        ProblemFactory.WriteAsync(context.HttpContext, error, extensions);
}

/// <summary>
/// Thrown by pipeline stages to reject or fail a request. The message is only the public code.
/// <see cref="Reason"/> is a short slug for the audit record and is never sent to the caller.
/// <see cref="Extensions"/> are sent to the caller and must contain nothing sensitive.
/// </summary>
public sealed class ProxyException : Exception
{
    public ProxyException(ProxyError error, string? reason = null, IReadOnlyDictionary<string, object?>? extensions = null)
        : base(error.Code)
    {
        Error = error;
        Reason = reason ?? error.Code;
        Extensions = extensions;
    }

    public ProxyError Error { get; }
    public string Reason { get; }
    public IReadOnlyDictionary<string, object?>? Extensions { get; }
}

public static class ProblemFactory
{
    public static async Task WriteAsync(HttpContext http, ProxyError error, IReadOnlyDictionary<string, object?>? extensions = null)
    {
        var response = http.Response;
        if (response.HasStarted || http.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        response.StatusCode = error.Status;
        response.ContentType = "application/problem+json";
        response.Headers[ProxyError.SourceHeader] = "proxy";

        var body = new Dictionary<string, object?>
        {
            ["type"] = $"urn:proxy:error:{error.Code}",
            ["title"] = error.Title,
            ["status"] = error.Status,
            ["code"] = error.Code,
            ["correlationId"] = http.TraceIdentifier,
        };
        if (extensions is not null)
        {
            foreach (var (key, value) in extensions)
            {
                body.TryAdd(key, value);
            }
        }

        await JsonSerializer.SerializeAsync(response.Body, body, cancellationToken: CancellationToken.None);
    }
}
