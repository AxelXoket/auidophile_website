using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Catalog.Accounts;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Xunit;

namespace Catalog.Tests;

internal sealed class AccountHost : IAsyncDisposable
{
    private readonly Uri origin = new("https://127.0.0.1");
    private readonly WebApplication app;
    internal IMeterFactory Meters => app.Services.GetRequiredService<IMeterFactory>();
    internal NpgsqlDataSource Database => app.Services.GetRequiredService<NpgsqlDataSource>();
    internal bool Started => app.Lifetime.ApplicationStarted.IsCancellationRequested;
    internal Task<bool> TryStart() => AccountDatabase.StartAsync(app, Cancel);
    private readonly X509Certificate2 certificate;
    private readonly GoogleTransport google = new();
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Windows TLS needs a key handle that survives certificate handoff to Kestrel.
    internal static X509Certificate2 Certificate() =>
        X509CertificateLoader.LoadPkcs12(TestCertificate(null), null);

    internal static byte[] TestCertificate(string? password)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        return generated.Export(X509ContentType.Pfx,password);
    }

    public AccountHost(string connection, int pool = 1, Action<IServiceCollection>? configure = null,
        bool googleEnabled = true)
    {
        certificate = Certificate();

        var database = new NpgsqlConnectionStringBuilder(connection)
        {
            Pooling = true, MaxPoolSize = pool, NoResetOnClose = true
        };
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        AccountServer.Configure(builder, origin, database.ConnectionString,
            googleEnabled ? "local-client" : null, googleEnabled ? "local-secret" : null);
        configure?.Invoke(builder.Services);
        builder.Services.Configure<OpenIdConnectOptions>("Google", google.Configure);
        app = AccountServer.Build(builder);
    }

    public async Task<HttpClient> Client()
    {
        if (app.Urls.Count == 0) await app.StartAsync(Cancel);
        var client = LoopbackClient.Create(new Uri(app.Urls.Single()), certificate);
        client.DefaultRequestHeaders.Host = origin.Host;
        return client;
    }

    public SecurityKey VerificationKey => app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
        .Get("Google").Configuration!.SigningKeys.Single();

    public async Task<HttpResponseMessage> Login(HttpClient client, string subject, string fault = "", HttpContent? form = null)
    {
        var callback = await GoogleRedirect(client, subject, fault, form);
        return await client.GetAsync(callback, Cancel);
    }

    public async Task<string> GoogleRedirect(HttpClient client, string subject, string fault = "", HttpContent? form = null)
    {
        using var challenge = form == null ? await client.GetAsync("/auth/google", Cancel)
            : await client.PostAsync("/auth/google", form, Cancel);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var redirect = challenge.Headers.Location!;
        Assert.Equal("accounts.google.com", redirect.Host);
        var query = QueryHelpers.ParseQuery(redirect.Query);
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal("openid", query["scope"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal(new Uri(origin, "/auth/google/callback").AbsoluteUri, query["redirect_uri"].ToString());
        var state = query["state"].ToString();
        Assert.NotEmpty(state);
        Assert.NotEmpty(query["nonce"].ToString());
        var code = google.Issue(subject, fault, query["nonce"].ToString(), query["code_challenge"].ToString());
        var callback = QueryHelpers.AddQueryString("/auth/google/callback", "code", code);
        return QueryHelpers.AddQueryString(callback, "state", fault == "state" ? "invalid" : state);
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
        certificate.Dispose();
        google.Dispose();
    }

    // The transport has no network path. The application still validates signed tokens.
    private sealed class GoogleTransport : HttpMessageHandler
    {
        private const string Issuer = "https://accounts.google.com";
        private const string TokenUrl = "https://oauth2.googleapis.com/token";
        private readonly RSA rsa = RSA.Create(2048);
        private readonly RsaSecurityKey verification;
        private readonly SigningCredentials signer;
        private readonly ConcurrentDictionary<string, Grant> codes = new();
        private sealed record Grant(string Subject, string Fault, string Nonce, string Challenge);

        public GoogleTransport()
        {
            // Materialize the key before concurrent requests. The relying party sees only public parameters.
            verification = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "local" };
            signer = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "local" }, SecurityAlgorithms.RsaSha256);
        }

        public void Configure(OpenIdConnectOptions options)
        {
            options.BackchannelHttpHandler = this;
            options.Configuration = new OpenIdConnectConfiguration
            {
                Issuer = Issuer, AuthorizationEndpoint = Issuer + "/o/oauth2/v2/auth", TokenEndpoint = TokenUrl,
                SigningKeys = { verification }
            };
        }

        public string Issue(string subject, string fault, string nonce, string challenge)
        {
            var code = Guid.NewGuid().ToString("N");
            codes[code] = new(subject, fault, nonce, challenge);
            return code;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Assert.Equal(TokenUrl, request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancel));
            if (!codes.TryRemove(form["code"].ToString(), out var grant))
                return new(HttpStatusCode.BadRequest);
            var verifier = Encoding.ASCII.GetBytes(form["code_verifier"].ToString());
            Assert.NotEmpty(verifier);
            Assert.Equal(grant.Challenge, WebEncoders.Base64UrlEncode(SHA256.HashData(verifier)));
            using var other = grant.Fault == "signature" ? RSA.Create(2048) : null;
            var now = DateTime.UtcNow;
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = grant.Fault == "issuer" ? "https://invalid.example" : Issuer,
                Audience = grant.Fault == "audience" ? "another-client" : "local-client",
                IssuedAt = now.AddMinutes(-5), NotBefore = now.AddMinutes(-5),
                Expires = grant.Fault == "expired" ? now.AddMinutes(-3) : now.AddMinutes(5),
                SigningCredentials = other is null ? signer :
                    new(new RsaSecurityKey(other) { KeyId = "local" }, SecurityAlgorithms.RsaSha256),
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = grant.Subject, ["email"] = "same@example.invalid", ["plan"] = "premium",
                    ["nonce"] = grant.Fault == "nonce" ? "invalid" : grant.Nonce
                }
            });
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id_token = token, access_token = "local", token_type = "Bearer" })
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) rsa.Dispose();
            base.Dispose(disposing);
        }
    }
}
