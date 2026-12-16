using System.Text.Json;
using System.Text.Json.Serialization;
using Catalog.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Accounts;

internal static class WatchEndpoints
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Watch(string VariantId, string Topic, Destination Destination,
        decimal? Maximum = null, string? Seller = null, string? Alternative = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    public static void Map(RouteGroupBuilder premium)
    {
        premium.MapPost("/watchlist", Save);
        premium.MapGet("/watchlist", (AccountSession session, CancellationToken cancel) => List(session, false, cancel));
        premium.MapGet("/notifications", (AccountSession session, CancellationToken cancel) => List(session, true, cancel));
        premium.MapDelete("/watchlist/{id}", (string id, AccountSession session, CancellationToken cancel) =>
            Modify(session, id, false, cancel));
        premium.MapPut("/notifications/{id}/read", (string id, AccountSession session, CancellationToken cancel) =>
            Modify(session, id, true, cancel));
    }

    private static async Task<IResult> Save(HttpRequest request, AccountSession session, CancellationToken cancel)
    {
        if (!request.HasJsonContentType()) return Results.Problem(statusCode: 415);
        Watch? item;
        try { item = await request.ReadFromJsonAsync<Watch>(Json, cancel); }
        catch (JsonException) { return Results.Problem(statusCode: 422); }
        static bool Key(string? key) => key is { Length: > 0 and <= 128 } && !key.Any(char.IsControl);
        static bool Code(string? code, int size) => code?.Length == size && code.All(char.IsAsciiLetterUpper);
        if (item?.Destination is not { } destination || !Key(item.VariantId) || !Key(item.Topic) ||
            !Code(destination.Market, 2) || !Code(destination.ShipTo, 2) || !Code(destination.Currency, 3) ||
            item.Seller != null && !Key(item.Seller) || item.Alternative != null && !Key(item.Alternative))
            return Results.Problem(statusCode: 422);

        await using var cmd = new NpgsqlCommand("SELECT * FROM alerts.save($1,$2,$3,$4,$5,$6,$7)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(item.VariantId);
        cmd.Parameters.AddWithValue(item.Topic);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(destination));
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)item.Seller ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)item.Alternative ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Numeric, (object?)item.Maximum ?? DBNull.Value);
        await using var rows = await cmd.ExecuteReaderAsync(cancel);
        await rows.ReadAsync(cancel);
        int code = rows.GetInt32(0);
        return code is 200 or 201 ? Results.Json(new { id = rows.GetGuid(1) }, statusCode: code)
            : Results.Problem(statusCode: code);
    }

    private static async Task<IResult> List(AccountSession session, bool inbox, CancellationToken cancel)
    {
        await using var cmd = new NpgsqlCommand("SELECT alerts.list_items($1,$2)::text", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(inbox);
        return await cmd.ExecuteScalarAsync(cancel) is string items
            ? Results.Text(items, "application/json") : Results.Problem(statusCode: 403);
    }

    private static async Task<IResult> Modify(AccountSession session, string key, bool read, CancellationToken cancel)
    {
        if (!Guid.TryParseExact(key, "D", out var id)) return Results.Problem(statusCode: 404);
        await using var cmd = new NpgsqlCommand("SELECT alerts.modify($1,$2,$3)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(read);
        var code = (int)(await cmd.ExecuteScalarAsync(cancel))!;
        return code == 204 ? Results.NoContent() : Results.Problem(statusCode: code);
    }
}
