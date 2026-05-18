using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Bedrock.Tests;

/// <summary>Starts a real Postgres via Testcontainers. When Docker is unavailable, tests skip instead of failing.</summary>
public sealed class PgFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    public bool Available { get; private set; }
    public string? UnavailableReason { get; private set; }
    public string AppCs { get; private set; } = "";
    public string SystemCs { get; private set; } = "";
    public string AdminCs { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await _container.StartAsync();
            AdminCs = _container.GetConnectionString();
            await using var admin = new NpgsqlConnection(AdminCs);
            await admin.OpenAsync();
            foreach (var sql in new[]
            {
                "CREATE ROLE app_user LOGIN PASSWORD 'app' NOBYPASSRLS",
                "CREATE ROLE app_system LOGIN PASSWORD 'sys' BYPASSRLS",
                "CREATE TABLE orders (id uuid PRIMARY KEY, tenant_id text NOT NULL, name text NOT NULL)",
                "CREATE TABLE unprotected (id int, tenant_id text)",
                BedrockMigrationExtensions.EnableTenantRlsSql("orders"),
                "GRANT SELECT, INSERT, UPDATE, DELETE ON orders, unprotected TO app_user, app_system",
            })
            {
                await using var cmd = new NpgsqlCommand(sql, admin);
                await cmd.ExecuteNonQueryAsync();
            }
            var b = new NpgsqlConnectionStringBuilder(AdminCs);
            AppCs = new NpgsqlConnectionStringBuilder(AdminCs) { Username = "app_user", Password = "app" }.ConnectionString;
            SystemCs = new NpgsqlConnectionStringBuilder(AdminCs) { Username = "app_system", Password = "sys" }.ConnectionString;
            Available = true;
        }
        catch (Exception ex)
        {
            UnavailableReason = "Docker/Postgres unavailable: " + ex.GetType().Name;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}

public class PostgresRlsTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private ServiceProvider Build(Action<BedrockOptions>? cfg = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddBedrock(o => { o.ConnectionString = pg.AppCs; o.SystemConnectionString = pg.SystemCs; cfg?.Invoke(o); });
        return s.BuildServiceProvider();
    }

    private static async Task Insert(NpgsqlConnection c, string tenant, string name)
    {
        await using var cmd = new NpgsqlCommand("INSERT INTO orders (id, tenant_id, name) VALUES (@id, @t, @n)", c);
        cmd.Parameters.AddWithValue("id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("t", tenant);
        cmd.Parameters.AddWithValue("n", name);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> Names(NpgsqlConnection c)
    {
        await using var cmd = new NpgsqlCommand("SELECT name FROM orders ORDER BY name", c);
        var r = new List<string>();
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) r.Add(rd.GetString(0));
        return r;
    }

    [Fact]
    public async Task Rls_isolates_tenants_on_read_and_blocks_cross_tenant_writes()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (ta, tb) = ("a" + suffix, "b" + suffix);

        using (tenants.Use(ta)) { await using var c = await sp.CreateScope().ServiceProvider.GetRequiredService<IBedrockConnectionFactory>().OpenTenantConnectionAsync(); await Insert(c, ta, "a-order"); }
        using (tenants.Use(tb)) { await using var c = await sp.CreateScope().ServiceProvider.GetRequiredService<IBedrockConnectionFactory>().OpenTenantConnectionAsync(); await Insert(c, tb, "b-order"); }

        using (tenants.Use(ta))
        {
            await using var c = await sp.CreateScope().ServiceProvider.GetRequiredService<IBedrockConnectionFactory>().OpenTenantConnectionAsync();
            Assert.Equal(["a-order"], (await Names(c)).Where(n => n.EndsWith("-order")));
            var ex = await Assert.ThrowsAsync<PostgresException>(() => Insert(c, tb, "smuggled")); // WITH CHECK
            Assert.Equal("42501", ex.SqlState);
        }
    }

    [Fact]
    public async Task No_tenant_fails_fast_or_sees_nothing()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var strict = Build();
        await Assert.ThrowsAsync<TenantContextMissingException>(() => strict.CreateScope().ServiceProvider.GetRequiredService<IBedrockConnectionFactory>().OpenTenantConnectionAsync());

        await using var lenient = Build(o => o.ThrowWhenNoTenant = false);
        await using var c = await lenient.CreateScope().ServiceProvider.GetRequiredService<IBedrockConnectionFactory>().OpenTenantConnectionAsync();
        Assert.Empty(await Names(c));
    }

    [Fact]
    public async Task System_connection_sees_every_tenant_but_only_inside_UseSystem()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var factory = sp.CreateScope().ServiceProvider.GetRequiredService<IBedrockConnectionFactory>();

        await Assert.ThrowsAsync<TenantViolationException>(() => factory.OpenSystemConnectionAsync());
        using (tenants.UseSystem())
        {
            await using var c = await factory.OpenSystemConnectionAsync();
            var names = await Names(c);
            Assert.Contains("a-order", names);
            Assert.Contains("b-order", names);
        }
    }

    [Fact]
    public async Task Auditor_flags_tables_with_a_tenant_column_but_no_forced_rls()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var c = new NpgsqlConnection(pg.AdminCs);
        await c.OpenAsync();
        var bad = await RlsAuditor.FindUnprotectedTablesAsync(c);
        Assert.Contains("public.unprotected", bad);
        Assert.DoesNotContain("public.orders", bad);
    }

    private sealed class PgOrder : ITenantScoped
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string TenantId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class PgDb(DbContextOptions<PgDb> o, ITenantContext t) : BedrockDbContext(o, t)
    {
        public DbSet<PgOrder> Orders => Set<PgOrder>();
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<PgOrder>().ToTable("orders").Property(x => x.Id).HasColumnName("id");
            mb.Entity<PgOrder>().Property(x => x.Name).HasColumnName("name");
            base.OnModelCreating(mb);
        }
    }

    [Fact]
    public async Task Ef_context_end_to_end_with_interceptors()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddBedrock(o => { o.ConnectionString = pg.AppCs; o.SystemConnectionString = pg.SystemCs; });
        s.AddBedrockDbContext<PgDb>();
        await using var sp = s.BuildServiceProvider();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var t = "ef" + Guid.NewGuid().ToString("N")[..6];

        using (tenants.Use(t))
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PgDb>();
            db.Orders.Add(new PgOrder { Name = "via-ef" });
            await db.SaveChangesAsync();
            Assert.Equal(["via-ef"], await db.Orders.Select(o => o.Name).ToListAsync());
        }
        using (tenants.Use("someone-else"))
        {
            using var scope = sp.CreateScope();
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<PgDb>().Orders.Where(o => o.Name == "via-ef").ToListAsync());
        }
        using (tenants.UseSystem())
        {
            await using var sys = sp.GetRequiredService<IBedrockDbContextFactory<PgDb>>().CreateSystem();
            Assert.Contains("via-ef", await sys.Orders.Select(o => o.Name).ToListAsync());
        }
    }
}
