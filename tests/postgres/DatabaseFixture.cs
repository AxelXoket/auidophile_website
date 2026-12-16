using Npgsql;
using Xunit;

namespace Catalog.Tests;

public sealed class DatabaseFixture : LocalPostgres, IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await StartAsync(TestContext.Current.CancellationToken);

    public async Task<string> CreateDatabase()
    {
        var name = "test_" + Guid.NewGuid().ToString("N");
        await using var admin = await Connect("postgres");
        await Execute(admin, $"CREATE DATABASE {name} TEMPLATE catalog_template");
        return name;
    }

    public async Task<NpgsqlConnection> Connect(string database, string role = "postgres")
    {
        var connection = new NpgsqlConnection(Connection(database, role));
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    public static async Task<object?> Scalar(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    public static async Task Execute(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
