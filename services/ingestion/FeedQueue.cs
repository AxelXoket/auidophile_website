using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Ingestion;

public sealed record FeedLease(FeedSource Feed, Guid Token, string? Etag, long GrantVersion);

public sealed class FeedQueue(NpgsqlDataSource data)
{
    public async Task<string> CollectNext(FeedClient client, CancellationToken cancel)
    {
        var lease = await Acquire(cancel);
        if (lease is null) return "idle";

        var response = await client.Fetch(lease.Feed, lease.Etag, cancel);
        return await Complete(lease, response, cancel);
    }

    public async Task<FeedLease?> Acquire(CancellationToken cancel)
    {
        await using var command = data.CreateCommand("SELECT * FROM ingestion.acquire()");
        await using var row = await command.ExecuteReaderAsync(cancel);
        if (!await row.ReadAsync(cancel)) return null;
        var feed = new FeedSource(row.GetString(0), row.GetString(2), row.GetString(3),
            new(row.GetString(4), row.GetString(5), row.GetString(6)));
        return new(feed, row.GetGuid(1), row.IsDBNull(7) ? null : row.GetString(7), row.GetInt64(8));
    }

    public async Task<string> Complete(FeedLease lease, FetchResult result, CancellationToken cancel)
    {
        await using var command = data.CreateCommand("SELECT ingestion.complete($1, $2, $3, $4, $5, $6, $7)");
        command.Parameters.AddWithValue(lease.Feed.Source);
        command.Parameters.AddWithValue(lease.Token);
        command.Parameters.AddWithValue(lease.GrantVersion);
        command.Parameters.AddWithValue(result.Status);
        command.Parameters.AddWithValue(result.RetrySeconds);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)result.Etag ?? DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb,
            result.Document is null ? DBNull.Value : JsonSerializer.Serialize(result.Document));
        return (string)(await command.ExecuteScalarAsync(cancel))!;
    }
}
