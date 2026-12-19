using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Bedrock;

/// <summary>
/// The model-level record of which entities are tenant-owned. <see cref="BedrockDbContext"/>, the save interceptor and
/// <see cref="BedrockSchema"/> read it from here, so an entity is protected the same way whether it implements
/// <see cref="ITenantScoped{TKey}"/> or is marked with <see cref="IsTenantScoped{TKey}(EntityTypeBuilder)"/>.
/// </summary>
public static class TenantModel
{
    /// <summary>Annotation on a root entity type naming its tenant key type: <c>"text"</c> or <c>"uuid"</c>.</summary>
    public const string TenantKeyAnnotation = "Bedrock:TenantKey";

    /// <summary>The property every tenant-owned entity carries (mapped to <c>tenant_id</c>).</summary>
    public const string TenantProperty = nameof(ITenantScoped.TenantId);

    /// <summary>
    /// Marks an entity as tenant-owned without implementing <see cref="ITenantScoped{TKey}"/>, for entity types that must not
    /// reference Bedrock (a domain model with no infrastructure dependencies). The entity needs a <c>TenantId</c> property of
    /// type <typeparamref name="TKey"/> (<see cref="string"/> or <see cref="Guid"/>); it then gets the same column, index,
    /// query filter, write checks and RLS script as an <see cref="ITenantScoped{TKey}"/> entity.
    /// </summary>
    public static EntityTypeBuilder IsTenantScoped<TKey>(this EntityTypeBuilder builder) where TKey : notnull
    {
        builder.Metadata.SetAnnotation(TenantKeyAnnotation, KeyName(typeof(TKey)));
        return builder;
    }

    /// <inheritdoc cref="IsTenantScoped{TKey}(EntityTypeBuilder)"/>
    public static EntityTypeBuilder<TEntity> IsTenantScoped<TEntity, TKey>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class where TKey : notnull
    {
        ((EntityTypeBuilder)builder).IsTenantScoped<TKey>();
        return builder;
    }

    /// <summary>The tenant key type of an entity type (<see cref="string"/> or <see cref="Guid"/>), or null when it is not tenant-owned.</summary>
    public static Type? TenantKeyOf(IReadOnlyEntityType entityType)
    {
        if (TenantKeyOf(entityType.ClrType) is { } fromInterface) return fromInterface;
        return entityType.GetRootType().FindAnnotation(TenantKeyAnnotation)?.Value switch
        {
            "text" => typeof(string),
            "uuid" => typeof(Guid),
            _ => null,
        };
    }

    /// <summary>The tenant key type declared through <see cref="ITenantScoped{TKey}"/>, or null.</summary>
    internal static Type? TenantKeyOf(Type clrType)
    {
        if (typeof(ITenantScoped<string>).IsAssignableFrom(clrType)) return typeof(string);
        if (typeof(ITenantScoped<Guid>).IsAssignableFrom(clrType)) return typeof(Guid);
        return null;
    }

    internal static string KeyName(Type keyType)
        => keyType == typeof(string) ? "text"
         : keyType == typeof(Guid) ? "uuid"
         : throw new BedrockException($"A tenant key is a string or a Guid, not {keyType.Name}.");
}
