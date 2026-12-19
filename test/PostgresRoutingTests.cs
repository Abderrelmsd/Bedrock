using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Bedrock.Tests;

/// <summary>
/// Routing against a real Postgres: sessions go to the tenant's cluster; lag-tolerant ones to the replica unless the caller's
/// last write is not replayed there yet; inside a sharing scope a nested session takes no second connection.
/// </summary>
public class PostgresRoutingTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private sealed class RInvoice : ITenantScoped<Guid>
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid TenantId { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class RDb(DbContextOptions<RDb> o, ITenantContext t) : BedrockDbContext(o, t)
    {
        public DbSet<RInvoice> Invoices => Set<RInvoice>();
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<RInvoice>().ToTable("invoices").Property(x => x.Id).HasColumnName("id");
            mb.Entity<RInvoice>().Property(x => x.Name).HasColumnName("name");
            base.OnModelCreating(mb);
        }
    }

    private sealed class ByPrefix : ITenantPlacement
    {
        public ValueTask<string> ClusterOfAsync(string tenantId, CancellationToken cancellationToken) => ValueTask.FromResult(tenantId.StartsWith('0') ? "eu-1" : "eu-2");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Named(string connectionString, string name) => new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = name }.ConnectionString;

    private ServiceProvider Build(Action<BedrockOptions> clusters, bool placement = false)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        if (placement) s.AddSingleton<ITenantPlacement, ByPrefix>();
        s.AddBedrock(o =>
        {
            o.TenantScope = TenantScope.Transaction;
            o.ApplicationRole = "app_rls";
            o.ReplicaCatchUpTimeout = TimeSpan.FromMilliseconds(50);
            clusters(o);
        });
        s.AddBedrockSessions<RDb>();
        return s.BuildServiceProvider();
    }

    private static async Task<string?> ApplicationNameAsync(BedrockSession session)
    {
        await using var cmd = new NpgsqlCommand("SELECT current_setting('application_name')", session.Connection, session.Transaction);
        return (string?)await cmd.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task Sessions_go_to_the_cluster_that_holds_the_tenant()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build(o => o.Clusters =
        [
            new BedrockCluster { Id = "eu-1", ConnectionString = Named(pg.LoginCs, "eu-1") },
            new BedrockCluster { Id = "eu-2", ConnectionString = Named(pg.LoginCs, "eu-2") },
        ], placement: true);
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var factory = sp.GetRequiredService<IBedrockSessionFactory<RDb>>();

        foreach (var (tenant, cluster) in new[] { ("00000000-0000-7000-8000-000000000001", "eu-1"), ("10000000-0000-7000-8000-000000000001", "eu-2") })
        {
            using (tenants.Use(tenant))
            {
                await using var session = await factory.OpenAsync(Ct);
                Assert.Equal(cluster, session.ClusterId);
                Assert.Equal(cluster, await ApplicationNameAsync(session));
            }
        }
    }

    [Fact]
    public async Task Lag_tolerant_reads_use_the_replica_until_it_lags_behind_the_callers_write()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        // The "replica" is the same server, which is not a standby: it never reports a replayed position, like a lagging replica.
        await using var sp = Build(o => { o.ConnectionString = Named(pg.LoginCs, "writer"); o.ReplicaConnectionString = Named(pg.LoginCs, "reader"); });
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var factory = sp.GetRequiredService<IBedrockSessionFactory<RDb>>();

        using (tenants.Use(Guid.CreateVersion7().ToString()))
        {
            await using (var read = await factory.OpenAsync(ReadIntent.LagTolerant, Ct))
            {
                Assert.True(read.IsReplica, "nothing written yet: the replica is fine");
                Assert.Equal("reader", await ApplicationNameAsync(read));
            }

            await using (var write = await factory.OpenAsync(Ct))
            {
                Assert.False(write.IsReplica);
                write.Db.Invoices.Add(new RInvoice { Name = "written" });
                await write.Db.SaveChangesAsync(Ct);
                await write.CommitAsync(Ct);
            }

            await using (var read = await factory.OpenAsync(ReadIntent.LagTolerant, Ct))
            {
                Assert.False(read.IsReplica, "the replica has not replayed the caller's write: read the writer");
                Assert.Equal(["written"], await read.Db.Invoices.Select(i => i.Name).ToListAsync(Ct));
            }
        }

        using (tenants.Use(Guid.CreateVersion7().ToString()))
        {
            await using var other = await factory.OpenAsync(ReadIntent.LagTolerant, Ct);
            Assert.True(other.IsReplica, "another tenant's writes do not hold it back");
        }
    }

    [Fact]
    public async Task Inside_a_sharing_scope_a_nested_session_uses_the_outer_connection_in_a_savepoint()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build(o => o.ConnectionString = pg.LoginCs); // a pool of one: a second connection would wait and time out
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var sharing = sp.GetRequiredService<IBedrockSessionSharing>();
        var factory = sp.GetRequiredService<IBedrockSessionFactory<RDb>>();
        var after = new List<string>();

        using (tenants.Use(Guid.CreateVersion7().ToString()))
        {
            using (sharing.Begin())
            {
                await using var outer = await factory.OpenAsync(Ct);
                outer.Db.Invoices.Add(new RInvoice { Name = "outer" });
                await outer.Db.SaveChangesAsync(Ct);

                await using (var kept = await factory.OpenAsync(ReadIntent.LagTolerant, Ct))
                {
                    Assert.Same(outer.Connection, kept.Connection);
                    Assert.Same(outer, kept.Parent);
                    Assert.Equal(["outer"], await kept.Db.Invoices.Select(i => i.Name).ToListAsync(Ct));
                    kept.Db.Invoices.Add(new RInvoice { Name = "nested, kept" });
                    await kept.Db.SaveChangesAsync(Ct);
                    kept.OnAfterCommit((_, _) => { after.Add("nested"); return Task.CompletedTask; });
                    await kept.CommitAsync(Ct);
                }

                Assert.Empty(after);
                await using (var dropped = await factory.OpenAsync(Ct))
                {
                    dropped.Db.Invoices.Add(new RInvoice { Name = "nested, dropped" });
                    await dropped.Db.SaveChangesAsync(Ct);
                    // disposed without committing: back to its savepoint
                }

                Assert.True(outer.HasWritten);
                await outer.CommitAsync(Ct);
                Assert.Equal(["nested"], after);
            }

            await using var check = await factory.OpenAsync(Ct);
            Assert.Equal(["nested, kept", "outer"], await check.Db.Invoices.OrderBy(i => i.Name).Select(i => i.Name).ToListAsync(Ct));
        }
    }
}
