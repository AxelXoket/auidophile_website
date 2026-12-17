using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Ingestion;
using Catalog.PublicApi;
using Npgsql;
using Xunit;
using static Catalog.Publication.PostgresPublisher;
using static Catalog.Tests.DatabaseFixture;
using static FeedFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const Usage FeedRights = Usage.Read | Usage.Store | Usage.Display | Usage.Search | Usage.Commercial;
    private static DateTimeOffset FeedTime => DateTimeOffset.UtcNow.AddMinutes(-5);

    private sealed class RefreshDb(DatabaseFixture fixture, string database, Action? opened = null) : IAsyncDisposable
    {
        public const int Limit = 4;
        public readonly NpgsqlDataSource Collector = CreateSource(fixture.Connection(database, "test_ingestion"), opened);
        public readonly NpgsqlDataSource Publisher = CreateSource(fixture.Connection(database, "test_projection"), opened);
        public readonly NpgsqlDataSource Reader = CreateSource(fixture.Connection(database, "test_reader"), opened);

        private static NpgsqlDataSource CreateSource(string connection, Action? opened)
        {
            var builder = new NpgsqlDataSourceBuilder(connection);
            builder.ConnectionStringBuilder.Pooling = true;
            builder.ConnectionStringBuilder.MaxPoolSize = Limit;
            if (opened is not null)
                builder.UsePhysicalConnectionInitializer(_ => opened(), _ =>
                {
                    opened();
                    return Task.CompletedTask;
                });
            return builder.Build();
        }

        public FeedQueue Queue => new(Collector);
        public Task<string> Publish() => ApplyNextAsync(Publisher, Cancel);
        public Task<Snapshot> Read() => new PostgresCatalog(Reader).ReadAsync(Cancel);

        public async Task Grant(string source, long version, Usage usage)
        {
            await using var rights = await fixture.Connect(database, "test_rights");
            await ChangeGrantAsync(rights, source, new(version, usage, DateTimeOffset.UtcNow.AddHours(1)), Cancel);
        }

        public async Task Register(string source, bool maker, string? root = null, Usage rights = FeedRights | Usage.History)
        {
            await Grant(source, 1, rights);
            await using var admin = await fixture.Connect(database);
            var initiallyDue = await Scalar(admin, $"""
                INSERT INTO ingestion.feed(source,grant_version,endpoint,root_key,evidence_ref,
                    manufacturer,brand,market,ship_to,currency)
                VALUES ('{source}',1,'{Source(source).Endpoint}','{root ?? source}','test',
                    {maker},'Sample','DE','FR','EUR')
                RETURNING next_at = transaction_timestamp() AND lease IS NULL AND lease_end IS NULL
                """);
            Assert.Equal(true, initiallyDue);
            await Due(admin, source);
        }

        public async Task<string> Receive(string source, JsonObject document, string tag = "\"v1\"")
        {
            using var http = new HttpClient(new Transport(request =>
            {
                Assert.Equal(Source(source).Endpoint, request.RequestUri!.AbsoluteUri);
                return Response(document, tag);
            }));
            return await Queue.CollectNext(new FeedClient(http, TimeProvider.System), Cancel);
        }

        public async Task Import(string source, JsonObject document)
        {
            Assert.Equal("queued", await Receive(source, document));
            Assert.Equal("published", await Publish());
        }

        public async ValueTask DisposeAsync()
        {
            await Collector.DisposeAsync();
            await Publisher.DisposeAsync();
            await Reader.DisposeAsync();
        }
    }

    // Ready fixtures share one past instant. Ties use the queue's source order even across clock adjustments.
    private static Task Due(NpgsqlConnection admin, string source) =>
        Execute(admin, $"UPDATE ingestion.feed SET next_at = timestamptz 'epoch' WHERE source = '{source}'");

    [Fact]
    public async Task FeedSessionsStayIsolatedAndReusable()
    {
        var db = await Published();
        var opens = 0;
        await using var feeds = new RefreshDb(fixture, db, () => Interlocked.Increment(ref opens));
        async Task<int> Session(NpgsqlDataSource source, string role)
        {
            await using var connection = await source.OpenConnectionAsync(Cancel);
            Assert.Equal(role, await Scalar(connection, "SELECT current_user"));
            Assert.Equal(db, await Scalar(connection, "SELECT current_database()"));
            Assert.NotEqual("feed-probe", await Scalar(connection, "SHOW application_name"));
            await Execute(connection, "SET application_name = 'feed-probe'");
            return connection.ProcessID;
        }

        async Task<int[]> Sessions() =>
        [
            await Session(feeds.Collector, "test_ingestion"),
            await Session(feeds.Publisher, "test_projection"),
            await Session(feeds.Reader, "test_reader")
        ];

        var before = await Sessions();
        Assert.Distinct(before);
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(FeedTime, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(FeedTime));
        Assert.Contains((await feeds.Read()).Variants, v => v.Id == Id);
        var after = await Sessions();
        Assert.Equal(before.Length, opens);
        Assert.Equal(before, after);

        var busy = new List<NpgsqlConnection>();
        try
        {
            for (var i = 0; i < RefreshDb.Limit; i++)
                busy.Add(await feeds.Publisher.OpenConnectionAsync(Cancel));
            Assert.Distinct(busy.Select(c => c.ProcessID));
            var next = feeds.Publisher.OpenConnectionAsync(Cancel);
            var released = busy[0].ProcessID;
            await busy[0].CloseAsync();
            await using var resumed = await next;
            Assert.Equal(released, resumed.ProcessID);
            Assert.Equal(before.Length + RefreshDb.Limit - 1, opens);
        }
        finally
        {
            foreach (var connection in busy) await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task VerifiedDiscoveryAndImmediateWithdrawal()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        var time = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(time, null));
        Assert.DoesNotContain((await feeds.Read()).Variants, v => v.Id == Id);
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(time));
        await using var api = DemoServer.Create(0, TimeProvider.System, database: feeds.Reader);
        await api.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(api.Urls.Single()));
        const string query = "?lang=en&market=DE&shipTo=FR&currency=EUR";
        async Task<JsonNode> Get(string route) =>
            (await client.GetFromJsonAsync<JsonNode>(route + query, Cancel))!["data"]!;
        var product = "products/" + Id;
        Assert.Equal(515, (decimal)(await Get(product))["lowestTotal"]!);
        var offer = Assert.Single((await Get(product + "/offers")).AsArray());
        Assert.Equal("https://shop.example/item", (string?)offer!["quote"]!["url"]);
        Assert.Single((await Get(product + "/price-history")).AsArray());
        Assert.Single((await Get("products")).AsArray(), v => (string?)v!["variant"]!["id"] == Id);
        var match = await client.GetFromJsonAsync<JsonNode>("search" + query + "&q=Aurora", Cancel);
        Assert.Single(match!["data"]!.AsArray());
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var member = await host.Client();
        var login = await SignIn(host, member, "120");
        await Request(member, HttpMethod.Put, "collection/" + Id, 204, login.Token);
        await feeds.Grant("maker", 2, Usage.None);
        foreach (var path in new[] { product, product + "/offers", product + "/price-history" })
        {
            using var response = await client.GetAsync(path + query, Cancel);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.DoesNotContain("Sample", (await Get("filters")).ToJsonString());
        Assert.DoesNotContain(Id, (await Get("products")).ToJsonString());
        var search = await client.GetFromJsonAsync<JsonNode>("search" + query + "&q=Aurora", Cancel);
        Assert.Empty(search!["data"]!.AsArray());
        using var compare = await client.PostAsJsonAsync("comparisons" + query,
            new { ids = new[] { "ananda-stealth", Id } }, Cancel);
        Assert.Equal(HttpStatusCode.NotFound, compare.StatusCode);
        var item = Assert.Single((await Request(member, HttpMethod.Get, "collection", 200))!.AsArray());
        Assert.False((bool)item!["available"]!);
        Assert.Equal("ananda-stealth", (string?)(await Get("products/ananda-stealth"))["variant"]!["id"]);
        await feeds.Grant("maker", 3, FeedRights);
        Assert.DoesNotContain((await feeds.Read()).Variants, v => v.Id == Id);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("copy")]
    [InlineData("repacked")]
    [InlineData("manufacturer")]
    [InlineData("variant")]
    [InlineData("mpn")]
    public async Task AmbiguousEvidenceIsNotPublished(string reason)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        var time = FeedTime;
        await feeds.Register("maker", reason != "manufacturer");
        await feeds.Import("maker", List(time, null));
        await feeds.Register("shop", false, reason == "root" ? "maker" : "shop");
        var other = List(time, reason is "copy" or "repacked" ? null : 500);
        if (reason == "repacked") other["name"] = "Mirrored list";
        if (reason == "variant") Product(other)["model"] = "Aurora 1 SE";
        if (reason == "mpn") Product(other)["mpn"] = "A2";
        await feeds.Import("shop", other);
        var snapshot = await feeds.Read();
        Assert.Empty(snapshot.Variants);
        Assert.Empty(snapshot.Listings);
        await using var admin = await fixture.Connect(db);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.price_sample"));
    }

    [Fact]
    public async Task MirrorsCannotCombineIntoIndependentProof()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        var time = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(time, null));
        await feeds.Register("shop", false, "maker");
        await feeds.Import("shop", List(time));
        await feeds.Register("mirror", false);
        await feeds.Import("mirror", List(time, null));
        Assert.Empty((await feeds.Read()).Variants);
    }

    [Theory]
    [InlineData("url")]
    [InlineData("amount")]
    [InlineData("time")]
    public async Task InvalidStagedOfferCannotBreakApi(string field)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        var time = field == "time" ? FeedTime.AddDays(-2) : FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(time, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(time));
        await using var admin = await fixture.Connect(db);
        await Due(admin, "shop");
        var lease = Assert.IsType<FeedLease>(await feeds.Queue.Acquire(Cancel));
        var document = JsonSerializer.SerializeToNode(ProductFeed.Parse(Bytes(List(FeedTime.AddMinutes(1))),
            lease.Feed, DateTimeOffset.UtcNow))!;
        var quote = document["Items"]![0]!["Quote"]!;
        if (field == "time") quote["ObservedAt"] = time.ToString("yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture) + "T24:00:00Z";
        else if (field == "url") quote["Url"] = "https://other.example/item";
        else quote["Price"] = "10";
        await using var command = feeds.Collector.CreateCommand(
            "SELECT ingestion.complete('shop', $1, 1, 'received', 0, null, $2::jsonb)");
        command.Parameters.AddWithValue(lease.Token);
        command.Parameters.AddWithValue(document.ToJsonString());
        Assert.Equal("queued", await command.ExecuteScalarAsync(Cancel));
        Assert.Equal("rejected", await feeds.Publish());
        Assert.Equal(500, (await feeds.Read()).Listings.Single().Quote.Price);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task RemovedQuoteCannotRollBack(int minutes)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        var time = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(time, null));
        await feeds.Register("shop", false, rights: FeedRights);
        await feeds.Import("shop", List(time));
        await Due(admin, "shop");
        await feeds.Import("shop", List(time.AddMinutes(1), null));
        await Due(admin, "shop");
        var late = List(time.AddMinutes(2), 1);
        Product(late)["offers"]!["dateModified"] = Product(List(time.AddMinutes(minutes)))["offers"]!["dateModified"]!.DeepClone();
        Assert.Equal("queued", await feeds.Receive("shop", late));
        Assert.Equal("rejected", await feeds.Publish());
        Assert.Empty((await feeds.Read()).Listings);
        Assert.Empty((await feeds.Read()).History);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TemporaryErrorsNeverEraseEvidence(HttpStatusCode status)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(FeedTime));
        await Due(admin, "shop");
        using var http = new HttpClient(new Transport(_ => new HttpResponseMessage(status)
        {
            Headers = { CacheControl = new() { NoStore = true }, RetryAfter = new(TimeSpan.FromHours(1)) }
        }));
        Assert.Equal("busy", await feeds.Queue.CollectNext(new FeedClient(http, TimeProvider.System), Cancel));
        Assert.True((bool)(await Scalar(admin, "SELECT next_at > now() + interval '59 minutes' FROM ingestion.feed"))!);
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM projection.claim"));
    }

    [Fact]
    public async Task ExpiryBeforePublicationDoesNotLockClaims()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var monitor = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        var time = FeedTime;
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(time));
        await Due(admin, "shop");
        Assert.Equal("queued", await feeds.Receive("shop", List(time.AddMinutes(1), 490)));
        await using var tx = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin, "SELECT source FROM ingestion.feed FOR UPDATE");
        var publish = Scalar(writer, "SELECT projection.apply_next()");
        await WaitForBlock(monitor, admin, writer);
        await Execute(admin, "SELECT id FROM projection.claim FOR UPDATE NOWAIT");
        await Execute(admin, "UPDATE rights.source SET expires_at = now(); SELECT * FROM ingestion.acquire()");
        await tx.CommitAsync(Cancel);
        Assert.Equal("stale", await publish);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM ingestion.outbox"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidCacheReplyDoesNotRenewEvidence(bool withdraw)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        var time = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(time, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(time));
        await Execute(admin, "UPDATE ingestion.feed SET checked_at = now() - interval '3 days' WHERE source = 'shop'");
        await Due(admin, "shop");
        using var http = new HttpClient(new Transport(_ => new HttpResponseMessage(HttpStatusCode.NotModified)
        {
            Headers = { ETag = new(withdraw ? "\"v1\"" : "\"v2\""), CacheControl = new() { NoStore = withdraw } }
        }));
        Assert.Equal(withdraw ? "withdrawn" : "invalid",
            await feeds.Queue.CollectNext(new FeedClient(http, TimeProvider.System), Cancel));
        Assert.Empty((await feeds.Read()).Variants);
        if (withdraw)
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.claim WHERE source = 'shop'"));
    }

    [Fact]
    public async Task SourceIsolationAndPriceHistory()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        var time = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(time, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(time));
        var old = await feeds.Read();
        await Due(admin, "shop");
        using var http = new HttpClient(new Transport(request =>
        {
            Assert.Equal("\"v1\"", request.Headers.IfNoneMatch.Single().Tag);
            return new(HttpStatusCode.NotModified);
        }));
        Assert.Equal("unchanged", await feeds.Queue.CollectNext(new FeedClient(http, TimeProvider.System), Cancel));
        Assert.Equal(old.Listings.Single(), (await feeds.Read()).Listings.Single());
        await Due(admin, "shop");
        Assert.Equal("unchanged", await feeds.Receive("shop", List(time)));
        await Due(admin, "shop");
        Assert.Equal("conflict", await feeds.Receive("shop", List(time, 2)));
        await Due(admin, "shop");
        Assert.Equal("older", await feeds.Receive("shop", List(time.AddMinutes(-1), 2)));
        await Due(admin, "shop");
        var partial = List(time.AddMinutes(1), 2);
        partial["numberOfItems"] = 2;
        Assert.Equal("invalid", await feeds.Receive("shop", partial));
        Assert.Equal(old.PublicationVersion, (await feeds.Read()).PublicationVersion);
        await Due(admin, "shop");
        await feeds.Import("shop", List(time.AddMinutes(1), 480));
        var current = await feeds.Read();
        Assert.Equal(480, current.Listings.Single().Quote.Price);
        Assert.Equal(2, current.History.Length);
        await Due(admin, "shop");
        var regression = List(time.AddMinutes(2), 1);
        Product(regression)["offers"]!["dateModified"] = Product(List(time))["offers"]!["dateModified"]!.DeepClone();
        Assert.Equal("queued", await feeds.Receive("shop", regression));
        Assert.Equal("rejected", await feeds.Publish());
        Assert.Equal(current.Listings.Single(), (await feeds.Read()).Listings.Single());
        await feeds.Register("other", false, rights: FeedRights);
        await feeds.Import("other", List(time, 400, "other"));
        current = await feeds.Read();
        Assert.Equal(2, current.Listings.Length);
        Assert.DoesNotContain(current.History, row => row.Source == "other");
        await Due(admin, "other");
        var conflict = List(time.AddMinutes(1), 395, "other");
        Product(conflict)["model"] = "Aurora 2";
        await feeds.Import("other", conflict);
        Assert.Empty((await feeds.Read()).Variants);
        await feeds.Grant("other", 2, Usage.None);
        Assert.Single((await feeds.Read()).Variants);
        await Execute(admin, "UPDATE rights.source SET expires_at = now() WHERE source = 'shop'");
        Assert.Empty((await feeds.Read()).Listings);
        Assert.Null(await feeds.Queue.Acquire(Cancel));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.price_sample"));
    }

    [Fact]
    public async Task IdenticalResponseUpdatesTheConditionalRequestTag()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await feeds.Register("shop", false);
        var document = List(FeedTime);
        await feeds.Import("shop", document);
        await Due(admin, "shop");
        Assert.Equal("unchanged", await feeds.Receive("shop", document, "\"v2\""));
        await Due(admin, "shop");
        using var http = new HttpClient(new Transport(request =>
        {
            Assert.Equal("\"v2\"", request.Headers.IfNoneMatch.Single().Tag);
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        }));
        Assert.Equal("unchanged", await feeds.Queue.CollectNext(new FeedClient(http, TimeProvider.System), Cancel));
        Assert.Equal("\"v2\"", await Scalar(admin, "SELECT etag FROM ingestion.feed"));
        Assert.Equal(1L, await Scalar(admin, "SELECT published FROM ingestion.feed"));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM ingestion.outbox"));
    }

    [Fact]
    public async Task LeasesAndBackoffSurviveRestart()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await feeds.Register("shop", false);
        var job = Assert.IsType<FeedLease>(await feeds.Queue.Acquire(Cancel));
        Assert.Null(await feeds.Queue.Acquire(Cancel));
        var due = await Scalar(admin, "SELECT next_at FROM ingestion.feed");
        await Execute(admin, "UPDATE ingestion.feed SET lease_end = clock_timestamp() - interval '1 minute'");
        Assert.Equal("stale", await feeds.Queue.Complete(job, new("timeout"), Cancel));
        Assert.Equal(due, await Scalar(admin, "SELECT next_at FROM ingestion.feed"));
        await using var restarted = new RefreshDb(fixture, db);
        await using (var held = await admin.BeginTransactionAsync(Cancel))
        {
            await Execute(admin, "SELECT 1 FROM ingestion.feed FOR UPDATE");
            Assert.Null(await restarted.Queue.Acquire(Cancel));
            await held.RollbackAsync(Cancel);
        }
        var next = Assert.IsType<FeedLease>(await restarted.Queue.Acquire(Cancel));
        Assert.NotEqual(job.Token, next.Token);
        Assert.Equal("stale", await feeds.Queue.Complete(job, new("timeout"), Cancel));
        Assert.Equal("busy", await restarted.Queue.Complete(next, new("busy", RetrySeconds: 3600), Cancel));
        Assert.True((bool)(await Scalar(admin, "SELECT next_at > now() + interval '59 minutes' FROM ingestion.feed"))!);
        Assert.Null(await feeds.Queue.Acquire(Cancel));
        await feeds.Register("maker", true);
        var other = Assert.IsType<FeedLease>(await feeds.Queue.Acquire(Cancel));
        await feeds.Grant("maker", 2, Usage.None);
        Assert.Equal("stale", await feeds.Queue.Complete(other, new("invalid"), Cancel));
        await feeds.Register("unlicensed", true, rights: FeedRights & ~Usage.Store);
        Assert.Null(await feeds.Queue.Acquire(Cancel));
    }

    [Fact]
    public async Task PublicationIsAtomicAndOrdered()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await feeds.Register("maker", true);
        Assert.Equal("queued", await feeds.Receive("maker", List(FeedTime, null)));
        await Execute(admin, "UPDATE ingestion.outbox SET revision = 2");
        Assert.Equal("idle", await feeds.Publish());
        await Execute(admin, "UPDATE ingestion.outbox SET revision = 1");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using (var tx = await writer.BeginTransactionAsync(Cancel))
        {
            Assert.Equal("published", await Scalar(writer, "SELECT projection.apply_next()"));
            Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM ingestion.outbox"));
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.claim"));
            await tx.RollbackAsync(Cancel);
        }
        await using var restarted = new RefreshDb(fixture, db);
        var results = await Task.WhenAll(feeds.Publish(), restarted.Publish());
        Assert.Single(results, status => status == "published");
        Assert.Equal(1L, (await feeds.Read()).PublicationVersion);
        Assert.Equal("idle", await feeds.Publish());
        await feeds.Register("shop", false);
        Assert.Equal("queued", await feeds.Receive("shop", List(FeedTime)));
        await feeds.Grant("shop", 2, Usage.None);
        Assert.Equal("idle", await feeds.Publish());
        Assert.Empty((await feeds.Read()).Variants);
    }

    [Fact]
    public async Task RefreshRolesAreSeparated()
    {
        var db = await fixture.CreateDatabase();
        await using var collector = await fixture.Connect(db, "test_ingestion");
        await using var reader = await fixture.Connect(db, "test_reader");
        await using var writer = await fixture.Connect(db, "test_projection");
        foreach (var connection in new[] { collector, reader, writer })
            foreach (var table in new[] { "ingestion.feed", "ingestion.outbox", "projection.claim", "projection.price_sample" })
                await Denied("42501", () => Scalar(connection, $"SELECT * FROM {table}"));
        await Denied("42501", () => Scalar(reader, "SELECT * FROM read_model.curated"));
        await Denied("42501", () => Scalar(reader, "SELECT * FROM ingestion.acquire()"));
        await Denied("42501", () => Scalar(collector, "SELECT projection.apply_next()"));
        await Denied("42501", () => Scalar(writer, "SELECT * FROM ingestion.acquire()"));
    }
}
