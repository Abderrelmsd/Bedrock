using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Bedrock;

/// <summary>One Postgres cluster: a writer, optionally a readable standby and a system (BYPASSRLS) login.</summary>
public sealed class BedrockCluster
{
    public string Id { get; set; } = "";

    /// <summary>The writer, as the application login.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>A readable standby (the reader endpoint); null when the cluster has none.</summary>
    public string? ReplicaConnectionString { get; set; }

    /// <summary>The system role on the writer for cross-tenant work; null disables it on this cluster.</summary>
    public string? SystemConnectionString { get; set; }

    /// <summary>Connections each of this cluster's pools may hold; null keeps the connection string's (Npgsql's default is 100).</summary>
    public int? MaxPoolSize { get; set; }
}

/// <summary>Where a unit of work reads from.</summary>
public enum ReadIntent
{
    /// <summary>The writer. Anything that decides a write (availability, limits, numbering, validation) reads here.</summary>
    Primary,

    /// <summary>The cluster's replica once it has replayed the caller's own last write (waiting briefly); otherwise the writer.</summary>
    LagTolerant,
}

/// <summary>The data sources of every configured cluster, created once and shared.</summary>
public interface IBedrockDataSources
{
    IReadOnlyList<string> ClusterIds { get; }

    NpgsqlDataSource Primary(string clusterId);

    NpgsqlDataSource? Replica(string clusterId);

    NpgsqlDataSource? System(string clusterId);
}

/// <summary>Which cluster holds a tenant's data. The default knows one cluster; a product with several resolves its own placement.</summary>
public interface ITenantPlacement
{
    ValueTask<string> ClusterOfAsync(string tenantId, CancellationToken cancellationToken);
}

internal sealed class SingleClusterPlacement(IBedrockDataSources sources) : ITenantPlacement
{
    public ValueTask<string> ClusterOfAsync(string tenantId, CancellationToken cancellationToken) =>
        sources.ClusterIds.Count == 1
            ? ValueTask.FromResult(sources.ClusterIds[0])
            : throw new BedrockException("Several clusters are configured: register an ITenantPlacement that says which one holds a tenant.");
}

internal sealed class BedrockDataSources : IBedrockDataSources, IAsyncDisposable
{
    public const string DefaultClusterId = "default";

    private readonly Dictionary<string, BedrockCluster> _clusters;
    private readonly ConcurrentDictionary<string, NpgsqlDataSource> _sources = new(StringComparer.Ordinal);

    public BedrockDataSources(IOptions<BedrockOptions> options)
    {
        var o = options.Value;
        var clusters = o.Clusters.Count > 0
            ? o.Clusters
            : [new BedrockCluster
            {
                Id = DefaultClusterId, ConnectionString = o.ConnectionString, ReplicaConnectionString = o.ReplicaConnectionString,
                SystemConnectionString = o.SystemConnectionString, MaxPoolSize = o.MaxPoolSize,
            }];
        _clusters = clusters.ToDictionary(c => c.Id, StringComparer.Ordinal);
        ClusterIds = [.. clusters.Select(c => c.Id)];
    }

    public IReadOnlyList<string> ClusterIds { get; }

    /// <summary>The first cluster's writer: where contexts registered with AddBedrockDbContext (not sessions) connect.</summary>
    public NpgsqlDataSource Tenant => Primary(ClusterIds[0]);

    public NpgsqlDataSource Primary(string clusterId) => Get(clusterId, "primary", Cluster(clusterId).ConnectionString)!;

    public NpgsqlDataSource? Replica(string clusterId) => Get(clusterId, "replica", Cluster(clusterId).ReplicaConnectionString);

    public NpgsqlDataSource? System(string clusterId) => Get(clusterId, "system", Cluster(clusterId).SystemConnectionString);

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _sources.Values) await source.DisposeAsync().ConfigureAwait(false);
        _sources.Clear();
    }

    private BedrockCluster Cluster(string clusterId) =>
        _clusters.TryGetValue(clusterId, out var cluster) ? cluster : throw new BedrockException($"Cluster '{clusterId}' is not configured.");

    private NpgsqlDataSource? Get(string clusterId, string kind, string? connectionString)
    {
        if (string.IsNullOrEmpty(connectionString)) return null;
        return _sources.GetOrAdd($"{clusterId}/{kind}", name =>
        {
            var builder = new NpgsqlDataSourceBuilder(connectionString) { Name = name };
            if (Cluster(clusterId).MaxPoolSize is { } size) builder.ConnectionStringBuilder.MaxPoolSize = size;
            return builder.Build();
        });
    }
}
