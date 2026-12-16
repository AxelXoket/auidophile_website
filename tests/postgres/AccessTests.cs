using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Catalog.Accounts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private sealed class FixedTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class LocalAccess : HttpMessageHandler
    {
        internal readonly FixedTime Clock = new();
        private readonly System.Threading.Channels.Channel<string> codes =
            System.Threading.Channels.Channel.CreateUnbounded<string>();
        internal Task<string> ReadCode() => codes.Reader.ReadAsync(Cancel).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        internal readonly TaskCompletionSource Attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? Hold;
        internal int Captchas;
        internal bool Offline;
        internal bool Risk;
        internal DirectoryInfo? Ring;
        internal X509Certificate2? Certificate;
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

        internal void Configure(IServiceCollection services)
        {
            if (Ring != null)
                services.AddSingleton(DataProtectionProvider.Create(Ring, builder =>
                    builder.SetApplicationName("Audiophile.Accounts").ProtectKeysWithCertificate(Certificate!)
                        .UnprotectKeysWithAnyCertificate(Certificate!)));
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(new AccessOptions(key, "test", "test@example.invalid", "test", "test",
                Risk ? [System.Net.IPNetwork.Parse("127.0.0.0/8")] : []));
            services.AddHttpClient("access").ConfigurePrimaryHttpMessageHandler(() => this);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsoluteUri == "https://api.resend.com/emails")
            {
                Attempt.TrySetResult();
                if (Hold != null) await Hold.Task.WaitAsync(ct);
                if (Offline) return new(HttpStatusCode.ServiceUnavailable);
                var mail = await request.Content!.ReadFromJsonAsync<JsonNode>(ct);
                string code = ((string)mail!["text"]!).Split(' ')[4].TrimEnd('.');
                Assert.Equal(8, code.Length);
                Assert.True(codes.Writer.TryWrite(code));
                return new(HttpStatusCode.OK);
            }
            Assert.Equal("https://challenges.cloudflare.com/turnstile/v0/siteverify", request.RequestUri!.AbsoluteUri);
            Captchas++;
            var response = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct))["response"].ToString();
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    success = response != "invalid", hostname = response == "host" ? "bad.invalid" : "127.0.0.1",
                    action = response switch { "action" => "login", "google" => "google", _ => "register" },
                    challenge_ts = Clock.Now.AddSeconds(response == "old" ? -300 : 0)
                })
            };
        }
    }

    private const string Pass = "A synthetic test phrase 93!";
    private static object RegistrationBody(string? captcha = null, string confirmation = Pass) =>
        new { username = "Listener", email = "listener@example.invalid", password = Pass, confirmation, captcha };

    private static async Task RefreshToken(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonNode>("/auth/session", Cancel);
        client.DefaultRequestHeaders.Remove("X-CSRF-Token");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", (string)body!["csrfToken"]!);
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, object body, int expected)
    {
        var response = await client.PostAsJsonAsync(path, body, Cancel);
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return response;
    }

    private static async Task Signup(HttpClient client, LocalAccess provider)
    {
        await RefreshToken(client);
        using var start = await Post(client, "/auth/register", RegistrationBody(), 202);
        using var finish = await Post(client, "/auth/verify-email", new { code = await provider.ReadCode() }, 204);
    }

    [Fact]
    public void AuthenticatorMatchesPublishedTimeVectors()
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Authenticator.Base32(key));
        var now = DateTimeOffset.FromUnixTimeSeconds(59);
        Assert.Equal(1L, Authenticator.Match(key, "287082", now));
        Assert.Equal(1L, Authenticator.Match(key, "287082", now.AddSeconds(30)));
        Assert.Null(Authenticator.Match(key, "287082", now.AddSeconds(31)));
        Assert.Null(Authenticator.Match(key, "28708", now));
    }

    [Fact]
    public async Task ImmediateRetryPreservesTheFirstVerificationCode()
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1, provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        using var first = await Post(client, "/auth/register", RegistrationBody(), 202);
        var proof = new { code = await provider.ReadCode() };
        using var retry = await Post(client, "/auth/register", RegistrationBody(), 202);
        Assert.NotEqual(Receipt(first), Receipt(retry));
        await Post(client, "/auth/verify-email", proof, 204);
        await using var admin = await fixture.Connect(db);
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM accounts.member"));
    }

    [Fact]
    public async Task RegistrationDoesNotWaitForMailOrDiscloseExistingAccounts()
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1, provider.Configure);
        using var client = await host.Client();
        await Signup(client, provider);
        await using var admin = await fixture.Connect(db);
        await Execute(admin, "UPDATE accounts.throttle SET expires_at=now()");
        provider.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var other = new { username = "other", email = "other@example.invalid", password = Pass, confirmation = Pass };
            using var a = await Post(client, "/auth/register", other, 202).WaitAsync(TimeSpan.FromSeconds(3), Cancel);
            using var b = await Post(client, "/auth/register", RegistrationBody(), 202);
            Assert.Empty(await a.Content.ReadAsByteArrayAsync(Cancel));
            Assert.Empty(await b.Content.ReadAsByteArrayAsync(Cancel));
            Assert.Equal(Receipt(a).Length, Receipt(b).Length);
            Assert.NotEqual(Receipt(a), Receipt(b));
        }
        finally { provider.Hold.TrySetResult(); }
        var code = await provider.ReadCode();
        await Post(client, "/auth/verify-email", new { code }, 401);
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM accounts.member"));
    }

    private static string Receipt(HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith("__Host-registration=")).Split(';')[0];

    [Fact]
    public async Task UnusedExpiredEmailProofCannotCreateAnAccount()
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1, provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        await Post(client, "/auth/register", RegistrationBody(), 202);
        var code = await provider.ReadCode();
        await using var admin = await fixture.Connect(db);
        Assert.Equal(0, await Scalar(admin, "SELECT attempts FROM accounts.registration"));
        await Execute(admin, "UPDATE accounts.registration SET expires_at=now() - interval '1 second'");
        await Post(client, "/auth/verify-email", new { code }, 401);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM accounts.member"));
    }

    [Fact]
    public async Task EmailProofIsPrivateSingleUseAndBounded()
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 3, provider.Configure, false);
        using var a = await host.Client();
        using var b = await host.Client();
        await Request(a, HttpMethod.Get, "/auth/google", 503);
        await Post(a, "/auth/register", RegistrationBody(), 403);
        await RefreshToken(a);
        await RefreshToken(b);
        await Post(a, "/auth/register", RegistrationBody(confirmation: "different"), 422);
        await Post(a, "/auth/register", RegistrationBody(), 202);
        await using var admin = await fixture.Connect(db);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM accounts.member"));
        var proof = new { code = await provider.ReadCode() };
        await Post(b, "/auth/verify-email", proof, 401);
        var wrong = new { code = "abcdefgh" };
        for (int i = 0; i < 5; i++) await Post(a, "/auth/verify-email", wrong, 401);
        await Post(a, "/auth/verify-email", proof, 401);
        Assert.Equal(5, await Scalar(admin, "SELECT attempts FROM accounts.registration"));
        await Execute(admin, "UPDATE accounts.registration SET expires_at=now()");
        await Post(a, "/auth/register", RegistrationBody(), 202);
        var next = new { code = await provider.ReadCode() };
        var tasks = Enumerable.Range(0, 2).Select(_ =>
            a.PostAsJsonAsync("/auth/verify-email", next, Cancel)).ToArray();
        Assert.Equal(new[] { 204, 401 }, (await Task.WhenAll(tasks)).Select(r => (int)r.StatusCode).Order());
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM accounts.member"));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM accounts.session"));
        Assert.Equal(0, provider.Captchas);
    }

    [Fact]
    public async Task LocalLoginAndRememberedSessionSurviveRestart()
    {
        string db = await Published(), connection = fixture.Connection(db, "test_account");
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=local", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var provider = new LocalAccess { Ring = Directory.CreateTempSubdirectory(), Certificate = cert };
        string cookie;
        await using var admin = await fixture.Connect(db);
        await using (var host = new AccountHost(connection, configure: provider.Configure, googleEnabled: false))
        {
            using var client = await host.Client();
            await Signup(client, provider);
            await Post(client, "/auth/login", new { identifier = "listener", password = "wrong" }, 401);
            await Post(client, "/auth/login", new { identifier = "other", password = Pass }, 401);
            using var login = await Post(client, "/auth/login",
                new { identifier = "LISTENER@example.invalid", password = Pass, remember = true }, 204);
            var header = Assert.Single(login.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-session="));
            var parsed = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(header);
            Assert.InRange(parsed.Expires!.Value - DateTimeOffset.UtcNow, TimeSpan.FromDays(30).Add(TimeSpan.FromSeconds(-10)), TimeSpan.FromDays(30));
            Assert.True(parsed.HttpOnly && parsed.Secure);
            cookie = header.Split(';')[0];
            Assert.Equal(true, await Scalar(admin,
                "SELECT expires_at - issued_at BETWEEN interval '719 hours 59 minutes' AND interval '720 hours' FROM accounts.session"));
            await RefreshToken(client);
            await Request(client, HttpMethod.Put, "collection/he1000se", 204);
            await Request(client, HttpMethod.Post, "research", 403);
            await Request(client, HttpMethod.Post, "assistant/messages", 403);
        }
        await using var next = new AccountHost(connection, configure: provider.Configure);
        using var again = await next.Client();
        again.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Single((await Request(again, HttpMethod.Get, "collection", 200))!.AsArray());
        await Execute(admin, "UPDATE accounts.session SET expires_at=now()");
        await Request(again, HttpMethod.Get, "me", 401);
        using var other = await next.Client();
        await RefreshToken(other);
        using var ephemeral = await Post(other, "/auth/login", new { identifier = "Listener", password = Pass }, 204);
        Assert.DoesNotContain("expires=", ephemeral.Headers.GetValues("Set-Cookie").Single(), StringComparison.OrdinalIgnoreCase);
        await RefreshToken(other);
        await Request(other, HttpMethod.Delete, "me", 204);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM accounts.member"));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("action")]
    [InlineData("old")]
    [InlineData("invalid")]
    [InlineData("good")]
    public async Task RiskRequiresServerVerifiedCaptcha(string token)
    {
        using var provider = new LocalAccess { Risk = true };
        await using var host = new AccountHost(fixture.Connection(await Published(), "test_account"), 1, provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        await Post(client, "/auth/register", RegistrationBody(), 403);
        Assert.Equal(0, provider.Captchas);
        await Post(client, "/auth/register", RegistrationBody(token), token == "good" ? 202 : 403);
        if (token == "good") Assert.Equal(8, (await provider.ReadCode()).Length);
        else Assert.False(provider.Attempt.Task.IsCompleted);
        Assert.Equal(1, provider.Captchas);
        await Post(client, "/auth/register", RegistrationBody(token), 403);
    }

    [Fact]
    public async Task DeliveryFailureDoesNotLeaveUsableRegistration()
    {
        var db = await Published();
        using var provider = new LocalAccess { Offline = true };
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1, provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        await Post(client, "/auth/register", RegistrationBody(), 202);
        await provider.Attempt.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        await using var admin = await fixture.Connect(db);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (await Scalar(admin, "SELECT count(*) FROM accounts.registration") is 1L)
            await Task.Delay(10, deadline.Token);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM accounts.registration"));
        await using var account = await fixture.Connect(db, "test_account");
        foreach (string statement in new[] { "SELECT * FROM accounts.registration", "SELECT * FROM accounts.challenge",
            "SELECT * FROM accounts.throttle", "SELECT accounts.sign_in(sha256('a'),sha256('b'))" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Execute(account, statement))).SqlState);
    }

    private static string Code(string uri, DateTimeOffset now)
    {
        var secret = QueryHelpers.ParseQuery(new Uri(uri).Query)["secret"].ToString();
        var bits = string.Concat(secret.Select(c =>
            Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        var key = bits.Chunk(8).Select(chunk => Convert.ToByte(new string(chunk), 2)).ToArray();
        var input = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(now.ToUnixTimeSeconds() / 30));
        var mac = HMACSHA1.HashData(key, input);
        return ((BinaryPrimitives.ReadUInt32BigEndian(mac.AsSpan(mac[^1] % 16)) & 0x7fffffff) % 1000000).ToString("D6");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothLoginMethodsRequireFreshSecondFactor(bool google)
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 3, provider.Configure);
        using var user = await host.Client();
        var credentials = new { identifier = "listener", password = Pass };
        async Task LoginAgain(HttpClient client, int status)
        {
            await RefreshToken(client);
            if (google) Assert.Equal(status, (int)(await host.Login(client, "181")).StatusCode);
            else await Post(client, "/auth/login", credentials, status);
        }
        if (!google) await Signup(user, provider);
        await LoginAgain(user, google ? 302 : 204);
        await RefreshToken(user);
        var setup = await (await Post(user, "authenticator/setup", new { }, 200)).Content.ReadFromJsonAsync<JsonNode>(Cancel);
        var uri = (string)setup!["uri"]!;
        var enrollment = (string)setup["enrollment"]!;
        var current = Code(uri, provider.Clock.Now);
        var confirmation = await Post(user, "authenticator/confirm", new { code = current, enrollment }, 200);
        var recovery = (await confirmation.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["recoveryCodes"]!.AsArray();
        Assert.Equal(8, recovery.Count);
        await Request(user, HttpMethod.Post, "logout", 204);
        using var a = await host.Client();
        using var b = await host.Client();
        await LoginAgain(a, 202);
        await LoginAgain(b, 202);
        await Request(a, HttpMethod.Get, "me", 401);
        await using var admin = await fixture.Connect(db);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM accounts.session"));
        await Post(a, "/auth/factor", new { code = current }, 401);
        provider.Clock.Now = provider.Clock.Now.AddSeconds(30);
        var proof = new { code = Code(uri, provider.Clock.Now) };
        var results = await Task.WhenAll(a.PostAsJsonAsync("/auth/factor", proof, Cancel),
            b.PostAsJsonAsync("/auth/factor", proof, Cancel));
        Assert.Equal(new[] { 204, 401 }, results.Select(r => (int)r.StatusCode).Order());
        var loser = results[0].IsSuccessStatusCode ? b : a;
        var rescue = new { code = (string)recovery[0]! };
        await Execute(admin, "UPDATE accounts.member SET factor=decode('0000','hex')");
        await Post(loser, "/auth/factor", rescue, 204);
        using var last = await host.Client();
        if (!google) await Execute(admin, "UPDATE accounts.throttle SET expires_at=now()");
        await LoginAgain(last, 202);
        await Post(last, "/auth/factor", rescue, 401);
        Assert.Equal(7, await Scalar(admin, "SELECT cardinality(recovery) FROM accounts.member"));
        await Request(loser, HttpMethod.Get, "me", 200);
    }
    [Fact]
    public async Task BrowserCanStartGoogleWithRememberAndChallenge()
    {
        var db = await Published();
        using var provider = new LocalAccess { Risk = true };
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1, provider.Configure);
        using var client = await host.Client();
        var csrf = (string)(await client.GetFromJsonAsync<JsonNode>("/auth/session", Cancel))!["csrfToken"]!;
        await Request(client, HttpMethod.Get, "/auth/google", 403);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf, ["remember"] = "true", ["captcha"] = "google"
        });
        using var result = await host.Login(client, "181", form: form);
        Assert.Equal(302, (int)result.StatusCode);
        Assert.Contains(result.Headers.GetValues("Set-Cookie"), value =>
            value.StartsWith("__Host-session=") && value.Contains("expires=", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, provider.Captchas);
    }
}
