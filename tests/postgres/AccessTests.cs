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

    [Theory]
    [InlineData(14, "ascii", 422)]
    [InlineData(15, "ascii", 202)]
    [InlineData(256, "ascii", 202)]
    [InlineData(257, "ascii", 422)]
    [InlineData(14, "pair", 422)]
    [InlineData(15, "pair", 202)]
    [InlineData(64, "pair", 202)]
    [InlineData(128, "pair", 202)]
    [InlineData(129, "pair", 202)]
    [InlineData(255, "pair", 202)]
    [InlineData(256, "pair", 202)]
    [InlineData(257, "pair", 422)]
    [InlineData(15, "repeated", 422)]
    [InlineData(15, "different", 422)]
    [InlineData(15, "spaces", 202)]
    public async Task PasswordLimitsCountUnicodeCharacters(int count, string sample, int status)
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), configure: provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        const string note = "\U0001F3B5";
        var password = sample switch
        {
            "ascii" => new string('a', count - 1) + "b",
            "repeated" => string.Concat(Enumerable.Repeat(note, count)),
            "spaces" => " " + new string('a', count - 2) + " ",
            _ => string.Concat(Enumerable.Repeat(note, count - 1)) + "\U0001F3B6"
        };
        var confirmation = sample == "different" ? password[..^2] + note : password;
        var body = new { username = "listener", email = "listener@example.invalid", password, confirmation };
        using var signup = await Post(client, "/auth/register", body, status);
        if (status == 422)
        {
            Assert.False(provider.Attempt.Task.IsCompleted);
            await using var admin = await fixture.Connect(db);
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM accounts.registration"));
            return;
        }

        using var verified = await Post(client, "/auth/verify-email", new { code = await provider.ReadCode() }, 204);
        var other = sample switch
        {
            "spaces" => password.Trim(),
            "pair" => password[..^2] + note,
            _ => "b" + password[1..]
        };
        using var wrong = await Post(client, "/auth/login", new { identifier = body.username, password = other }, 401);
        using var accepted = await Post(client, "/auth/login", new { identifier = body.email, password }, 204);
        Assert.Empty(await accepted.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Theory]
    [InlineData(0, 422)]
    [InlineData(1, 401)]
    [InlineData(128, 401)]
    [InlineData(129, 401)]
    [InlineData(256, 401)]
    [InlineData(257, 422)]
    public async Task LoginLengthDoesNotApplyNewRegistrationRules(int count, int status)
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), configure: provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        var password = string.Concat(Enumerable.Repeat("\U0001F3B5", count));
        using var reply = await Post(client, "/auth/login", new { identifier = "listener", password }, status);
        Assert.False(reply.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task ExistingPasswordRemainsValidWhenRegistrationValidationChanges()
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), configure: provider.Configure);
        using var client = await host.Client();
        await Signup(client, provider);
        var password = string.Concat(Enumerable.Repeat("\U0001F3B5", 15));
        var stored = new Microsoft.AspNetCore.Identity.PasswordHasher<object>().HashPassword(new object(), password);
        await using var admin = await fixture.Connect(db);
        await using var seed = new NpgsqlCommand("UPDATE accounts.member SET password_hash=$1 WHERE password_hash IS NOT NULL", admin);
        seed.Parameters.AddWithValue(stored);
        Assert.Equal(1, await seed.ExecuteNonQueryAsync(Cancel));
        using var reply = await Post(client, "/auth/login", new { identifier = "listener", password }, 204);
        Assert.Equal(stored, await Scalar(admin, "SELECT password_hash FROM accounts.member"));
    }

    [Theory]
    [InlineData(16384, 202)]
    [InlineData(16385, 413)]
    public async Task RegistrationBodyHasAnIndependentByteLimit(int bytes, int status)
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), configure: provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        var json = System.Text.Json.JsonSerializer.Serialize(RegistrationBody());
        using var payload = new StringContent(json.PadRight(bytes), Encoding.UTF8, "application/json");
        Assert.Equal(bytes, payload.Headers.ContentLength);
        using var response = await client.PostAsync("/auth/register", payload, Cancel);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"registration bytes={bytes} status={(int)response.StatusCode} media={response.Content.Headers.ContentType?.MediaType} no-store={response.Headers.CacheControl?.NoStore}");
        Assert.Equal(status, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (status == 202) await provider.ReadCode();
        else Assert.False(provider.Attempt.Task.IsCompleted);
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

    [Theory]
    [InlineData(false, 4, 200)]
    [InlineData(false, 6, 409)]
    [InlineData(false, 0, 409)]
    [InlineData(true, 4, 200)]
    [InlineData(true, 6, 409)]
    [InlineData(true, 0, 409)]
    public async Task EnrollmentAffectsOnlyEarlierSessionsForTheSameAccount(bool google, int minutes, int status)
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), configure: provider.Configure);
        using var first = await host.Client();
        using var second = await host.Client();
        using var other = await host.Client();
        if (!google) await Signup(first, provider);
        foreach (var browser in new[] { first, second })
        {
            if (google) await SignIn(host, browser, "181");
            else
            {
                await RefreshToken(browser);
                using var login = await Post(browser, "/auth/login",
                    new { identifier = "listener", password = Pass, remember = true }, 204);
            }
            await RefreshToken(browser);
        }
        Assert.Equal(2, (await SessionsPage(first))["items"]!.AsArray().Count);
        await using var admin = await fixture.Connect(db);
        // Keep the other account outside the synthetic age change. Zero represents a legacy session.
        await using (var age = new NpgsqlCommand("""
            UPDATE accounts.session SET issued_at=CASE WHEN $1>0 THEN clock_timestamp()-make_interval(mins=>$1) END
            """, admin))
        {
            age.Parameters.AddWithValue(minutes);
            Assert.Equal(2, await age.ExecuteNonQueryAsync(Cancel));
        }
        await SignIn(host, other, "182");
        using var setup = await Post(first, "authenticator/setup", new { }, 200);
        var details = await setup.Content.ReadFromJsonAsync<JsonNode>(Cancel);
        var proof = new
        {
            enrollment = (string)details!["enrollment"]!,
            code = Code((string)details["uri"]!, provider.Clock.Now)
        };
        using var rejected = await Post(second, "authenticator/confirm", proof, 401);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(factor) FROM accounts.member"));
        await Request(second, HttpMethod.Get, "me", 200);
        using var confirmed = await Post(first, "authenticator/confirm", proof, status);
        bool enabled = status == 200;
        await Request(first, HttpMethod.Get, "me", 200);
        await Request(second, HttpMethod.Get, "me", enabled ? 401 : 200);
        await Request(other, HttpMethod.Get, "me", 200);
        Assert.Equal(enabled ? 1L : 0L, await Scalar(admin, "SELECT count(factor) FROM accounts.member"));
        Assert.Equal(enabled ? 2L : 3L, await Scalar(admin, "SELECT count(*) FROM accounts.session"));
    }

    [Theory]
    [InlineData(false, 3, 204)]
    [InlineData(false, 4, 403)]
    [InlineData(true, 5, 204)]
    [InlineData(true, 6, 403)]
    [InlineData(false, 20, 204)]
    [InlineData(false, 21, 429)]
    [InlineData(true, 60, 204)]
    [InlineData(true, 61, 429)]
    [InlineData(false, 21, 204, true)]
    [InlineData(true, 61, 204, true)]
    public async Task SignInUsesSeparateIdentifierAndNetworkLimits(bool network, int attempt, int status,
        bool expired = false)
    {
        var db = await Published();
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), configure: provider.Configure);
        using var first = await host.Client();
        await Signup(first, provider);
        // Three accepted visits leave distinct counts for the network, username and email.
        foreach (var identifier in new[] { "listener", "listener@example.invalid", "listener" })
        {
            await RefreshToken(first);
            using var login = await Post(first, "/auth/login", new { identifier, password = Pass }, 204);
        }
        await using var admin = await fixture.Connect(db);
        await using (var counter = new NpgsqlCommand("""
            UPDATE accounts.throttle SET hits=$1,
                expires_at=clock_timestamp()+CASE WHEN $2 THEN interval '-1 minute' ELSE interval '10 minutes' END
            WHERE hits=$3
            """, admin))
        {
            counter.Parameters.AddWithValue(attempt - 1);
            counter.Parameters.AddWithValue(expired);
            counter.Parameters.AddWithValue(network ? 3 : 2);
            Assert.Equal(1, await counter.ExecuteNonQueryAsync(Cancel));
        }
        using var next = await host.Client();
        await RefreshToken(next);
        var request = new { identifier = "Listener", password = Pass, captcha = attempt >= 20 && !expired ? "action" : null };
        using var result = await Post(next, "/auth/login", request, status);
        Assert.Equal(status == 204 && request.captcha != null ? 1 : 0, provider.Captchas);
        await Request(first, HttpMethod.Get, "me", 200);
        await Request(next, HttpMethod.Get, "me", status == 204 ? 200 : 401);
        if (status != 204)
        {
            Assert.False(result.Headers.Contains("Set-Cookie"));
            Assert.Equal("application/problem+json", result.Content.Headers.ContentType?.MediaType);
            var problem = await result.Content.ReadFromJsonAsync<JsonNode>(Cancel);
            Assert.Equal(status, (int)problem!["status"]!);
            if (status == 403)
            {
                Assert.Equal("captcha_required", (string?)problem["code"]);
                Assert.Equal("login", (string?)problem["action"]);
                using var retry = await Post(next, "/auth/login", request with { captcha = "action" }, 204);
                Assert.Equal(1, provider.Captchas);
                await Request(next, HttpMethod.Get, "me", 200);
            }
        }
        Assert.Equal(status == 429 ? 3L : 4L, await Scalar(admin, "SELECT count(*) FROM accounts.session"));
    }

    [Theory]
    [InlineData("case")]
    [InlineData("combining")]
    public async Task SignInPreservesTheExactPasswordText(string change)
    {
        using var provider = new LocalAccess();
        await using var host = new AccountHost(fixture.Connection(await Published(), "test_account"), configure: provider.Configure);
        using var client = await host.Client();
        await RefreshToken(client);
        var password = Pass + "e\u0301";
        var changed = change == "case" ? password.ToLowerInvariant() : password.Normalize();
        Assert.NotEqual(password, changed);
        var body = new { username = "listener", email = "listener@example.invalid", password, confirmation = password };
        using var registration = await Post(client, "/auth/register", body, 202);
        using var verified = await Post(client, "/auth/verify-email", new { code = await provider.ReadCode() }, 204);
        using var different = await Post(client, "/auth/login", new { identifier = body.username, password = changed }, 401);
        using var same = await Post(client, "/auth/login", new { identifier = body.username, password }, 204);
    }
}
