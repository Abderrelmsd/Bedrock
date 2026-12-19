using Npgsql;

namespace Bedrock;

/// <summary>
/// A unit of work on one tenant's data: a connection, its transaction and the tenant it was opened for. Contexts of other
/// modules join it (<see cref="IBedrockSessionFactory{TContext}.JoinAsync"/>) so their writes commit or roll back together.
/// <see cref="CommitAsync"/> runs the before-commit hooks inside the transaction (an outbox write, say), commits, then runs the
/// after-commit hooks. Disposing without committing rolls back.
/// <para>
/// A session opened inside another one's sharing scope (<see cref="IBedrockSessionSharing"/>) is <i>nested</i>: it runs on the outer
/// session's connection inside a savepoint. Committing it releases the savepoint (its work commits when the outer session does,
/// and its after-commit hooks run then); disposing it uncommitted rolls back to the savepoint.
/// </para>
/// </summary>
public abstract class BedrockSession : IAsyncDisposable
{
    private readonly List<Func<BedrockSession, CancellationToken, Task>> _beforeCommit = [];
    private readonly List<Func<BedrockSession, CancellationToken, Task>> _afterCommit = [];
    private readonly string? _savepoint;
    private bool _committed;
    private bool _disposed;

    private protected BedrockSession(ITenantContext tenant, string clusterId, bool isReplica, NpgsqlConnection connection, NpgsqlTransaction transaction,
        BedrockSession? parent, string? savepoint)
    {
        Tenant = tenant;
        ClusterId = clusterId;
        IsReplica = isReplica;
        Connection = connection;
        Transaction = transaction;
        Parent = parent;
        _savepoint = savepoint;
    }

    /// <summary>The tenant the session was opened for; joined contexts work for it too.</summary>
    public ITenantContext Tenant { get; }

    /// <summary>The cluster that holds the tenant's data.</summary>
    public string ClusterId { get; }

    /// <summary>True when the session reads from a replica (the server refuses its writes).</summary>
    public bool IsReplica { get; }

    public NpgsqlConnection Connection { get; }

    public NpgsqlTransaction Transaction { get; }

    /// <summary>The session this one is nested in (sharing its connection inside a savepoint), or null.</summary>
    public BedrockSession? Parent { get; }

    /// <summary>State the product keeps for the unit of work and its joined contexts (domain events to publish, say).</summary>
    public IDictionary<string, object?> Items { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>True once a command of the session changed a row (or <see cref="MarkWritten"/> was called).</summary>
    public bool HasWritten { get; private set; }

    public bool IsCommitted => _committed;

    internal bool IsDisposed => _disposed;

    internal Func<BedrockSession, CancellationToken, Task>? AfterTopLevelCommit { get; set; }

    internal Action<BedrockSession>? OnDisposed { get; set; }

    public void MarkWritten()
    {
        HasWritten = true;
        Parent?.MarkWritten();
    }

    /// <summary>Runs inside the transaction, just before it commits (a nested session's: before its savepoint is released), in the order added.</summary>
    public void OnBeforeCommit(Func<BedrockSession, CancellationToken, Task> action) => _beforeCommit.Add(action ?? throw new ArgumentNullException(nameof(action)));

    /// <summary>Runs after the transaction committed, in the order added (the connection is still open). A nested session's run when the outer one commits.</summary>
    public void OnAfterCommit(Func<BedrockSession, CancellationToken, Task> action) => _afterCommit.Add(action ?? throw new ArgumentNullException(nameof(action)));

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_committed) throw new BedrockException("The session has already committed.");
        foreach (var action in _beforeCommit) await action(this, cancellationToken).ConfigureAwait(false);
        if (Parent is not null)
        {
            await Transaction.ReleaseAsync(_savepoint!, cancellationToken).ConfigureAwait(false);
            _committed = true;
            foreach (var action in _afterCommit) Parent.OnAfterCommit((_, ct) => action(this, ct));
            return;
        }

        await Transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _committed = true;
        if (AfterTopLevelCommit is not null) await AfterTopLevelCommit(this, cancellationToken).ConfigureAwait(false);
        foreach (var action in _afterCommit) await action(this, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            await DisposeContextsAsync().ConfigureAwait(false);
            if (Parent is not null)
            {
                if (!_committed) await RollBackAsync(() => Transaction.RollbackAsync(_savepoint!)).ConfigureAwait(false);
                return;
            }

            if (!_committed) await RollBackAsync(() => Transaction.RollbackAsync()).ConfigureAwait(false);
            await Transaction.DisposeAsync().ConfigureAwait(false);
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            OnDisposed?.Invoke(this);
            GC.SuppressFinalize(this);
        }
    }

    private protected abstract ValueTask DisposeContextsAsync();

    // A transaction someone finished directly (through EF, say) has nothing left to roll back: disposing still succeeds.
    private static async Task RollBackAsync(Func<Task> rollback)
    {
        try
        {
            await rollback().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
        }
    }
}

/// <summary>A <see cref="BedrockSession"/> opened for <typeparamref name="TContext"/>, whose context is <see cref="Db"/>.</summary>
public sealed class BedrockSession<TContext> : BedrockSession where TContext : BedrockDbContext
{
    internal BedrockSession(ITenantContext tenant, string clusterId, bool isReplica, NpgsqlConnection connection, NpgsqlTransaction transaction,
        BedrockSession? parent = null, string? savepoint = null)
        : base(tenant, clusterId, isReplica, connection, transaction, parent, savepoint)
    {
    }

    public TContext Db { get; internal set; } = null!;

    private protected override ValueTask DisposeContextsAsync() => Db?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>Opens units of work for <typeparamref name="TContext"/>, and joins the context to units of work other modules opened.</summary>
public interface IBedrockSessionFactory<TContext> where TContext : BedrockDbContext
{
    /// <summary>
    /// A unit of work for the current tenant on its cluster: the writer, or with <see cref="ReadIntent.LagTolerant"/> a replica that has
    /// caught up with the caller's last write. Inside a sharing scope with an open writer session for the tenant, it nests in that session.
    /// </summary>
    Task<BedrockSession<TContext>> OpenAsync(ReadIntent intent, CancellationToken cancellationToken = default);

    /// <summary>A unit of work on the writer (<see cref="ReadIntent.Primary"/>).</summary>
    Task<BedrockSession<TContext>> OpenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <typeparamref name="TContext"/> inside <paramref name="session"/>'s transaction (same connection, same tenant), so its writes commit or roll
    /// back with that session. Dispose the returned context; the session's owner commits.
    /// </summary>
    Task<TContext> JoinAsync(BedrockSession session, CancellationToken cancellationToken = default);
}

/// <summary>Watches every session the factories open: the product adds its own commit-time work here (an outbox, say).</summary>
public interface IBedrockSessionObserver
{
    /// <summary>After the transaction (or a nested session's savepoint) began and the tenant was set.</summary>
    ValueTask OnOpenedAsync(BedrockSession session, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
