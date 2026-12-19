using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Bedrock.Tests;

internal sealed class FakeTransaction(FakeConnection connection) : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
    protected override DbConnection DbConnection => connection;
    public override void Commit() { }
    public override void Rollback() { }
}

public class Invoice : ITenantScoped<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";
}

public class LedgerDb(DbContextOptions<LedgerDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
}

public class TransactionScopeTests
{
    private static readonly Guid TenantA = Guid.CreateVersion7();
    private static readonly Guid TenantB = Guid.CreateVersion7();

    private static IOptions<BedrockOptions> Options(Action<BedrockOptions>? cfg = null)
    {
        var o = new BedrockOptions { ConnectionString = "x", TenantScope = TenantScope.Transaction };
        cfg?.Invoke(o);
        return Microsoft.Extensions.Options.Options.Create(o);
    }

    [Fact]
    public void A_transaction_switches_role_and_sets_the_tenant_locally_with_parameters()
    {
        var conn = new FakeConnection();
        var tx = new FakeTransaction(conn);
        using var cmd = new TenantTransactionInterceptor(new FixedTenantContext("acme"), Options(o => o.ApplicationRole = "app \"rls\""))
            .CreateCommand(conn, tx, null)!;
        cmd.ExecuteNonQuery();

        var (sql, p) = conn.Executed.Single();
        Assert.Equal("SET LOCAL ROLE \"app \"\"rls\"\"\"; SELECT set_config(@name, @value, true)", sql);
        Assert.Same(tx, cmd.Transaction);
        Assert.Equal("app.tenant_id", p["name"]);
        Assert.Equal("acme", p["value"]);
    }

    [Fact]
    public void Without_a_role_only_the_tenant_is_set_and_system_contexts_set_nothing()
    {
        var conn = new FakeConnection();
        var tx = new FakeTransaction(conn);
        using var cmd = new TenantTransactionInterceptor(new FixedTenantContext("acme"), Options()).CreateCommand(conn, tx, null)!;
        Assert.Equal("SELECT set_config(@name, @value, true)", cmd.CommandText);
        Assert.Null(new TenantTransactionInterceptor(FixedTenantContext.System, Options()).CreateCommand(conn, tx, null));
        Assert.Throws<TenantContextMissingException>(() => new TenantTransactionInterceptor(new FixedTenantContext(null), Options()).CreateCommand(conn, tx, null));
    }

    [Fact]
    public void Each_scope_sets_the_tenant_in_one_place_only()
    {
        var conn = new FakeConnection();
        Assert.Null(new TenantConnectionInterceptor(new FixedTenantContext("acme"), Options()).CreateCommand(conn, null));
        Assert.Null(new TenantTransactionInterceptor(new FixedTenantContext("acme"), Options(o => o.TenantScope = TenantScope.Connection))
            .CreateCommand(conn, new FakeTransaction(conn), null));
    }

    [Fact]
    public void In_transaction_scope_a_command_outside_a_transaction_is_refused()
    {
        var conn = new FakeConnection();
        var guard = new TenantCommandGuard(new FixedTenantContext("acme"), Options());
        Assert.Throws<TenantViolationException>(() => guard.Guard(conn.CreateCommand(), null));

        var inside = conn.CreateCommand();
        inside.Transaction = new FakeTransaction(conn);
        guard.Guard(inside, null);
        new TenantCommandGuard(FixedTenantContext.System, Options()).Guard(conn.CreateCommand(), null);
        new TenantCommandGuard(new FixedTenantContext("acme"), Options(o => o.TenantScope = TenantScope.Connection)).Guard(conn.CreateCommand(), null);
    }

    [Fact]
    public async Task Guid_keyed_rows_are_stamped_filtered_and_kept_to_their_tenant()
    {
        var root = new InMemoryDatabaseRoot();
        var name = Guid.NewGuid().ToString();
        LedgerDb Ctx(string? tenant, bool system = false)
        {
            var tc = new FixedTenantContext(tenant, system);
            return new LedgerDb(new DbContextOptionsBuilder<LedgerDb>().UseInMemoryDatabase(name, root).AddInterceptors(new TenantSaveChangesInterceptor(tc)).Options, tc);
        }

        await using (var a = Ctx(TenantA.ToString())) { a.Invoices.Add(new Invoice { Name = "a1" }); await a.SaveChangesAsync(); }
        await using (var b = Ctx(TenantB.ToString())) { b.Invoices.Add(new Invoice { Name = "b1" }); await b.SaveChangesAsync(); }

        await using (var a = Ctx(TenantA.ToString()))
        {
            var mine = await a.Invoices.ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(["a1"], mine.Select(i => i.Name));
            Assert.Equal(TenantA, mine[0].TenantId);
            a.Invoices.Add(new Invoice { Name = "smuggled", TenantId = TenantB });
            await Assert.ThrowsAsync<TenantViolationException>(() => a.SaveChangesAsync());
        }

        await using (var none = Ctx("not-a-guid"))
        {
            Assert.Empty(await none.Invoices.ToListAsync(TestContext.Current.CancellationToken));
            none.Invoices.Add(new Invoice { Name = "x" });
            await Assert.ThrowsAsync<TenantViolationException>(() => none.SaveChangesAsync());
        }

        await using var sys = Ctx(null, system: true);
        Assert.Equal(2, await sys.Invoices.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Uuid_policies_cast_the_setting_and_name_their_role()
    {
        var sql = BedrockMigrationExtensions.EnableTenantRlsSql("invoices", "ledger", setting: "example.tenant_id", keyType: TenantKeyType.Uuid, role: "example_app");
        Assert.Contains("CREATE POLICY tenant_isolation ON \"ledger\".\"invoices\" TO \"example_app\" " +
            "USING (\"tenant_id\" = NULLIF(current_setting('example.tenant_id', true), '')::uuid) " +
            "WITH CHECK (\"tenant_id\" = NULLIF(current_setting('example.tenant_id', true), '')::uuid);", sql);
        Assert.Throws<ArgumentException>(() => BedrockMigrationExtensions.EnableTenantRlsSql("invoices", role: "x; DROP TABLE y"));
    }
}
