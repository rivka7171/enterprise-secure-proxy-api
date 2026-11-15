using EnterpriseProxy.Api.Proxy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EnterpriseProxy.Api.Controllers;

[ApiController]
[Route("api/proxy/execute")]
public class ProxyController(ProxyExecutor executor) : ControllerBase
{
    [HttpPost]
    [EnableRateLimiting("proxy")]
    public Task Execute(CancellationToken ct) => executor.ExecuteAsync(HttpContext, ct);

    /// <summary>Any other method gets the same uniform 405 as every other proxy error.</summary>
    [AcceptVerbs("GET", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS")]
    [EnableRateLimiting("proxy")]
    public Task OtherMethods(CancellationToken ct) => executor.ExecuteAsync(HttpContext, ct);
}
