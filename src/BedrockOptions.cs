using System.ComponentModel.DataAnnotations;

namespace Bedrock;

public sealed class BedrockOptions
{
    public const string SectionName = "Bedrock";

    /// <summary>Connection string for the normal application role (must NOT have BYPASSRLS and must not own the tables).</summary>
    [Required]
    public string ConnectionString { get; set; } = "";

    /// <summary>Connection string for the distinct system role (BYPASSRLS) used for superadmin/cross-tenant access. Null disables system access.</summary>
    public string? SystemConnectionString { get; set; }

    /// <summary>Postgres custom setting that carries the tenant id; must match the RLS policies (see <see cref="RlsConvention"/>).</summary>
    public string TenantSetting { get; set; } = RlsConvention.DefaultSetting;

    /// <summary>Fail fast when a tenant connection is opened without a tenant. When false, RLS still returns no rows.</summary>
    public bool ThrowWhenNoTenant { get; set; } = true;
}

/// <summary>Names shared by migrations, interceptors and audits so the convention has one source of truth.</summary>
public static class RlsConvention
{
    public const string DefaultSetting = "app.tenant_id";
    public const string DefaultColumn = "tenant_id";
    public const string PolicyName = "tenant_isolation";
}
