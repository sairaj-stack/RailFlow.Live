using Microsoft.Data.SqlClient;

namespace RailFlow.Live.Services;
public sealed class SqlDb(IConfiguration configuration)
{
    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var cs = configuration.GetConnectionString("RailFlow")
            ?? throw new InvalidOperationException("ConnectionStrings:RailFlow must be configured");
        var connection = new SqlConnection(cs);
        await connection.OpenAsync(ct);
        return connection;
    }
}
public static class DbExt
{
    public static SqlCommand Command(this SqlConnection cn, string sql, SqlTransaction? tx = null)
        => new(sql, cn, tx) { CommandTimeout = 30 };
    public static SqlCommand P(this SqlCommand cmd, string name, object? value)
    {
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}
