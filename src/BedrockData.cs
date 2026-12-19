using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Bedrock;

/// <summary>Raw connections for code that bypasses EF (bulk operations, admin tooling).</summary>
public interface IBedrockConnectionFactory
{
    /// <summary>
    /// Opens a connection as the application role with the current tenant applied. Requires a tenant (or throws <see cref="TenantContextMissingException"/>).
    /// In transaction scope the tenant is applied by <see cref="BeginTenantTransactionAsync"/> instead.
    /// </summary>
    Task<NpgsqlConnection> OpenTenantConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>Begins a transaction on a tenant connection; in transaction scope it also switches role and sets the tenant (<c>SET LOCAL</c>).</summary>
    Task<NpgsqlTransaction> BeginTenantTransactionAsync(NpgsqlConnection connection, IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken cancellationToken = default);

    /// <summary>Opens a connection as the distinct system role (BYPASSRLS) for cross-tenant access. Only honoured inside <see cref="ITenantContextAccessor.UseSystem"/>.</summary>
    Task<NpgsqlConnection> OpenSystemConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>The system role on one cluster's writer (migrations, operator jobs across that cluster's tenants).</summary>
    Task<NpgsqlConnection> OpenSystemConnectionAsync(string clusterId, CancellationToken cancellationToken = default);
}

/// <summary>Creates DbContexts on demand, including system (cross-tenant) ones.</summary>
public interface IBedrockDbContextFactory<TContext> where TContext : BedrockDbContext
{
    /// <summary>A context bound to the current ambient tenant.</summary>
    TContext CreateTenant();

    /// <summary>A cross-tenant context on the system role's connection. Requires ambient <c>UseSystem()</c>.</summary>
    TContext CreateSystem();

    /// <summary>A cross-tenant context on one cluster's system role. Requires ambient <c>UseSystem()</c>.</summary>
    TContext CreateSystem(string clusterId);
}

internal sealed class BedrockConnectionFactory(IOptions<BedrockOptions> options, ITenantContext tenant, BedrockDataSources sources) : IBedrockConnectionFactory
{
    public async Task<NpgsqlConnection> OpenTenantConnectionAsync(CancellationToken ct = default)
    {
        var id = TenantSql.TenantValue(tenant, options.Value);
        var conn = await sources.Tenant.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (options.Value.TenantScope == TenantScope.Transaction) return conn;
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT set_config(@name, @value, false)", conn);
            cmd.Parameters.AddWithValue("name", options.Value.TenantSetting);
            cmd.Parameters.AddWithValue("value", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch { await conn.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task<NpgsqlTransaction> BeginTenantTransactionAsync(NpgsqlConnection connection, IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var transaction = await connection.BeginTransactionAsync(isolationLevel, ct).ConfigureAwait(false);
        try
        {
            await using var cmd = options.Value.TenantScope == TenantScope.Transaction ? TenantSql.TransactionCommand(connection, transaction, tenant, options.Value) : null;
            if (cmd is not null) await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return transaction;
        }
        catch { await transaction.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public Task<NpgsqlConnection> OpenSystemConnectionAsync(CancellationToken ct = default) => OpenSystemConnectionAsync(sources.ClusterIds[0], ct);

    public Task<NpgsqlConnection> OpenSystemConnectionAsync(string clusterId, CancellationToken ct = default)
    {
        if (!tenant.IsSystem) throw new TenantViolationException("System connections require ITenantContextAccessor.UseSystem().");
        var ds = sources.System(clusterId) ?? throw new BedrockException($"No system connection string is configured for cluster '{clusterId}'.");
        return ds.OpenConnectionAsync(ct).AsTask();
    }
}

internal sealed class BedrockDbContextFactory<TContext>(IServiceProvider sp, BedrockDataSources sources, ITenantContext ambient,
    TenantConnectionInterceptor connectionInterceptor, TenantTransactionInterceptor transactionInterceptor, TenantCommandGuard commandGuard,
    TenantSaveChangesInterceptor saveInterceptor) : IBedrockDbContextFactory<TContext>
    where TContext : BedrockDbContext
{
    public TContext CreateTenant() => Create(sources.Tenant, ambient);

    public TContext CreateSystem() => CreateSystem(sources.ClusterIds[0]);

    public TContext CreateSystem(string clusterId)
    {
        if (!ambient.IsSystem) throw new TenantViolationException("System contexts require ITenantContextAccessor.UseSystem().");
        var ds = sources.System(clusterId) ?? throw new BedrockException($"No system connection string is configured for cluster '{clusterId}'.");
        return Create(ds, FixedTenantContext.System);
    }

    private TContext Create(NpgsqlDataSource ds, ITenantContext tenant)
    {
        var builder = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(ds)
            .AddInterceptors(connectionInterceptor, transactionInterceptor, commandGuard, saveInterceptor);
        return ActivatorUtilities.CreateInstance<TContext>(sp, builder.Options, tenant);
    }
}
