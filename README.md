# Bedrock

Multi-tenant data access for **Postgres and EF Core**, where tenant isolation is enforced by the database itself. Tables are shared by all tenants; every row carries a `tenant_id`, and Postgres row-level security (RLS) makes sure a connection can only see its own tenant's rows.

Bedrock is the base for every package that owns data (Passport, Chronicle, Silo and the rest). It depends on nothing else from this set of packages.

## Install

```bash
dotnet add package abderrelmsd.Bedrock
```

## Quick start

```csharp
services.AddBedrock(o =>
{
    o.ConnectionString       = "...Username=app_user...";      // NOBYPASSRLS, and not the table owner
    o.SystemConnectionString = "...Username=app_system...";    // BYPASSRLS: the distinct cross-tenant role
});
services.AddBedrockDbContext<ShopDb>();

public class ShopDb(DbContextOptions<ShopDb> o, ITenantContext t) : BedrockDbContext(o, t)
{
    public DbSet<Order> Orders => Set<Order>();
    protected override void OnModelCreating(ModelBuilder mb) { /* your mapping */ base.OnModelCreating(mb); }   // call base LAST
}
public class Order : ITenantScoped { public Guid Id { get; set; } public string TenantId { get; set; } = ""; }

using (tenants.Use("acme")) { /* every connection sets app.tenant_id; RLS scopes all SQL */ }
using (tenants.UseSystem()) { await using var c = await connections.OpenSystemConnectionAsync(); /* cross-tenant */ }
```

## How the tenant is set

The current tenant lives in an ambient context (`AsyncLocal`) behind `ITenantContextAccessor`. `Use("acme")` sets it for a scope; `FixedTenantContext` serves single-tenant contexts. When EF opens a connection, an interceptor runs a parameterized `set_config('app.tenant_id', ...)` using the tenant of the context that opened it. Opening a connection with no tenant throws by default (`ThrowWhenNoTenant`); if you turn that off, RLS still returns no rows.

Beware that the ambient tenant flows with async calls, so set it in the calling code, not inside an async helper that returns to the caller.

## The RLS convention

Every tenant table, join tables included, has:
- a `tenant_id` column,
- `ENABLE` and `FORCE ROW LEVEL SECURITY`, so even the table owner is not exempt,
- one policy: `tenant_id = current_setting('app.tenant_id', true)` for both `USING` and `WITH CHECK`.

If the setting is not set, the comparison is NULL and no rows match, so the policy fails closed. Add it in a migration with `migrationBuilder.EnableTenantRls("orders")`, or get the DDL and RLS for a whole context with `db.GenerateScript()`. `RlsAuditor` finds tables that are not protected.

The application role must not own the tables and must not have `BYPASSRLS`. Creating database roles is left to your infrastructure.

## Defence in depth

Beyond RLS, EF adds a global query filter (`IsSystem || TenantId == current`), stamps `TenantId` on new rows, and rejects saves that add rows for another tenant or reassign a row to a different tenant.

## Cross-tenant access (superadmin)

Cross-tenant work uses a **separate database role and connection string**, never a flag on the normal connection. Code must call `UseSystem()` *and* `SystemConnectionString` must be configured. System-scoped contexts come from `IBedrockDbContextFactory<T>.CreateSystem()`.

## No soft delete

Properties such as `IsDeleted` or `DeletedAt` make model creation fail. Rows are hard-deleted; history belongs in Chronicle.

## Configuration

Section `Bedrock`.

| Option | Default | Meaning |
|---|---|---|
| `ConnectionString` | (required) | Normal application role (no `BYPASSRLS`, not the owner) |
| `SystemConnectionString` | `null` | The system role used for cross-tenant access. `null` disables system access |
| `TenantSetting` | `app.tenant_id` | Postgres setting carrying the tenant; must match the policies |
| `ThrowWhenNoTenant` | `true` | Fail fast when a tenant connection opens without a tenant |

## Testing note

The logic is covered with EF InMemory and a fake connection. The tests against a real Postgres use Testcontainers and are skipped when Docker is unavailable, so run them where Docker is present.

## Depends on

Nothing else from this set of packages (uses EF Core and Npgsql).
