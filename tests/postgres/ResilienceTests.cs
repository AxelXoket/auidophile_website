using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Ingestion;
using Catalog.Intelligence;
using Catalog.PublicApi;
using Microsoft.AspNetCore.Builder;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static FeedFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static async Task<JsonNode> VerifiedBody(Task<HttpResponseMessage> pending)
    {
        using var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        ResponseTests.Headers(response);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!;
    }

    private static async Task SeedOffers(RefreshDb feeds, DateTimeOffset instant)
    {
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(instant, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(instant));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task ReadersOnlySeeCommittedPricesDuringFeedChanges(int outage)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        var instant = FeedTime;
        await SeedOffers(feeds, instant);
        await using var api = DemoServer.Create(0, TimeProvider.System, database: feeds.Reader);
        await api.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(api.Urls.Single()));
        string[] ids = [Id, "ananda-stealth", "he1000-stealth", "s12-pro", "airpods-pro-3"];
        var compare = "comparisons" + DestinationQuery;
        var filter = "products" + DestinationQuery + "&brand=Sample&form=over-ear&maxTotal=500&inStock=true";
        var product = $"products/{Id}";
        var others = new Dictionary<string, string>();

        async Task<long> Read(decimal total)
        {
            var requests = new[]
            {
                VerifiedBody(client.PostAsJsonAsync(compare, new { ids }, Cancel)),
                VerifiedBody(client.GetAsync(filter, Cancel)),
                VerifiedBody(client.GetAsync(product + DestinationQuery, Cancel))
            };
            var pages = await Task.WhenAll(requests);
            var pair = pages[0]["data"]!.AsArray();
            Assert.Equal(ids, pair.Select(item => (string)item!["variant"]!["id"]!));
            Assert.Equal(total, (decimal)pair[0]!["lowestTotal"]!);
            foreach (var item in pair.Skip(1))
            {
                var key = (string)item!["variant"]!["id"]!;
                if (others.TryGetValue(key, out var saved)) Assert.Equal(saved, item.ToJsonString());
                else others.Add(key, item.ToJsonString());
            }
            Assert.Equal(4, others.Count);
            var results = pages[1]["data"]!.AsArray();
            if (total > 500) Assert.Empty(results);
            else
            {
                var only = Assert.Single(results)!;
                Assert.Equal(Id, (string)only["variant"]!["id"]!);
                Assert.Equal(total, (decimal)only["lowestTotal"]!);
            }
            Assert.Equal(Id, (string)pages[2]["data"]!["variant"]!["id"]!);
            Assert.Equal(total, (decimal)pages[2]["data"]!["lowestTotal"]!);
            return Assert.Single(pages.Select(p => (long)p["publicationVersion"]!).Distinct());
        }

        var first = await Read(515);
        await Due(admin, "shop");
        Assert.Equal("queued", await feeds.Receive("shop", List(instant.AddMinutes(1), 480), "\"v2\""));
        await using (var publisher = await feeds.Publisher.OpenConnectionAsync(Cancel))
        await using (var tx = await publisher.BeginTransactionAsync(Cancel))
        {
            Assert.Equal("published", await Scalar(publisher, "SELECT projection.apply_next()"));
            Assert.Equal(first, await Read(515));
            await tx.CommitAsync(Cancel);
        }
        var published = await Read(495);
        Assert.True(published > first);
        await Due(admin, "shop");
        using var transport = new HttpClient(new Transport(_ => new HttpResponseMessage((HttpStatusCode)outage)
        {
            Headers = { RetryAfter = new(TimeSpan.FromMinutes(10)) }
        }));
        Assert.Equal("busy", await feeds.Queue.CollectNext(new FeedClient(transport, TimeProvider.System), Cancel));
        Assert.Equal(published, await Read(495));

        // Losing the second independent source removes the listing and the feed-only product.
        await feeds.Grant("shop", 2, Usage.None);
        foreach (var route in new[] { product, product + "/offers", product + "/price-history" })
        {
            using var denied = await client.GetAsync(route + DestinationQuery, Cancel);
            Assert.Equal(404, (int)denied.StatusCode);
            ResponseTests.Headers(denied);
            Assert.Equal("application/problem+json", denied.Content.Headers.ContentType?.MediaType);
            Assert.False(denied.Headers.Contains("Link"));
            var problem = await denied.Content.ReadFromJsonAsync<JsonObject>(Cancel);
            Assert.Equal(404, (int)problem!["status"]!);
            Assert.DoesNotContain("shop.example", problem.ToJsonString());
            Assert.All(problem, p => Assert.Contains(p.Key, new[] { "type", "title", "status" }));
        }
        var last = await VerifiedBody(client.GetAsync(filter, Cancel));
        Assert.Empty(last["data"]!.AsArray());
        await api.StopAsync(Cancel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullReaderPoolRecoversWithoutReturningStaleOffers(bool exhaust)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        var instant = FeedTime;
        await SeedOffers(feeds, instant);
        var config = new NpgsqlConnectionStringBuilder(fixture.Connection(db, "test_reader"))
        {
            Pooling = true, MaxPoolSize = 1, Timeout = exhaust ? 1 : 5
        };
        var poolName = Guid.NewGuid().ToString("N");
        await using var source = new NpgsqlDataSourceBuilder(config.ConnectionString) { Name = poolName }.Build();
        await using var api = DemoServer.Create(0, TimeProvider.System, database: source);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Use((http, next) => { reached.TrySetResult(); return next(http); });
        await api.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(api.Urls.Single()));
        var path = "products/" + Id + DestinationQuery;
        await using var held = await source.OpenConnectionAsync(Cancel);
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int waiting = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == "Npgsql" && instrument.Name == "db.client.connection.npgsql.pending_requests")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, delta, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key != "db.client.connection.pool.name" || !Equals(tag.Value, poolName)) continue;
                if (Interlocked.Add(ref waiting, delta) == 1) wait.TrySetResult();
                else if (Volatile.Read(ref waiting) == 0) done.TrySetResult();
            }
        });
        listener.Start();
        var pending = client.GetAsync(path, Cancel);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(4), Cancel);
        await wait.Task.WaitAsync(TimeSpan.FromSeconds(4), Cancel);
        Assert.Equal(1, Volatile.Read(ref waiting));
        Assert.False(pending.IsCompleted);
        if (exhaust)
        {
            using var denied = await pending;
            Assert.Equal(503, (int)denied.StatusCode);
            ResponseTests.Headers(denied);
            Assert.Equal("application/problem+json", denied.Content.Headers.ContentType?.MediaType);
            var problem = await denied.Content.ReadFromJsonAsync<JsonObject>(Cancel);
            Assert.Equal(503, (int)problem!["status"]!);
            Assert.All(problem, p => Assert.Contains(p.Key, new[] { "type", "title", "status" }));
        }
        await Due(admin, "shop");
        await feeds.Import("shop", List(instant.AddMinutes(1), 480));
        if (!exhaust) Assert.Equal(1, Volatile.Read(ref waiting));
        await held.CloseAsync();
        var result = await VerifiedBody(exhaust ? client.GetAsync(path, Cancel) : pending);
        Assert.Equal(495, (decimal)result["data"]!["lowestTotal"]!);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(2), Cancel);
        Assert.Equal(0, Volatile.Read(ref waiting));
        await api.StopAsync(Cancel);
    }

    [Fact]
    public async Task FourStreamsFollowOneJobWithoutSharingAnotherAccountsAccess()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1);
        using var first = await host.Client();
        using var second = await host.Client();
        var a = await SignIn(host, first, "101");
        var b = await SignIn(host, second, "102");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        var job = await CreatedJob(first, a.Token);
        var route = $"research/{job}/events";
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        bound.CancelAfter(TimeSpan.FromSeconds(18));
        var responses = new List<HttpResponseMessage>();
        var streams = new List<StreamReader>();
        async Task ReadStage(StreamReader reader, int sequence, string state)
        {
            Assert.Equal($"id: {job}:{sequence}", await reader.ReadLineAsync(bound.Token));
            Assert.Equal("event: status", await reader.ReadLineAsync(bound.Token));
            var line = await reader.ReadLineAsync(bound.Token);
            Assert.NotNull(line);
            Assert.StartsWith("data: ", line);
            var doc = JsonNode.Parse(line[6..])!;
            Assert.Equal(job, (Guid)doc["id"]!);
            Assert.Equal(sequence, (int)doc["sequence"]!);
            Assert.Equal($"{job}:{sequence}", (string)doc["eventId"]!);
            Assert.Equal(state, (string)doc["data"]!["state"]!);
            Assert.Null(doc["report"]);
            Assert.Equal("", await reader.ReadLineAsync(bound.Token));
        }

        try
        {
            for (int i = 0; i < 4; i++)
            {
                var response = await first.GetAsync(route, HttpCompletionOption.ResponseHeadersRead, bound.Token);
                responses.Add(response);
                Assert.Equal(200, (int)response.StatusCode);
                Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
                ResponseTests.Headers(response);
                var stream = new StreamReader(await response.Content.ReadAsStreamAsync(bound.Token));
                streams.Add(stream);
                await ReadStage(stream, 1, "Created");
                await ReadStage(stream, 2, "Authorized");
                await ReadStage(stream, 3, "Queued");
            }

            var model = new SimulatedResearch("valid", async () =>
            {
                await Task.WhenAll(streams.Select(s => ReadStage(s, 4, "Running")));
                await Request(first, HttpMethod.Get, "me", 200);
                var other = await CreatedJob(second, b.Token);
                Assert.NotEqual(job, other);
                await State(second, other, "Queued", "Reserved");
                foreach (bool resume in new[] { false, true })
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, route);
                    if (resume) request.Headers.Add("Last-Event-ID", $"{job}:3");
                    using var denied = await second.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bound.Token);
                    Assert.Equal(404, (int)denied.StatusCode);
                    ResponseTests.Headers(denied);
                    Assert.Equal("application/problem+json", denied.Content.Headers.ContentType?.MediaType);
                    Assert.DoesNotContain(job.ToString(), await denied.Content.ReadAsStringAsync(bound.Token));
                }
            });
            await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
            Assert.Equal("processed", await new ResearchWorker(data, model).RunOnce(bound.Token));
            await Task.WhenAll(streams.Select(async stream =>
            {
                await ReadStage(stream, 5, "Completed");
                Assert.Equal("", await stream.ReadToEndAsync(bound.Token));
            }));
            Assert.Equal(1, model.Calls);
            var final = await State(first, job, "Completed", "Settled");
            Assert.Equal(12, (long)final["cost"]!["spentMicros"]!);
            Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM billing.reservation"));
            Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM billing.reservation WHERE status='Settled' AND spent=12"));
            Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM billing.reservation WHERE status='Reserved' AND dispatched_at IS NULL"));
        }
        finally
        {
            foreach (var reader in streams) reader.Dispose();
            foreach (var response in responses) response.Dispose();
        }
    }
}
