using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Bedrock.Tests;

public class TenancyTests
{
    [Fact]
    public async Task Ambient_context_scopes_nest_flow_across_await_and_restore()
    {
        var ctx = new AmbientTenantContext();
        Assert.Null(ctx.TenantId);
        using (ctx.Use("a"))
        {
            await Task.Yield();
            Assert.Equal("a", ctx.TenantId);
            using (ctx.Use("b")) Assert.Equal("b", ctx.TenantId);
            Assert.Equal("a", ctx.TenantId);
            using (ctx.UseSystem()) { Assert.True(ctx.IsSystem); Assert.Null(ctx.TenantId); }
            Assert.False(ctx.IsSystem);
        }
        Assert.Null(ctx.TenantId);
    }

    [Fact]
    public async Task Ambient_context_is_isolated_between_concurrent_flows()
    {
        var ctx = new AmbientTenantContext();
        async Task<string?> Run(string t) { using (ctx.Use(t)) { await Task.Delay(10); return ctx.TenantId; } }
        Assert.Equal(["t1", "t2", "t3"], await Task.WhenAll(Run("t1"), Run("t2"), Run("t3")));
    }

    [Fact]
    public void RequireTenantId_throws_without_tenant()
    {
        var ctx = new AmbientTenantContext();
        Assert.Throws<TenantContextMissingException>(() => ctx.RequireTenantId());
        using (ctx.Use("x")) Assert.Equal("x", ctx.RequireTenantId());
        Assert.Throws<ArgumentException>(() => ctx.Use(" "));
    }

    [Fact]
    public void Enable_rls_sql_enables_forces_and_creates_using_plus_with_check_policy()
    {
        var sql = BedrockMigrationExtensions.EnableTenantRlsSql("orders");
        Assert.Contains("""ALTER TABLE "public"."orders" ENABLE ROW LEVEL SECURITY;""", sql);
        Assert.Contains("""ALTER TABLE "public"."orders" FORCE ROW LEVEL SECURITY;""", sql);
        Assert.Contains("""USING ("tenant_id" = current_setting('app.tenant_id', true)) WITH CHECK ("tenant_id" = current_setting('app.tenant_id', true))""", sql);
        Assert.Contains("DROP POLICY IF EXISTS tenant_isolation", sql); // idempotent re-run
    }

    [Fact]
    public void Migration_extensions_emit_sql_operations()
    {
        var mb = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        mb.EnableTenantRls("orders", "app", "org_id", "app.org");
        mb.DisableTenantRls("orders", "app");
        var ops = mb.Operations.OfType<SqlOperation>().ToList();
        Assert.Equal(2, ops.Count);
        Assert.Contains("\"app\".\"orders\"", ops[0].Sql);
        Assert.Contains("\"org_id\" = current_setting('app.org', true)", ops[0].Sql);
        Assert.Contains("DISABLE ROW LEVEL SECURITY", ops[1].Sql);
    }

    [Theory]
    [InlineData("orders; DROP TABLE x")]
    [InlineData("a\"b")]
    [InlineData("")]
    [InlineData("1abc")]
    public void Unsafe_identifiers_are_rejected(string table)
        => Assert.Throws<ArgumentException>(() => BedrockMigrationExtensions.EnableTenantRlsSql(table));

    [Fact]
    public void Unsafe_setting_names_are_rejected()
        => Assert.Throws<ArgumentException>(() => BedrockMigrationExtensions.EnableTenantRlsSql("t", setting: "x'); --"));
}
