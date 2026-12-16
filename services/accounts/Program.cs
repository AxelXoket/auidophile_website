using Catalog.Accounts;
using Npgsql;

if (!Uri.TryCreate(Environment.GetEnvironmentVariable("ACCOUNT_ORIGIN"), UriKind.Absolute, out var origin) ||
    Environment.GetEnvironmentVariable("ACCOUNT_DATABASE") is not { Length: > 0 } database ||
    Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") is not { Length: > 0 } clientId ||
    Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET") is not { Length: > 0 } secret)
{
    Console.Error.WriteLine("Configure the HTTPS origin, account database and Google credentials.");
    return 2;
}
var connection = new NpgsqlConnectionStringBuilder(database);
if (connection.SslMode != SslMode.VerifyFull && connection.Host is not ("127.0.0.1" or "::1"))
    throw new InvalidOperationException("Remote PostgreSQL requires SSL Mode=VerifyFull.");

var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls(origin.GetLeftPart(UriPartial.Authority));
AccountServer.Configure(builder, origin, connection.ConnectionString, clientId, secret);
await using var app = AccountServer.Build(builder);
await app.RunAsync();
return 0;
