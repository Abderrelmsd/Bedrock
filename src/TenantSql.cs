using System.Data.Common;

namespace Bedrock;

/// <summary>The SQL that puts the tenant (and the application role) on a Postgres session, shared by the interceptors and the connection factory.</summary>
internal static class TenantSql
{
    /// <summary>The <c>SET LOCAL</c> command for a transaction, or null for a system context.</summary>
    public static DbCommand? TransactionCommand(DbConnection connection, DbTransaction transaction, ITenantContext tenant, BedrockOptions options)
    {
        if (tenant.IsSystem) return null;
        var id = TenantValue(tenant, options);
        var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = (options.ApplicationRole is { Length: > 0 } role ? $"SET LOCAL ROLE {QuoteIdentifier(role)}; " : "") + "SELECT set_config(@name, @value, true)";
        AddParameter(cmd, "name", options.TenantSetting);
        AddParameter(cmd, "value", id);
        return cmd;
    }

    /// <summary>The session-level command for connection scope.</summary>
    public static DbCommand ConnectionCommand(DbConnection connection, ITenantContext tenant, BedrockOptions options)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT set_config(@name, @value, false)";
        AddParameter(cmd, "name", options.TenantSetting);
        AddParameter(cmd, "value", TenantValue(tenant, options));
        return cmd;
    }

    /// <summary>The tenant to send, or "" (matching no row) when there is none and the options allow it.</summary>
    public static string TenantValue(ITenantContext tenant, BedrockOptions options) =>
        tenant.TenantId ?? (options.ThrowWhenNoTenant ? throw new TenantContextMissingException() : "");

    public static void AddParameter(DbCommand cmd, string name, string value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    public static string QuoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
