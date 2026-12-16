using System.Text.Json;
using Catalog.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Catalog.PublicApi;

public sealed class PostgresCatalog(NpgsqlDataSource source)
{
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
