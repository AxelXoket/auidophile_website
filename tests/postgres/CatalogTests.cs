using System.Text;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Catalog.Publication;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

public sealed partial class CatalogTests : IClassFixture<DatabaseFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;
    private readonly DatabaseFixture fixture;
    private readonly DateTimeOffset Now;
    private readonly Snapshot Seed;
    private Grant Original => Seed.Grants["demo"];

    public CatalogTests(DatabaseFixture fixture) : this(fixture, DateTimeOffset.UtcNow) { }

    private CatalogTests(DatabaseFixture fixture, DateTimeOffset now)
    {
        this.fixture = fixture;
        Now = now;
        // Keep retries identical within a case without aging prices across the suite.
        Seed = DemoServer.Seed(Now).Read(Now);
    }

    private static Variant SampleModel(string id)
    {
        var time = DateTimeOffset.UtcNow;
        return DemoServer.Seed(time).Read(time).Variants.Single(v => v.Id == id);
    }

    private async Task<string> Published()
    {
        var db = await fixture.CreateDatabase();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        Assert.Equal(1, await ChangeGrantAsync(rights, "demo", Original, Cancel));
        Assert.True(await PublishAsync(writer, Seed, Cancel));
        return db;
    }

    private static async Task Denied(string code, Func<Task> attempt)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(attempt);
        Assert.Equal(code, error.SqlState);
    }

    private static async Task WaitForBlock(NpgsqlConnection monitor, NpgsqlConnection first, NpgsqlConnection second)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!(bool)(await Scalar(monitor, $"SELECT {first.ProcessID} = ANY(pg_blocking_pids({second.ProcessID}))"))!)
            await Task.Delay(10, limit.Token);
    }

    [Fact]
    public async Task ReaderCanOnlyReadProtectedView()
    {
        var db = await Published();
        await using var reader = await fixture.Connect(db, "test_reader");
        Assert.Equal(1L, await Scalar(reader, "SELECT count(*) FROM read_model.catalog"));
        foreach (var sql in new[] {
            "SELECT * FROM rights.source", "SELECT * FROM projection.listing",
            "SELECT * FROM accounts.collection", "DELETE FROM projection.variant",
            "SET ROLE catalog_migration", "SET ROLE catalog_rights",
            "SELECT projection.publish('{}')", "CREATE TABLE public.unsupported (id int)" })
            await Denied("42501", () => Execute(reader, sql));
        Assert.Equal(0L, await Scalar(reader, """
            SELECT count(*) FROM pg_roles WHERE (rolname LIKE 'catalog_%' OR rolname LIKE 'test_%')
              AND (rolsuper OR rolbypassrls OR rolcreaterole OR rolcreatedb)
            """));
    }

    [Fact]
    public async Task InvalidVariantCannotReplaceGoodSnapshot()
    {
        var db = await Published();
        await using var writer = await fixture.Connect(db, "test_projection");
        foreach (var body in new[] {
            """{"Id":"x","Brand":"b","Model":123,"Form":"f"}""",
            """{"Id":"x","Brand":"b","Model":"x","Form":"f","Price":"25 EUR"}""",
            """{"Id":"x","Brand":"b","Model":"x","Form":"f","Price":25}""" })
        {
            var payload = $$"""
                {"PublicationVersion":42,"RightsVersion":1,"Listings":[],"History":[],"Variants":[{{body}}]}
                """;
            await Denied("P1004", () => Execute(writer, $"SELECT projection.publish('{payload}')"));
        }
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        Assert.Equal(Seed.PublicationVersion, (await new PostgresCatalog(reader).ReadAsync(Cancel)).PublicationVersion);
    }

    [Fact]
    public async Task AllRoutesReadTheSamePublishedSnapshot()
    {
        var db = await Published();
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: data);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        const string product = "products/ananda-stealth";
        async Task<JsonNode> Fetch(string route, string country = "FR")
        {
            var url = route + $"?lang=tr&market=DE&currency=EUR&shipTo={country}";
            if (route == "search") url += "&q=ananda";
            using var body = new StringContent("""{"ids":["s12-pro","he1000se"]}""", Encoding.UTF8, "application/json");
            using var response = route == "comparisons" ? await client.PostAsync(url, body, Cancel)
                : await client.GetAsync(url, Cancel);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore);
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(Cancel))!;
            Assert.Equal(Seed.PublicationVersion, (long)result["publicationVersion"]!);
            return result["data"]!;
        }

        Assert.Equal(5, (await Fetch("products")).AsArray().Count);
        Assert.Equal(3, (await Fetch("filters"))["brands"]!.AsArray().Count);
        Assert.Equal(515m, (decimal)(await Fetch(product))["lowestTotal"]!);
        Assert.Null((await Fetch("search"))[0]!["lowestTotal"]);
        Assert.Empty((await Fetch(product + "/measurements")).AsArray());
        Assert.Equal(2, (await Fetch("comparisons")).AsArray().Count);
        Assert.Equal(2, (await Fetch(product + "/price-history")).AsArray().Count);
        foreach (var target in new[] { "TR", "FR", "FR", "TR" })
        {
            var offer = (await Fetch(product + "/offers", target))[0]!;
            Assert.Equal(target == "FR" ? 515m : (decimal?)null, (decimal?)offer["total"]);
            Assert.Equal(target == "FR" ? 3 : (int?)null, (int?)offer["quote"]!["stock"]);
        }
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, "demo", Original with { Version = 2, Allowed = Usage.None }, Cancel);
        Assert.Empty((await Fetch(product + "/offers")).AsArray());
        Assert.Empty((await Fetch(product + "/price-history")).AsArray());
        Assert.Null((await Fetch(product))["lowestTotal"]);
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task NoMemoryFallbackWhenNoProjectionExists()
    {
        var db = await fixture.CreateDatabase();
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: data);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        using var response = await client.GetAsync("products?lang=tr&market=DE&currency=EUR&shipTo=FR", Cancel);
        Assert.Equal(503, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task CheckpointAndRollbackPreservePublishedState()
    {
        var db = await Published();
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var catalog = new PostgresCatalog(data);
        Assert.False(await PublishAsync(writer, Seed, Cancel));
        await Denied("P1003", () => PublishAsync(writer, Seed with { History = [] }, Cancel));
        await Denied("P1002", () => PublishAsync(writer, Seed with { PublicationVersion = 1 }, Cancel));
        await Denied("42501", () => Execute(writer, "UPDATE rights.source SET allowed=15"));
        var first = Seed.Listings[0];
        var changed = first with { Quote = first.Quote with { Price = 777 } };
        var next = Seed with
        {
            PublicationVersion = Seed.PublicationVersion + 1, Listings = Seed.Listings.SetItem(0, changed)
        };
        async Task<decimal?> Price() => (await catalog.ReadAsync(Cancel)).Listings
            .Single(l => l.Quote.VariantId == first.Quote.VariantId && l.Quote.Destination == first.Quote.Destination).Quote.Price;
        await Denied("23505", () => PublishAsync(writer, next with { Variants = next.Variants.Add(next.Variants[0]) }, Cancel));
        Assert.Equal(Seed.PublicationVersion, (await catalog.ReadAsync(Cancel)).PublicationVersion);
        await using var tx = await writer.BeginTransactionAsync(Cancel);
        Assert.True(await PublishAsync(writer, next, Cancel));
        Assert.Equal(first.Quote.Price, await Price());
        Assert.Equal(Seed.PublicationVersion, (await catalog.ReadAsync(Cancel)).PublicationVersion);
        await tx.RollbackAsync(Cancel);
        Assert.Equal(first.Quote.Price, await Price());
        Assert.Equal(Seed.PublicationVersion, (await catalog.ReadAsync(Cancel)).PublicationVersion);
        Assert.True(await PublishAsync(writer, next, Cancel));
        Assert.Equal(next.PublicationVersion, (await catalog.ReadAsync(Cancel)).PublicationVersion);
        Assert.Equal(777m, await Price());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationWinsBothWriterOrders(bool revokeFirst)
    {
        var db = await Published();
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var monitor = await fixture.Connect(db);
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var catalog = new PostgresCatalog(data);
        var next = Seed with { PublicationVersion = Seed.PublicationVersion + 1 };
        var revoked = Original with { Version = 2, Allowed = Usage.None };
        var first = revokeFirst ? rights : writer;
        var second = revokeFirst ? writer : rights;
        Assert.NotEqual(first.ProcessID, second.ProcessID);
        await using var tx = await first.BeginTransactionAsync(Cancel);
        if (revokeFirst) await ChangeGrantAsync(rights, "demo", revoked, Cancel);
        else await PublishAsync(writer, next, Cancel);

        Task pending = revokeFirst ? PublishAsync(writer, next, Cancel) : ChangeGrantAsync(rights, "demo", revoked, Cancel);
        await WaitForBlock(monitor, first, second);
        await tx.CommitAsync(Cancel);
        if (revokeFirst) await Denied("P1002", () => pending);
        else await pending;
        var view = await catalog.ReadAsync(Cancel);
        Assert.Empty(view.Listings);
        Assert.Empty(view.History);
        Assert.True((long)(await Scalar(monitor, "SELECT count(*) FROM projection.listing"))! > 0);
        await Denied("P1001", () => ChangeGrantAsync(rights, "demo", Original, Cancel));
        await ChangeGrantAsync(rights, "demo", Original with { Version = 3 }, Cancel);
        await Denied("P1005", () => PublishAsync(writer, next with { RightsVersion = 3 }, Cancel));
        Assert.Empty((await catalog.ReadAsync(Cancel)).Listings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccountContextIsTransactionLocal(bool commit)
    {
        var db = await fixture.CreateDatabase();
        var settings = new NpgsqlConnectionStringBuilder(fixture.Connection(db, "test_account"))
        {
            Pooling = true, MaxPoolSize = 1, NoResetOnClose = true
        };
        await using var pool = NpgsqlDataSource.Create(settings.ConnectionString);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using (var admin = await fixture.Connect(db))
            await Execute(admin, $"INSERT INTO accounts.member(id, google_key) VALUES ('{a}', sha256('a')), ('{b}', sha256('b'))");
        const string count = "SELECT count(*) FROM accounts.collection";
        int process;
        await using (var first = await pool.OpenConnectionAsync(Cancel))
        {
            process = first.ProcessID;
            await using var tx = await first.BeginTransactionAsync(Cancel);
            await Execute(first, $"SET LOCAL app.account_id = '{a}'");
            await Execute(first, $"INSERT INTO accounts.collection VALUES ('{a}', 'airpods-pro-3')");
            await tx.CommitAsync(Cancel);
            await using var modification = await first.BeginTransactionAsync(Cancel);
            await Execute(first, $"SET LOCAL app.account_id = '{a}'");
            await Execute(first, $"INSERT INTO accounts.collection VALUES ('{a}', 's12-pro')");
            Assert.Equal(2L, await Scalar(first, count));
            if (commit) await modification.CommitAsync(Cancel);
            else await modification.RollbackAsync(Cancel);
        }
        await using var second = await pool.OpenConnectionAsync(Cancel);
        Assert.Equal(process, second.ProcessID);
        Assert.Equal(0L, await Scalar(second, count));
        Assert.Equal(true, await Scalar(second, "SELECT row_security_active('accounts.collection')"));
        await using var next = await second.BeginTransactionAsync(Cancel);
        await Execute(second, $"SET LOCAL app.account_id = '{b}'");
        Assert.Equal(0L, await Scalar(second, count));
        await Execute(second, $"INSERT INTO accounts.collection VALUES ('{b}', 'he1000se')");
        Assert.Equal(1L, await Scalar(second, count));
        await Denied("42501", () => Execute(second, $"INSERT INTO accounts.collection VALUES ('{a}', 'ananda-stealth')"));
        await next.RollbackAsync(Cancel);
        await using var check = await second.BeginTransactionAsync(Cancel);
        await Execute(second, $"SET LOCAL app.account_id = '{a}'");
        Assert.Equal(commit ? 2L : 1L, await Scalar(second, count));
        await check.RollbackAsync(Cancel);
        await using var migration = await fixture.Connect(db);
        await Execute(migration, "SET ROLE catalog_migration");
        Assert.Equal(true, await Scalar(migration, "SELECT row_security_active('accounts.collection')"));
        Assert.Equal(0L, await Scalar(migration, count));
    }

    [Fact]
    public async Task DatabaseRejectsHistoryWithoutPermissionAndHidesExpiredRows()
    {
        var db = await fixture.CreateDatabase();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var catalog = new PostgresCatalog(data);
        await ChangeGrantAsync(rights, "demo", Original with { Allowed = Usage.Display }, Cancel);
        await Denied("P1005", () => PublishAsync(writer, Seed, Cancel));
        Assert.True(await PublishAsync(writer, Seed with { History = [] }, Cancel));
        var published = await catalog.ReadAsync(Cancel);
        Assert.NotEmpty(published.Listings);
        Assert.Empty(published.History);
        await using var admin = await fixture.Connect(db);
        await Execute(admin, "UPDATE rights.source SET expires_at = 'epoch'");
        var expired = await catalog.ReadAsync(Cancel);
        Assert.Empty(expired.Listings);
        Assert.Empty(expired.Grants);
        Assert.Equal(published.RightsVersion, expired.RightsVersion);
        await Denied("P1005", () => PublishAsync(writer,
            Seed with { History = [], PublicationVersion = Seed.PublicationVersion + 1 }, Cancel));
    }

    [Fact]
    public async Task EqualConcurrentSnapshotsPublishOnce()
    {
        var db = await Published();
        await using var first = await fixture.Connect(db, "test_projection");
        await using var second = await fixture.Connect(db, "test_projection");
        Assert.NotEqual(first.ProcessID, second.ProcessID);
        var next = Seed with { PublicationVersion = Seed.PublicationVersion + 1 };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Publish(NpgsqlConnection connection)
        {
            await start.Task;
            return await PublishAsync(connection, next, Cancel);
        }
        var results = Task.WhenAll(Publish(first), Publish(second));
        start.SetResult();
        Assert.Single(await results, success => success);
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var snapshot = await new PostgresCatalog(reader).ReadAsync(Cancel);
        Assert.Equal(next.PublicationVersion, snapshot.PublicationVersion);
        Assert.Equal(next.Listings.Length, snapshot.Listings.Length);
    }

    [Fact]
    public async Task OriginalPhotoIsProtectedAcrossRoutesAndRegrant()
    {
        var photos = DemoServer.LoadPhotos();
        Assert.True(photos.ContainsKey("airpods-pro-3"), "Prepare the reviewed original before running the photo integration test.");
        var photo = photos["airpods-pro-3"];
        var db = await Published();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: data, photos: photos);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        const string query = "?lang=tr&market=DE&shipTo=FR&currency=EUR";
        const string detail = "products/airpods-pro-3";
        async Task<JsonNode> Get(string path)
        {
            using var content = new StringContent("""{"ids":["airpods-pro-3","s12-pro"]}""", Encoding.UTF8, "application/json");
            using var response = path == "comparisons" ? await client.PostAsync(path + query, content, Cancel)
                : await client.GetAsync(path + query + (path == "search" ? "&q=AirPods" : ""), Cancel);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore);
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(Cancel))!["data"]!;
            return path == detail ? result : result.AsArray().Single(v =>
                (string)v!["variant"]!["id"]! == photo.Variant.Id)!;
        }
        async Task CheckHidden()
        {
            foreach (var path in new[] { "products", detail, "comparisons", "search" })
                Assert.Null((await Get(path))["photo"]);
            using var missing = await client.GetAsync(photo.Info.Url, Cancel);
            Assert.Equal(404, (int)missing.StatusCode);
        }
        await CheckHidden();
        var grant = new Grant(photo.GrantVersion, ProductPhoto.Required | Usage.Search, Now.AddHours(1));
        await ChangeGrantAsync(rights, photo.GrantKey, grant, Cancel);
        foreach (var path in new[] { "products", detail, "comparisons", "search" })
        {
            var info = (await Get(path))["photo"]!;
            Assert.Equal(photo.Info.Url, (string)info["url"]!);
            Assert.Equal(photo.Info.Credit, (string)info["credit"]!);
            Assert.Equal(photo.Info.License, (string)info["license"]!);
        }
        using var found = await client.GetAsync(photo.Info.Url, Cancel);
        Assert.True(found.Headers.CacheControl!.NoStore);
        Assert.Equal("image/jpeg", found.Content.Headers.ContentType!.MediaType);
        Assert.Equal(photo.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            await found.Content.ReadAsByteArrayAsync(Cancel))));
        using var wrong = await client.GetAsync(photo.Info.Url.Replace(photo.Variant.Id, "s12-pro"), Cancel);
        Assert.Equal(404, (int)wrong.StatusCode);
        await ChangeGrantAsync(rights, photo.GrantKey, grant with { Version = 2, Allowed = Usage.None }, Cancel);
        await CheckHidden();
        await ChangeGrantAsync(rights, photo.GrantKey, grant with { Version = 3 }, Cancel);
        await CheckHidden();
        await app.StopAsync(Cancel);
    }
}
