using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Bedrock.Tests;

/// <summary>
/// Units of work against a real Postgres: a session opened by one module, joined by another, commits or rolls back as one;
/// hooks run inside the transaction before commit and after it; the session knows whether it wrote.
/// </summary>
public class PostgresSessionTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private sealed class SInvoice : ITenantScoped<Guid>
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid TenantId { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class SLine : ITenantScoped<Guid>
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid TenantId { get; set; }
        public Guid InvoiceId { get; set; }
        public string Text { get; set; } = "";
    }

    private sealed class SalesDb(DbContextOptions<SalesDb> o, ITenantContext t) : BedrockDbContext(o, t)
    {
        public DbSet<SInvoice> Invoices => Set<SInvoice>();
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<SInvoice>().ToTable("invoices").Property(x => x.Id).HasColumnName("id");
            mb.Entity<SInvoice>().Property(x => x.Name).HasColumnName("name");
            base.OnModelCreating(mb);
        }
    }

    private sealed class LedgerDb(DbContextOptions<LedgerDb> o, ITenantContext t) : BedrockDbContext(o, t)
    {
        public DbSet<SLine> Lines => Set<SLine>();
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<SLine>().ToTable("invoice_lines").Property(x => x.Id).HasColumnName("id");
            mb.Entity<SLine>().Property(x => x.InvoiceId).HasColumnName("invoice_id");
            mb.Entity<SLine>().Property(x => x.Text).HasColumnName("text");
            base.OnModelCreating(mb);
        }
    }

    private sealed class CountingObserver : IBedrockSessionObserver
    {
        public int Opened { get; private set; }
        public ValueTask OnOpenedAsync(BedrockSession session, CancellationToken cancellationToken)
        {
            Opened++;
            return ValueTask.CompletedTask;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider Build(CountingObserver? observer = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddBedrock(o =>
        {
            o.ConnectionString = pg.LoginCs;
            o.TenantScope = TenantScope.Transaction;
            o.ApplicationRole = "app_rls";
        });
        s.AddBedrockSessions<SalesDb>();
        s.AddBedrockSessions<LedgerDb>();
        if (observer is not null) s.AddSingleton<IBedrockSessionObserver>(observer);
        return s.BuildServiceProvider();
    }

    [Fact]
    public async Task A_joined_context_commits_and_rolls_back_with_the_session_that_opened_it()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        var observer = new CountingObserver();
        await using var sp = Build(observer);
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var sales = sp.GetRequiredService<IBedrockSessionFactory<SalesDb>>();
        var ledger = sp.GetRequiredService<IBedrockSessionFactory<LedgerDb>>();
        var tenant = Guid.CreateVersion7();

        using (tenants.Use(tenant.ToString()))
        {
            Guid kept;
            await using (var session = await sales.OpenAsync(Ct))
            {
                var invoice = new SInvoice { Name = "kept" };
                session.Db.Invoices.Add(invoice);
                await session.Db.SaveChangesAsync(Ct);
                await using (var books = await ledger.JoinAsync(session, Ct))
                {
                    books.Lines.Add(new SLine { InvoiceId = invoice.Id, Text = "posted with it" });
                    await books.SaveChangesAsync(Ct);
                }

                Assert.True(session.HasWritten);
                await session.CommitAsync(Ct);
                kept = invoice.Id;
            }

            await using (var session = await sales.OpenAsync(Ct))
            {
                session.Db.Invoices.Add(new SInvoice { Name = "rolled back" });
                await session.Db.SaveChangesAsync(Ct);
                await using var books = await ledger.JoinAsync(session, Ct);
                books.Lines.Add(new SLine { InvoiceId = Guid.NewGuid(), Text = "rolled back too" });
                await books.SaveChangesAsync(Ct);
                // disposed without committing
            }

            await using var check = await ledger.OpenAsync(Ct);
            Assert.Equal(["posted with it"], await check.Db.Lines.Select(l => l.Text).ToListAsync(Ct));
            Assert.False(check.HasWritten, "reading writes nothing");
            Assert.Equal(1, await check.Db.Set<SLine>().CountAsync(l => l.InvoiceId == kept, Ct));
        }

        Assert.Equal(3, observer.Opened);
    }

    [Fact]
    public async Task Hooks_run_inside_the_transaction_before_commit_and_after_it()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var sales = sp.GetRequiredService<IBedrockSessionFactory<SalesDb>>();
        var steps = new List<string>();

        using (tenants.Use(Guid.CreateVersion7().ToString()))
        {
            await using (var session = await sales.OpenAsync(Ct))
            {
                session.Db.Invoices.Add(new SInvoice { Name = "with hooks" });
                await session.Db.SaveChangesAsync(Ct);
                session.OnBeforeCommit(async (s, ct) =>
                {
                    // Same transaction: sees the uncommitted row, and writes of its own commit with it.
                    await using var cmd = new NpgsqlCommand("INSERT INTO invoices (id, tenant_id, name) SELECT gen_random_uuid(), tenant_id, 'from the hook' FROM invoices WHERE name = 'with hooks'",
                        s.Connection, s.Transaction);
                    steps.Add($"before:{await cmd.ExecuteNonQueryAsync(ct)}");
                });
                session.OnAfterCommit((s, _) =>
                {
                    steps.Add($"after:{s.IsCommitted}");
                    return Task.CompletedTask;
                });
                await session.CommitAsync(Ct);
                await Assert.ThrowsAsync<BedrockException>(() => session.CommitAsync(Ct));
            }

            await using var check = await sales.OpenAsync(Ct);
            Assert.Equal(["from the hook", "with hooks"], await check.Db.Invoices.OrderBy(i => i.Name).Select(i => i.Name).ToListAsync(Ct));
        }

        Assert.Equal(["before:1", "after:True"], steps);
    }

    [Fact]
    public async Task A_session_whose_transaction_was_finished_directly_still_disposes()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var sales = sp.GetRequiredService<IBedrockSessionFactory<SalesDb>>();

        using (tenants.Use(Guid.CreateVersion7().ToString()))
        {
            var session = await sales.OpenAsync(Ct);
            await session.Db.Database.CommitTransactionAsync(Ct);
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => session.Db.Invoices.CountAsync(Ct)); // no transaction left: refused
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task Only_work_for_the_same_tenant_joins_a_session()
    {
        Assert.SkipUnless(pg.Available, pg.UnavailableReason);
        await using var sp = Build();
        var tenants = sp.GetRequiredService<ITenantContextAccessor>();
        var sales = sp.GetRequiredService<IBedrockSessionFactory<SalesDb>>();
        var ledger = sp.GetRequiredService<IBedrockSessionFactory<LedgerDb>>();

        await Assert.ThrowsAsync<TenantContextMissingException>(() => sales.OpenAsync(Ct));
        using (tenants.Use(Guid.CreateVersion7().ToString()))
        {
            await using var session = await sales.OpenAsync(Ct);
            using (tenants.Use(Guid.CreateVersion7().ToString()))
            {
                await Assert.ThrowsAsync<TenantViolationException>(() => ledger.JoinAsync(session, Ct));
            }
        }
    }
}
