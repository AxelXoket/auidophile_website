using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Npgsql;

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
        closing.MapDelete("/me", (HttpContext http, AccountSession session) => Close(http, session, true));

        var premium = Protected(premiumOnly: true);
        static IResult Unavailable() => Results.Problem(statusCode: 503);
        premium.MapPost("/assistant/messages", Unavailable);
        premium.MapPost("/research", Unavailable);
        premium.MapGet("/research/{id}", Unavailable);
        premium.MapGet("/research/{id}/events", Unavailable);
        premium.MapDelete("/research/{id}", Unavailable);
        premium.MapPost("/watchlist", Unavailable);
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
