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
        var tenant = (context as BedrockDbContext)?.TenantContext ?? ambient;
        if (tenant.IsSystem) return null;
        var id = tenant.TenantId;
        if (id is null)
        {
            if (_o.ThrowWhenNoTenant) throw new TenantContextMissingException();
            id = ""; // RLS then matches nothing
        }

        var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT set_config(@name, @value, false)";
        AddParameter(cmd, "name", _o.TenantSetting);
        AddParameter(cmd, "value", id);
        return cmd;
    }

    private static void AddParameter(DbCommand cmd, string name, string value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}

/// <summary>Defense in depth on writes: stamps <c>TenantId</c> on new rows and refuses rows for another tenant or tenant reassignment (RLS' WITH CHECK is the hard stop).</summary>
public sealed class TenantSaveChangesInterceptor(ITenantContext ambient) : SaveChangesInterceptor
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
        var tenant = (db as BedrockDbContext)?.TenantContext ?? ambient;

        foreach (var entry in db.ChangeTracker.Entries<ITenantScoped>())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    if (string.IsNullOrEmpty(entry.Entity.TenantId))
                        entry.Entity.TenantId = tenant.RequireTenantId(); // system contexts must set TenantId explicitly
                    else if (!tenant.IsSystem && entry.Entity.TenantId != tenant.TenantId)
                        throw new TenantViolationException($"Cannot add {entry.Metadata.ShortName()} for tenant '{entry.Entity.TenantId}' from tenant '{tenant.TenantId}'.");
                    break;

                case EntityState.Modified:
                    if (IsTenantChanged(entry) && !tenant.IsSystem)
                        throw new TenantViolationException($"Cannot change the tenant of an existing {entry.Metadata.ShortName()}.");
                    break;
            }
        }
    }

    private static bool IsTenantChanged(EntityEntry<ITenantScoped> entry)
    {
        var p = entry.Property(nameof(ITenantScoped.TenantId));
        return p.IsModified && !Equals(p.OriginalValue, p.CurrentValue);
    }
}
