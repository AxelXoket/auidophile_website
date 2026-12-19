using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Npgsql;
using NpgsqlTypes;
using System.Text.Json;
using System.Text.Json.Serialization;
using Catalog.Contracts;

namespace Catalog.Accounts;

internal static class AccountEndpoints
{
    public static void Map(WebApplication app)
    {
        RouteGroupBuilder Protected(bool premiumOnly = false, bool closing = false)
        {
            var group = app.MapGroup("/api/v1");
            group.AddEndpointFilter((context, next) => context.HttpContext.RequestServices
                .GetRequiredService<AccountSession>().Authorize(context, next, premiumOnly, closing));
            return group;
        }

        var member = Protected();
        Membership.Map(app, member);
        member.MapPost("/export", Export);
        member.MapDelete("/history/{id}", RemoveRequest);
        member.MapGet("/preferences/chat-history", ChatHistory);
        member.MapPut("/preferences/chat-history", ChatHistory);
        member.MapGet("/sessions", Sessions);
        member.MapGet("/me", (HttpContext http, AccountSession session, IAntiforgery csrf) => Results.Ok(new
        {
            plan = session.Premium ? "premium" : "free",
            csrfToken = csrf.GetAndStoreTokens(http).RequestToken
        }));
        member.MapGet("/collection", List);
        member.MapPut("/collection/{id}", Save);
        member.MapDelete("/collection/{id}", Remove);
        var closing = Protected(closing: true);
        AccessEndpoints.Map(app, closing, app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthenticationOptions>>()
            .Value.Schemes.Any(s => s.Name == "Google"));
        closing.MapPost("/logout", (HttpContext http, AccountSession session) => Close(http, session, false));
        closing.MapDelete("/sessions", EndSessions);
        closing.MapDelete("/me", (HttpContext http, AccountSession session) => Close(http, session, true));

        var premium = Protected(premiumOnly: true);
        ResearchEndpoints.Map(premium);
        WatchEndpoints.Map(premium);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ExportRequest(string Section, string? After = null);

    private static async Task<IResult> Export(HttpContext http, AccountSession session, CancellationToken cancel)
    {
        if (!http.Request.HasJsonContentType()) return Results.Problem(statusCode: 415);
        ExportRequest? request;
        try { request = await http.Request.ReadFromJsonAsync<ExportRequest>(ResearchJson.Options, cancel); }
        catch (JsonException) { return Results.Problem(statusCode: 422); }
        if (request?.Section is not ("profile" or "collection" or "watches" or "requests") ||
            request.After?.Contains('\0') == true || http.Request.QueryString.HasValue)
            return Results.Problem(statusCode: 422);

        await using var cmd = new NpgsqlCommand(
            "SELECT code,document::text FROM accounts.export_page($1,$2,$3)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(request.Section);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)request.After ?? DBNull.Value);
        await using var result = await cmd.ExecuteReaderAsync(cancel);
        if (!await result.ReadAsync(cancel)) return Results.Problem(statusCode: 503);
        var status = result.GetInt32(0);
        if (status != 200) return Results.Problem(statusCode: status);
        http.Response.Headers.ContentDisposition = "attachment; filename=account.json";
        return Results.Content(result.GetString(1), "application/json");
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ChatPreference([property: JsonRequired] bool Save);

    private static async Task<IResult> ChatHistory(HttpContext http, AccountSession session, CancellationToken cancel)
    {
        if (http.Request.QueryString.HasValue) return Results.Problem(statusCode: 422);
        ChatPreference? preference = null;
        if (HttpMethods.IsPut(http.Request.Method))
        {
            if (!http.Request.HasJsonContentType()) return Results.Problem(statusCode: 415);
            try { preference = await http.Request.ReadFromJsonAsync<ChatPreference>(ResearchJson.Options, cancel); }
            catch (JsonException) { return Results.Problem(statusCode: 422); }
            if (preference == null) return Results.Problem(statusCode: 422);
        }
        await using var cmd = new NpgsqlCommand("SELECT accounts.chat_history($1,$2)::text", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Boolean, (object?)preference?.Save ?? DBNull.Value);
        return await cmd.ExecuteScalarAsync(cancel) is string json
            ? Results.Content(json, "application/json") : Results.Problem(statusCode: 403);
    }

    private static async Task<IResult> RemoveRequest(string id, HttpContext http, AccountSession session, CancellationToken cancel)
    {
        // The UUID parser also accepts surrounding whitespace and legacy numeric prefixes.
        if (http.Request.QueryString.HasValue || id.Length != 36 ||
            id.AsSpan().ContainsAnyExcept("0123456789abcdefABCDEF-".AsSpan()) ||
            !Guid.TryParseExact(id, "D", out var job) || job == Guid.Empty)
            return Results.Problem(statusCode: 422);
        await using var cmd = new NpgsqlCommand("SELECT accounts.remove_request($1,$2)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(job);
        var status = (int)(await cmd.ExecuteScalarAsync(cancel))!;
        return status == 204 ? Results.NoContent() : Results.Problem(statusCode: status);
    }

    private static async Task<IResult> List(AccountSession session, CancellationToken cancel)
    {
        await using var command = new NpgsqlCommand("""
            SELECT c.variant_id, v.id IS NOT NULL
            FROM accounts.collection c LEFT JOIN read_model.variant_ids v ON c.variant_id = v.id
            ORDER BY c.variant_id
            """, session.Connection);
        await using var rows = await command.ExecuteReaderAsync(cancel);
        var items = new List<CollectionItem>();
        while (await rows.ReadAsync(cancel))
            items.Add(new(rows.GetString(0), rows.GetBoolean(1)));
        return Results.Ok(items);
    }

    private sealed record CollectionItem(string VariantId, bool Available);

    private static async Task<IResult> Save(string id, AccountSession session, CancellationToken cancel)
    {
        await using var command = new NpgsqlCommand("""
            WITH visible AS (SELECT id FROM read_model.variant_ids WHERE id = $1),
            saved AS (
                INSERT INTO accounts.collection(variant_id) SELECT id FROM visible
                ON CONFLICT DO NOTHING
            )
            SELECT EXISTS (SELECT FROM visible)
            """, session.Connection);
        command.Parameters.AddWithValue(id);
        return await command.ExecuteScalarAsync(cancel) is true
            ? Results.NoContent() : Results.Problem(statusCode: 404);
    }

    private static async Task<IResult> Remove(string id, AccountSession session, CancellationToken cancel)
    {
        await using var command = new NpgsqlCommand("DELETE FROM accounts.collection WHERE variant_id = $1", session.Connection);
        command.Parameters.AddWithValue(id);
        await command.ExecuteNonQueryAsync(cancel);
        return Results.NoContent();
    }

    private static async Task<IResult> Sessions(HttpContext http, AccountSession session, CancellationToken cancel)
    {
        var page = 1;
        var query = http.Request.Query;
        if (query.Count != 0 && (query.Count != 1 || !query.TryGetValue("page", out var value) ||
            value.Count != 1 || value[0]?.Contains('\0') == true || !int.TryParse(value[0], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out page) || page < 1))
            return Results.Problem(statusCode: 422);

        await using var cmd = new NpgsqlCommand(
            "SELECT code,document::text FROM accounts.active_sessions($1,$2)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        cmd.Parameters.AddWithValue(page);
        await using var result = await cmd.ExecuteReaderAsync(cancel);
        if (!await result.ReadAsync(cancel)) return Results.Problem(statusCode: 503);
        var status = result.GetInt32(0);
        return status == 200 ? Results.Content(result.GetString(1), "application/json")
            : Results.Problem(statusCode: status);
    }

    private static async Task<IResult> EndSessions(HttpContext http, AccountSession session, CancellationToken cancel)
    {
        if (http.Request.QueryString.HasValue) return Results.Problem(statusCode: 422);
        await using var cmd = new NpgsqlCommand("SELECT accounts.end_sessions($1)", session.Connection);
        cmd.Parameters.AddWithValue(session.TokenHash);
        if (await cmd.ExecuteScalarAsync(cancel) is not int status) return Results.Problem(statusCode: 503);
        if (status != 204) return Results.Problem(statusCode: status);
        await http.SignOutAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Close(HttpContext http, AccountSession session, bool erase)
    {
        var sql = erase ? "SELECT accounts.erase_member($1)" : "SELECT accounts.sign_out($1)";
        await using var command = new NpgsqlCommand(sql, session.Connection);
        command.Parameters.AddWithValue(session.TokenHash);
        if (await command.ExecuteScalarAsync(http.RequestAborted) is not true)
            return Results.Problem(statusCode: 401);
        await http.SignOutAsync();
        return Results.NoContent();
    }
}
