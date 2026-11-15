namespace EnterpriseProxy.Api.Data.Entities;

public enum ParameterLocation { Path, Query, Body }

public enum ParameterType { String, Integer, Decimal, Boolean, Guid }

public enum UnknownParameterPolicy { Reject, AllowInBody }

public enum AuditOutcome { Forwarded, Rejected, Failed, Cancelled }

public class Destination
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Comma separated. Empty means only the default port of the scheme.</summary>
    public string AllowedPorts { get; set; } = "";
    public bool AllowPrivateAddress { get; set; }
    public int MaxConcurrency { get; set; } = 50;
    public long MaxResponseBytes { get; set; } = 10 * 1024 * 1024;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public byte[] RowVersion { get; set; } = [];

    public List<Operation> Operations { get; set; } = [];
}

public class Operation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string OperationKey { get; set; } = "";

    /// <summary>Null means the operation is not bound to a destination and is refused.</summary>
    public Guid? DestinationId { get; set; }
    public Destination? Destination { get; set; }
    public string HttpMethod { get; set; } = "GET";
    public string PathTemplate { get; set; } = "/";
    public bool IsEnabled { get; set; } = true;
    public long MaxRequestBytes { get; set; } = 64 * 1024;
    public bool RequiresEncryption { get; set; }
    public Guid? EncryptionProfileId { get; set; }
    public EncryptionProfile? EncryptionProfile { get; set; }
    public UnknownParameterPolicy UnknownParameterPolicy { get; set; } = UnknownParameterPolicy.Reject;

    /// <summary>Overrides the destination timeout when set.</summary>
    public int? TimeoutSeconds { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public byte[] RowVersion { get; set; } = [];

    public List<ParameterRule> ParameterRules { get; set; } = [];
    public List<HeaderRule> HeaderRules { get; set; } = [];
}

public class ParameterRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OperationId { get; set; }
    public string Name { get; set; } = "";
    public ParameterLocation Location { get; set; }
    public bool IsRequired { get; set; }
    public ParameterType DataType { get; set; } = ParameterType.String;
    public int? MaxLength { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
    public string? Pattern { get; set; }
}

public class HeaderRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OperationId { get; set; }
    public string HeaderName { get; set; } = "";
}

public class EncryptionProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Algorithm { get; set; } = "AES-256-GCM";

    /// <summary>A name resolved by IKeyProvider. Never the key itself.</summary>
    public string KeyReference { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class RequestLog
{
    public long Id { get; set; }
    public string CorrelationId { get; set; } = "";
    public string? OperationKey { get; set; }
    public Guid? DestinationId { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public long? DurationMs { get; set; }
    public bool Forwarded { get; set; }
    public int? UpstreamStatusCode { get; set; }
    public int ProxyStatusCode { get; set; }
    public AuditOutcome Outcome { get; set; }
    public string Reason { get; set; } = "";
}

public class ConfigurationHistory
{
    public long Id { get; set; }
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public string ChangeType { get; set; } = "";
    public DateTime ChangedAtUtc { get; set; }
    public string ChangedBy { get; set; } = "";

    /// <summary>JSON: { "Field": { "old": ..., "new": ... } }. Configuration holds no secrets.</summary>
    public string ChangedFields { get; set; } = "{}";
}
