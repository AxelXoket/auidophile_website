using System.Text.Json;
using Catalog.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Publication;

public static class PostgresPublisher
{
    public static async Task<Guid?> RecordCompatibilityAsync(NpgsqlConnection connection, CompatibilityEvent entry,
        CancellationToken cancel)
    {
        await using var cmd = new NpgsqlCommand("SELECT projection.submit_compatibility($1)", connection);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(entry));
        return await cmd.ExecuteScalarAsync(cancel) as Guid?;
    }

    public static async Task<Guid?> RecordOpinionAsync(NpgsqlConnection connection, OpinionEvent entry,
        CancellationToken cancel)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT projection.submit_opinion($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
            """, connection);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(entry.Variant));
        foreach (var value in new object[] { entry.HardwareVersion, entry.Source, entry.Category,
            entry.SourceVersion, entry.FieldVersion, entry.Digest, entry.Url, entry.Topic, entry.Setting,
            entry.Position, entry.ObservedAt.ToUniversalTime() })
            cmd.Parameters.AddWithValue(value);
        return await cmd.ExecuteScalarAsync(cancel) as Guid?;
    }

    public static async Task<string> VerifyCheckAsync(NpgsqlDataSource data, FieldEvent[]? proof, CancellationToken cancel)
    {
        if (proof is not [_, _] || proof.Any(p => p?.Variant == null || p.Value == null ||
                p.Value.Curve != null || !p.Value.Valid())) return "invalid";
        await using var command = data.CreateCommand("SELECT projection.verify_check($1,$2)");
        foreach (var entry in proof)
            command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(entry));
        return (string)(await command.ExecuteScalarAsync(cancel))!;
    }

    public static async Task<string> ExpireFieldsAsync(NpgsqlDataSource data, CancellationToken cancel)
    {
        await using var command = data.CreateCommand("SELECT projection.expire_fields()");
        return (long)(await command.ExecuteScalarAsync(cancel))! == 0 ? "idle" : "expired";
    }

    public static async Task<string> RecordFieldAsync(NpgsqlConnection connection, FieldEvent entry,
        CancellationToken cancel)
    {
        if (!entry.Value.Valid()) return "invalid";
        await using var command = new NpgsqlCommand("SELECT projection.record_field($1)", connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(entry));
        return (string)(await command.ExecuteScalarAsync(cancel))!;
    }

    public static async Task<string> ApplyNextAsync(NpgsqlDataSource data, CancellationToken cancel)
    {
        await using var command = data.CreateCommand("SELECT projection.apply_next()");
        return (string)(await command.ExecuteScalarAsync(cancel))!;
    }

    private static string CuratedBatch(Snapshot snapshot) =>
        JsonSerializer.Serialize(new
        {
            snapshot.PublicationVersion, snapshot.RightsVersion, snapshot.Variants,
            snapshot.Listings, snapshot.History
        });

    public static async Task<bool> RebuildCatalogAsync(NpgsqlConnection connection,
        long expectedRights, long expectedPublication, Snapshot? original, bool liveOnly, CancellationToken cancel)
    {
        await using var command = new NpgsqlCommand("SELECT projection.rebuild_catalog($1,$2,$3,$4)", connection);
        command.Parameters.AddWithValue(expectedRights);
        command.Parameters.AddWithValue(expectedPublication);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, original is null ? DBNull.Value : CuratedBatch(original));
        command.Parameters.AddWithValue(liveOnly);
        return (bool)(await command.ExecuteScalarAsync(cancel))!;
    }

    public static async Task<bool> PublishAsync(NpgsqlConnection connection, Snapshot snapshot,
        CancellationToken cancel = default)
    {
        await using var command = new NpgsqlCommand("SELECT projection.publish($1)", connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, CuratedBatch(snapshot));
        return (bool)(await command.ExecuteScalarAsync(cancel))!;
    }

    public static async Task<long> ChangeGrantAsync(NpgsqlConnection connection, string source,
        Grant grant, CancellationToken cancel = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT rights.change_grant($1, $2, $3, $4)";
        command.Parameters.AddWithValue(source);
        command.Parameters.AddWithValue(grant.Version);
        command.Parameters.AddWithValue((int)grant.Allowed);
        command.Parameters.AddWithValue(grant.ExpiresAt);
        return (long)(await command.ExecuteScalarAsync(cancel))!;
    }
}
