using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Migrations.Operations.Builders;

namespace Bedrock;

public static partial class BedrockMigrationExtensions
{
    /// <summary>
    /// Turns on row-level security for a tenant table: ENABLE + FORCE (owners are not exempt) and one policy that limits both
    /// visibility (USING) and writes (WITH CHECK) to <c>tenant_id = current_setting('app.tenant_id', true)</c>.
    /// With no tenant set the setting is NULL, the comparison is never true, and no row is visible — fail closed.
    /// </summary>
    /// <param name="keyType">The tenant column's type: <see cref="TenantKeyType.Uuid"/> casts the setting (an empty setting becomes NULL, matching nothing).</param>
    /// <param name="role">The role the policy applies to (<see cref="BedrockOptions.ApplicationRole"/>); null applies it to every role.</param>
    public static OperationBuilder<SqlOperation> EnableTenantRls(this MigrationBuilder migrationBuilder, string table, string schema = "public",
        string tenantColumn = RlsConvention.DefaultColumn, string setting = RlsConvention.DefaultSetting, TenantKeyType keyType = TenantKeyType.Text, string? role = null)
        => migrationBuilder.Sql(EnableTenantRlsSql(table, schema, tenantColumn, setting, keyType, role));

    /// <summary>Reverses <see cref="EnableTenantRls"/>.</summary>
    public static OperationBuilder<SqlOperation> DisableTenantRls(this MigrationBuilder migrationBuilder, string table, string schema = "public")
        => migrationBuilder.Sql(DisableTenantRlsSql(table, schema));

    public static string EnableTenantRlsSql(string table, string schema = "public", string tenantColumn = RlsConvention.DefaultColumn, string setting = RlsConvention.DefaultSetting,
        TenantKeyType keyType = TenantKeyType.Text, string? role = null)
    {
        var t = $"{Ident(schema)}.{Ident(table)}";
        var current = keyType == TenantKeyType.Uuid
            ? $"NULLIF(current_setting({Literal(setting)}, true), '')::uuid"
            : $"current_setting({Literal(setting)}, true)";
        var predicate = $"{Ident(tenantColumn)} = {current}";
        var to = role is null ? "" : $" TO {Ident(role)}";
        return $"""
            ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {t} FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS {RlsConvention.PolicyName} ON {t};
            CREATE POLICY {RlsConvention.PolicyName} ON {t}{to} USING ({predicate}) WITH CHECK ({predicate});
            """;
    }

    public static string DisableTenantRlsSql(string table, string schema = "public")
    {
        var t = $"{Ident(schema)}.{Ident(table)}";
        return $"""
            DROP POLICY IF EXISTS {RlsConvention.PolicyName} ON {t};
            ALTER TABLE {t} NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE {t} DISABLE ROW LEVEL SECURITY;
            """;
    }

    /// <summary>Quotes a SQL identifier after rejecting anything that isn't a plain identifier (these values come from code, but injection-proofing is cheap).</summary>
    private static string Ident(string name)
        => SafeName().IsMatch(name) ? $"\"{name}\"" : throw new ArgumentException($"'{name}' is not a valid identifier.", nameof(name));

    private static string Literal(string value)
        => SafeSetting().IsMatch(value) ? $"'{value}'" : throw new ArgumentException($"'{value}' is not a valid setting name.", nameof(value));

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,62}$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SafeSetting();
}
