using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Bedrock.Tests;

internal sealed class FakeParam : DbParameter
{
    public override DbType DbType { get; set; }
    public override ParameterDirection Direction { get; set; }
    public override bool IsNullable { get; set; }
    public override string ParameterName { get; set; } = "";
    public override string SourceColumn { get; set; } = "";
    public override object? Value { get; set; }
    public override bool SourceColumnNullMapping { get; set; }
    public override int Size { get; set; }
    public override void ResetDbType() { }
}

internal sealed class FakeParams : DbParameterCollection
{
    public List<DbParameter> Items { get; } = [];
    public override int Count => Items.Count;
    public override object SyncRoot => Items;
    public override int Add(object value) { Items.Add((DbParameter)value); return Items.Count - 1; }
    public override void AddRange(Array values) { foreach (var v in values) Add(v); }
    public override void Clear() => Items.Clear();
    public override bool Contains(object value) => Items.Contains((DbParameter)value);
    public override bool Contains(string value) => Items.Any(p => p.ParameterName == value);
    public override void CopyTo(Array array, int index) => Items.ToArray().CopyTo(array, index);
    public override System.Collections.IEnumerator GetEnumerator() => Items.GetEnumerator();
    public override int IndexOf(object value) => Items.IndexOf((DbParameter)value);
    public override int IndexOf(string parameterName) => Items.FindIndex(p => p.ParameterName == parameterName);
    public override void Insert(int index, object value) => Items.Insert(index, (DbParameter)value);
    public override void Remove(object value) => Items.Remove((DbParameter)value);
    public override void RemoveAt(int index) => Items.RemoveAt(index);
    public override void RemoveAt(string parameterName) => Items.RemoveAt(IndexOf(parameterName));
    protected override DbParameter GetParameter(int index) => Items[index];
    protected override DbParameter GetParameter(string parameterName) => Items[IndexOf(parameterName)];
    protected override void SetParameter(int index, DbParameter value) => Items[index] = value;
    protected override void SetParameter(string parameterName, DbParameter value) => Items[IndexOf(parameterName)] = value;
}

internal sealed class FakeCommand(FakeConnection conn) : DbCommand
{
    private readonly FakeParams _params = new();
    public override string CommandText { get; set; } = "";
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection? DbConnection { get => conn; set { } }
    protected override DbParameterCollection DbParameterCollection => _params;
    protected override DbTransaction? DbTransaction { get; set; }
    public override void Cancel() { }
    public override int ExecuteNonQuery() { conn.Executed.Add((CommandText, _params.Items.ToDictionary(p => p.ParameterName, p => p.Value))); return 0; }
    public override object? ExecuteScalar() => null;
    public override void Prepare() { }
    protected override DbParameter CreateDbParameter() => new FakeParam();
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
}

internal sealed class FakeConnection : DbConnection
{
    public List<(string Sql, Dictionary<string, object?> Params)> Executed { get; } = [];
    [System.Diagnostics.CodeAnalysis.AllowNull] public override string ConnectionString { get; set; } = "";
    public override string Database => "fake";
    public override string DataSource => "fake";
    public override string ServerVersion => "1";
    public override ConnectionState State => ConnectionState.Open;
    public override void ChangeDatabase(string databaseName) { }
    public override void Close() { }
    public override void Open() { }
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
    protected override DbCommand CreateDbCommand() => new FakeCommand(this);
}

public class ConnectionInterceptorTests
{
    private static TenantConnectionInterceptor Make(ITenantContext ctx, Action<BedrockOptions>? cfg = null)
    {
        var o = new BedrockOptions { ConnectionString = "x" };
        cfg?.Invoke(o);
        return new TenantConnectionInterceptor(ctx, Options.Create(o));
    }

    [Fact]
    public void Sets_the_tenant_setting_with_parameters_not_string_concatenation()
    {
        var conn = new FakeConnection();
        using var cmd = Make(new FixedTenantContext("acme'; DROP TABLE x;--")).CreateCommand(conn, null)!;
        cmd.ExecuteNonQuery();

        var (sql, p) = conn.Executed.Single();
        Assert.Equal("SELECT set_config(@name, @value, false)", sql);
        Assert.Equal("app.tenant_id", p["name"]);
        Assert.Equal("acme'; DROP TABLE x;--", p["value"]);
    }

    [Fact]
    public void Missing_tenant_throws_unless_configured_to_fail_closed_via_rls()
    {
        Assert.Throws<TenantContextMissingException>(() => Make(new FixedTenantContext(null)).CreateCommand(new FakeConnection(), null));

        var conn = new FakeConnection();
        using var cmd = Make(new FixedTenantContext(null), o => o.ThrowWhenNoTenant = false).CreateCommand(conn, null)!;
        cmd.ExecuteNonQuery();
        Assert.Equal("", conn.Executed.Single().Params["value"]); // NULL-ish tenant → RLS matches nothing
    }

    [Fact]
    public void System_context_sets_nothing_and_custom_setting_name_is_honoured()
    {
        Assert.Null(Make(FixedTenantContext.System).CreateCommand(new FakeConnection(), null));

        var conn = new FakeConnection();
        using var cmd = Make(new FixedTenantContext("t"), o => o.TenantSetting = "app.org").CreateCommand(conn, null)!;
        cmd.ExecuteNonQuery();
        Assert.Equal("app.org", conn.Executed.Single().Params["name"]);
    }

    [Fact]
    public void The_dbcontexts_own_tenant_wins_over_the_ambient_one()
    {
        var options = new DbContextOptionsBuilder<ShopDb>().UseInMemoryDatabase("x").Options;
        using var sysCtx = new ShopDb(options, FixedTenantContext.System);
        Assert.Null(Make(new FixedTenantContext("ambient")).CreateCommand(new FakeConnection(), sysCtx)); // system context: no tenant applied
    }
}
