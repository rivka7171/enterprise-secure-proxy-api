using System.Text.RegularExpressions;
using EnterpriseProxy.Api.Errors;

namespace EnterpriseProxy.Api.Middleware;

/// <summary>
/// Accepts a well-formed X-Correlation-Id or generates one, exposes it as TraceIdentifier,
/// echoes it in the response and adds it to the logging scope.
/// </summary>
public sealed partial class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    public const string HeaderName = "X-Correlation-Id";

    [GeneratedRegex(@"^[A-Za-z0-9-]{8,64}\z")]
    private static partial Regex ValidId();

    public async Task InvokeAsync(HttpContext http)
    {
        var supplied = http.Request.Headers[HeaderName].ToString();
        var id = ValidId().IsMatch(supplied) ? supplied : Guid.NewGuid().ToString("N");

        http.TraceIdentifier = id;
        http.Response.Headers[HeaderName] = id;

        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id }))
        {
            await next(http);
        }
    }
}

public sealed class ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext http)
    {
        try
        {
            await next(http);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            if (!http.Response.HasStarted)
            {
                http.Response.StatusCode = 499;
            }
        }
        catch (ProxyException ex)
        {
            await ProblemFactory.WriteAsync(http, ex.Error, ex.Extensions);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception {ExceptionType}", ex.GetType().Name);
            await ProblemFactory.WriteAsync(http, ProxyError.InternalError);
        }
    }
}
