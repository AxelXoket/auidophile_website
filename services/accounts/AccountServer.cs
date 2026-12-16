using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Catalog.Accounts;

public static class AccountServer
{
    private const string Google = "Google";
    private const string Issuer = "https://accounts.google.com";

    public static void Configure(WebApplicationBuilder builder, Uri origin, string connection,
        string clientId, string clientSecret)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            origin.PathAndQuery != "/" || origin.Fragment.Length != 0)
            throw new ArgumentException("Use an HTTPS origin without a path.", nameof(origin));

        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 16384;
        });
        var services = builder.Services;
        services.AddSingleton(origin);
        services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
        services.AddScoped<AccountSession>();
        // A single process holds cookie keys. Restarting requires a new sign-in.
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-Token";
            options.Cookie.Name = "__Host-csrf";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "__Host-session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.SlidingExpiration = false;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
            })
            .AddOpenIdConnect(Google, options =>
            {
                options.Authority = Issuer;
                options.ClientId = clientId;
                options.ClientSecret = clientSecret;
                options.CallbackPath = "/auth/google/callback";
                options.RemoteSignOutPath = PathString.Empty;
                options.SignedOutCallbackPath = PathString.Empty;
                options.ResponseType = "code";
                options.ResponseMode = "query";
                options.UsePkce = true;
                options.MapInboundClaims = false;
                options.SaveTokens = false;
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
                options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
                options.TokenValidationParameters.ValidIssuer = Issuer;
                options.TokenValidationParameters.ValidAudience = clientId;
                options.Events.OnTokenValidated = context =>
                {
                    if (context.SecurityToken.Issuer != Issuer) context.Fail("Unexpected issuer.");
                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = async context =>
                {
                    context.HandleResponse();
                    await Results.Problem(statusCode: 401).ExecuteAsync(context.HttpContext);
                };
                options.Events.OnTicketReceived = Register;
            });
    }

    private static async Task Register(TicketReceivedContext context)
    {
        var subject = context.Principal?.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255)
        {
            context.HandleResponse();
            await Results.Problem(statusCode: 401).ExecuteAsync(context.HttpContext);
            return;
        }

        var http = context.HttpContext;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var data = http.RequestServices.GetRequiredService<NpgsqlDataSource>();
        await using var command = data.CreateCommand(
            "SELECT accounts.sign_in($1, $2) WHERE row_security_active('accounts.collection')");
        command.Parameters.AddWithValue(SHA256.HashData(Encoding.UTF8.GetBytes(Issuer + "/" + subject)));
        command.Parameters.AddWithValue(AccountSession.Digest(token));
        if (await command.ExecuteScalarAsync(http.RequestAborted) is not true)
        {
            context.HandleResponse();
            await Results.Problem(statusCode: 503).ExecuteAsync(http);
            return;
        }

        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, token)], CookieAuthenticationDefaults.AuthenticationScheme));
        context.Properties = new AuthenticationProperties();
        context.ReturnUri = "/api/v1/me";
    }

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var app = builder.Build();
        var origin = app.Services.GetRequiredService<Uri>();
        app.Use(async (http, next) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (!http.Request.IsHttps || http.Request.Host != new HostString(origin.Authority) ||
                http.Request.PathBase.HasValue)
            {
                await Results.Problem(statusCode: 400).ExecuteAsync(http);
                return;
            }
            try { await next(http); }
            catch (Exception error) when (!http.Response.HasStarted &&
                error is NpgsqlException or TimeoutException or HttpRequestException or AuthenticationFailureException)
            {
                await Results.Problem(statusCode: 503).ExecuteAsync(http);
            }
        });
        app.UseAuthentication();
        app.MapGet("/auth/google", () => Results.Challenge(
            new AuthenticationProperties { RedirectUri = "/api/v1/me" }, [Google]));
        AccountEndpoints.Map(app);
        return app;
    }
}
