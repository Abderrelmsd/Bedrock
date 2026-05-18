using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Bedrock;

/// <summary>
/// Base DbContext for tenant-scoped data. Conventions applied to every <see cref="ITenantScoped"/> entity:
/// <c>tenant_id</c> column (required, indexed) and a global query filter <c>IsSystem || TenantId == current tenant</c>
/// (the filter is a second line of defence; Postgres RLS is the enforcement). Hard deletes only: any soft-delete-style
/// property (IsDeleted, DeletedAt…) fails model creation — history lives in Chronicle.
/// <para>Call <c>base.OnModelCreating(modelBuilder)</c> <b>last</b> in your override so all entity types are already registered.</para>
/// </summary>
public abstract class BedrockDbContext(DbContextOptions options, ITenantContext tenantContext) : DbContext(options)
{
    private static readonly HashSet<string> SoftDeleteNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsDeleted", "Deleted", "DeletedAt", "DeletedOn", "DeletedUtc", "DeletedBy", "SoftDeleted", "IsRemoved", "RemovedAt",
    };

    internal ITenantContext TenantContext { get; } = tenantContext;

    /// <summary>Read by the tenant query filter.</summary>
    public string? CurrentTenantId => TenantContext.TenantId;
    public bool IsSystemContext => TenantContext.IsSystem;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            RejectSoftDelete(entityType);
            if (!typeof(ITenantScoped).IsAssignableFrom(entityType.ClrType)) continue;

            var builder = modelBuilder.Entity(entityType.ClrType);
            builder.Property(nameof(ITenantScoped.TenantId)).HasColumnName(RlsConvention.DefaultColumn).IsRequired();
            builder.HasIndex(nameof(ITenantScoped.TenantId));

            if (entityType.BaseType is null && !entityType.IsOwned())
                GetType().BaseType!.GetMethod(nameof(SetTenantFilter), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .MakeGenericMethod(entityType.ClrType).Invoke(this, [modelBuilder]);
        }
    }

    private void SetTenantFilter<T>(ModelBuilder modelBuilder) where T : class, ITenantScoped
        => modelBuilder.Entity<T>().HasQueryFilter(e => IsSystemContext || e.TenantId == CurrentTenantId);

    private static void RejectSoftDelete(IMutableEntityType entityType)
    {
        var offender = entityType.GetProperties().FirstOrDefault(p => SoftDeleteNames.Contains(p.Name));
        if (offender is not null)
            throw new BedrockException($"{entityType.ShortName()}.{offender.Name} looks like soft delete. Bedrock is hard-delete only; record history in Chronicle instead.");
    }
}
