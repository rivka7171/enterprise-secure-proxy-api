using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseProxy.Api.Audit;

public sealed class SqlAuditWriter(IDbContextFactory<ProxyDbContext> dbFactory) : IAuditWriter
{
    private const int MaxReasonLength = 200;

    public async Task InsertAsync(RequestLog record, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        record.Reason = Truncate(record.Reason);
        db.RequestLogs.Add(record);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(RequestLog record, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var reason = Truncate(record.Reason);
        await db.RequestLogs.Where(x => x.Id == record.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.DestinationId, record.DestinationId)
            .SetProperty(x => x.CompletedAtUtc, record.CompletedAtUtc)
            .SetProperty(x => x.DurationMs, record.DurationMs)
            .SetProperty(x => x.Forwarded, record.Forwarded)
            .SetProperty(x => x.UpstreamStatusCode, record.UpstreamStatusCode)
            .SetProperty(x => x.ProxyStatusCode, record.ProxyStatusCode)
            .SetProperty(x => x.Outcome, record.Outcome)
            .SetProperty(x => x.Reason, reason), ct);
    }

    private static string Truncate(string reason) =>
        reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
}

public interface IAuditWriter
{
    Task InsertAsync(RequestLog record, CancellationToken ct);

    Task UpdateAsync(RequestLog record, CancellationToken ct);
}
