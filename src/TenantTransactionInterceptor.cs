using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace Bedrock;

/// <summary>
/// Transaction scope (<see cref="TenantScope.Transaction"/>): at the start of every transaction, switches to the
/// <see cref="BedrockOptions.ApplicationRole"/> and sets the tenant, both with <c>SET LOCAL</c>, so they end with the
/// transaction. A transaction joined with <c>UseTransaction</c> already carries them.
/// </summary>
public sealed class TenantTransactionInterceptor(ITenantContext ambient, IOptions<BedrockOptions> options) : DbTransactionInterceptor
{
    private readonly BedrockOptions _o = options.Value;

    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        using var cmd = CreateCommand(connection, result, eventData.Context);
        cmd?.ExecuteNonQuery();
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = CreateCommand(connection, result, eventData.Context);
        if (cmd is not null) await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    internal DbCommand? CreateCommand(DbConnection connection, DbTransaction transaction, DbContext? context)
    {
        if (_o.TenantScope != TenantScope.Transaction) return null;
        var tenant = (context as BedrockDbContext)?.TenantContext ?? ambient;
        return TenantSql.TransactionCommand(connection, transaction, tenant, _o);
    }
}

/// <summary>
/// Transaction scope: refuses a command outside a transaction on a tenant context, because that is where the tenant is set
/// (fails closed). System contexts run on the system role and are not checked.
/// </summary>
public sealed class TenantCommandGuard(ITenantContext ambient, IOptions<BedrockOptions> options) : DbCommandInterceptor
{
    private readonly BedrockOptions _o = options.Value;

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Guard(command, eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Guard(command, eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Guard(command, eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Guard(command, eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Guard(command, eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Guard(command, eventData.Context);
        return ValueTask.FromResult(result);
    }

    internal void Guard(DbCommand command, DbContext? context)
    {
        if (_o.TenantScope != TenantScope.Transaction || command.Transaction is not null) return;
        if (((context as BedrockDbContext)?.TenantContext ?? ambient).IsSystem) return;
        throw new TenantViolationException("In transaction scope every tenant command runs inside a transaction, where the tenant is set. Begin one first.");
    }
}
