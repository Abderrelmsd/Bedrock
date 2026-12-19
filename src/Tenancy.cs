namespace Bedrock;

/// <summary>The tenant-context contract every package in this set assumes. <see cref="IsSystem"/> marks explicit cross-tenant (superadmin/ops) access.</summary>
public interface ITenantContext
{
    string? TenantId { get; }
    bool IsSystem { get; }
}

public interface ITenantContextAccessor : ITenantContext
{
    /// <summary>Makes <paramref name="tenantId"/> the current tenant until the scope is disposed (flows across async calls).</summary>
    IDisposable Use(string tenantId);

    /// <summary>Marks the current flow as system/cross-tenant until disposed. Grants nothing by itself: data access additionally needs the system connection.</summary>
    IDisposable UseSystem();
}

public static class TenantContextExtensions
{
    public static string RequireTenantId(this ITenantContext context)
        => context.TenantId ?? throw new TenantContextMissingException();
}

public class BedrockException(string message) : InvalidOperationException(message);

public sealed class TenantContextMissingException()
    : BedrockException("No tenant is set for this operation. Wrap the work in ITenantContextAccessor.Use(tenantId) (or UseSystem() for cross-tenant ops).");

public sealed class TenantViolationException(string message) : BedrockException(message);

/// <summary>AsyncLocal-backed accessor: the default. Register as a singleton.</summary>
public sealed class AmbientTenantContext : ITenantContextAccessor
{
    private sealed record State(string? TenantId, bool IsSystem);
    private static readonly AsyncLocal<State?> Slot = new();

    public string? TenantId => Slot.Value?.TenantId;
    public bool IsSystem => Slot.Value?.IsSystem ?? false;

    public IDisposable Use(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return Push(new State(tenantId, false));
    }

    public IDisposable UseSystem() => Push(new State(null, true));

    private static Scope Push(State next)
    {
        var previous = Slot.Value;
        Slot.Value = next;
        return new Scope(previous);
    }

    private sealed class Scope(State? previous) : IDisposable
    {
        public void Dispose() => Slot.Value = previous;
    }
}

/// <summary>Fixed context for a single unit of work (e.g. a system DbContext, or tests).</summary>
public sealed class FixedTenantContext(string? tenantId, bool isSystem = false) : ITenantContext
{
    public static readonly FixedTenantContext System = new(null, true);
    public string? TenantId { get; } = tenantId;
    public bool IsSystem { get; } = isSystem;
}

/// <summary>Marks an entity as tenant-owned. Every tenant table — including join tables — carries <c>TenantId</c>, even where derivable via a FK.</summary>
public interface ITenantScoped : ITenantScoped<string>;

/// <summary>
/// A tenant-owned entity whose tenant key is <typeparamref name="TKey"/>: <see cref="string"/> (<see cref="ITenantScoped"/>) or
/// <see cref="Guid"/> for a <c>uuid</c> column (with <see cref="TenantKeyType.Uuid"/> policies). The ambient tenant id is the key's text form.
/// </summary>
public interface ITenantScoped<TKey> where TKey : notnull
{
    TKey TenantId { get; set; }
}
