using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Bedrock.Tests;

/// <summary>
/// Transaction scope against a real Postgres: a login with no grants of its own switches to the RLS-bound role inside each
/// transaction, tenants are uuid, and nothing of the tenant outlives the transaction on the pooled connection.
/// </summary>
public class PostgresTransactionScopeTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private sealed class PgInvoice : ITenantScoped<Guid>
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid TenantId { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class InvoiceDb(DbContextOptions<InvoiceDb> o, ITenantContext t) : BedrockDbContext(o, t)
    {
        public DbSet<PgInvoice> Invoices => Set<PgInvoice>();
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<PgInvoice>().ToTable("invoices").Property(x => x.Id).HasColumnName("id");
            mb.Entity<PgInvoice>().Property(x => x.Name).HasColumnName("name");
            base.OnModelCreating(mb);
        }
    }

    private ServiceProvider Build()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddBedrock(o =>
        {
            o.ConnectionString = pg.LoginCs;
            o.SystemConnectionString = pg.SystemCs;
            o.TenantScope = TenantScope.Transaction;
            o.ApplicationRole = "app_rls";
            o.TenantKeyType = TenantKeyType.Uuid;
        });
        s.AddBedrockDbContext<InvoiceDb>();
        return s.BuildServiceProvider();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Tenants_are_isolated_per_transaction_and_queries_outside_one_are_refused()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        using (tenants.Use(a.ToString()))
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InvoiceDb>();
            db.Invoices.Add(new PgInvoice { Name = "a-invoice" }); // SaveChanges runs in its own transaction, which sets the tenant
            await db.SaveChangesAsync(Ct);
        }

        using (tenants.Use(b.ToString()))
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InvoiceDb>();
            await Assert.ThrowsAsync<TenantViolationException>(() => db.Invoices.ToListAsync(Ct));
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            Assert.Empty(await db.Invoices.IgnoreQueryFilters().Where(i => i.Name == "a-invoice").ToListAsync(Ct)); // RLS, not only the EF filter
        }

        using (tenants.Use(a.ToString()))
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InvoiceDb>();
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            var mine = await db.Invoices.ToListAsync(Ct);
            Assert.Equal(["a-invoice"], mine.Select(i => i.Name));
            Assert.Equal(a, mine[0].TenantId);
        }
    }

    [Fact]
    public async Task Nothing_of_the_tenant_outlives_its_transaction_on_the_pooled_connection()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var factory = sp.CreateScope().ServiceProvider.GetRequiredService<IBedrockConnectionFactory>();

        using (tenants.Use(Guid.CreateVersion7().ToString()))
        {
            await using var c = await factory.OpenTenantConnectionAsync(Ct);
            await using var tx = await factory.BeginTenantTransactionAsync(c, cancellationToken: Ct);
            Assert.Equal("app_rls", await Scalar(c, tx, "SELECT current_user"));
            await tx.CommitAsync(Ct);

            // Same physical connection (pool of one), after the transaction: back to the login role, no tenant.
            Assert.Equal("app_login", await Scalar(c, null, "SELECT current_user"));
            Assert.True(string.IsNullOrEmpty(await Scalar(c, null, "SELECT current_setting('app.tenant_id', true)")));
            var denied = await Assert.ThrowsAsync<PostgresException>(() => Scalar(c, null, "SELECT count(*)::text FROM invoices"));
            Assert.Equal("42501", denied.SqlState); // the login itself holds no grants
        }
    }

    private static async Task<string?> Scalar(NpgsqlConnection c, NpgsqlTransaction? tx, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        return (await cmd.ExecuteScalarAsync(Ct))?.ToString();
    }
}
