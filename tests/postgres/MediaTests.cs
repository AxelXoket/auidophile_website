using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Npgsql;
using NpgsqlTypes;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;
using static FeedFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    [Theory]
    [InlineData("media")]
    [InlineData("detail")]
    [InlineData("compare")]
    [InlineData("history")]
    [InlineData("list")]
    [InlineData("search")]
    [InlineData("empty")]
    [InlineData("destination")]
    public async Task CatalogSlicesOnlyCarryGrantsForTheirOwnOffers(string route)
    {
        var db = await Published();
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, "unrelated", Original, Cancel);
        await ChangeGrantAsync(rights, "photo:" + new string('b', 64),
            Original with { Allowed = ProductPhoto.Required }, Cancel);
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var catalog = new PostgresCatalog(source);
        var target = new Destination("DE", "FR", "EUR");
        var query = route == "search" ? "Ananda" : "";
        var browse = new BrowseRequest("en", query, CatalogQuery.SearchTerm(query), [], [], [], [],
            null, null, false, false, 50, false, null);
        var request = route switch
        {
            "media" => new CatalogRead(["ananda-stealth"], null),
            "detail" => new CatalogRead(["ananda-stealth"], target, Fields: true),
            "compare" => new CatalogRead(["ananda-stealth", "s12-pro"], target, Fields: true),
            "history" => new CatalogRead(["ananda-stealth"], target, History: true),
            "empty" => new CatalogRead(["missing"], target),
            "destination" => new CatalogRead(["ananda-stealth"], target with { ShipTo = "NL" }),
            _ => new CatalogRead(null, target, Browse: browse)
        };
        var snapshot = await catalog.ReadAsync(request, Cancel);
        var offers = snapshot.Listings.Concat(snapshot.History).ToArray();
        if (route is "empty" or "media" or "destination") Assert.Empty(offers);
        else Assert.NotEmpty(offers);
        if (route == "compare") Assert.Equal(2, offers.Length);
        if (route == "empty") Assert.Empty(snapshot.Variants);
        else Assert.NotEmpty(snapshot.Variants);
        Assert.Equal(offers.Select(x => x.Source).Distinct().Order(), snapshot.Grants.Keys.Order());
        foreach (var listing in offers)
            Assert.Equal(listing.GrantVersion, snapshot.Grants[listing.Source].Version);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedPricesKeepOnlyTheRelevantSellerGrant(bool history)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        var now = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(now, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(now));
        var api = new PostgresCatalog(feeds.Reader);
        var query = new CatalogRead([Id], new("DE", "FR", "EUR"), History: history);
        var page = await api.ReadAsync(query, Cancel);
        var offer = Assert.Single(history ? page.History : page.Listings);
        Assert.Equal("shop", offer.Source);
        Assert.Equal(offer.Source, Assert.Single(page.Grants.Keys));
        await feeds.Grant("maker", 2, Usage.None);
        var withdrawn = await api.ReadAsync(query, Cancel);
        Assert.Empty(withdrawn.Variants);
        Assert.Empty(withdrawn.Grants);
    }

    private static async Task<string?> PhotoGrants(NpgsqlConnection reader, Snapshot page, object input)
    {
        await using var cmd = new NpgsqlCommand("SELECT read_model.photo_grants($1,$2,$3)::text", reader);
        cmd.Parameters.AddWithValue(page.PublicationVersion);
        cmd.Parameters.AddWithValue(page.RightsVersion);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(input));
        return await cmd.ExecuteScalarAsync(Cancel) as string;
    }

    [Theory]
    [InlineData("publication")]
    [InlineData("refresh")]
    [InlineData("revoke")]
    [InlineData("expiry")]
    [InlineData("model")]
    [InlineData("empty")]
    [InlineData("duplicate")]
    [InlineData("digest")]
    [InlineData("type")]
    public async Task PhotoGrantsRequireTheSameVersionAndProduct(string change)
    {
        var db = await Published();
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        await using var rights = await fixture.Connect(db, "test_rights");
        var grant = new Grant(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1));
        await ChangeGrantAsync(rights, photo.GrantKey, grant, Cancel);
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var page = await new PostgresCatalog(source).ReadAsync(new([photo.Variant.Id], null), Cancel);
        await using var reader = await source.OpenConnectionAsync(Cancel);
        Assert.Equal(photo.Variant, Assert.Single(page.Variants));
        var item = new { photo.Variant, photo.Sha256 };
        object input = new[] { item };
        var ok = await PhotoGrants(reader, page, input);
        Assert.Equal(photo.GrantKey, Assert.Single(JsonNode.Parse(ok!)!.AsObject()).Key);
        await using var admin = await fixture.Connect(db);
        switch (change)
        {
            case "publication": await Execute(admin, "UPDATE projection.checkpoint SET publication=publication+1"); break;
            case "refresh": await Execute(admin, "UPDATE projection.checkpoint SET refresh_version=refresh_version+1"); break;
            case "revoke":
                await ChangeGrantAsync(rights, photo.GrantKey, grant with { Version = 2, Allowed = Usage.None }, Cancel);
                break;
            case "expiry":
                await Execute(admin, "UPDATE rights.source SET expires_at=now()-interval '1 minute' WHERE source LIKE 'photo:%'");
                break;
            case "model": input = new[] { new { Variant = photo.Variant with { Model = "Other" }, photo.Sha256 } }; break;
            case "empty": input = Array.Empty<object>(); break;
            case "duplicate": input = new[] { item, item }; break;
            case "digest": input = new[] { new { photo.Variant, Sha256 = "other" } }; break;
            case "type": input = item; break;
        }
        var result = await PhotoGrants(reader, page, input);
        if (change == "expiry") Assert.Equal("{}", result);
        else Assert.Null(result);
    }

    [Fact]
    public async Task PhotoPermissionCannotOutlastTheVerifiedProduct()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        var now = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(now, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(now));
        var query = new CatalogRead([Id], null);
        var api = new PostgresCatalog(feeds.Reader);
        var variant = Assert.Single((await api.ReadAsync(query, Cancel)).Variants);
        var photo = FixturePhoto(variant);
        var input = new[] { new { photo.Variant, photo.Sha256 } };
        await feeds.Grant(photo.GrantKey, photo.GrantVersion, ProductPhoto.Required);
        var page = await api.ReadAsync(query, Cancel);
        await using var reader = await feeds.Reader.OpenConnectionAsync(Cancel);
        var granted = await PhotoGrants(reader, page, input);
        Assert.Equal(photo.GrantKey, Assert.Single(JsonNode.Parse(granted!)!.AsObject()).Key);
        await using var admin = await fixture.Connect(db);
        await Execute(admin, "UPDATE ingestion.feed SET checked_at=now()-interval '3 days' WHERE source='maker'");
        var expired = await api.ReadAsync(query, Cancel);
        Assert.Equal(page.PublicationVersion, expired.PublicationVersion);
        Assert.Equal(page.RightsVersion, expired.RightsVersion);
        Assert.Empty(expired.Variants);
        Assert.Null(await PhotoGrants(reader, page, input));
    }

    // Synthetic grant identities only. No file or URL is served from this fixture.
    private static ProductPhoto FixturePhoto(Variant product) =>
        new(product, new string('b', 64), 1, new("", 1920, 1080, "", "", ""), () => true,
            _ => ValueTask.FromResult(ReadOnlyMemory<byte>.Empty));

    // Trace only commands on the public reader. Setup and grant changes use independent connections.
    private static ActivityListener ListenForCommands()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private NpgsqlDataSource TraceReader(string db, Action beforeCommand)
    {
        var builder = new NpgsqlDataSourceBuilder(fixture.Connection(db, "test_reader"));
        builder.ConfigureTracing(options => options.ConfigureCommandFilter(_ =>
        {
            beforeCommand();
            return true;
        }));
        return builder.Build();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task OnlyTheRequestedPhotosReturnWithAPage(int size)
    {
        var db = await Published();
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        var products = Enumerable.Range(1, 51)
            .Select(i => new Variant($"device-{i:D2}", "Example", $"Device {i:D2}", "over-ear")).ToArray();
        var photos = products.ToDictionary(v => v.Id, FixturePhoto);
        Assert.True(await PublishAsync(writer, Seed with {
            PublicationVersion = Seed.PublicationVersion + 1, Variants = [.. products], Listings = [], History = []
        }, Cancel));
        foreach (var photo in photos.Values)
            await ChangeGrantAsync(rights, photo.GrantKey,
                new(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1)), Cancel);
        using var listener = ListenForCommands();
        int commands = 0;
        await using var source = TraceReader(db, () => Interlocked.Increment(ref commands));
        var catalog = new PostgresCatalog(source);
        var browse = new BrowseRequest("en", "", "", [], [], [], [], null, null, false, false, size, false, null);
        var query = new CatalogRead(null, new("DE", "FR", "EUR"), Browse: browse, Photos: photos);
        var page = await catalog.ReadAsync(query, Cancel);
        Assert.Equal(size, page.Variants.Length);
        Assert.Equal(page.Variants.Select(v => photos[v.Id].GrantKey).Order(), page.Grants.Keys.Order());
        var first = page.Variants.First();
        Assert.True(photos[first.Id].Visible(page, first, Now, false));
        Assert.False(photos[first.Id].Visible(page, first, Now, true));
        var unavailable = await catalog.ReadAsync(query with { Photos = null }, Cancel);
        Assert.Empty(unavailable.Grants);
        await using var app = DemoServer.Create(0, TimeProvider.System, database: source, photos: photos);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        Interlocked.Exchange(ref commands, 0);
        var body = await client.GetStringAsync("products" + DestinationQuery + $"&limit={size}", Cancel);
        var rows = JsonNode.Parse(body)!["data"]!.AsArray();
        Assert.Equal(size, rows.Count);
        Assert.All(rows, row => Assert.NotNull(row!["photo"]));
        Assert.Equal(2, Volatile.Read(ref commands));
        Interlocked.Exchange(ref commands, 0);
        var empty = await client.GetStringAsync("products" + DestinationQuery + "&brand=Other", Cancel);
        Assert.Empty(JsonNode.Parse(empty)!["data"]!.AsArray());
        Assert.Equal(1, Volatile.Read(ref commands));
        await app.StopAsync(Cancel);
        var all = photos.Values.Select(p => new { p.Variant, p.Sha256 }).ToArray();
        await using var reader = await source.OpenConnectionAsync(Cancel);
        Assert.Null(await PhotoGrants(reader, page, all));
        await Denied("42501", () => Execute(reader, "SELECT * FROM rights.source"));
    }

    [Theory]
    [InlineData(Usage.Display)]
    [InlineData(Usage.Read)]
    [InlineData(Usage.Store)]
    [InlineData(Usage.Media)]
    [InlineData(Usage.Commercial)]
    public async Task PhotoGrantsCheckEachPermission(Usage missing)
    {
        var db = await Published();
        var photos = DemoServer.LoadPhotos();
        var photo = photos["airpods-pro-3"];
        await using var rights = await fixture.Connect(db, "test_rights");
        var grant = new Grant(photo.GrantVersion, (ProductPhoto.Required | Usage.Search) & ~missing, Now.AddHours(1));
        await ChangeGrantAsync(rights, photo.GrantKey, grant, Cancel);
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var catalog = new PostgresCatalog(source);
        var page = await catalog.ReadAsync(new([photo.Variant.Id], null, Photos: photos), Cancel);
        Assert.Equal(photo.Variant, Assert.Single(page.Variants));
        Assert.Empty(page.Grants);
    }

    [Theory]
    [InlineData("detail", false)]
    [InlineData("detail", true)]
    [InlineData("jpeg", false)]
    [InlineData("jpeg", true)]
    [InlineData("comparison", false)]
    public async Task PhotoReadsRejectChangesBetweenCommands(string route, bool withdraw)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        if (route == "comparison")
        {
            var now = FeedTime;
            await feeds.Register("maker", true);
            await feeds.Import("maker", List(now, null));
            await feeds.Register("shop", false);
            await feeds.Import("shop", List(now));
        }
        var photos = DemoServer.LoadPhotos();
        var photo = photos["airpods-pro-3"];
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var admin = await fixture.Connect(db);
        var grant = new Grant(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1));
        await ChangeGrantAsync(rights, photo.GrantKey, grant, Cancel);
        using var listener = ListenForCommands();
        int commands = 0;
        using var changed = new ManualResetEventSlim();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var source = TraceReader(db, () =>
        {
            if (Interlocked.Increment(ref commands) != 2) return;
            second.SetResult();
            if (!changed.Wait(TimeSpan.FromSeconds(4), Cancel))
                throw new InvalidOperationException("The intervening change did not finish.");
        });
        await using var app = DemoServer.Create(0, TimeProvider.System, database: source, photos: photos);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        Task<HttpResponseMessage> Send() => route switch
        {
            "jpeg" => client.GetAsync(photo.Info.Url, Cancel),
            "comparison" => client.PostAsJsonAsync("comparisons" + DestinationQuery,
                new { ids = new[] { photo.Variant.Id, Id } }, Cancel),
            _ => client.GetAsync("products/airpods-pro-3" + DestinationQuery, Cancel)
        };
        var pending = Send();
        try
        {
            await second.Task.WaitAsync(TimeSpan.FromSeconds(3), Cancel);
            if (route == "comparison")
            {
                // The second product has no photo. Its evidence ages out without a version change.
                await Execute(admin, "UPDATE ingestion.feed SET checked_at=now()-interval '3 days' WHERE source='maker'");
            }
            else if (withdraw)
                await ChangeGrantAsync(rights, photo.GrantKey, grant with { Version = 2, Allowed = Usage.None }, Cancel);
            else
                await Execute(admin, "UPDATE projection.checkpoint SET publication=publication+1");
        }
        finally { changed.Set(); }
        using var rejected = await pending;
        Assert.Equal(2, Volatile.Read(ref commands));
        Assert.Equal(503, (int)rejected.StatusCode);
        Assert.True(rejected.Headers.CacheControl!.NoStore);
        ResponseTests.Headers(rejected);
        Assert.False(rejected.Headers.Contains("Link"));
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType!.MediaType);
        var error = JsonNode.Parse(await rejected.Content.ReadAsStringAsync(Cancel))!.AsObject();
        Assert.Equal(503, (int)error["status"]!);
        Assert.All(error, pair => Assert.Contains(pair.Key, new[] { "type", "title", "status" }));
        using var retry = await Send();
        Assert.Equal(route == "comparison" || (route == "jpeg" && withdraw) ? 404 : 200, (int)retry.StatusCode);
        ResponseTests.Headers(retry);
        if (route == "jpeg" && withdraw)
        {
            Assert.False(retry.Headers.Contains("Link"));
            Assert.Equal("application/problem+json", retry.Content.Headers.ContentType?.MediaType);
            var problem = await retry.Content.ReadFromJsonAsync<JsonObject>(Cancel);
            Assert.Equal(404, (int)problem!["status"]!);
            Assert.All(problem, pair => Assert.Contains(pair.Key, new[] { "type", "title", "status" }));
        }
        if (route == "detail")
        {
            var detail = JsonNode.Parse(await retry.Content.ReadAsStringAsync(Cancel))!["data"]!;
            Assert.Equal(photo.Variant.Id, (string)detail["variant"]!["id"]!);
            Assert.Equal(withdraw, detail["photo"] is null);
        }
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task PhotoAlternativesFollowTheOriginalsCurrentRights()
    {
        var db = await Published();
        var real = DemoServer.LoadPhotos()["airpods-pro-3"];
        var low = FixturePhoto(real.Variant);
        var origin = new PhotoOrigin(low.Sha256, 960, 540);
        low = low with { Info = low.Info with { Width = 960, Height = 540, Original = origin } };
        var edit = low with { Sha256 = new string('e', 64), Info = low.Info with {
            Width = 1920, Height = 1080, Processing = Catalog.Ingestion.PhotoPreview.Recipe } };
        var high = real with { Alternatives = [low with { Presentation = edit }] };
        var photos = new Dictionary<string, ProductPhoto> { [real.Variant.Id] = high };
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var importer = await fixture.Connect(db, "test_ingestion");
        await using var reader = await fixture.Connect(db, "test_reader");
        var check = $"SELECT ingestion.hold_photo_use('{low.GrantKey}',1,2048)";
        await Denied("42501", () => Execute(reader, check));
        await Denied("23514", () => Execute(rights,
            "SELECT rights.change_grant('seller',1,2048,now()+interval '1 hour')"));
        Assert.Equal(false, await Scalar(importer, check));
        var grant = new Grant(1, ProductPhoto.Required | Usage.EditMedia, Now.AddHours(1));
        await ChangeGrantAsync(rights, low.GrantKey, grant, Cancel);
        Assert.Equal(true, await Scalar(importer, check));
        await using (var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_ingestion")))
        {
            await using var detail = new Catalog.Ingestion.PhotoImport.GrantLock(data, editing: true);
            await using var lookup = new Catalog.Ingestion.PhotoImport.GrantLock(data, editing: true, search: true);
            Assert.True(await detail.Hold(low.GrantKey, 1, Cancel));
            Assert.False(await lookup.Hold(low.GrantKey, 1, Cancel));
        }
        Assert.Equal(false, await Scalar(importer, $"SELECT ingestion.hold_photo_use('{low.GrantKey}',2,2048)"));

        using var listener = ListenForCommands();
        int commands = 0;
        await using var source = TraceReader(db, () => Interlocked.Increment(ref commands));
        var catalog = new PostgresCatalog(source);
        async Task<string?> Selected()
        {
            Interlocked.Exchange(ref commands, 0);
            var page = await catalog.ReadAsync(new([real.Variant.Id], null, Photos: photos), Cancel);
            Assert.Equal(2, Volatile.Read(ref commands));
            return photos[real.Variant.Id].Select(page, real.Variant, Now, false)?.Sha256;
        }

        Assert.Equal(edit.Sha256, await Selected());
        await ChangeGrantAsync(rights, real.GrantKey, grant with { Allowed = ProductPhoto.Required }, Cancel);
        Assert.Equal(real.Sha256, await Selected());
        Assert.Equal(false, await Scalar(importer, $"SELECT ingestion.hold_photo_use('{real.GrantKey}',1,2048)"));
        await ChangeGrantAsync(rights, real.GrantKey, grant with { Version = 2, Allowed = Usage.None }, Cancel);
        Assert.Equal(edit.Sha256, await Selected());
        await ChangeGrantAsync(rights, low.GrantKey, grant with { Version = 2, Allowed = ProductPhoto.Required }, Cancel);
        Assert.Null(await Selected());
        Assert.Equal(false, await Scalar(importer, check));
        photos[real.Variant.Id] = high with { Alternatives = [low with { GrantVersion = 2 }] };
        Assert.Equal(low.Sha256, await Selected());
    }

    [Fact]
    public async Task InfinitePhotoRightsCannotExposeAJpeg()
    {
        var db = await Published();
        var photos = DemoServer.LoadPhotos();
        var photo = photos["airpods-pro-3"];
        await using var rights = await fixture.Connect(db, "test_rights");
        var mask = (int)(ProductPhoto.Required | Usage.EditMedia);
        await using var importer = await fixture.Connect(db, "test_ingestion");
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: source, photos: photos);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var address = $"products/{photo.Variant.Id}" + DestinationQuery;
        await using var admin = await fixture.Connect(db);
        await Execute(rights, $"SELECT rights.change_grant('{photo.GrantKey}',1,{mask | (int)Usage.Search},'infinity')");
        foreach (var expiry in new[] { "infinity", "10000-01-01 00:00:00+00", "9999-12-31 22:00:00+00" })
        {
            // Keep the exact grant version so a stale index cannot explain a denial.
            await Execute(admin, $"UPDATE rights.source SET expires_at='{expiry}' WHERE source='{photo.GrantKey}'");
            var valid = expiry.StartsWith("9999", StringComparison.Ordinal);
            Assert.Equal(valid, await Scalar(importer, $"SELECT ingestion.hold_photo('{photo.GrantKey}',1)"));
            foreach (var extra in new[] { Usage.None, Usage.EditMedia, Usage.Search, Usage.Search | Usage.EditMedia })
                Assert.Equal(valid, await Scalar(importer,
                    $"SELECT ingestion.hold_photo_use('{photo.GrantKey}',1,{(int)extra})"));
            var item = JsonNode.Parse(await client.GetStringAsync(address, Cancel))!["data"]!;
            Assert.Equal(photo.Variant.Id, (string?)item["variant"]!["id"]);
            Assert.Equal(valid, item["photo"] != null);
            using var response = await client.GetAsync(photo.Info.Url, Cancel);
            Assert.Equal(valid ? 200 : 404, (int)response.StatusCode);
            Assert.Equal(valid, response.Headers.Contains("Link"));
            Assert.Equal(valid ? "image/jpeg" : "application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task SearchRequiresSeparatePhotoPermission()
    {
        var db = await Published();
        var photos = DemoServer.LoadPhotos();
        var photo = photos["airpods-pro-3"];
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, photo.GrantKey, new(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1)), Cancel);
        using var listener = ListenForCommands();
        int commands = 0;
        await using var source = TraceReader(db, () => Interlocked.Increment(ref commands));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: source, photos: photos);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var plain = await client.GetStringAsync("products" + DestinationQuery + "&brand=HIFIMAN", Cancel);
        Assert.NotEmpty(JsonNode.Parse(plain)!["data"]!.AsArray());
        Assert.Equal(1, Volatile.Read(ref commands));
        foreach (var route in new[] { "products" + DestinationQuery + "&brand=Apple", "search" + DestinationQuery + "&q=AirPods" })
        {
            Interlocked.Exchange(ref commands, 0);
            var page = JsonNode.Parse(await client.GetStringAsync(route, Cancel))!;
            var item = Assert.Single(page["data"]!.AsArray())!;
            Assert.Equal(photo.Variant.Id, (string)item["variant"]!["id"]!);
            Assert.Equal(route.StartsWith("search", StringComparison.Ordinal), item["photo"] is null);
            Assert.Equal(2, Volatile.Read(ref commands));
        }
        var bytes = await client.GetByteArrayAsync(photo.Info.Url, Cancel);
        Assert.Equal(photo.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        await app.StopAsync(Cancel);
    }
}
