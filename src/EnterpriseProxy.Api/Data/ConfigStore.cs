using System.Collections.Concurrent;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EnterpriseProxy.Api.Data;

public interface IConfigStore
{
    Task<OperationConfig?> GetOperationAsync(string key, CancellationToken ct);

    void InvalidateAll();
}

/// <summary>
/// Per-process cache with absolute expiry. A change made elsewhere is visible after at most
/// <see cref="ProxyOptions.ConfigCacheSeconds"/>; a change made through this process is visible at once.
/// Misses are not cached, so an unknown key always asks the database.
/// </summary>
public sealed class ConfigStore(
    IDbContextFactory<ProxyDbContext> dbFactory,
    IOptions<ProxyOptions> options,
    TimeProvider time) : IConfigStore
{
    private sealed record Entry(OperationConfig Config, DateTimeOffset LoadedAt, int Generation);

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private int _generation;

    public async Task<OperationConfig?> GetOperationAsync(string key, CancellationToken ct)
    {
        var ttl = TimeSpan.FromSeconds(options.Value.ConfigCacheSeconds);
        var generation = Volatile.Read(ref _generation);

        if (_cache.TryGetValue(key, out var hit) && hit.Generation == generation && time.GetUtcNow() - hit.LoadedAt < ttl)
        {
            return hit.Config;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var operation = await db.Operations.AsNoTracking().AsSplitQuery()
            .Include(o => o.Destination)
            .Include(o => o.EncryptionProfile)
            .Include(o => o.ParameterRules)
            .Include(o => o.HeaderRules)
            .FirstOrDefaultAsync(o => o.OperationKey == key, ct);

        // SQL Server compares case-insensitively by default; the contract is an exact match.
        if (operation is null || !string.Equals(operation.OperationKey, key, StringComparison.Ordinal))
        {
            _cache.TryRemove(key, out _);
            return null;
        }

        var config = OperationConfig.From(operation);
        _cache[key] = new Entry(config, time.GetUtcNow(), generation);
        return config;
    }

    public void InvalidateAll() => Interlocked.Increment(ref _generation);
}

public sealed record OperationConfig(
    Guid Id,
    string Key,
    bool Enabled,
    string Method,
    string PathTemplate,
    long MaxRequestBytes,
    bool RequiresEncryption,
    UnknownParameterPolicy UnknownPolicy,
    int? TimeoutSeconds,
    DestinationConfig? Destination,
    EncryptionProfileConfig? Encryption,
    IReadOnlyList<ParameterRuleConfig> Rules,
    IReadOnlySet<string> AllowedHeaders)
{
    public static OperationConfig From(Operation o) => new(
        o.Id,
        o.OperationKey,
        o.IsEnabled,
        o.HttpMethod,
        o.PathTemplate,
        o.MaxRequestBytes,
        o.RequiresEncryption,
        o.UnknownParameterPolicy,
        o.TimeoutSeconds,
        o.Destination is null ? null : DestinationConfig.From(o.Destination),
        o.EncryptionProfile is null ? null : EncryptionProfileConfig.From(o.EncryptionProfile),
        // Fixed order, so the upstream query string and body do not depend on database row order.
        o.ParameterRules.OrderBy(r => r.Name, StringComparer.Ordinal).Select(ParameterRuleConfig.From).ToList(),
        o.HeaderRules.Select(h => h.HeaderName).ToHashSet(StringComparer.OrdinalIgnoreCase));
}

public sealed record DestinationConfig(
    Guid Id,
    string Name,
    string BaseUrl,
    bool Enabled,
    int TimeoutSeconds,
    IReadOnlyList<int> AllowedPorts,
    bool AllowPrivateAddress,
    int MaxConcurrency,
    long MaxResponseBytes)
{
    public static DestinationConfig From(Destination d) => new(
        d.Id,
        d.Name,
        d.BaseUrl,
        d.IsEnabled,
        d.TimeoutSeconds,
        ParsePorts(d.AllowedPorts),
        d.AllowPrivateAddress,
        d.MaxConcurrency,
        d.MaxResponseBytes);

    /// <summary>Invalid tokens are dropped, which can only shrink the set of allowed ports.</summary>
    private static List<int> ParsePorts(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => int.TryParse(t, out var p) && p is > 0 and <= 65535 ? p : 0)
            .Where(p => p != 0)
            .ToList();
}

public sealed record EncryptionProfileConfig(Guid Id, string Algorithm, string KeyReference, bool Enabled)
{
    public static EncryptionProfileConfig From(EncryptionProfile p) => new(p.Id, p.Algorithm, p.KeyReference, p.IsEnabled);
}

public sealed record ParameterRuleConfig(
    string Name,
    ParameterLocation Location,
    bool Required,
    ParameterType Type,
    int? MaxLength,
    decimal? Min,
    decimal? Max,
    string? Pattern)
{
    public static ParameterRuleConfig From(ParameterRule r) =>
        new(r.Name, r.Location, r.IsRequired, r.DataType, r.MaxLength, r.MinValue, r.MaxValue, r.Pattern);
}
