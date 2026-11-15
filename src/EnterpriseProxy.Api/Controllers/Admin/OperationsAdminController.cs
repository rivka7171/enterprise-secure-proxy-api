using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Errors;
using EnterpriseProxy.Api.Proxy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseProxy.Api.Controllers.Admin;

public sealed record OperationView(
    Guid Id, string OperationKey, Guid? DestinationId, string HttpMethod, string PathTemplate, bool IsEnabled,
    long MaxRequestBytes, bool RequiresEncryption, Guid? EncryptionProfileId,
    UnknownParameterPolicy UnknownParameterPolicy, int? TimeoutSeconds);

public sealed record OperationUpdate(
    Guid? DestinationId, string HttpMethod, string PathTemplate, bool IsEnabled, long MaxRequestBytes,
    bool RequiresEncryption, Guid? EncryptionProfileId, UnknownParameterPolicy UnknownParameterPolicy, int? TimeoutSeconds);

[ApiController]
[Route("api/admin/operations")]
[ServiceFilter(typeof(AdminKeyFilter))]
public sealed class OperationsAdminController(
    IDbContextFactory<ProxyDbContext> dbFactory, IConfigStore configStore, TimeProvider time) : ControllerBase
{
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct)
            ?? throw new ProxyException(ProxyError.NotFound);

        ConfigChange.SetETag(Response, entity.RowVersion);
        return Ok(View(entity));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Put(Guid id, [FromBody] OperationUpdate update, CancellationToken ct)
    {
        var expected = ConfigChange.ReadIfMatch(Request);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Operations
                         .Include(o => o.Destination).Include(o => o.EncryptionProfile).Include(o => o.ParameterRules)
                         .FirstOrDefaultAsync(o => o.Id == id, ct)
                     ?? throw new ProxyException(ProxyError.NotFound);
        ConfigChange.EnsureCurrent(entity.RowVersion, expected);

        var before = Fields(entity);
        entity.Destination = update.DestinationId is null
            ? null
            : await db.Destinations.FindAsync([update.DestinationId], ct)
              ?? throw new ProxyException(ProxyError.InvalidRequest, "unknown_destination");
        entity.EncryptionProfile = update.EncryptionProfileId is null
            ? null
            : await db.EncryptionProfiles.FindAsync([update.EncryptionProfileId], ct)
              ?? throw new ProxyException(ProxyError.InvalidRequest, "unknown_encryption_profile");
        entity.DestinationId = update.DestinationId;
        entity.EncryptionProfileId = update.EncryptionProfileId;
        entity.HttpMethod = update.HttpMethod;
        entity.PathTemplate = update.PathTemplate;
        entity.IsEnabled = update.IsEnabled;
        entity.MaxRequestBytes = update.MaxRequestBytes;
        entity.RequiresEncryption = update.RequiresEncryption;
        entity.UnknownParameterPolicy = update.UnknownParameterPolicy;
        entity.TimeoutSeconds = update.TimeoutSeconds;

        var invalid = ConfigValidator.Check(OperationConfig.From(entity));
        if (invalid is not null)
        {
            throw new ProxyException(ProxyError.InvalidRequest, invalid);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var history = ConfigChange.Record("Operation", entity.Id, now, before, Fields(entity));
        if (history is null)
        {
            ConfigChange.SetETag(Response, entity.RowVersion);
            return Ok(View(entity)); // nothing changed: no write, no history
        }

        entity.UpdatedAtUtc = now;
        db.Entry(entity).Property(x => x.RowVersion).OriginalValue = expected;
        db.ConfigurationHistory.Add(history);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ProxyException(ProxyError.ConcurrencyConflict, "stale_rowversion_on_save");
        }

        configStore.InvalidateAll();
        ConfigChange.SetETag(Response, entity.RowVersion);
        return Ok(View(entity));
    }

    private static OperationView View(Operation o) => new(
        o.Id, o.OperationKey, o.DestinationId, o.HttpMethod, o.PathTemplate, o.IsEnabled, o.MaxRequestBytes,
        o.RequiresEncryption, o.EncryptionProfileId, o.UnknownParameterPolicy, o.TimeoutSeconds);

    private static Dictionary<string, object?> Fields(Operation o) => new()
    {
        [nameof(Operation.DestinationId)] = o.DestinationId,
        [nameof(Operation.HttpMethod)] = o.HttpMethod,
        [nameof(Operation.PathTemplate)] = o.PathTemplate,
        [nameof(Operation.IsEnabled)] = o.IsEnabled,
        [nameof(Operation.MaxRequestBytes)] = o.MaxRequestBytes,
        [nameof(Operation.RequiresEncryption)] = o.RequiresEncryption,
        [nameof(Operation.EncryptionProfileId)] = o.EncryptionProfileId,
        [nameof(Operation.UnknownParameterPolicy)] = o.UnknownParameterPolicy,
        [nameof(Operation.TimeoutSeconds)] = o.TimeoutSeconds,
    };
}
