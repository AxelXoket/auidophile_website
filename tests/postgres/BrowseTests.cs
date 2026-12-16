using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using Xunit;
using static Catalog.Publication.PostgresPublisher;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const string DestinationQuery = "?lang=tr&market=DE&shipTo=FR&currency=EUR";

    [Fact]
    public async Task CatalogPageIsBoundedAndDestinationSpecific()
    {
        var db = await Published();
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        async Task<JsonNode> Read(string route) => (await client.GetFromJsonAsync<JsonNode>(route, Cancel))!;
        async Task<JsonArray> Rows(string route) => (await Read(route))["data"]!.AsArray();
        static string IdOf(JsonNode? r) => (string)r!["variant"]!["id"]!;
        const string list = "products" + DestinationQuery;
        const string search = "search" + DestinationQuery + "&q=";
        foreach (var query in new[] { "HE1000STEALTH", "HE1K+Stealth", "HE1000+stelth", "HE1000+Steatlh" })
            Assert.Equal("he1000-stealth", IdOf(Assert.Single(await Rows(search + query))));
        foreach (var query in new[] { "hiifman", "hifimn", "hi%CC%87fiman", "HİFİMAN" })
            Assert.Equal(3, (await Rows(search + query)).Count);
        foreach (var query in new[] { "HE100", "HE1001se" }) Assert.Empty(await Rows(search + query));
        foreach (var query in new[] { "Kablosuz+kulak+içi", "wireless-in-ear" })
            Assert.Equal("airpods-pro-3", IdOf(Assert.Single(await Rows(search + query))));
        Assert.Empty(await Rows(search + "Ananda&maxTotal=515"));
        Assert.Equal("s12-pro", IdOf(Assert.Single(await Rows(list + "&maxTotal=514"))));
        Assert.Equal(2, (await Rows(list + "&maxTotal=515&inStock=true")).Count);
        Assert.Empty(await Rows(list.Replace("shipTo=FR", "shipTo=TR") + "&maxTotal=515"));
        Assert.Empty(await Rows(list.Replace("market=DE", "market=US") + "&inStock=true"));
        Assert.Empty(await Rows(list.Replace("currency=EUR", "currency=USD") + "&maxTotal=515"));
        Assert.Equal(3, (await Rows(list + "&brand=hifiman&brand=Apple&form=over-ear")).Count);
        var facets = (await Read("filters" + DestinationQuery + "&brand=hifiman"))["data"]!;
        Assert.Equal("HIFIMAN", (string)Assert.Single(facets["brands"]!.AsArray())!);
        Assert.Equal("over-ear", (string)Assert.Single(facets["forms"]!.AsArray())!);

        const string address = list + "&sort=price-asc&limit=2";
        var page = await Read(address);
        var results = page["data"]!.AsArray().Select(IdOf).ToList();
        Assert.Equal(new[] { "s12-pro", "ananda-stealth" }, results);
        string cursor = (string)page["nextCursor"]!;
        for (int count = 0; page["nextCursor"] != null; count++)
        {
            Assert.True(count < Seed.Variants.Length);
            page = await Read(address + "&after=" + (string)page["nextCursor"]!);
            var products = page["data"]!.AsArray();
            Assert.InRange(products.Count, 1, 2);
            Assert.All(products, item => Assert.Null(item!["lowestTotal"]));
            results.AddRange(products.Select(IdOf));
        }
        Assert.Equal(Seed.Variants.Length, results.Distinct().Count());
        Assert.Equal(results.Count, results.Distinct().Count());
        var next = address + "&after=" + cursor;
        using var changed = await client.GetAsync(next.Replace("shipTo=FR","shipTo=TR"), Cancel);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, changed.StatusCode);
        var anchor = JsonSerializer.Deserialize<PageAnchor>(WebEncoders.Base64UrlDecode(cursor))!;
        foreach (var (id, code) in new[] { ("bad\0id", HttpStatusCode.UnprocessableEntity), ("absent", HttpStatusCode.Conflict) })
        {
            var mutated = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(anchor with { Id = id }));
            using var invalid = await client.GetAsync(address + "&after=" + mutated, Cancel);
            Assert.Equal(code, invalid.StatusCode);
        }
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, "demo", new(2, Usage.None, Now.AddDays(1)), Cancel);
        using var stale = await client.GetAsync(next, Cancel);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Empty(await Rows(list + "&inStock=true"));
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task SearchKeepsShortNamesAndNumericIdentitiesDistinct()
    {
        var db = await Published();
        await using var writer = await fixture.Connect(db, "test_projection");
        Variant[] samples = [
            new("short", "Acme", "Abaaa", "in-ear"), new("repeated", "Bbbbb", "Xxyyx", "over-ear"),
            new("hd600", "Sample", "HD 600", "over-ear"), new("hd650", "Sample", "HD 650", "over-ear"),
            new("sample-gtin-9", "Örnek", "Kulaklık", "over-ear") ];
        var batch = Seed with { PublicationVersion = Seed.PublicationVersion + 1, Variants = [.. samples] ,
            Listings = [], History = [] };
        Assert.True(await PublishAsync(writer, batch, Cancel));
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var pg = new PostgresCatalog(reader);
        foreach (var query in new[] { "Abaaa", "Aabaa", "Bbbab", "Xyxyx", "ÖRNEK", "Kulaklik", "HD 60",
            "HD600", "HD650", "HD6000", "sample-gtin-9" })
        {
            BrowseRequest page = new("tr",query,CatalogQuery.SearchTerm(query),[],[],[],[],null,null,false,false,5,false,null);
            var expected = CatalogQuery.Select(samples, page).Select(x => x.Id).Order().ToArray();
            if (query is "HD 60" or "HD6000") Assert.Empty(expected);
            else Assert.Single(expected);
            var actual = await pg.ReadAsync(new(null, new("DE","FR","EUR"), Browse: page), Cancel);
            Assert.True(expected.SequenceEqual(actual.Window!.Ids.Order()), query);
        }
    }

    [Fact]
    public async Task CursorEndsWhenItsOwnPricesChange()
    {
        var db = await Published();
        await using var admin = await fixture.Connect(db);
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var catalog = new PostgresCatalog(reader);
        var now = (DateTime)(await Scalar(admin, "SELECT date_trunc('second',clock_timestamp())"))!;
        var origin = new DateTimeOffset(now);
        var destination = new Destination("DE", "FR", "EUR");
        var rows = Seed.Listings.Select(l => l with { Quote = l.Quote with {
            ObservedAt = origin.AddMinutes(l.Quote.Destination == destination ? -27 : -29) } });
        var version = Seed.PublicationVersion + 1;
        await using var writer = await fixture.Connect(db, "test_projection");
        var next = Seed with { PublicationVersion = version, Listings = [.. rows] };
        Assert.True(await PublishAsync(writer, next, Cancel));
        BrowseRequest page = new("en", "", "", [], [], [], [], null, null, false, true, 1, false, null);
        var first = await catalog.ReadAsync(new(null, destination, Browse: page), Cancel);
        Assert.True(first.Window!.More);
        Assert.Equal(origin.AddMinutes(3), first.Window.Until);
        Assert.Single(first.Variants);
        Assert.Single(first.Listings);
        var other = await catalog.ReadAsync(new(null, new("DE","TR","EUR"), Browse: page), Cancel);
        Assert.Equal(origin.AddMinutes(1), other.Window!.Until);
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        const string address = "products" + DestinationQuery + "&sort=price-asc&limit=1";
        var before = (await client.GetFromJsonAsync<JsonNode>(address, Cancel))!;
        var revised = next.Listings.Select(l => l with { Quote = l.Quote with { Price = l.Quote.Price + 20 } });
        Assert.True(await PublishAsync(writer, next with { PublicationVersion = version+1, Listings = [.. revised] }, Cancel));
        using var stale = await client.GetAsync(address + "&after=" + (string)before["nextCursor"]!, Cancel);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task AmbiguousOfferCannotSetTheCatalogPrice()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var writer = await fixture.Connect(db, "test_projection");
        var conflict = new Variant(FeedFixture.Id, "Other", "Delta", "over-ear");
        Assert.True(await PublishAsync(writer, Seed with { PublicationVersion = Seed.PublicationVersion + 1,
            Variants = Seed.Variants.Add(conflict) }, Cancel));
        await feeds.Register("maker", true);
        await feeds.Import("maker", FeedFixture.List(FeedTime, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", FeedFixture.List(FeedTime, 1));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: feeds.Reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        async Task<JsonArray> Rows(string path) =>
            (await client.GetFromJsonAsync<JsonNode>(path, Cancel))!["data"]!.AsArray();
        Assert.Empty(await Rows($"products/{conflict.Id}/offers" + DestinationQuery));
        Assert.Empty(await Rows("products" + DestinationQuery + "&maxTotal=100"));
        var first = Assert.Single(await Rows("products" + DestinationQuery + "&sort=price-asc&limit=1"));
        Assert.Equal("s12-pro", (string)first!["variant"]!["id"]!);
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task FieldFilterNeedsSearchRightsAndIndependentProof()
    {
        var db = await WithEvidence();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        async Task<JsonArray> Filter(string query) =>
            (await client.GetFromJsonAsync<JsonNode>("products" + DestinationQuery + "&" + query, Cancel))!["data"]!.AsArray();
        foreach (var name in new[] { "a", "b" })
            Assert.Equal("recorded", await RecordFieldAsync(writer, Claim(name, Weight), Cancel));
        Assert.Single(await Fields(reader));
        Assert.Empty(await Filter("maxWeight=25"));
        var driver = new FieldValue("v1","driver","category",Label:"planar");
        var enclosure = new FieldValue("v1","enclosure","category",Label:"closed");
        foreach (var name in new[] { "a", "b" })
        {
            await ChangeGrantAsync(rights, name, new(2, FieldAccess | Usage.Search, Now.AddDays(1)), Cancel);
            foreach (var value in new[] { Weight, driver, enclosure })
            {
                await Execute(rights, $"""
                    SELECT rights.set_field('{name}','{value.Kind}',2,2,{(int)(FieldAccess | Usage.Search)},
                        '{name}','{name}.invalid','terms',now()+interval '1 day')
                    """);
                var evidence = Claim(name, value, value == Weight ? 2 : 1) with { SourceVersion = 2, FieldVersion = 2 };
                Assert.Equal("recorded", await RecordFieldAsync(writer, evidence, Cancel));
            }
        }
        var match = Assert.Single(await Filter("maxWeight=25&driver=dynamic&driver=planar&enclosure=closed"));
        Assert.Equal(Unit.Id, (string)match!["variant"]!["id"]!);
        Assert.Empty(await Filter("maxWeight=24.999"));
        Assert.Empty(await Filter("driver=dynamic"));
        Assert.Empty(await Filter("enclosure=open"));
        await ChangeGrantAsync(rights, "b", new(3, Usage.None, Now.AddDays(1)), Cancel);
        Assert.Empty(await Filter("driver=planar"));
        await app.StopAsync(Cancel);
    }
}
