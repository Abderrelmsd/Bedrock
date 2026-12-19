using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bedrock;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the tenant context (ambient), interceptors and connection factory.</summary>
    public static IServiceCollection AddBedrock(this IServiceCollection services, Action<BedrockOptions> configure)
    {
        services.AddOptions<BedrockOptions>().Configure(configure)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ConnectionString) || o.Clusters.Count > 0, "BedrockOptions.ConnectionString (or Clusters) is required.")
            .Validate(o => o.Clusters.All(c => c.Id.Length > 0 && c.ConnectionString.Length > 0) && o.Clusters.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() == o.Clusters.Count,
                "Every cluster has a unique Id and a ConnectionString.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AmbientTenantContext>();
        services.TryAddSingleton<ITenantContextAccessor>(sp => sp.GetRequiredService<AmbientTenantContext>());
        services.TryAddSingleton<ITenantContext>(sp => sp.GetRequiredService<AmbientTenantContext>());
        services.TryAddSingleton<BedrockDataSources>();
        services.TryAddSingleton<IBedrockDataSources>(sp => sp.GetRequiredService<BedrockDataSources>());
        services.TryAddSingleton<ITenantPlacement, SingleClusterPlacement>();
        services.TryAddSingleton<IReadYourWritesStore, MemoryReadYourWritesStore>();
        services.TryAddSingleton<IReadYourWritesKey, TenantReadYourWritesKey>();
        services.TryAddSingleton<IBedrockSessionSharing, BedrockSessionSharing>();
        services.TryAddSingleton<TenantConnectionInterceptor>();
        services.TryAddSingleton<TenantTransactionInterceptor>();
        services.TryAddSingleton<TenantCommandGuard>();
        services.TryAddSingleton<TenantSaveChangesInterceptor>();
        services.TryAddScoped<IBedrockConnectionFactory, BedrockConnectionFactory>();
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="TContext"/> on the tenant (application-role) connection with Bedrock's interceptors,
    /// plus <see cref="IBedrockDbContextFactory{TContext}"/> for system contexts. The context needs a constructor
    /// <c>(DbContextOptions&lt;TContext&gt;, ITenantContext)</c> passed to <see cref="BedrockDbContext"/>.
    /// </summary>
    public static IServiceCollection AddBedrockDbContext<TContext>(this IServiceCollection services, Action<DbContextOptionsBuilder>? configure = null)
        where TContext : BedrockDbContext
    {
        services.AddDbContext<TContext>((sp, o) =>
        {
            o.UseNpgsql(sp.GetRequiredService<BedrockDataSources>().Tenant)
             .AddInterceptors(sp.GetRequiredService<TenantConnectionInterceptor>(), sp.GetRequiredService<TenantTransactionInterceptor>(),
                 sp.GetRequiredService<TenantCommandGuard>(), sp.GetRequiredService<TenantSaveChangesInterceptor>());
            configure?.Invoke(o);
        });
        services.TryAddSingleton<IBedrockDbContextFactory<TContext>, BedrockDbContextFactory<TContext>>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IBedrockSessionFactory{TContext}"/>: units of work on their own connection and transaction, which contexts of other
    /// modules join. <paramref name="configure"/> sets the context's Npgsql options and adds the product's per-session interceptors.
    /// </summary>
    public static IServiceCollection AddBedrockSessions<TContext>(this IServiceCollection services, Action<BedrockSessionOptions<TContext>>? configure = null)
        where TContext : BedrockDbContext
    {
        var options = services.AddOptions<BedrockSessionOptions<TContext>>();
        if (configure is not null) options.Configure(configure);
        services.TryAddSingleton<IBedrockSessionFactory<TContext>, BedrockSessionFactory<TContext>>();
        return services;
    }
}
