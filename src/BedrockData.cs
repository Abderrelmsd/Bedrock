using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Bedrock;

/// <summary>Raw connections for code that bypasses EF (bulk operations, admin tooling).</summary>
public interface IBedrockConnectionFactory
{
    /// <summary>Opens a connection as the application role with the current tenant applied. Requires a tenant (or throws <see cref="TenantContextMissingException"/>).</summary>
    Task<NpgsqlConnection> OpenTenantConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>Opens a connection as the distinct system role (BYPASSRLS) for cross-tenant access. Only honoured inside <see cref="ITenantContextAccessor.UseSystem"/>.</summary>
    Task<NpgsqlConnection> OpenSystemConnectionAsync(CancellationToken cancellationToken = default);
}

/// <summary>Creates DbContexts on demand, including system (cross-tenant) ones.</summary>
public interface IBedrockDbContextFactory<TContext> where TContext : BedrockDbContext
{
    /// <summary>A context bound to the current ambient tenant.</summary>
    TContext CreateTenant();

    /// <summary>A cross-tenant context on the system role's connection. Requires ambient <c>UseSystem()</c>.</summary>
    TContext CreateSystem();
}

internal sealed class BedrockConnectionFactory(IOptions<BedrockOptions> options, ITenantContext tenant, BedrockDataSources sources) : IBedrockConnectionFactory
{
    public async Task<NpgsqlConnection> OpenTenantConnectionAsync(CancellationToken ct = default)
    {
        var id = tenant.TenantId;
        if (id is null && options.Value.ThrowWhenNoTenant) throw new TenantContextMissingException();

        var conn = await sources.Tenant.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT set_config(@name, @value, false)", conn);
            cmd.Parameters.AddWithValue("name", options.Value.TenantSetting);
            cmd.Parameters.AddWithValue("value", id ?? "");
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch { await conn.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public Task<NpgsqlConnection> OpenSystemConnectionAsync(CancellationToken ct = default)
    {
        if (!tenant.IsSystem) throw new TenantViolationException("System connections require ITenantContextAccessor.UseSystem().");
        var ds = sources.System ?? throw new BedrockException("BedrockOptions.SystemConnectionString is not configured.");
        return ds.OpenConnectionAsync(ct).AsTask();
    }
}

internal sealed class BedrockDataSources(IOptions<BedrockOptions> options) : IAsyncDisposable
{
    public NpgsqlDataSource Tenant { get; } = NpgsqlDataSource.Create(options.Value.ConnectionString);
    public NpgsqlDataSource? System { get; } = options.Value.SystemConnectionString is { Length: > 0 } s ? NpgsqlDataSource.Create(s) : null;

    public async ValueTask DisposeAsync()
    {
        await Tenant.DisposeAsync();
        if (System is not null) await System.DisposeAsync();
    }
}

internal sealed class BedrockDbContextFactory<TContext>(IServiceProvider sp, BedrockDataSources sources, ITenantContext ambient,
    TenantConnectionInterceptor connectionInterceptor, TenantSaveChangesInterceptor saveInterceptor) : IBedrockDbContextFactory<TContext>
    where TContext : BedrockDbContext
{
    public TContext CreateTenant() => Create(sources.Tenant, ambient);

    public TContext CreateSystem()
    {
        if (!ambient.IsSystem) throw new TenantViolationException("System contexts require ITenantContextAccessor.UseSystem().");
        var ds = sources.System ?? throw new BedrockException("BedrockOptions.SystemConnectionString is not configured.");
        return Create(ds, FixedTenantContext.System);
    }

    private TContext Create(NpgsqlDataSource ds, ITenantContext tenant)
    {
        var builder = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(ds)
            .AddInterceptors(connectionInterceptor, saveInterceptor);
        return ActivatorUtilities.CreateInstance<TContext>(sp, builder.Options, tenant);
    }
}
