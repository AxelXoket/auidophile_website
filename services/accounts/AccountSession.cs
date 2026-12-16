using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace Catalog.Accounts;

public sealed class AccountSession(NpgsqlDataSource data, IAntiforgery antiforgery)
{
    public NpgsqlConnection Connection { get; private set; } = null!;
    public bool Premium { get; private set; }
    public byte[] TokenHash { get; private set; } = [];

    public static byte[] Digest(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public async ValueTask<object?> Authorize(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next, bool premiumOnly, bool closing)
    {
        var http = context.HttpContext;
        var cancel = http.RequestAborted;
        if (http.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { } token)
            return Results.Problem(statusCode: 401);

        TokenHash = Digest(token);
        await using var connection = await data.OpenConnectionAsync(cancel);
        await using var tx = await connection.BeginTransactionAsync(cancel);
        await using var command = new NpgsqlCommand(
            "SELECT accounts.enter_session($1, $2) WHERE row_security_active('accounts.collection')", connection);
        command.Parameters.AddWithValue(TokenHash);
        command.Parameters.AddWithValue(closing);
        if (await command.ExecuteScalarAsync(cancel) is not bool premium)
            return Results.Problem(statusCode: 401);
        if (premiumOnly && !premium)
            return Results.Problem(statusCode: 403);

        if (!HttpMethods.IsGet(http.Request.Method) &&
            (!http.Request.Headers.ContainsKey("X-CSRF-Token") || !await antiforgery.IsRequestValidAsync(http)))
            return Results.Problem(statusCode: 403);

        Connection = connection;
        Premium = premium;
        var result = await next(context);
        await tx.CommitAsync(cancel);
        return result;
    }
}
