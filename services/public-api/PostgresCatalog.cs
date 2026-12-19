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
        var rows = snapshot.Variants.Select(v => (Variant: v, Hashes: photos.TryGetValue(v.Id, out var photo)
            ? photo.Originals().Where(p => p.Variant == v).Select(p => p.Sha256).ToArray() : [])).ToArray();
        var count = rows.Length == 0 ? 0 : rows.Max(r => r.Hashes.Length);
        if (count == 0) return snapshot;

        // One statement snapshot, with one distinct variant per position in each batch.
        var batches = Enumerable.Range(0, count).Select(rank => rows.Select(row => new
        {
            row.Variant, Sha256 = row.Hashes.ElementAtOrDefault(rank)
        }));
        await using var grants = source.CreateCommand("""
            SELECT CASE WHEN grants IS NOT NULL THEN coalesce((
                SELECT jsonb_object_agg(key,value) FROM jsonb_each(grants)
                WHERE (value->>'ExpiresAt')::timestamptz < timestamptz '10000-01-01 00:00:00+00'
            ), '{}'::jsonb)::text END
            FROM jsonb_array_elements($3) AS requests(batch)
            CROSS JOIN LATERAL read_model.photo_grants($1,$2,batch) AS approvals(grants)
            """);
        grants.Parameters.AddWithValue(snapshot.PublicationVersion);
        grants.Parameters.AddWithValue(snapshot.RightsVersion);
        grants.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(batches));
        await using var reader = await grants.ExecuteReaderAsync(cancel);
        var approved = snapshot.Grants.ToBuilder();
        int returned = 0;
        while (await reader.ReadAsync(cancel))
        {
            if (reader.IsDBNull(0) ||
                JsonSerializer.Deserialize<Dictionary<string, Grant>>(reader.GetString(0)) is not { } items)
                throw new CatalogUnavailableException();
            foreach (var pair in items) approved[pair.Key] = pair.Value;
            returned++;
        }
        if (returned != count) throw new CatalogUnavailableException();
        return snapshot with { Grants = approved.ToImmutable() };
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
