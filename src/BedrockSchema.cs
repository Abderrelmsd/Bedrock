using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Bedrock;

public static class BedrockSchema
{
    /// <summary>
    /// The full DDL for a context (EF's create script) followed by ENABLE + FORCE RLS and the isolation policy for every
    /// <see cref="ITenantScoped"/> table. Use it as a product's initial migration (<c>migrationBuilder.Sql(script)</c>) or for provisioning.
    /// </summary>
    /// <param name="tenantColumnOverrides">Tables whose isolation column isn't <c>tenant_id</c> (e.g. the tenants table itself keyed by <c>id</c>): entity type → column.</param>
    public static string GenerateScript(this DbContext db, IReadOnlyDictionary<Type, string>? tenantColumnOverrides = null)
    {
        var sb = new StringBuilder(db.Database.GenerateCreateScript());
        sb.AppendLine();
        foreach (var et in db.GetService<IDesignTimeModel>().Model.GetEntityTypes().OrderBy(e => e.GetTableName(), StringComparer.Ordinal))
        {
            var table = et.GetTableName();
            if (table is null || et.BaseType is not null) continue;
            string? column = null;
            if (tenantColumnOverrides is not null && tenantColumnOverrides.TryGetValue(et.ClrType, out var over)) column = over;
            else if (typeof(ITenantScoped).IsAssignableFrom(et.ClrType)) column = RlsConvention.DefaultColumn;
            if (column is null) continue;
            sb.AppendLine(BedrockMigrationExtensions.EnableTenantRlsSql(table, et.GetSchema() ?? "public", column));
        }
        return sb.ToString();
    }
}
