using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace EnterpriseProxy.Tests.Support;

/// <summary>
/// Test host: the real application on an in-memory SQLite database, with the upstream HTTP
/// handler replaced by <see cref="Destination"/>. Create one per test for isolation.
/// </summary>
public sealed class ProxyFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString = $"DataSource=file:proxy-{Guid.NewGuid():N}?mode=memory&cache=shared";
    private readonly SqliteConnection _keeper;
    private readonly Dictionary<string, string?> _settings;
    private bool _created;

    private readonly Action<IServiceCollection>? _configureServices;

    public ProxyFactory(Dictionary<string, string?>? settings = null, Action<IServiceCollection>? configureServices = null)
    {
        _settings = settings ?? [];
        _configureServices = configureServices;
        _keeper = new SqliteConnection(_connectionString);
        _keeper.Open();
    }

    public const string KeyReference = "test-key";

    /// <summary>Random per factory, so no key material exists in the repository.</summary>
    public byte[] EncryptionKey { get; } = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    public RecordingHandler Destination { get; } = new();

    /// <summary>Random per factory.</summary>
    public string AdminKey { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    public CapturingLoggerProvider Logs { get; } = new();

    /// <summary>Controls the clock seen by the application (cache expiry, audit timestamps).</summary>
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Proxy", "Server=unused");
        builder.UseSetting("Admin:ApiKey", AdminKey);
        builder.UseSetting($"Encryption:Keys:{KeyReference}", Convert.ToBase64String(EncryptionKey));
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<ProxyDbContext>>();
            services.RemoveAll<DbContextOptions>();
            services.RemoveAll<IDbContextFactory<ProxyDbContext>>();
            services.RemoveAll<ProxyDbContext>();
            services.AddDbContextFactory<ProxyDbContext>(o =>
                o.UseSqlite(_connectionString).AddInterceptors(new SqliteRowVersionInterceptor()));

            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);

            services.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => Destination);
            _configureServices?.Invoke(services);
        });
        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
    }

    public ProxyDbContext NewDbContext()
    {
        var db = Services.GetRequiredService<IDbContextFactory<ProxyDbContext>>().CreateDbContext();
        if (!_created)
        {
            db.Database.EnsureCreated();
            _created = true;
        }
        return db;
    }

    /// <summary>Applies setup to the database through a fresh context.</summary>
    public void Seed(Action<ProxyDbContext> setup)
    {
        using var db = NewDbContext();
        setup(db);
        db.SaveChanges();
    }

    /// <summary>A client that already sends the admin key.</summary>
    public HttpClient CreateAdminClient()
    {
        var client = CreateProxyClient();
        client.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);
        return client;
    }

    public HttpClient CreateProxyClient()
    {
        using (NewDbContext())
        {
        }
        return CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _keeper.Dispose();
        }
    }
}

/// <summary>Builders for configuration rows used by tests.</summary>
public static class TestData
{
    public const string DestinationHost = "mock.internal";

    public static Destination Destination(string name = "mock", string baseUrl = "https://mock.internal/api") =>
        new() { Name = name, BaseUrl = baseUrl, TimeoutSeconds = 5, AllowPrivateAddress = true };

    public static ParameterRule Rule(
        string name,
        ParameterLocation location,
        ParameterType type = ParameterType.String,
        bool required = true,
        int? maxLength = null,
        decimal? min = null,
        decimal? max = null,
        string? pattern = null) =>
        new()
        {
            Name = name,
            Location = location,
            DataType = type,
            IsRequired = required,
            MaxLength = maxLength,
            MinValue = min,
            MaxValue = max,
            Pattern = pattern,
        };

    /// <summary>customer.get: GET /customers/{urlId} on the given destination, header X-Tenant allowed.</summary>
    public static Operation Operation(
        Destination? destination,
        string key = "customer.get",
        string method = "GET",
        string template = "/customers/{urlId}",
        params ParameterRule[] rules)
    {
        var op = new Operation
        {
            OperationKey = key,
            Destination = destination,
            HttpMethod = method,
            PathTemplate = template,
        };
        op.ParameterRules.AddRange(rules.Length > 0 ? rules : [Rule("urlId", ParameterLocation.Path)]);
        op.HeaderRules.Add(new HeaderRule { HeaderName = "X-Tenant" });
        return op;
    }
}

/// <summary>Emulates SQL Server rowversion on SQLite: a new value on every insert and update.</summary>
public sealed class SqliteRowVersionInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Bump(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Bump(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Bump(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        foreach (var entry in context.ChangeTracker.Entries()
                     .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            var property = entry.Metadata.FindProperty("RowVersion");
            if (property is not null)
            {
                entry.Property("RowVersion").CurrentValue = Guid.NewGuid().ToByteArray();
            }
        }
    }
}
