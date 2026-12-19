using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Bedrock;

/// <summary>
/// Read-your-writes on replicas: after a session that wrote commits on a writer, its WAL position is remembered for the
/// caller (<see cref="IReadYourWritesKey"/>); a later lag-tolerant read uses the replica only once it has replayed that position.
/// </summary>
public interface IReadYourWritesStore
{
    ValueTask RecordAsync(string key, string clusterId, string position, CancellationToken cancellationToken);

    ValueTask<string?> GetAsync(string key, string clusterId, CancellationToken cancellationToken);
}

/// <summary>Whose writes a read must see: by default the tenant's; a product can narrow it to the user.</summary>
public interface IReadYourWritesKey
{
    string KeyFor(ITenantContext tenant);
}

internal sealed class TenantReadYourWritesKey : IReadYourWritesKey
{
    public string KeyFor(ITenantContext tenant) => "tenant:" + tenant.TenantId;
}

/// <summary>In memory, per instance, for <see cref="BedrockOptions.ReadYourWritesWindow"/>. Several instances need a shared store (Redis).</summary>
internal sealed class MemoryReadYourWritesStore(IOptions<BedrockOptions> options, TimeProvider time) : IReadYourWritesStore
{
    private readonly ConcurrentDictionary<(string Key, string Cluster), (string Position, DateTimeOffset Until)> _positions = new();

    public ValueTask RecordAsync(string key, string clusterId, string position, CancellationToken cancellationToken)
    {
        _positions[(key, clusterId)] = (position, time.GetUtcNow() + options.Value.ReadYourWritesWindow);
        return ValueTask.CompletedTask;
    }

    public ValueTask<string?> GetAsync(string key, string clusterId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_positions.TryGetValue((key, clusterId), out var entry) && entry.Until > time.GetUtcNow() ? entry.Position : null);
}

/// <summary>Standard streaming-replication positions.</summary>
internal static class WalPositions
{
    public static async Task<string> CurrentAsync(NpgsqlConnection writer, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_current_wal_lsn()::text", writer);
        return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>False on a server that is not a standby (pg_last_wal_replay_lsn is NULL there).</summary>
    public static async Task<bool> HasReplayedAsync(NpgsqlDataSource replica, string position, CancellationToken cancellationToken)
    {
        await using var command = replica.CreateCommand("SELECT COALESCE(pg_last_wal_replay_lsn() >= $1::pg_lsn, false)");
        command.Parameters.AddWithValue(position);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }
}
