using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Accounts;

internal sealed record MembershipEvent(Guid Reference, long Revision, string State,
    string? Cadence, string? PaidUntil);

internal sealed class MembershipInbox : IAsyncDisposable
{
    private readonly NpgsqlDataSource data;
    private readonly byte[] key;

    internal MembershipInbox(string connection, ReadOnlySpan<byte> signingKey)
    {
        if (signingKey.Length != 32) throw new ArgumentException("Expected a 256-bit signing key.");
        key = signingKey.ToArray();
        data = new NpgsqlDataSourceBuilder(connection) { Name = "membership" }.Build();
    }

    internal static readonly JsonSerializerOptions Protocol = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 3
    };

    internal bool Verify(IHeaderDictionary headers, ReadOnlySpan<byte> body, DateTimeOffset now,
        out Guid id, out DateTimeOffset sent) => VerifySignature(key,headers,body,now,out id,out sent);

    internal static bool VerifySignature(ReadOnlySpan<byte> key, IHeaderDictionary headers,
        ReadOnlySpan<byte> body, DateTimeOffset now,
        out Guid id, out DateTimeOffset sent)
    {
        id = default;
        sent = default;
        if (key.Length != 32) return false;
        if (headers["webhook-id"] is not [string token] || !Guid.TryParseExact(token, "D", out id) ||
            id == Guid.Empty || token != id.ToString("D") ||
            headers["webhook-timestamp"] is not [string time] || time.Length != 10 ||
            !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) ||
            Math.Abs(now.ToUnixTimeSeconds() - stamp) > 300 ||
            headers["webhook-signature"] is not [string signatures] || signatures.Length > 95) return false;

        sent = DateTimeOffset.FromUnixTimeSeconds(stamp);
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        mac.AppendData(Encoding.ASCII.GetBytes($"{token}.{time}."));
        mac.AppendData(body);
        var expected = mac.GetHashAndReset();
        Span<byte> actual = stackalloc byte[32];
        bool accepted = false;
        foreach (var signature in signatures.Split(' '))
        {
            if (signature.Length != 47 || !signature.StartsWith("v1,", StringComparison.Ordinal) ||
                !Convert.TryFromBase64Chars(signature.AsSpan(3), actual, out var length) || length != actual.Length)
                return false;
            accepted |= CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        return accepted;
    }

    internal static MembershipEvent? Parse(ReadOnlySpan<byte> body, out DateTimeOffset? paidUntil)
    {
        var change = JsonSerializer.Deserialize<MembershipEvent>(body, Protocol);
        return ValidPeriod(change, out paidUntil) ? change : null;
    }

    internal static bool ValidPeriod(MembershipEvent? change, out DateTimeOffset? paidUntil)
    {
        paidUntil = null;
        if (change == null || change.Reference == Guid.Empty || change.State.Contains('\0') ||
            change.Cadence?.Contains('\0') == true) return false;
        if (change.PaidUntil is { } timestamp)
        {
            if (!DateTimeOffset.TryParseExact(timestamp, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss'+00:00'"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end)) return false;
            paidUntil = end;
        }
        return true;
    }

    internal async Task<int> Receive(HttpRequest request, TimeProvider time, CancellationToken cancel)
    {
        const int limit = 2048;
        if (!request.HasJsonContentType() || request.Headers.ContainsKey("Content-Encoding")) return 415;
        if (request.ContentLength > limit) return 413;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[limit + 1];
        var size = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
        if (size > limit) return 413;
        if (!Verify(request.Headers, buffer.AsSpan(0, size), time.GetUtcNow(), out var id, out var sent)) return 401;

        MembershipEvent? change;
        DateTimeOffset? paidUntil;
        try { change = Parse(buffer.AsSpan(0, size), out paidUntil); }
        catch (JsonException) { return 400; }
        if (change == null) return 422;

        await using var cmd = data.CreateCommand("SELECT membership.apply_event($1,$2,$3,$4,$5,$6,$7,$8)");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(SHA256.HashData(buffer.AsSpan(0, size)));
        cmd.Parameters.AddWithValue(change.Reference);
        cmd.Parameters.AddWithValue(change.Revision);
        cmd.Parameters.AddWithValue(change.State);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)change.Cadence ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, (object?)paidUntil ?? DBNull.Value);
        cmd.Parameters.AddWithValue(sent);
        return (int)(await cmd.ExecuteScalarAsync(timeout.Token))!;
    }

    public async ValueTask DisposeAsync()
    {
        CryptographicOperations.ZeroMemory(key);
        await data.DisposeAsync();
    }
}

internal static class Membership
{
    internal static void Map(WebApplication app, RouteGroupBuilder member)
    {
        member.MapGet("/membership", Status);
        // A price record alone cannot enable a browser checkout.
        member.MapGet("/membership/sales", () => Results.Ok(new { available = false, prices = Array.Empty<object>() }));
        // Only a separately configured adapter can deliver verified membership changes.
        if (app.Services.GetService<MembershipInbox>() is not null)
            app.MapPost("/internal/v1/membership/events", Receive);
    }

    private static async Task<IResult> Status(AccountSession session, CancellationToken cancel)
    {
        await using var cmd = new NpgsqlCommand("SELECT membership.status_for($1)::text", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        return await cmd.ExecuteScalarAsync(cancel) is string body
            ? Results.Content(body, "application/json") : Results.Problem(statusCode: 401);
    }

    private static async Task<IResult> Receive(HttpRequest request, MembershipInbox inbox,
        TimeProvider time, CancellationToken cancel)
    {
        int status = await inbox.Receive(request, time, cancel);
        return status == 204 ? Results.NoContent() : Results.Problem(statusCode: status);
    }
}
