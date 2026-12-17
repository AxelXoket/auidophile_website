using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Catalog.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Accounts;

internal static class ResearchEndpoints
{
    public static void Map(RouteGroupBuilder premium)
    {
        premium.MapPost("/assistant/messages", (HttpContext http, AccountSession session, AccessSecurity security) =>
            Submit(http, session, security, "assistant"));
        premium.MapPost("/research", (HttpContext http, AccountSession session, AccessSecurity security) =>
            Submit(http, session, security, "research"));
        premium.MapGet("/research", Library);
        premium.MapPost("/research/{id}/refresh", Refresh);
        premium.MapGet("/research/{id}", Read);
        premium.MapGet("/research/{id}/events", Events);
        premium.MapDelete("/research/{id}", Cancel);
    }

    private static async Task<bool> Enabled(AccountSession session, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT research.enabled($1)", session.Connection);
        command.Parameters.AddWithValue(session.TokenHash);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<IResult> Library(HttpContext http, AccountSession session)
    {
        if (!await Enabled(session, http.RequestAborted)) return Results.Problem(statusCode: 503);
        var query = http.Request.Query;
        Guid? cursor = null;
        if (query.Count > 0)
        {
            if (query.Count != 1 || !query.TryGetValue("before", out var before) ||
                !Guid.TryParseExact(before.ToString(), "D", out var value))
                return Results.Problem(statusCode: 422);
            cursor = value;
        }
        await using var cmd = new NpgsqlCommand("SELECT research.library($1,$2)::text", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)cursor ?? DBNull.Value);
        var json = JsonSerializer.Deserialize<JsonElement>((string)(await cmd.ExecuteScalarAsync(http.RequestAborted))!);
        return json.TryGetProperty("code", out var code) ? Results.Problem(statusCode: code.GetInt32()) : Results.Json(json);
    }

    private static bool ValidKey(string key) => key.Length is >= 16 and <= 128 &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RefreshRequest(long CeilingMicros);

    private static async Task<IResult> Refresh(string id, HttpContext http, AccountSession session, AccessSecurity security)
    {
        if (!await Enabled(session, http.RequestAborted)) return Results.Problem(statusCode: 503);
        if (!Guid.TryParseExact(id, "D", out var original)) return Results.Problem(statusCode: 404);
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (!ValidKey(key)) return Results.Problem(statusCode: 422);
        if (!http.Request.HasJsonContentType()) return Results.Problem(statusCode: 415);
        RefreshRequest? body;
        try { body = await http.Request.ReadFromJsonAsync<RefreshRequest>(ResearchJson.Options, http.RequestAborted); }
        catch (JsonException) { return Results.Problem(statusCode: 422); }
        if (body is not { CeilingMicros: > 0 }) return Results.Problem(statusCode: 422);
        var fingerprint = FormattableString.Invariant($"{original:D}/{body.CeilingMicros}");
        await using var cmd = new NpgsqlCommand("SELECT * FROM research.refresh($1,$2,$3,$4,$5)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(original);
        cmd.Parameters.AddWithValue(security.Index("operation", key));
        cmd.Parameters.AddWithValue(security.Index("refresh", fingerprint));
        cmd.Parameters.AddWithValue(body.CeilingMicros);
        return await Receipt(cmd, "research", http);
    }

    private static async Task<IResult> Submit(HttpContext http, AccountSession session, AccessSecurity security, string operation)
    {
        var ct = http.RequestAborted;
        if (!await Enabled(session, ct)) return Results.Problem(statusCode: 503);
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (!ValidKey(key)) return Results.Problem(statusCode: 422);
        if (!http.Request.HasJsonContentType()) return Results.Problem(statusCode: 415);
        ResearchRequest? body;
        try { body = await http.Request.ReadFromJsonAsync<ResearchRequest>(ResearchJson.Options, ct); }
        catch (JsonException) { return Results.Problem(statusCode: 422); }
        if (body == null || ListeningIntent.Parse(body) is not { } intent) return Results.Problem(statusCode: 422);

        await using var cmd = new NpgsqlCommand("SELECT * FROM research.submit($1,$2,$3,$4,$5)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(operation);
        cmd.Parameters.AddWithValue(security.Index("operation", key));
        cmd.Parameters.AddWithValue(security.Index("question", JsonSerializer.Serialize(body, ResearchJson.Options)));
        if (operation == "research") intent = intent with { Deep = true, ReviewTopic = null };
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(intent, ResearchJson.Options));
        return await Receipt(cmd, operation, http);
    }

    private static async Task<IResult> Receipt(NpgsqlCommand cmd, string operation, HttpContext http)
    {
        await using var rows = await cmd.ExecuteReaderAsync(http.RequestAborted);
        await rows.ReadAsync(http.RequestAborted);
        int code = rows.GetInt32(0);
        if (code == 429) http.Response.Headers.RetryAfter = "60";
        if (code is not (200 or 202)) return Results.Problem(statusCode: code);
        Guid id = rows.GetGuid(1);
        http.Response.Headers.Location = $"/api/v1/research/{id}";
        return Results.Json(new { id, operation }, statusCode: code);
    }

    private static async Task<IResult> Cancel(string id, AccountSession session, CancellationToken ct)
    {
        if (!await Enabled(session, ct)) return Results.Problem(statusCode: 503);
        if (!Guid.TryParseExact(id, "D", out var task)) return Results.Problem(statusCode: 404);
        await using var cmd = new NpgsqlCommand("SELECT research.cancel($1,$2)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(task);
        var status = (int)(await cmd.ExecuteScalarAsync(ct))!;
        return status == 204 ? Results.NoContent() : Results.Problem(statusCode: status);
    }

    private static async Task<JsonElement> Load(NpgsqlConnection connection, byte[] token, Guid task, long? after,
        CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT research.read_job($1,$2,$3)::text", connection);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(task);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Bigint, (object?)after ?? DBNull.Value);
        return JsonSerializer.Deserialize<JsonElement>((string)(await cmd.ExecuteScalarAsync(ct))!);
    }

    private static async Task<IResult> Read(string id, AccountSession session, CancellationToken ct)
    {
        if (!await Enabled(session, ct)) return Results.Problem(statusCode: 503);
        if (!Guid.TryParseExact(id, "D", out var task)) return Results.Problem(statusCode: 404);
        var item = await Load(session.Connection, session.TokenHash, task, null, ct);
        return item.TryGetProperty("code", out var code) ? Results.Problem(statusCode: code.GetInt32()) : Results.Json(item);
    }

    private static async Task<IResult> Events(string id, HttpContext http, AccountSession session, NpgsqlDataSource data)
    {
        var ct = http.RequestAborted;
        if (!await Enabled(session, ct)) return Results.Problem(statusCode: 503);
        if (!Guid.TryParseExact(id, "D", out var task)) return Results.Problem(statusCode: 404);
        long after = 0;
        var cursor = http.Request.Headers["Last-Event-ID"].ToString();
        if (cursor.Length > 0 && (cursor.Split(':') is not [var name, var number] || name != task.ToString("D") ||
            !long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out after) || after < 1))
            return Results.Problem(statusCode: 410);
        var token = session.TokenHash;
        var item = await Load(session.Connection, token, task, after, ct);
        if (item.TryGetProperty("code", out var code)) return Results.Problem(statusCode: code.GetInt32());
        if (Finished(item, after)) return Results.NoContent();
        http.Response.Headers["X-Accel-Buffering"] = "no";
        return Results.Stream(output => Stream(output, data, token, task, after, ct), "text/event-stream");
    }

    private static bool Finished(JsonElement item, long after) =>
        item.GetProperty("state").GetString() is not ("Running" or "Queued") &&
        after == item.GetProperty("sequence").GetInt64();

    // Never hold a database session while waiting for a browser to read an event.
    private static async Task Stream(Stream output, NpgsqlDataSource data, byte[] token, Guid task, long after,
        CancellationToken ct)
    {
        using var duration = CancellationTokenSource.CreateLinkedTokenSource(ct);
        duration.CancelAfter(TimeSpan.FromMinutes(2));
        var cancel = duration.Token;
        try
        {
            await using var writer = new StreamWriter(output, leaveOpen: true) { NewLine = "\n" };
            int idle = 0;
            while (!cancel.IsCancellationRequested)
            {
                JsonElement current;
                await using (var connection = await data.OpenConnectionAsync(cancel))
                await using (var tx = await connection.BeginTransactionAsync(cancel))
                {
                    await using var enter = new NpgsqlCommand(
                        "SELECT accounts.enter_session($1,false) WHERE row_security_active('accounts.collection')", connection);
                    enter.Parameters.AddWithValue(token);
                    if (await enter.ExecuteScalarAsync(cancel) is not true) return;
                    current = await Load(connection, token, task, after, cancel);
                    await tx.CommitAsync(cancel);
                }
                if (current.TryGetProperty("code", out _)) return;
                var events = current.GetProperty("events");
                if (events.GetArrayLength() > 0)
                {
                    var row = events[0];
                    after = row.GetProperty("sequence").GetInt64();
                    var eventId = $"{task}:{after}";
                    var payload = JsonSerializer.Serialize(new { id = task, eventId, sequence = after, type = "status",
                        time = row.GetProperty("time"), data = new { state = row.GetProperty("state") } });
                    await writer.WriteAsync($"id: {eventId}\nevent: status\ndata: {payload}\n\n".AsMemory(), cancel);
                    await writer.FlushAsync(cancel);
                    idle = 0;
                }
                else
                {
                    if (++idle % 10 == 0)
                    {
                        await writer.WriteAsync(": keep-alive\n\n".AsMemory(), cancel);
                        await writer.FlushAsync(cancel);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), cancel);
                }
                if (Finished(current, after)) return;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }
}
