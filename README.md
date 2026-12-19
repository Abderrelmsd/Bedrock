# Bedrock

Multi-tenant data access for **Postgres and EF Core**, where tenant isolation is enforced by the database itself. Tables are shared by all tenants; every row carries a `tenant_id`, and Postgres row-level security (RLS) makes sure a connection can only see its own tenant's rows.

Bedrock is the base for every package that owns data (Passport, Chronicle, Silo and the rest). It depends on nothing else from this set of packages.

## Install

```bash
dotnet add package Abderrelmsd.Bedrock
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

## Transaction scope

By default the tenant is set when a connection opens and stays on that session. With `TenantScope = Transaction` it is set
with `SET LOCAL` at the start of every transaction instead, together with an optional `SET LOCAL ROLE`, so both end with the
transaction. Nothing can then outlive a unit of work on a pooled connection, and the tenant stays correct behind a
transaction-mode pooler (RDS Proxy, PgBouncer).

- A tenant command outside a transaction is refused (`TenantViolationException`): that is where the tenant is set. Read inside
  `BeginTransactionAsync`; `SaveChanges` always runs in a transaction in this scope, even for a single row.
- Raw connections: `OpenTenantConnectionAsync`, then `BeginTenantTransactionAsync(connection)`.
- With `ApplicationRole`, the login role can hold no grants at all: only the role it switches to can read or write tenant tables,
  and the policies name that role (`EnableTenantRls(..., role: "app_rls")`).

## Units of work

`AddBedrockSessions<TContext>()` registers `IBedrockSessionFactory<TContext>`. `OpenAsync` takes a connection, begins a
transaction for the current tenant and puts `TContext` on it as `session.Db`. Another module's context joins that unit of
work with `JoinAsync(session)`: same connection, same transaction, same tenant, so a document and its journal entry commit
or roll back together. Only work for the same tenant can join.

```csharp
await using var session = await sales.OpenAsync();
session.Db.Invoices.Add(invoice);
await session.Db.SaveChangesAsync();
await using (var books = await ledger.JoinAsync(session)) { books.Lines.Add(line); await books.SaveChangesAsync(); }
await session.CommitAsync();   // disposing without committing rolls back
```

- `session.OnBeforeCommit(...)` runs inside the transaction just before it commits (an outbox write); `OnAfterCommit(...)` runs after.
- `session.Items` holds the product's state for the unit of work, shared by the joined contexts.
- `session.HasWritten` tells whether a command changed a row.
- `IBedrockSessionObserver` sees every session the factories open.
- `BedrockSessionOptions<TContext>` sets the context's Npgsql options and adds the product's interceptors per session.

## Clusters, replicas and read-your-writes

Sessions open on the cluster that holds the tenant: one cluster by default, or `Clusters` with an `ITenantPlacement` the product
registers. `OpenAsync(ReadIntent.LagTolerant)` reads the cluster's replica, unless the caller wrote recently and the replica
has not replayed that write yet (it waits up to `ReplicaCatchUpTimeout`, then reads the writer). After a session that wrote
commits on a writer, its WAL position is kept in `IReadYourWritesStore` (in memory; register a shared store for several
instances) under `IReadYourWritesKey` (the tenant by default; a product can narrow it to the user). `session.IsReplica` says
where it landed; the server refuses writes on a replica. System access is per cluster: `CreateSystem(clusterId)`,
`OpenSystemConnectionAsync(clusterId)`.

## Connection sharing

A request that opens a session, then calls code that opens another for the same tenant, holds two connections at once. Inside
`IBedrockSessionSharing.Begin()` the inner session nests in the outer one instead: same connection and transaction, inside a
savepoint. Committing it releases the savepoint (its work commits with the outer session, and its after-commit hooks run then);
disposing it uncommitted rolls back to the savepoint. Only writer sessions host nested ones. Work in a scope must use its sessions
one at a time, since a connection runs one command at a time: start the scope where the flow is sequential (a request, a job step).

## Guid tenant keys

Entities keyed by a `uuid` tenant column implement `ITenantScoped<Guid>` (`ITenantScoped` is `ITenantScoped<string>`). The ambient
tenant id is the Guid's text form; rows are stamped and filtered by it, and a tenant id that is not a Guid matches nothing. Their
policies cast the setting: `EnableTenantRls("invoices", keyType: TenantKeyType.Uuid)`; `GenerateScript` does this by itself.

## Tenant entities without the interface

An entity that must not reference Bedrock (a domain model with no infrastructure dependencies) is marked in the model instead
of implementing `ITenantScoped`:

```csharp
modelBuilder.Entity<Contact>(e => e.ToTable("contacts").IsTenantScoped<Contact, Guid>());   // needs a Guid TenantId property
```

It gets everything an `ITenantScoped<Guid>` entity gets: the `tenant_id` column and index, the query filter, stamping and the
cross-tenant write checks, and RLS in `GenerateScript`. Both kinds are recorded as the `Bedrock:TenantKey` model annotation, and
`TenantModel.TenantKeyOf(entityType)` reads it. A `TenantId` property of the wrong type fails model creation.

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
| `ReplicaConnectionString` | `null` | A readable standby, for lag-tolerant sessions |
| `MaxPoolSize` | `null` | Connections each pool may hold (Npgsql's default is 100) |
| `Clusters` | empty | Several clusters (writer, replica, system login, pool size each); sessions route by `ITenantPlacement` |
| `ReplicaCatchUpTimeout` / `ReplicaPollInterval` | 200 ms / 10 ms | How long a lag-tolerant session waits for the replica to catch up |
| `ReadYourWritesWindow` | 5 min | How long a caller's last write position is remembered |
| `TenantScope` | `Connection` | `Transaction` sets the tenant with `SET LOCAL` at the start of every transaction instead of on connection open |
| `ApplicationRole` | `null` | Transaction scope: the role switched to inside each transaction (`SET LOCAL ROLE`), when the login is a member of it |
| `TenantKeyType` | `Text` | `Uuid` for `uuid` tenant columns; the policies cast the setting |

## Testing note

The logic is covered with EF InMemory and a fake connection. The tests against a real Postgres use Testcontainers and are skipped when Docker is unavailable, so run them where Docker is present.

## Depends on

Nothing else from this set of packages (uses EF Core and Npgsql).
