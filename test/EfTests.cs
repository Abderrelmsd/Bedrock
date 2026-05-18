using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bedrock.Tests;

public class Order : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>A join entity: carries TenantId even though it is derivable from the FKs.</summary>
public class OrderTag : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TenantId { get; set; } = "";
    public Guid OrderId { get; set; }
    public string Tag { get; set; } = "";
}

public class Global { public int Id { get; set; } public string Name { get; set; } = ""; } // not tenant-owned

public class ShopDb(DbContextOptions<ShopDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderTag> OrderTags => Set<OrderTag>();
    public DbSet<Global> Globals => Set<Global>();
}

public class SoftDeleteDb(DbContextOptions<SoftDeleteDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<Doc> Docs => Set<Doc>();
    public class Doc : ITenantScoped { public int Id { get; set; } public string TenantId { get; set; } = ""; public DateTime? DeletedAt { get; set; } }
}

public class EfTests
{
    private readonly InMemoryDatabaseRoot _root = new();
    private readonly string _db = Guid.NewGuid().ToString();
    private readonly SaveInterceptorHolder _ = new();

    private sealed class SaveInterceptorHolder { }

    private ShopDb Ctx(string? tenant, bool system = false)
    {
        var tc = new FixedTenantContext(tenant, system);
        var options = new DbContextOptionsBuilder<ShopDb>().UseInMemoryDatabase(_db, _root)
            .AddInterceptors(new TenantSaveChangesInterceptor(tc)).Options;
        return new ShopDb(options, tc);
    }

    [Fact]
    public async Task Tenant_id_is_stamped_and_queries_are_filtered_to_the_tenant()
    {
        await using (var a = Ctx("a")) { a.Orders.Add(new Order { Name = "a1" }); a.Orders.Add(new Order { Name = "a2" }); await a.SaveChangesAsync(); }
        await using (var b = Ctx("b")) { b.Orders.Add(new Order { Name = "b1" }); await b.SaveChangesAsync(); }

        await using var qa = Ctx("a");
        Assert.Equal(["a1", "a2"], (await qa.Orders.OrderBy(o => o.Name).ToListAsync()).Select(o => o.Name));
        Assert.All(await qa.Orders.ToListAsync(), o => Assert.Equal("a", o.TenantId));
        await using var qb = Ctx("b");
        Assert.Equal(["b1"], (await qb.Orders.ToListAsync()).Select(o => o.Name));
        await using var none = Ctx(null);
        Assert.Empty(await none.Orders.ToListAsync());
    }

    [Fact]
    public async Task System_context_sees_all_tenants()
    {
        await using (var a = Ctx("a")) { a.Orders.Add(new Order { Name = "a1" }); await a.SaveChangesAsync(); }
        await using (var b = Ctx("b")) { b.Orders.Add(new Order { Name = "b1" }); await b.SaveChangesAsync(); }
        await using var sys = Ctx(null, system: true);
        Assert.Equal(2, await sys.Orders.CountAsync());
    }

    [Fact]
    public async Task Adding_for_another_tenant_or_without_any_tenant_is_refused()
    {
        await using var a = Ctx("a");
        a.Orders.Add(new Order { Name = "x", TenantId = "b" });
        await Assert.ThrowsAsync<TenantViolationException>(() => a.SaveChangesAsync());

        await using var none = Ctx(null);
        none.Orders.Add(new Order { Name = "x" });
        await Assert.ThrowsAsync<TenantContextMissingException>(() => none.SaveChangesAsync());
    }

    [Fact]
    public async Task System_context_may_write_for_an_explicit_tenant_but_must_name_it()
    {
        await using var sys = Ctx(null, system: true);
        sys.Orders.Add(new Order { Name = "seed", TenantId = "b" });
        await sys.SaveChangesAsync();
        sys.Orders.Add(new Order { Name = "orphan" });
        await Assert.ThrowsAsync<TenantContextMissingException>(() => sys.SaveChangesAsync());
    }

    [Fact]
    public async Task Reassigning_an_existing_rows_tenant_is_refused()
    {
        await using (var a = Ctx("a")) { a.Orders.Add(new Order { Name = "a1" }); await a.SaveChangesAsync(); }
        await using var ctx = Ctx("a");
        var o = await ctx.Orders.SingleAsync();
        o.TenantId = "b";
        await Assert.ThrowsAsync<TenantViolationException>(() => ctx.SaveChangesAsync());
    }

    [Fact]
    public async Task Deletes_are_hard_and_tenant_scoped()
    {
        await using (var a = Ctx("a")) { a.Orders.Add(new Order { Name = "a1" }); await a.SaveChangesAsync(); }
        await using (var b = Ctx("b")) { b.Orders.Add(new Order { Name = "b1" }); await b.SaveChangesAsync(); }

        await using (var a = Ctx("a")) { a.Orders.RemoveRange(await a.Orders.ToListAsync()); await a.SaveChangesAsync(); }
        await using var sys = Ctx(null, true);
        Assert.Equal(["b1"], (await sys.Orders.ToListAsync()).Select(o => o.Name)); // a1 physically gone, b1 untouched
    }

    [Fact]
    public async Task Join_entities_are_tenant_scoped_and_non_tenant_entities_are_untouched()
    {
        await using (var a = Ctx("a")) { a.OrderTags.Add(new OrderTag { Tag = "t" }); a.Globals.Add(new Global { Id = 1, Name = "g" }); await a.SaveChangesAsync(); }
        await using var b = Ctx("b");
        Assert.Empty(await b.OrderTags.ToListAsync());
        Assert.Single(await b.Globals.ToListAsync());
    }

    [Fact]
    public void Model_maps_tenant_id_column_required_and_indexed()
    {
        using var ctx = Ctx("a");
        foreach (var t in new[] { typeof(Order), typeof(OrderTag) })
        {
            var et = ctx.GetService<IDesignTimeModel>().Model.FindEntityType(t)!;
            var p = et.FindProperty(nameof(ITenantScoped.TenantId))!;
            Assert.Equal("tenant_id", p.GetColumnName());
            Assert.False(p.IsNullable);
            Assert.Contains(et.GetIndexes(), i => i.Properties.Any(x => x.Name == "TenantId"));
            Assert.NotEmpty(et.GetDeclaredQueryFilters());
        }
    }

    [Fact]
    public void Schema_script_enables_rls_for_every_tenant_table_and_only_those()
    {
        var options = new DbContextOptionsBuilder<ShopDb>().UseNpgsql("Host=localhost;Database=x").Options; // never connects
        using var ctx = new ShopDb(options, new FixedTenantContext("a"));
        var script = ctx.GenerateScript();

        Assert.Contains("CREATE TABLE", script);
        Assert.Contains("\"tenant_id\"", script);
        Assert.Contains("ALTER TABLE \"public\".\"Orders\" FORCE ROW LEVEL SECURITY", script);
        Assert.Contains("ALTER TABLE \"public\".\"OrderTags\" FORCE ROW LEVEL SECURITY", script);
        Assert.DoesNotContain("\"Globals\" FORCE", script);
    }

    [Fact]
    public void Soft_delete_style_properties_fail_model_creation()
    {
        var options = new DbContextOptionsBuilder<SoftDeleteDb>().UseInMemoryDatabase("sd").Options;
        using var ctx = new SoftDeleteDb(options, new FixedTenantContext("a"));
        var ex = Assert.Throws<BedrockException>(() => ctx.Docs.ToList());
        Assert.Contains("hard-delete only", ex.Message);
    }
}
