namespace Bedrock;

public sealed class BedrockOptions
{
    public const string SectionName = "Bedrock";

    /// <summary>
    /// Connection string for the normal application role (must NOT have BYPASSRLS and must not own the tables). Required unless
    /// <see cref="Clusters"/> describes the databases.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>A readable standby of <see cref="ConnectionString"/>'s database, for lag-tolerant sessions; null when there is none.</summary>
    public string? ReplicaConnectionString { get; set; }

    /// <summary>Connections each pool may hold; null keeps the connection string's (Npgsql's default is 100).</summary>
    public int? MaxPoolSize { get; set; }

    /// <summary>Several clusters, which sessions route to by the tenant's placement (<see cref="ITenantPlacement"/>). Empty: one cluster from the options above.</summary>
    public List<BedrockCluster> Clusters { get; set; } = [];

    /// <summary>How long a lag-tolerant session waits for the replica to replay the caller's last write before reading the writer.</summary>
    public TimeSpan ReplicaCatchUpTimeout { get; set; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan ReplicaPollInterval { get; set; } = TimeSpan.FromMilliseconds(10);

    /// <summary>How long a caller's last write position is remembered for read-your-writes.</summary>
    public TimeSpan ReadYourWritesWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Connection string for the distinct system role (BYPASSRLS) used for superadmin/cross-tenant access. Null disables system access.</summary>
    public string? SystemConnectionString { get; set; }

    /// <summary>Postgres custom setting that carries the tenant id; must match the RLS policies (see <see cref="RlsConvention"/>).</summary>
    public string TenantSetting { get; set; } = RlsConvention.DefaultSetting;

    /// <summary>Fail fast when a tenant connection is opened without a tenant. When false, RLS still returns no rows.</summary>
    public bool ThrowWhenNoTenant { get; set; } = true;

    /// <summary>
    /// When the tenant reaches Postgres. <see cref="TenantScope.Connection"/> sets it when a connection opens;
    /// <see cref="TenantScope.Transaction"/> sets it at the start of every transaction with <c>SET LOCAL</c>, so it ends with the
    /// transaction and can never outlive it on a pooled connection or behind a transaction-mode pooler (RDS Proxy, PgBouncer).
    /// In transaction scope, a command outside a transaction fails.
    /// </summary>
    public TenantScope TenantScope { get; set; } = TenantScope.Connection;

    /// <summary>
    /// The role row-level security applies to, switched to inside each transaction (<c>SET LOCAL ROLE</c>) when the login role is
    /// a member of it rather than the role itself. Transaction scope only; null keeps the login role.
    /// </summary>
    public string? ApplicationRole { get; set; }

    /// <summary>The tenant column's type; the policies cast the setting to it (<see cref="TenantKeyType.Uuid"/> for <c>uuid</c> columns).</summary>
    public TenantKeyType TenantKeyType { get; set; } = TenantKeyType.Text;
}

/// <summary>When the tenant setting is applied to a Postgres session.</summary>
public enum TenantScope
{
    /// <summary>On every connection open (session-level setting).</summary>
    Connection,

    /// <summary>At the start of every transaction (<c>SET LOCAL</c>); commands outside a transaction are refused.</summary>
    Transaction,
}

/// <summary>The type of the tenant column.</summary>
public enum TenantKeyType
{
    Text,
    Uuid,
}

/// <summary>Names shared by migrations, interceptors and audits so the convention has one source of truth.</summary>
public static class RlsConvention
{
    public const string DefaultSetting = "app.tenant_id";
    public const string DefaultColumn = "tenant_id";
    public const string PolicyName = "tenant_isolation";
}
