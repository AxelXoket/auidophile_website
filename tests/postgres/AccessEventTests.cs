using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Catalog.Accounts;
using Catalog.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Catalog.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class AccountDiagnostics;

[Collection(typeof(AccountDiagnostics))]
public sealed class AccessEventTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    internal sealed class Capture(bool fail = false) : EventListener
    {
        private readonly ConcurrentQueue<EventWrittenEventArgs> records = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Catalog-Access") EnableEvents(source, EventLevel.Informational);
        }

        private int failures;
        private int diagnostics;

        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            // Event ID zero carries the runtime's own listener diagnostics.
            if (data.EventId == 0 && data.EventName == "EventSourceMessage")
            {
                Interlocked.Increment(ref diagnostics);
                return;
            }
            records.Enqueue(data);
            if (fail && data.EventId == 1)
            {
                Interlocked.Increment(ref failures);
                throw new InvalidOperationException("Listener test");
            }
        }

        public void Check(string operation, int status, string? outcome)
        {
            if (outcome == null) CheckAll();
            else CheckAll((operation,status,outcome));
        }

        public void CheckAll(params (string Operation, int Status, string Outcome)[] expected)
        {
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"access application={records.Count} listenerFailures={failures} runtimeDiagnostics={diagnostics}");
            Assert.Equal(expected.Length, records.Count);
            Assert.Equal(fail ? expected.Length : 0, failures);
            Assert.Equal(failures, diagnostics);
            foreach (var (operation,status,outcome) in expected) Next(operation,status,outcome);
        }

        private void Next(string operation, int status, string outcome)
        {
            Assert.True(records.TryDequeue(out var item));
            Assert.Equal(1, item.EventId);
            Assert.Equal("Access", item.EventName);
            Assert.Equal(EventLevel.Informational, item.Level);
            Assert.Equal(new[] { "status", "operation", "outcome" }, item.PayloadNames);
            Assert.Null(item.Message);
            Assert.True(item.Payload?.SequenceEqual(new object[] { status, operation, outcome }) == true);
        }
    }

    [Theory]
    [InlineData("password-a",403,"password","denied")]
    [InlineData("password-b",403,"password","denied")]
    [InlineData("register",403,"register","denied")]
    [InlineData("factor",403,"factor","denied")]
    [InlineData("verify-email",403,"verify_email","denied")]
    [InlineData("provider",503,"google","error")]
    [InlineData("missing",404,"other",null)]
    [InlineData("disabled",404,"other",null)]
    [InlineData("session",200,"session",null)]
    [InlineData("problem",500,"session","error")]
    [InlineData("guest",401,"member","denied")]
    [InlineData("collection",401,"other","denied")]
    [InlineData("assistant",401,"assistant","denied")]
    [InlineData("logout",401,"logout","denied")]
    [InlineData("erase",401,"erase","denied")]
    [InlineData("close",401,"logout_all","denied")]
    public async Task AccountSignalsContainOnlyFixedFields(string scenario, int status, string operation, string? outcome)
    {
        using var capture = new Capture();
        var host = new AccountHost("Host=127.0.0.1;Port=1;Pooling=false",configure: services =>
        {
            if (scenario == "problem")
                services.AddScoped<IAntiforgery>(_ => throw new InvalidOperationException("private-example"));
        },googleEnabled:false);
        await using (host)
        {
            using var client = await host.Client();
            client.DefaultRequestHeaders.Add("X-Private-Field",scenario);
            var form = new { identifier = scenario, password = "example-" + scenario };
            using var response = await (scenario switch
            {
                "password-a" or "password-b" => client.PostAsJsonAsync("/auth/login?name="+scenario,form,Cancel),
                "register" or "verify-email" or "factor" => client.PostAsJsonAsync("/auth/"+scenario,form,Cancel),
                "session" or "problem" => client.GetAsync("/auth/session",Cancel),
                "provider" => client.GetAsync("/auth/google",Cancel),
                "disabled" => client.GetAsync("/auth/google/callback?state=sample&code=example",Cancel),
                "guest" => client.GetAsync("me",Cancel),
                "assistant" => client.PostAsJsonAsync("assistant/messages",form,Cancel),
                "logout" => client.PostAsync("logout",null,Cancel),
                "erase" => client.DeleteAsync("me",Cancel),
                "close" => client.DeleteAsync("sessions",Cancel),
                "collection" => client.GetAsync("collection",Cancel),
                _ => client.GetAsync("missing?example=private",Cancel)
            });
            Assert.Equal(status,(int)response.StatusCode);
            ResponseTests.Headers(response);
            if (scenario is "provider" or "disabled")
            {
                Assert.False(response.Headers.Contains("Set-Cookie"));
                var bytes = await response.Content.ReadAsByteArrayAsync(Cancel);
                if (scenario == "disabled")
                {
                    Assert.Empty(bytes);
                    Assert.Null(response.Content.Headers.ContentType);
                }
                else
                {
                    Assert.Equal("application/problem+json",response.Content.Headers.ContentType?.MediaType);
                    Assert.Equal(status,(int?)JsonNode.Parse(bytes)!["status"]);
                }
            }
        }
        capture.Check(operation,status,outcome);
    }

    [Theory]
    [InlineData("google",302,false,"redirect")]
    [InlineData("google_callback",302,false,"unconfirmed")]
    [InlineData("google_callback",302,true,"signed_in")]
    [InlineData("google_callback",202,false,"factor_required")]
    [InlineData("password",202,false,"factor_required")]
    [InlineData("password",204,false,"unconfirmed")]
    [InlineData("password",204,true,"signed_in")]
    [InlineData("factor",204,true,"signed_in")]
    [InlineData("factor",204,false,"unconfirmed")]
    [InlineData("factor",429,false,"limited")]
    [InlineData("password",422,false,"invalid")]
    [InlineData("register",202,false,"accepted")]
    [InlineData("verify_email",204,false,"verified")]
    [InlineData("confirm",200,false,"enrolled")]
    [InlineData("logout",204,false,"signed_out")]
    [InlineData("logout_all",204,false,"signed_out")]
    [InlineData("erase",204,false,"erased")]
    [InlineData("member",200,false,null)]
    public void OnlyIssuedSessionsSignalSignIn(string operation, int status, bool issued, string? outcome)
    {
        using var capture = new Capture();
        var context = new DefaultHttpContext();
        if (issued) AccessEvents.MarkSignIn(context);
        AccessEvents.Log.Observe(context,operation,status,"complete");
        capture.Check(operation,status,outcome);
    }

    [Theory]
    [InlineData("cancelled",0)]
    [InlineData("timeout",0)]
    [InlineData("faulted",0)]
    [InlineData("faulted",302)]
    [InlineData("cancelled",302)]
    public async Task InterruptedCallbackCannotClaimSignIn(string end, int status)
    {
        using var capture = new Capture();
        await using var app = DemoServer.Build(0);
        app.MeasureRequests("accounts","/auth/google/callback",AccessEvents.Log);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Run(async context =>
        {
            AccessEvents.MarkSignIn(context);
            context.Response.StatusCode = 302;
            if (status != 0)
            {
                await context.Response.WriteAsync("ok",context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(8),context.RequestAborted);
            if (end == "timeout") throw new TimeoutException("example");
            throw new InvalidOperationException("example");
        });
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var response = client.GetAsync("/auth/google/callback?code=fixture",HttpCompletionOption.ResponseHeadersRead,stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5),Cancel);
        using var started = status == 0 ? null : await response.WaitAsync(TimeSpan.FromSeconds(5),Cancel);
        if (started != null) Assert.Equal(302,(int)started.StatusCode);
        capture.CheckAll();
        if (end == "cancelled")
        {
            if (started == null)
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
            }
            else
            {
                started.Dispose();
                client.Dispose();
            }
        }
        else
        {
            release.SetResult();
            if (started == null)
            {
                using var rejected = await response;
                Assert.Equal(500,(int)rejected.StatusCode);
            }
        }
        await app.StopAsync(Cancel);
        capture.Check("google_callback",status,end);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListenerFailurePreservesDenialAndRequestMetrics(bool fail)
    {
        using var capture = new Capture(fail);
        var host = new AccountHost("Host=127.0.0.1;Port=1;Pooling=false",googleEnabled:false);
        using var probe = new HttpProbe(host.Meters);
        await using (host)
        {
            using var client = await host.Client();
            using var result = await client.GetAsync("me",Cancel);
            Assert.Equal(401,(int)result.StatusCode);
            Assert.False(result.Headers.Contains("Set-Cookie"));
            ResponseTests.Headers(result);
        }
        capture.Check("member",401,"denied");
        probe.Check("accounts","member",401);
    }

    [Theory]
    [InlineData("before",false)]
    [InlineData("before",true)]
    [InlineData("during",false)]
    [InlineData("during",true)]
    [InlineData("after",false)]
    [InlineData("after",true)]
    [InlineData("replace",false)]
    [InlineData("replace",true)]
    public async Task AccessObservationStartsWithTheRequest(string stage, bool metrics)
    {
        var enabled = stage is "before" or "replace";
        Capture? listener = enabled ? new Capture() : null;
        var initial = listener;
        await using var app = DemoServer.Build(0);
        using var probe = metrics ? new HttpProbe(
            app.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()) : null;
        app.MeasureRequests("accounts","/auth/google/callback",AccessEvents.Log);
        var entered = false;
        var marked = false;
        app.Run(context =>
        {
            entered = AccessEvents.Log.IsEnabled();
            if (stage == "replace") listener!.Dispose();
            if (stage == "during") listener = new Capture();
            marked = AccessEvents.Log.IsEnabled();
            AccessEvents.MarkSignIn(context);
            if (stage is "after" or "replace") listener = new Capture();
            context.Response.StatusCode = 302;
            return Task.CompletedTask;
        });
        try
        {
            await app.StartAsync(Cancel);
            using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
            using var response = await client.GetAsync("/auth/google/callback",Cancel);
            Assert.Equal(302,(int)response.StatusCode);
            await app.StopAsync(Cancel);
            Assert.Equal(enabled,entered);
            Assert.Equal(stage is "before" or "during",marked);
            if (stage == "replace") initial!.CheckAll();
            listener!.Check("google_callback",302,enabled ? "signed_in" : null);
            probe?.Check("accounts","google_callback",302);
        }
        finally
        {
            listener?.Dispose();
        }
    }
}

// The listener also observes requests from other hosts in this process.
[Collection(typeof(AccountDiagnostics))]
public sealed partial class CatalogTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task CallbackOutcomeMatchesTheNextSession(bool fail, bool rejected)
    {
        using var capture = new AccessEventTests.Capture(fail);
        var host = new AccountHost(fixture.Connection(await Published(),"test_account"));
        await using (host)
        {
            using var client = await host.Client();
            var callback = await host.GoogleRedirect(client,"361",rejected ? "state" : "");
            await Request(client,HttpMethod.Get,"me",401);
            using var response = await client.GetAsync(callback,Cancel);
            ResponseTests.Headers(response);
            Assert.Equal(rejected ? 401 : 302,(int)response.StatusCode);
            Assert.Equal(!rejected,IssuedCookie(response));
            if (!rejected) Assert.Equal("/api/v1/me",response.Headers.Location?.OriginalString);
            var member = await Request(client,HttpMethod.Get,"me",rejected ? 401 : 200);
            if (!rejected) Assert.Equal("free",(string?)member!["plan"]);
        }
        if (rejected)
            capture.CheckAll(("google",302,"redirect"),("member",401,"denied"),
                ("google_callback",401,"denied"),("member",401,"denied"));
        else
            capture.CheckAll(("google",302,"redirect"),("member",401,"denied"),("google_callback",302,"signed_in"));
    }

    private static bool IssuedCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie",out var cookies) &&
        cookies.Any(value => value.StartsWith("__Host-session=",StringComparison.Ordinal) &&
            !value.StartsWith("__Host-session=;",StringComparison.Ordinal));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FactorChallengeDoesNotSignalSignIn(bool google) => CheckFactor(google, fail: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ListenerFailurePreservesFactorChallenge(bool google) => CheckFactor(google, fail: true);

    private async Task CheckFactor(bool google, bool fail)
    {
        var db = await Published();
        using var provider = new LocalAccess();
        var host = new AccountHost(fixture.Connection(db,"test_account"),configure:provider.Configure);
        var credentials = new { identifier = "listener", password = Pass };
        using var capture = new AccessEventTests.Capture(fail);
        await using (host)
        {
            using var first = await host.Client();
            first.DefaultRequestHeaders.Add("Sec-CH-UA-Mobile","?1");
            if (google) await SignIn(host,first,"362");
            else
            {
                await Signup(first,provider);
                using var login = await Post(first,"/auth/login",credentials,204);
                Assert.True(IssuedCookie(login));
                await Request(first,HttpMethod.Get,"me",200);
            }
            await RefreshToken(first);
            using var start = await Post(first,"authenticator/setup",new {},200);
            var setup = await start.Content.ReadFromJsonAsync<JsonNode>(Cancel);
            var uri = (string)setup!["uri"]!;
            using var enroll = await Post(first,"authenticator/confirm",
                new { enrollment = (string)setup["enrollment"]!, code = Code(uri,provider.Clock.Now) },200);
            using var second = await host.Client();
            await RefreshToken(second);
            using var challenge = google ? await host.Login(second,"362") :
                await Post(second,"/auth/login",credentials,202);
            Assert.Equal(202,(int)challenge.StatusCode);
            Assert.False(IssuedCookie(challenge));
            await Request(second,HttpMethod.Get,"me",401);
            provider.Clock.Now = provider.Clock.Now.AddSeconds(30);
            using var completed = await Post(second,"/auth/factor",new { code = Code(uri,provider.Clock.Now) },204);
            Assert.True(IssuedCookie(completed));
            await Request(second,HttpMethod.Get,"me",200);
            await Request(first,HttpMethod.Get,"me",200);
            foreach (var browser in new[] { first,second })
            {
                var sessions = (await SessionsPage(browser))["items"]!.AsArray();
                Assert.Equal(2,sessions.Count);
                var mobile = Assert.Single(sessions,s => (bool?)s!["mobile"] == true)!;
                var other = Assert.Single(sessions,s => s!["mobile"] == null)!;
                Assert.Equal(browser == first,(bool)mobile["current"]!);
                Assert.Equal(browser == second,(bool)other["current"]!);
            }
        }
        if (google)
            capture.CheckAll(("google",302,"redirect"),("google_callback",302,"signed_in"),("confirm",200,"enrolled"),
                ("google",302,"redirect"),("google_callback",202,"factor_required"),("member",401,"denied"),
                ("factor",204,"signed_in"));
        else
            capture.CheckAll(("register",202,"accepted"),("verify_email",204,"verified"),("password",204,"signed_in"),
                ("confirm",200,"enrolled"),("password",202,"factor_required"),("member",401,"denied"),
                ("factor",204,"signed_in"));
    }
}
