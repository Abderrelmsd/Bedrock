using Npgsql;

namespace Bedrock;

/// <summary>Finds tables that carry a tenant column but lack ENABLE + FORCE row-level security. Run it in a product's integration tests or startup checks.</summary>
public static class RlsAuditor
{
    public static async Task<IReadOnlyList<string>> FindUnprotectedTablesAsync(NpgsqlConnection connection, string tenantColumn = RlsConvention.DefaultColumn,
        IReadOnlyCollection<string>? schemas = null, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT n.nspname || '.' || c.relname
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = @col AND NOT a.attisdropped
            WHERE c.relkind IN ('r','p') AND n.nspname = ANY(@schemas)
              AND NOT (c.relrowsecurity AND c.relforcerowsecurity)
            ORDER BY 1
            """;
        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("col", tenantColumn);
        cmd.Parameters.AddWithValue("schemas", (schemas ?? ["public"]).ToArray());

        var result = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result.Add(reader.GetString(0));
        return result;
    }
}
