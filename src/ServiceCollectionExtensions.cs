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
            .Validate(o => !string.IsNullOrWhiteSpace(o.ConnectionString), "BedrockOptions.ConnectionString is required.").ValidateOnStart();
        services.TryAddSingleton<AmbientTenantContext>();
        services.TryAddSingleton<ITenantContextAccessor>(sp => sp.GetRequiredService<AmbientTenantContext>());
        services.TryAddSingleton<ITenantContext>(sp => sp.GetRequiredService<AmbientTenantContext>());
        services.TryAddSingleton<BedrockDataSources>();
        services.TryAddSingleton<TenantConnectionInterceptor>();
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
             .AddInterceptors(sp.GetRequiredService<TenantConnectionInterceptor>(), sp.GetRequiredService<TenantSaveChangesInterceptor>());
            configure?.Invoke(o);
        });
        services.TryAddSingleton<IBedrockDbContextFactory<TContext>, BedrockDbContextFactory<TContext>>();
        return services;
    }
}
