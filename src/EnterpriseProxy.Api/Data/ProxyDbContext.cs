using EnterpriseProxy.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace EnterpriseProxy.Api.Data;

public class ProxyDbContext(DbContextOptions<ProxyDbContext> options) : DbContext(options)
{
    public DbSet<Destination> Destinations => Set<Destination>();
    public DbSet<Operation> Operations => Set<Operation>();
    public DbSet<ParameterRule> ParameterRules => Set<ParameterRule>();
    public DbSet<HeaderRule> HeaderRules => Set<HeaderRule>();
    public DbSet<EncryptionProfile> EncryptionProfiles => Set<EncryptionProfile>();
    public DbSet<RequestLog> RequestLogs => Set<RequestLog>();
    public DbSet<ConfigurationHistory> ConfigurationHistory => Set<ConfigurationHistory>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // Tests run on SQLite, which has no rowversion: there the token is a plain
        // concurrency token that the test host maintains. SQL Server uses rowversion.
        var sqlite = Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";

        b.Entity<Destination>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.BaseUrl).HasMaxLength(2048).IsRequired();
            e.Property(x => x.AllowedPorts).HasMaxLength(100).IsRequired();
            RowVersion(e.Property(x => x.RowVersion), sqlite);
        });

        b.Entity<Operation>(e =>
        {
            e.HasIndex(x => x.OperationKey).IsUnique();
            e.Property(x => x.OperationKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.HttpMethod).HasMaxLength(10).IsRequired();
            e.Property(x => x.PathTemplate).HasMaxLength(500).IsRequired();
            e.Property(x => x.UnknownParameterPolicy).HasConversion<string>().HasMaxLength(20);
            RowVersion(e.Property(x => x.RowVersion), sqlite);
            e.HasOne(x => x.Destination).WithMany(d => d.Operations)
                .HasForeignKey(x => x.DestinationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.EncryptionProfile).WithMany()
                .HasForeignKey(x => x.EncryptionProfileId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ParameterRule>(e =>
        {
            e.HasIndex(x => new { x.OperationId, x.Name }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Location).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.DataType).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.Pattern).HasMaxLength(500);
            e.Property(x => x.MinValue).HasPrecision(18, 4);
            e.Property(x => x.MaxValue).HasPrecision(18, 4);
            e.HasOne<Operation>().WithMany(o => o.ParameterRules)
                .HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<HeaderRule>(e =>
        {
            e.HasIndex(x => new { x.OperationId, x.HeaderName }).IsUnique();
            e.Property(x => x.HeaderName).HasMaxLength(100).IsRequired();
            e.HasOne<Operation>().WithMany(o => o.HeaderRules)
                .HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<EncryptionProfile>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Algorithm).HasMaxLength(30).IsRequired();
            e.Property(x => x.KeyReference).HasMaxLength(100).IsRequired();
        });

        b.Entity<RequestLog>(e =>
        {
            e.HasIndex(x => x.CorrelationId);
            e.HasIndex(x => x.StartedAtUtc);
            e.Property(x => x.CorrelationId).HasMaxLength(64).IsRequired();
            e.Property(x => x.OperationKey).HasMaxLength(100);
            e.Property(x => x.Outcome).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Reason).HasMaxLength(200).IsRequired();
        });

        b.Entity<ConfigurationHistory>(e =>
        {
            e.HasIndex(x => new { x.EntityType, x.EntityId });
            e.Property(x => x.EntityType).HasMaxLength(50).IsRequired();
            e.Property(x => x.ChangeType).HasMaxLength(20).IsRequired();
            e.Property(x => x.ChangedBy).HasMaxLength(100).IsRequired();
        });
    }

    private static void RowVersion(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<byte[]> p, bool sqlite)
    {
        if (sqlite)
        {
            p.IsConcurrencyToken().ValueGeneratedNever();
        }
        else
        {
            p.IsRowVersion();
        }
    }
}

/// <summary>Used only by `dotnet ef` to build migrations. Never connects, holds no credentials.</summary>
public sealed class ProxyDbContextFactory : IDesignTimeDbContextFactory<ProxyDbContext>
{
    public ProxyDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ProxyDbContext>()
            .UseSqlServer("Server=(localdb)\\MSSQLLocalDB;Database=EnterpriseProxy;Trusted_Connection=True;TrustServerCertificate=True")
            .Options);
}
