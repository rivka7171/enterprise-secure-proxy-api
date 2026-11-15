using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using EnterpriseProxy.Api.Audit;
using EnterpriseProxy.Api.Controllers.Admin;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Errors;
using EnterpriseProxy.Api.Middleware;
using EnterpriseProxy.Api.Proxy;
using EnterpriseProxy.Api.Security;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Proxy");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("ConnectionStrings:Proxy is not configured.");
}

builder.Services.Configure<ProxyOptions>(builder.Configuration.GetSection(ProxyOptions.Section));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddDbContextFactory<ProxyDbContext>(o => o.UseSqlServer(connectionString));
builder.Services.AddSingleton<IConfigStore, ConfigStore>();
builder.Services.AddSingleton<IAuditWriter, SqlAuditWriter>();
builder.Services.AddSingleton<IKeyProvider, ConfigurationKeyProvider>();
builder.Services.AddSingleton<AesGcmPayloadDecryptor>();
builder.Services.AddHttpClient(UpstreamClient.ClientName)
    .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan) // per-call timeout is applied by UpstreamClient
    .ConfigurePrimaryHttpMessageHandler(UpstreamClient.CreateHandler)
    .RemoveAllLoggers(); // the default handlers log the full URL, which carries decrypted path and query values
builder.Services.AddSingleton<UpstreamClient>();
builder.Services.AddSingleton<DestinationGate>();
builder.Services.AddSingleton<ProxyExecutor>();
var proxyOptions = builder.Configuration.GetSection(ProxyOptions.Section).Get<ProxyOptions>() ?? new ProxyOptions();
builder.Services.AddRateLimiter(limiter =>
{
    // Per remote address. Behind a reverse proxy, forwarded headers must be configured
    // so the real client address is seen here.
    limiter.AddPolicy("proxy", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = proxyOptions.RateLimit.PermitLimit,
            Window = TimeSpan.FromSeconds(proxyOptions.RateLimit.WindowSeconds),
            QueueLimit = 0,
        }));
    limiter.OnRejected = async (context, _) =>
    {
        // Logged but not written to the audit table: a flood of rejections must not become a flood of writes.
        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RateLimit")
            .LogWarning("Rate limit exceeded {CorrelationId}", context.HttpContext.TraceIdentifier);
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }
        await ProblemFactory.WriteAsync(context.HttpContext, ProxyError.RateLimited);
    };
});
builder.Services.AddTransient<AdminKeyFilter>();
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
    .ConfigureApiBehaviorOptions(o =>
        // Binding failures use the same uniform error body as everything else.
        o.InvalidModelStateResponseFactory = _ => new ProxyErrorResult(ProxyError.InvalidRequest));

var app = builder.Build();

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<ExceptionMiddleware>();
app.UseHttpsRedirection();
app.UseRateLimiter();
app.MapControllers();

app.Run();

public partial class Program;
