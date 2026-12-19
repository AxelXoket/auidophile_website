using Catalog.Accounts;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography.X509Certificates;

if (!Uri.TryCreate(Environment.GetEnvironmentVariable("ACCOUNT_ORIGIN"), UriKind.Absolute, out var origin) ||
    Environment.GetEnvironmentVariable("ACCOUNT_DATABASE") is not { Length: > 0 } database ||
    Environment.GetEnvironmentVariable("ACCOUNT_INDEX_KEY") is not { Length: > 0 } indexKey ||
    Environment.GetEnvironmentVariable("ACCOUNT_KEYRING") is not { Length: > 0 } directory ||
    Environment.GetEnvironmentVariable("ACCOUNT_CERTIFICATE") is not { Length: > 0 } certificate)
{
    Console.Error.WriteLine("Configure the HTTPS origin, database, index key and protected key ring.");
    return 2;
}
if (AccountDatabase.Configure(database) is not { } connection)
{
    Console.Error.WriteLine("Invalid account database configuration.");
    return 2;
}

var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls(origin.GetLeftPart(UriPartial.Authority));
static string? Setting(string name) => Environment.GetEnvironmentVariable(name);
var key = Convert.FromBase64String(indexKey);
if (key.Length != 32 || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
    throw new InvalidOperationException("An external key directory and a 256-bit index key are required.");
using var cert = X509CertificateLoader.LoadPkcs12FromFile(certificate, Setting("ACCOUNT_CERTIFICATE_PASSWORD"));
if (!cert.HasPrivateKey) throw new InvalidOperationException("Missing key encryption certificate.");
builder.Services.AddDataProtection().SetApplicationName("Audiophile.Accounts")
    .PersistKeysToFileSystem(new DirectoryInfo(directory)).ProtectKeysWithCertificate(cert)
    .UnprotectKeysWithAnyCertificate(cert);
var ranges = Setting("RISK_NETWORKS")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(x => System.Net.IPNetwork.Parse(x)).ToArray();
AccountServer.Configure(builder, origin, connection.ConnectionString, Setting("GOOGLE_CLIENT_ID"),
    Setting("GOOGLE_CLIENT_SECRET"), new AccessOptions(key, Setting("RESEND_API_KEY"), Setting("ACCOUNT_SENDER"),
        Setting("TURNSTILE_SITE_KEY"), Setting("TURNSTILE_SECRET"), ranges,
        Setting("ACCOUNT_EDGE") is { } ip ? System.Net.IPAddress.Parse(ip) : null));
await using var app = AccountServer.Build(builder);
if (!await AccountDatabase.StartAsync(app))
{
    Console.Error.WriteLine("Account database unavailable.");
    return 1;
}
Console.WriteLine("Account service started.");
await app.WaitForShutdownAsync();
return 0;
