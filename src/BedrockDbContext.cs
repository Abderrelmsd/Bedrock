using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Bedrock;

/// <summary>
/// Base DbContext for tenant-scoped data. Conventions applied to every tenant-owned entity (one implementing <see cref="ITenantScoped{TKey}"/>,
/// or marked with <see cref="TenantModel.IsTenantScoped{TKey}(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder)"/>):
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

    /// <summary>Read by the tenant query filter of <see cref="Guid"/>-keyed entities (<see cref="Guid.Empty"/>, matching nothing, without a tenant).</summary>
    public Guid CurrentTenantGuid => Guid.TryParse(TenantContext.TenantId, out var id) ? id : Guid.Empty;
    public bool IsSystemContext => TenantContext.IsSystem;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            RejectSoftDelete(entityType);
            var key = TenantModel.TenantKeyOf(entityType);
            if (key is null) continue;

            var property = entityType.FindProperty(TenantModel.TenantProperty);
            if (property is null || property.ClrType != key)
                throw new BedrockException($"{entityType.ShortName()} is tenant-owned and needs a {TenantModel.TenantProperty} property of type {key.Name}.");

            var builder = modelBuilder.Entity(entityType.ClrType);
            builder.Property(TenantModel.TenantProperty).HasColumnName(RlsConvention.DefaultColumn).IsRequired();
            builder.HasIndex(TenantModel.TenantProperty);

            if (entityType.BaseType is null && !entityType.IsOwned())
            {
                // Interface-marked entities get the annotation too, so every consumer reads one source of truth.
                entityType.SetAnnotation(TenantModel.TenantKeyAnnotation, TenantModel.KeyName(key));
                builder.HasQueryFilter(TenantFilter(entityType.ClrType, key));
            }
        }
    }

    /// <summary><c>e => IsSystemContext || EF.Property&lt;TKey&gt;(e, "TenantId") == current tenant</c>, re-evaluated per context instance.</summary>
    private LambdaExpression TenantFilter(Type clrType, Type key)
    {
        var e = Expression.Parameter(clrType, "e");
        var context = Expression.Constant(this);
        var rowTenant = Expression.Call(typeof(EF), nameof(EF.Property), [key], e, Expression.Constant(TenantModel.TenantProperty));
        var current = Expression.Property(context, key == typeof(Guid) ? nameof(CurrentTenantGuid) : nameof(CurrentTenantId));
        var body = Expression.OrElse(Expression.Property(context, nameof(IsSystemContext)), Expression.Equal(rowTenant, current));
        return Expression.Lambda(body, e);
    }

    private static void RejectSoftDelete(IMutableEntityType entityType)
    {
        var offender = entityType.GetProperties().FirstOrDefault(p => SoftDeleteNames.Contains(p.Name));
        if (offender is not null)
            throw new BedrockException($"{entityType.ShortName()}.{offender.Name} looks like soft delete. Bedrock is hard-delete only; record history in Chronicle instead.");
    }
}
