using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using Catalog.PublicApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Catalog.Tests;

internal sealed class HttpProbe : IDisposable
{
    private readonly MeterListener listener = new();
    private readonly ConcurrentQueue<(Instrument Instrument, double Value, KeyValuePair<string,object?>[] Tags)> samples = new();

    internal HttpProbe(IMeterFactory factory)
    {
        listener.InstrumentPublished = (instrument, receiver) =>
        {
            if (instrument.Meter.Name == "Catalog.Http" && ReferenceEquals(instrument.Meter.Scope, factory))
                receiver.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((i,n,tags,_) => samples.Enqueue((i,n,tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((i,n,tags,_) => samples.Enqueue((i,n,tags.ToArray())));
        listener.Start();
    }

    public void Dispose() => listener.Dispose();

    internal void Empty() => Assert.Empty(samples);

    internal double Check(string service, string operation, int status, string state = "complete")
    {
        return CheckAll(service, (operation,status,state)).Single();
    }

    internal double[] CheckAll(string service, params (string Operation, int Status, string State)[] expected)
    {
        var grouped = samples.ToArray().ToLookup(e =>
        {
            Assert.Equal(4, e.Tags.Length);
            var tags = e.Tags.ToDictionary();
            Assert.Equal(service,tags.GetValueOrDefault("service"));
            return (Assert.IsType<string>(tags.GetValueOrDefault("operation")),
                Assert.IsType<int>(tags.GetValueOrDefault("status")),
                Assert.IsType<string>(tags.GetValueOrDefault("state")));
        });
        Assert.Equal(2*expected.Length, samples.Count);
        Assert.Equal(expected.Length, grouped.Count);
        return expected.Select(Verify).ToArray();

        double Verify((string Operation, int Status, string State) key)
        {
            var events = grouped[key].ToArray();
            Assert.Equal(2, events.Length);
            var count = Assert.Single(events, e => e.Instrument.Name == "catalog.http.requests");
            Assert.IsType<Counter<long>>(count.Instrument);
            Assert.Equal(1, count.Value);
            var duration = Assert.Single(events, e => e.Instrument.Name == "catalog.http.duration");
            var histogram = Assert.IsType<Histogram<double>>(duration.Instrument);
            Assert.Equal("s", histogram.Unit);
            var bounds = histogram.Advice!.HistogramBucketBoundaries!;
            Assert.Contains(0.3, bounds);
            Assert.True(bounds.Any(x => x < 0.3) && bounds.Any(x => x > 0.3));
            Assert.True(double.IsFinite(duration.Value) && duration.Value >= 0);
            return duration.Value;
        }
    }
}

public sealed class HttpMetricTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("ok",200,"products")]
    [InlineData("bad",422,"products")]
    [InlineData("unavailable",503,"products")]
    [InlineData("fault",500,"products")]
    [InlineData("missing-one",404,"other")]
    [InlineData("missing-two",404,"other")]
    [InlineData("callback",404,"other")]
    [InlineData("search",422,"search")]
    [InlineData("comparisons",422,"compare")]
    [InlineData("media-type",415,"compare")]
    [InlineData("detail",422,"detail")]
    [InlineData("offers",422,"offers")]
    [InlineData("prices",422,"prices")]
    [InlineData("measurements",422,"measurements")]
    [InlineData("photo",200,"photo")]
    public async Task CatalogRecordsOnlyBoundedResults(string route,int status,string operation)
    {
        var photos = DemoServer.LoadPhotos();
        await using var app = route is "unavailable" or "fault" ? DemoServer.Build(0)
            : DemoServer.Create(0,TimeProvider.System,photos:photos);
        if (route == "unavailable")
            app.MapCatalog((_,_) => throw new TimeoutException("private-detail"),TimeProvider.System,() => null);
        if (route == "fault")
            app.MapCatalog((_,_) => throw new InvalidOperationException("private-detail"),TimeProvider.System,() => null);
        using var probe = new HttpProbe(app.Services.GetRequiredService<IMeterFactory>());
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var path = route switch
        {
            "bad" => "products?lang=private-field",
            "photo" => photos["airpods-pro-3"].Info.Url,
            "callback" => "/auth/google/callback",
            "search" or "comparisons" => route,
            "media-type" => "comparisons?lang=en&market=DE&shipTo=FR&currency=EUR",
            "detail" => "products/private-id",
            "offers" or "measurements" => "products/private-id/"+route,
            "prices" => "products/private-id/price-history",
            "missing-one" or "missing-two" => "/private/" + route + "?q=private-data",
            _ => "products?lang=en&market=DE&shipTo=FR&currency=EUR"
        };
        using var response = route is "comparisons" or "media-type" ? await client.PostAsync(path,null,Cancel)
            : await client.GetAsync(path,Cancel);
        Assert.Equal(status,(int)response.StatusCode);
        ResponseTests.Headers(response);
        await app.StopAsync(Cancel);
        probe.Check("catalog",operation,status);
    }

    [Theory]
    [InlineData("guest",401,"member")]
    [InlineData("callback",404,"other")]
    [InlineData("logout",401,"logout")]
    [InlineData("erase",401,"erase")]
    [InlineData("sessions",401,"sessions")]
    [InlineData("messages",401,"assistant")]
    [InlineData("research",401,"research")]
    [InlineData("events",401,"events")]
    [InlineData("session",200,"session")]
    [InlineData("origin",400,"session")]
    [InlineData("password-a",403,"password")]
    [InlineData("password-b",403,"password")]
    [InlineData("factor",403,"factor")]
    [InlineData("signup",403,"register")]
    [InlineData("verify",403,"verify_email")]
    [InlineData("provider",503,"google")]
    [InlineData("setup",401,"setup")]
    [InlineData("confirm",401,"confirm")]
    [InlineData("close",401,"logout_all")]
    public async Task AccountRecordsNoRequestValues(string scenario,int status,string operation)
    {
        var app = new AccountHost("Host=127.0.0.1;Port=1;Pooling=false",googleEnabled:false);
        using var probe = new HttpProbe(app.Meters);
        await using (app)
        {
            using var client = await app.Client();
            if (scenario == "origin") client.DefaultRequestHeaders.Host = "private.invalid";
            client.DefaultRequestHeaders.Add("X-Private-Field",scenario);
            using var response = await (scenario switch
            {
                "guest" => client.GetAsync("me",Cancel),
                "callback" => client.GetAsync("/auth/google/callback?code=private",Cancel),
                "logout" => client.PostAsync("logout",null,Cancel),
                "erase" => client.DeleteAsync("me",Cancel),
                "sessions" => client.GetAsync("sessions",Cancel),
                "messages" => client.PostAsJsonAsync("assistant/messages",new {},Cancel),
                "research" => client.PostAsJsonAsync("research",new {},Cancel),
                "events" => client.GetAsync("research/00000000-0000-4000-8000-000000000005/events",Cancel),
                "session" or "origin" => client.GetAsync("/auth/session",Cancel),
                "provider" => client.GetAsync("/auth/google",Cancel),
                "close" => client.DeleteAsync("sessions",Cancel),
                "setup" or "confirm" => client.PostAsJsonAsync("authenticator/"+scenario,new {},Cancel),
                "factor" => client.PostAsJsonAsync("/auth/factor",new {},Cancel),
                "signup" => client.PostAsJsonAsync("/auth/register",new {},Cancel),
                "verify" => client.PostAsJsonAsync("/auth/verify-email",new {},Cancel),
                _ => client.PostAsJsonAsync("/auth/login?key="+scenario,new {identifier=scenario,password=scenario},Cancel)
            });
            Assert.Equal(status,(int)response.StatusCode);
            ResponseTests.Headers(response);
        }
        probe.Check("accounts",operation,status);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("faulted")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    public async Task StreamDurationIncludesWorkAfterHeaders(string state)
    {
        await using var app = DemoServer.Create(0,TimeProvider.System);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/events",async (HttpContext http) =>
        {
            http.Response.ContentType = "text/event-stream";
            await http.Response.WriteAsync("ok",http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            try
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(8),http.RequestAborted);
                if (state == "timeout") throw new TimeoutException("private");
                if (state == "faulted") throw new InvalidOperationException("private");
            }
            finally { exited.TrySetResult(); }
        });
        using var probe = new HttpProbe(app.Services.GetRequiredService<IMeterFactory>());
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        using var response = await client.GetAsync("/events?key=private",HttpCompletionOption.ResponseHeadersRead,Cancel);
        Assert.Equal(200,(int)response.StatusCode);
        ResponseTests.Headers(response);
        await using var stream = await response.Content.ReadAsStreamAsync(Cancel);
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix,Cancel);
        Assert.Equal("ok"u8.ToArray(),prefix);
        var start = Stopwatch.GetTimestamp();
        await Task.Delay(40,Cancel);
        var held = Stopwatch.GetElapsedTime(start).TotalSeconds;
        probe.Empty();
        if (state == "cancelled")
        {
            response.Dispose();
            client.Dispose();
        }
        else
        {
            release.SetResult();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            if (state == "complete") Assert.Equal(0,await stream.ReadAsync(prefix,limit.Token));
            else await Assert.ThrowsAnyAsync<IOException>(() => stream.ReadAsync(prefix,limit.Token).AsTask());
        }
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(6),Cancel);
        await app.StopAsync(Cancel);
        Assert.True(probe.Check("catalog","other",200,state) >= held);
    }

    [Fact]
    public async Task OverlappingRequestsKeepSeparateResults()
    {
        await using var app = DemoServer.Create(0,TimeProvider.System);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/held",async (HttpContext http) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5),http.RequestAborted);
            return Results.NoContent();
        });
        using var probe = new HttpProbe(app.Services.GetRequiredService<IMeterFactory>());
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var pending = client.GetAsync("/held",Cancel);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4),Cancel);
        using var second = await client.GetAsync("products",Cancel);
        Assert.Equal(422,(int)second.StatusCode);
        Assert.False(pending.IsCompleted);
        release.SetResult();
        using var first = await pending;
        Assert.Equal(204,(int)first.StatusCode);
        await app.StopAsync(Cancel);
        probe.CheckAll("catalog",("products",422,"complete"),("other",204,"complete"));
    }

    [Fact]
    public async Task SeparateServersHaveIndependentMeasurements()
    {
        await using var a = DemoServer.Create(0,TimeProvider.System);
        await using var b = DemoServer.Create(0,TimeProvider.System);
        using var left = new HttpProbe(a.Services.GetRequiredService<IMeterFactory>());
        using var right = new HttpProbe(b.Services.GetRequiredService<IMeterFactory>());
        await Task.WhenAll(a.StartAsync(Cancel),b.StartAsync(Cancel));
        using var first = LoopbackClient.Create(new Uri(a.Urls.Single()));
        using var second = LoopbackClient.Create(new Uri(b.Urls.Single()));
        var responses = await Task.WhenAll(first.GetAsync("products",Cancel),second.GetAsync("filters",Cancel));
        foreach (var response in responses)
        {
            using (response) Assert.Equal(422,(int)response.StatusCode);
        }
        await Task.WhenAll(a.StopAsync(Cancel),b.StopAsync(Cancel));
        left.Check("catalog","products",422);
        right.Check("catalog","filters",422);
    }

    [Theory]
    [InlineData("return",0,"cancelled")]
    [InlineData("throw",0,"cancelled")]
    [InlineData("empty",200,"complete")]
    [InlineData("fault",500,"complete")]
    [InlineData("timeout",503,"complete")]
    [InlineData("unhandled-timeout",0,"timeout")]
    [InlineData("unhandled-fault",0,"faulted")]
    public async Task BeforeHeadersOnlyCompletedRequestsKeepAStatus(string end,int status,string state)
    {
        // Without the API problem handler, only Kestrel can respond after the exception escapes.
        var unhandled = end.StartsWith("unhandled-",StringComparison.Ordinal);
        await using var app = unhandled ? DemoServer.Build(0) : DemoServer.Create(0,TimeProvider.System);
        if (unhandled) Catalog.Http.ApiMetrics.MeasureRequests(app,"catalog");
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/before",async (HttpContext http) =>
        {
            ready.SetResult(http.Response.HasStarted);
            try
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(8),http.RequestAborted);
                if (end is "fault" or "unhandled-fault") throw new InvalidOperationException("private");
                if (end is "timeout" or "unhandled-timeout") throw new TimeoutException("private");
            }
            catch (OperationCanceledException) when (end == "return" && http.RequestAborted.IsCancellationRequested)
            {
                // A handler may acknowledge cancellation by returning without a body.
            }
            finally { done.TrySetResult(http.Response.HasStarted); }
        });
        using var probe = new HttpProbe(app.Services.GetRequiredService<IMeterFactory>());
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var pending = client.GetAsync("/before",HttpCompletionOption.ResponseHeadersRead,stop.Token);
        Assert.False(await ready.Task.WaitAsync(TimeSpan.FromSeconds(4),Cancel));
        Assert.False(pending.IsCompleted);
        probe.Empty();
        if (state == "cancelled")
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            release.SetResult();
            using var response = await pending;
            Assert.Equal(unhandled ? 500 : status,(int)response.StatusCode);
            if (!unhandled) ResponseTests.Headers(response);
            if (end == "empty" || unhandled) Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancel));
            else Assert.Equal("application/problem+json",response.Content.Headers.ContentType?.MediaType);
        }
        Assert.False(await done.Task.WaitAsync(TimeSpan.FromSeconds(5),Cancel));
        await app.StopAsync(Cancel);
        probe.Check("catalog","other",status,state);
    }
}

public sealed partial class CatalogTests
{
    [Theory]
    [InlineData("",302)]
    [InlineData("state",401)]
    public async Task GoogleActionsHaveSeparateMeasurements(string fault,int status)
    {
        var host = new AccountHost(fixture.Connection(await Published(),"test_account"));
        using var probe = new HttpProbe(host.Meters);
        await using (host)
        {
            using var client = await host.Client();
            using var result = await host.Login(client,"221",fault);
            Assert.Equal(status,(int)result.StatusCode);
            ResponseTests.Headers(result);
        }
        probe.CheckAll("accounts",("google",302,"complete"),("google_callback",status,"complete"));
    }

    [Fact]
    public async Task SeparateResearchOutcomesKeepTheRetryWindow()
    {
        var db = await Published();
        var host = new AccountHost(fixture.Connection(db,"test_account"),2);
        using var probe = new HttpProbe(host.Meters);
        await using (host)
        {
            using var client = await host.Client();
            var auth = await SignIn(host,client,"222");
            await using var admin = await fixture.Connect(db);
            await DatabaseFixture.Execute(admin,ActivateResearch);
            await DatabaseFixture.Execute(admin,"UPDATE billing.policy SET concurrency=1");
            using var accepted = await SubmitJob(client,auth.Token);
            Assert.Equal(202,(int)accepted.StatusCode);
            using var limited = await SubmitJob(client,auth.Token,JobKey+"b");
            Assert.Equal(429,(int)limited.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(60),limited.Headers.RetryAfter?.Delta);
            ResponseTests.Headers(limited);
            await Request(client,HttpMethod.Delete,"sessions",204,auth.Token);
        }
        probe.CheckAll("accounts",("google",302,"complete"),("google_callback",302,"complete"),
            ("member",200,"complete"),("research",202,"complete"),("research",429,"complete"),
            ("logout_all",204,"complete"));
    }

    [Fact]
    public async Task RegistrationAndPasswordMetricsOmitPrivateFields()
    {
        using var provider = new LocalAccess();
        var host = new AccountHost(fixture.Connection(await Published(),"test_account"),configure:provider.Configure);
        using var probe = new HttpProbe(host.Meters);
        await using (host)
        {
            using var client = await host.Client();
            await Signup(client,provider);
            using var denied = await Post(client,"/auth/login",new { identifier="listener",password="different" },401);
            using var login = await Post(client,"/auth/login",new { identifier="listener",password=Pass },204);
        }
        probe.CheckAll("accounts",("session",200,"complete"),("register",202,"complete"),
            ("verify_email",204,"complete"),("password",401,"complete"),("password",204,"complete"));
    }
}
