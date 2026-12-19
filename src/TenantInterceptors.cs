using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace Bedrock;

/// <summary>
/// After every connection open, publishes the current tenant to Postgres (<c>set_config('app.tenant_id', …)</c>) so RLS policies apply.
/// The tenant is read from the DbContext that opened the connection (a system context needs none — it uses the system role's connection).
/// </summary>
public sealed class TenantConnectionInterceptor(ITenantContext ambient, IOptions<BedrockOptions> options) : DbConnectionInterceptor
{
    private readonly BedrockOptions _o = options.Value;

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var cmd = CreateCommand(connection, eventData.Context);
        cmd?.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var cmd = CreateCommand(connection, eventData.Context);
        if (cmd is not null) await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal DbCommand? CreateCommand(DbConnection connection, DbContext? context)
    {
        if (_o.TenantScope == TenantScope.Transaction) return null; // set per transaction instead (TenantTransactionInterceptor)
        var tenant = (context as BedrockDbContext)?.TenantContext ?? ambient;
        if (tenant.IsSystem) return null;
        var id = TenantSql.TenantValue(tenant, _o); // "" when allowed: RLS then matches nothing

        var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT set_config(@name, @value, false)";
        TenantSql.AddParameter(cmd, "name", _o.TenantSetting);
        TenantSql.AddParameter(cmd, "value", id);
        return cmd;
    }
}

/// <summary>
/// Defense in depth on writes: stamps <c>TenantId</c> on new rows and refuses rows for another tenant or tenant reassignment (RLS' WITH CHECK is the hard stop).
/// In transaction scope it also makes every save run in a transaction, because EF skips the transaction for a single-command save and the tenant is set by one.
/// </summary>
public sealed class TenantSaveChangesInterceptor(ITenantContext ambient, IOptions<BedrockOptions>? options = null) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Apply(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Apply(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Apply(DbContext? db)
    {
        if (db is null) return;
        if (options?.Value.TenantScope == TenantScope.Transaction) db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        var tenant = (db as BedrockDbContext)?.TenantContext ?? ambient;

        foreach (var entry in db.ChangeTracker.Entries())
        {
            var key = TenantModel.TenantKeyOf(entry.Metadata);
            if (key is null) continue;
            var tenantProperty = entry.Property(TenantModel.TenantProperty);

            if (key == typeof(Guid))
            {
                var rowTenant = (Guid)tenantProperty.CurrentValue!;
                Check(entry, tenant, rowTenant == Guid.Empty, Guid.TryParse(tenant.TenantId, out var current) && rowTenant == current,
                    () => tenantProperty.CurrentValue = Guid.TryParse(tenant.RequireTenantId(), out var id) ? id
                        : throw new TenantViolationException($"The tenant '{tenant.TenantId}' is not a Guid, and {entry.Metadata.ShortName()} is keyed by one."),
                    rowTenant.ToString());
            }
            else
            {
                var rowTenant = (string?)tenantProperty.CurrentValue;
                Check(entry, tenant, string.IsNullOrEmpty(rowTenant), rowTenant == tenant.TenantId,
                    () => tenantProperty.CurrentValue = tenant.RequireTenantId(), rowTenant ?? "");
            }
        }
    }

    // New rows get the current tenant (system contexts must set it explicitly); rows for another tenant, and tenant changes, are refused.
    private static void Check(EntityEntry entry, ITenantContext tenant, bool unset, bool isCurrent, Action stamp, string rowTenant)
    {
        switch (entry.State)
        {
            case EntityState.Added:
                if (unset)
                    stamp();
                else if (!tenant.IsSystem && !isCurrent)
                    throw new TenantViolationException($"Cannot add {entry.Metadata.ShortName()} for tenant '{rowTenant}' from tenant '{tenant.TenantId}'.");
                break;

            case EntityState.Modified:
                if (IsTenantChanged(entry) && !tenant.IsSystem)
                    throw new TenantViolationException($"Cannot change the tenant of an existing {entry.Metadata.ShortName()}.");
                break;
        }
    }

    private static bool IsTenantChanged(EntityEntry entry)
    {
        var p = entry.Property(TenantModel.TenantProperty);
        return p.IsModified && !Equals(p.OriginalValue, p.CurrentValue);
    }
}
