using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bedrock.Tests;

public class RoutingTests
{
    private sealed class MovableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task One_cluster_holds_every_tenant_and_several_need_a_placement()
    {
        var one = new BedrockDataSources(Options.Create(new BedrockOptions { ConnectionString = "Host=a" }));
        Assert.Equal(["default"], one.ClusterIds);
        Assert.Equal("default", await new SingleClusterPlacement(one).ClusterOfAsync("t", TestContext.Current.CancellationToken));

        var two = new BedrockDataSources(Options.Create(new BedrockOptions
        {
            Clusters = [new BedrockCluster { Id = "eu-1", ConnectionString = "Host=a" }, new BedrockCluster { Id = "eu-2", ConnectionString = "Host=b" }],
        }));
        Assert.Equal(["eu-1", "eu-2"], two.ClusterIds);
        await Assert.ThrowsAsync<BedrockException>(async () => await new SingleClusterPlacement(two).ClusterOfAsync("t", TestContext.Current.CancellationToken));
        Assert.Throws<BedrockException>(() => two.Primary("eu-3"));
        Assert.Null(two.Replica("eu-1"));
    }

    [Fact]
    public async Task Pool_sizes_come_from_the_cluster()
    {
        await using var sources = new BedrockDataSources(Options.Create(new BedrockOptions
        {
            Clusters = [new BedrockCluster { Id = "eu-1", ConnectionString = "Host=a", ReplicaConnectionString = "Host=r", MaxPoolSize = 40 }],
        }));
        Assert.Contains("Maximum Pool Size=40", sources.Primary("eu-1").ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Maximum Pool Size=40", sources.Replica("eu-1")!.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Options_need_a_connection_string_or_unique_clusters()
    {
        static void Validate(Action<BedrockOptions> configure)
        {
            var services = new ServiceCollection().AddBedrock(configure).BuildServiceProvider();
            _ = services.GetRequiredService<IOptions<BedrockOptions>>().Value;
        }

        Assert.Throws<OptionsValidationException>(() => Validate(_ => { }));
        Assert.Throws<OptionsValidationException>(() => Validate(o => o.Clusters =
            [new BedrockCluster { Id = "a", ConnectionString = "Host=a" }, new BedrockCluster { Id = "a", ConnectionString = "Host=b" }]));
        Validate(o => o.Clusters = [new BedrockCluster { Id = "a", ConnectionString = "Host=a" }]);
    }

    [Fact]
    public async Task A_write_position_is_remembered_for_the_window_only()
    {
        var time = new MovableTime(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
        var store = new MemoryReadYourWritesStore(Options.Create(new BedrockOptions { ConnectionString = "x", ReadYourWritesWindow = TimeSpan.FromMinutes(5) }), time);
        var ct = TestContext.Current.CancellationToken;

        await store.RecordAsync("tenant:a", "eu-1", "0/16B3748", ct);
        Assert.Equal("0/16B3748", await store.GetAsync("tenant:a", "eu-1", ct));
        Assert.Null(await store.GetAsync("tenant:a", "eu-2", ct));
        time.Now += TimeSpan.FromMinutes(6);
        Assert.Null(await store.GetAsync("tenant:a", "eu-1", ct));
    }
}
