using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Bedrock;

/// <summary>How the session factory builds <typeparamref name="TContext"/>: the product's Npgsql settings and its own interceptors per session.</summary>
public sealed class BedrockSessionOptions<TContext> where TContext : BedrockDbContext
{
    /// <summary>Npgsql settings of the context (migrations history table and assembly, say).</summary>
    public Action<NpgsqlDbContextOptionsBuilder>? Npgsql { get; set; }

    /// <summary>The rest of the context's options for one session (naming conventions, the product's interceptors bound to the session).</summary>
    public Action<IServiceProvider, BedrockSession, DbContextOptionsBuilder>? Configure { get; set; }

    /// <summary>Isolation level of the sessions' transactions.</summary>
    public IsolationLevel IsolationLevel { get; set; } = IsolationLevel.ReadCommitted;
}

internal sealed class BedrockSessionFactory<TContext>(
    IServiceProvider services,
    BedrockDataSources sources,
    ITenantPlacement placement,
    IReadYourWritesStore positions,
    IReadYourWritesKey positionKey,
    ITenantContext ambient,
    IOptions<BedrockOptions> options,
    IOptions<BedrockSessionOptions<TContext>> sessionOptions,
    TenantCommandGuard commandGuard,
    IEnumerable<IBedrockSessionObserver> observers,
    TimeProvider time) : IBedrockSessionFactory<TContext>
    where TContext : BedrockDbContext
{
    private static long s_savepoints;

    public Task<BedrockSession<TContext>> OpenAsync(CancellationToken cancellationToken = default) => OpenAsync(ReadIntent.Primary, cancellationToken);

    public async Task<BedrockSession<TContext>> OpenAsync(ReadIntent intent, CancellationToken cancellationToken = default)
    {
        var tenant = new FixedTenantContext(TenantSql.TenantValue(ambient, options.Value));
        if (BedrockSessionSharing.Host(tenant.TenantId) is { } host)
        {
            return await NestAsync(host, tenant, cancellationToken).ConfigureAwait(false);
        }

        var clusterId = await placement.ClusterOfAsync(tenant.TenantId!, cancellationToken).ConfigureAwait(false);
        var replica = intent == ReadIntent.LagTolerant ? await CaughtUpReplicaAsync(tenant, clusterId, cancellationToken).ConfigureAwait(false) : null;
        var connection = await (replica ?? sources.Primary(clusterId)).OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        BedrockSession<TContext>? session = null;
        try
        {
            if (options.Value.TenantScope == TenantScope.Connection)
            {
                await using var set = TenantSql.ConnectionCommand(connection, tenant, options.Value);
                await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var transaction = await connection.BeginTransactionAsync(sessionOptions.Value.IsolationLevel, cancellationToken).ConfigureAwait(false);
            session = new BedrockSession<TContext>(tenant, clusterId, replica is not null, connection, transaction);
            if (options.Value.TenantScope == TenantScope.Transaction)
            {
                await using var set = TenantSql.TransactionCommand(connection, transaction, tenant, options.Value)!;
                await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (replica is null) session.AfterTopLevelCommit = RecordPositionAsync;
            session.Db = await CreateAsync(session, cancellationToken).ConfigureAwait(false);
            foreach (var observer in observers) await observer.OnOpenedAsync(session, cancellationToken).ConfigureAwait(false);
            if (replica is null) BedrockSessionSharing.Track(session);
            return session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            else await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // On the host's connection and transaction, inside a savepoint: no second connection, and the tenant is already set.
    private async Task<BedrockSession<TContext>> NestAsync(BedrockSession host, ITenantContext tenant, CancellationToken cancellationToken)
    {
        var savepoint = "bedrock_" + Interlocked.Increment(ref s_savepoints).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await host.Transaction.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
        var session = new BedrockSession<TContext>(tenant, host.ClusterId, isReplica: false, host.Connection, host.Transaction, host, savepoint);
        try
        {
            session.Db = await CreateAsync(session, cancellationToken).ConfigureAwait(false);
            foreach (var observer in observers) await observer.OnOpenedAsync(session, cancellationToken).ConfigureAwait(false);
            BedrockSessionSharing.Track(session);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The replica, if the cluster has one and it has replayed the caller's last write (waiting briefly); otherwise null: read the writer.</summary>
    private async Task<Npgsql.NpgsqlDataSource?> CaughtUpReplicaAsync(ITenantContext tenant, string clusterId, CancellationToken cancellationToken)
    {
        var replica = sources.Replica(clusterId);
        if (replica is null) return null;
        var position = await positions.GetAsync(positionKey.KeyFor(tenant), clusterId, cancellationToken).ConfigureAwait(false);
        if (position is null) return replica;

        var deadline = time.GetUtcNow() + options.Value.ReplicaCatchUpTimeout;
        while (true)
        {
            if (await WalPositions.HasReplayedAsync(replica, position, cancellationToken).ConfigureAwait(false)) return replica;
            if (time.GetUtcNow() >= deadline) return null;
            await Task.Delay(options.Value.ReplicaPollInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RecordPositionAsync(BedrockSession session, CancellationToken cancellationToken)
    {
        if (!session.HasWritten || sources.Replica(session.ClusterId) is null) return;
        var position = await WalPositions.CurrentAsync(session.Connection, cancellationToken).ConfigureAwait(false);
        await positions.RecordAsync(positionKey.KeyFor(session.Tenant), session.ClusterId, position, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TContext> JoinAsync(BedrockSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.IsCommitted) throw new BedrockException("A committed session cannot be joined.");
        if (ambient.IsSystem != session.Tenant.IsSystem || (!ambient.IsSystem && ambient.TenantId != session.Tenant.TenantId))
            throw new TenantViolationException("A session can only be joined by work for the same tenant.");
        return await CreateAsync(session, cancellationToken).ConfigureAwait(false);
    }

    // On the session's connection and transaction; the tenant was set when the session opened, so no tenant interceptor here.
    private async Task<TContext> CreateAsync(BedrockSession session, CancellationToken cancellationToken)
    {
        var builder = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(session.Connection, npgsql => sessionOptions.Value.Npgsql?.Invoke(npgsql))
            .AddInterceptors(commandGuard, new TenantSaveChangesInterceptor(session.Tenant, options), new SessionWriteTracker(session));
        sessionOptions.Value.Configure?.Invoke(services, session, builder);
        var db = ActivatorUtilities.CreateInstance<TContext>(services, builder.Options, session.Tenant);
        try
        {
            await db.Database.UseTransactionAsync(session.Transaction, cancellationToken).ConfigureAwait(false);
            return db;
        }
        catch
        {
            await db.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>Marks the session written once a command changes a row (read-your-writes needs to know).</summary>
internal sealed class SessionWriteTracker(BedrockSession session) : DbCommandInterceptor
{
    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        if (result > 0) session.MarkWritten();
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (result > 0) session.MarkWritten();
        return ValueTask.FromResult(result);
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        if (result.RecordsAffected > 0) session.MarkWritten();
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (result.RecordsAffected > 0) session.MarkWritten();
        return ValueTask.FromResult(result);
    }
}
