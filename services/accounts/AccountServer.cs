using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Catalog.Http;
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
    private const string Callback = "/auth/google/callback";

    public static void Configure(WebApplicationBuilder builder, Uri origin, string connection,
        string? clientId, string? clientSecret, AccessOptions? access = null)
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
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(connection) { Name = "accounts" }.Build());
        services.AddScoped<AccountSession>();
        services.AddSingleton(access ?? new AccessOptions(RandomNumberGenerator.GetBytes(32)));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AccessSecurity>();
        services.AddSingleton<RegistrationMail>();
        services.AddHostedService(sp => sp.GetRequiredService<RegistrationMail>());
        services.AddHttpClient("access", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.MaxResponseContentBufferSize = 65536;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false
        }).RemoveAllLoggers();
        if (access == null) services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-Token";
            options.Cookie.Name = "__Host-csrf";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });
        var auth = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "__Host-session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.SlidingExpiration = false;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
            });
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) return;
        auth.AddOpenIdConnect(Google, options =>
            {
                options.Authority = Issuer;
                options.ClientId = clientId;
                options.ClientSecret = clientSecret;
                options.CallbackPath = Callback;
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
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255 ||
            context.Properties?.Items.TryGetValue("started", out var marker) != true ||
            !long.TryParse(marker, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var started))
        {
            context.HandleResponse();
            await Results.Problem(statusCode: 401).ExecuteAsync(context.HttpContext);
            return;
        }

        context.HandleResponse();
        var result = await AccessEndpoints.Begin(context.HttpContext,
            SHA256.HashData(Encoding.UTF8.GetBytes(Issuer + "/" + subject)), null,
            context.Properties.Items.ContainsKey("remember"), started);
        await result.ExecuteAsync(context.HttpContext);
    }

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var app = builder.Build();
        var origin = app.Services.GetRequiredService<Uri>();
        bool google = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthenticationOptions>>()
            .Value.Schemes.Any(s => s.Name == Google);
        app.MeasureRequests("accounts", google ? Callback : null, AccessEvents.Log);
        app.UseApiResponses();
        app.Use(async (http, next) =>
        {
            if (!http.Request.IsHttps || http.Request.Host != new HostString(origin.Authority) ||
                http.Request.PathBase.HasValue)
            {
                await Results.Problem(statusCode: 400).ExecuteAsync(http);
                return;
            }
            try { await next(http); }
            catch (Exception error) when (!http.Response.HasStarted &&
                error is NpgsqlException or TimeoutException or HttpRequestException or AuthenticationFailureException
                    or System.Text.Json.JsonException or CryptographicException or TaskCanceledException)
            {
                await Results.Problem(statusCode: 503).ExecuteAsync(http);
            }
        });
        app.UseAuthentication();
        AccountEndpoints.Map(app, google);
        return app;
    }
}
