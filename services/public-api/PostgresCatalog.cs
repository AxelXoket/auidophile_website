using System.Text.Json;
using Catalog.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.PublicApi;

public sealed record CatalogRead(string[]? Ids, Destination? Target, bool History = false);

public sealed class PostgresCatalog(NpgsqlDataSource source)
{
    public async Task<Snapshot> ReadAsync(CatalogRead request, CancellationToken cancel)
    {
        await using var cmd = source.CreateCommand("SELECT read_model.slice($1,$2,$3)::text");
        cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, (object?)request.Ids ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb,
            request.Target == null ? DBNull.Value : JsonSerializer.Serialize(request.Target));
        cmd.Parameters.AddWithValue(request.History);
        if (await cmd.ExecuteScalarAsync(cancel) is not string payload) throw new CatalogUnavailableException();
        return JsonSerializer.Deserialize<Snapshot>(payload) ?? throw new CatalogUnavailableException();
    }

    private readonly DbContextOptions<DbContext> options =
        new DbContextOptionsBuilder<DbContext>().UseNpgsql(source).Options;

    public async Task<Snapshot> ReadAsync(CancellationToken cancel)
    {
        await using var db = new DbContext(options);
        var payload = await db.Database
            .SqlQueryRaw<string>("""SELECT payload::text AS "Value" FROM read_model.catalog""")
            .SingleOrDefaultAsync(cancel);
        return payload is null ? throw new CatalogUnavailableException() :
            JsonSerializer.Deserialize<Snapshot>(payload) ?? throw new CatalogUnavailableException();
    }
}

public sealed class CatalogUnavailableException : Exception;
