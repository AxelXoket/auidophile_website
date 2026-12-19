using System.Text.Json;
using Catalog.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.PublicApi;

public sealed record CatalogRead(string[]? Ids, Destination? Target, bool History = false, bool Fields = false,
    BrowseRequest? Browse = null, IReadOnlyDictionary<string, ProductPhoto>? Photos = null,
    string? DisplayCurrency = null);

public sealed class PostgresCatalog(NpgsqlDataSource source)
{
    public async Task<Snapshot> ReadAsync(CatalogRead request, CancellationToken cancel)
    {
        bool convert = request.DisplayCurrency != null;
        await using var cmd = source.CreateCommand(convert
            ? "SELECT read_model.priced_product($1,$2,$3,$4)::text" : request.Browse != null
            ? "SELECT read_model.browse($1,$2)::text" : request.Fields
            ? "SELECT read_model.detail($1,$2)::text" : "SELECT read_model.slice($1,$2,$3)::text");
        if (convert)
            cmd.Parameters.AddWithValue(request.Ids!.Single());
        else if (request.Browse != null)
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(request.Browse));
        else cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, (object?)request.Ids ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb,
            request.Target == null ? DBNull.Value : JsonSerializer.Serialize(request.Target));
        if (!request.Fields && request.Browse == null) cmd.Parameters.AddWithValue(request.History);
        if (convert) cmd.Parameters.AddWithValue(request.DisplayCurrency!);
        if (await cmd.ExecuteScalarAsync(cancel) is not string payload) throw new CatalogUnavailableException();
        var snapshot = JsonSerializer.Deserialize<Snapshot>(payload) ?? throw new CatalogUnavailableException();
        if (request.Photos is not { Count: > 0 } photos || snapshot.Window?.Missing == true)
            return snapshot;

        // A product without a photo may also lose its supporting evidence between statements.
        var requested = snapshot.Variants.Select(v => new
        {
            Variant = v,
            Sha256 = photos.TryGetValue(v.Id, out var photo) && photo.Variant == v ? photo.Sha256 : null
        }).ToArray();
        if (!requested.Any(item => item.Sha256 != null)) return snapshot;

        await using var grants = source.CreateCommand("SELECT read_model.photo_grants($1,$2,$3)::text");
        grants.Parameters.AddWithValue(snapshot.PublicationVersion);
        grants.Parameters.AddWithValue(snapshot.RightsVersion);
        grants.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(requested));
        if (await grants.ExecuteScalarAsync(cancel) is not string json ||
            JsonSerializer.Deserialize<Dictionary<string, Grant>>(json) is not { } approved)
            throw new CatalogUnavailableException();
        return snapshot with { Grants = snapshot.Grants.SetItems(approved) };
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
