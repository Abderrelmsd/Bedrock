namespace Bedrock;

/// <summary>
/// Connection sharing for nested units of work. Inside <see cref="Begin"/> (a web request, a job step), a session opened while another
/// writer session for the same tenant is open runs on that session's connection in a savepoint instead of taking a second
/// connection from the pool. Work inside a scope must use its sessions one at a time: a connection runs one command at a time.
/// </summary>
public interface IBedrockSessionSharing
{
    /// <summary>Starts a sharing scope for the calling flow until disposed. Call it from synchronous code at the top of the flow.</summary>
    IDisposable Begin();
}

internal sealed class BedrockSessionSharing : IBedrockSessionSharing
{
    private static readonly AsyncLocal<Scope?> Current = new();

    public IDisposable Begin()
    {
        var scope = new Scope(Current.Value);
        Current.Value = scope;
        return scope;
    }

    /// <summary>The innermost open writer session of the scope that the tenant's work can nest in, or null.</summary>
    internal static BedrockSession? Host(string? tenantId) =>
        Current.Value?.Open.LastOrDefault(s => !s.IsDisposed && !s.IsCommitted && !s.IsReplica && s.Tenant.TenantId == tenantId);

    /// <summary>Lets later sessions of the scope nest in <paramref name="session"/> until it is disposed.</summary>
    internal static void Track(BedrockSession session)
    {
        var scope = Current.Value;
        if (scope is null) return;
        scope.Open.Add(session);
        var previous = session.OnDisposed;
        session.OnDisposed = s => { scope.Open.Remove(s); previous?.Invoke(s); };
    }

    private sealed class Scope(Scope? outer) : IDisposable
    {
        public List<BedrockSession> Open { get; } = [];

        public void Dispose() => Current.Value = outer;
    }
}
