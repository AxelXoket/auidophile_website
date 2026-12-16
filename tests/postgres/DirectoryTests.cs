using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Catalog.Contracts;
using Catalog.Ingestion;
using Catalog.PublicApi;
using Xunit;
using static FeedFixture;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const Usage DiscoveryRights = Usage.Commercial | Usage.Store | Usage.Read;
    private const string PhoneRow = """
        {"licence_url":"https://creativecommons.org/licenses/by/4.0/","headphones":1,
         "data":[{"page":"https://thephonepath.com/headphones/test/","model":"Reference","brand":"Example",
         "type":"over-ear","source_url":"https://factory.example/one?tracking=removed"}]}
        """;
    private const string OpraRows = """
        {"type":"product","id":"vendor::alpha","data":{"type":"headphones","vendor_id":"vendor","subtype":"in_ear","name":"Alpha"}}
        {"type":"vendor","id":"vendor","data":{"name":"Sample"}}
        {"type":"eq","id":"ignored"}
        """;

    private static HttpResponseMessage DirectoryResponse(string payload, string type = "application/json") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, type), Headers = { ETag = new("\"version\"") }
        };

    [Fact]
    public async Task DiscoveryNeverPublishesOrPersistsRevokedRows()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        using var http = new HttpClient(new Transport(request =>
        {
            Assert.Equal("thephonepath.com", request.RequestUri!.Host);
            return request.Headers.IfNoneMatch.Count == 0 ? DirectoryResponse(PhoneRow)
                : new HttpResponseMessage(HttpStatusCode.NotModified);
        }));
        var worker = new DiscoverySources(http);
        await feeds.Grant(DiscoverySources.Phone, 1, Usage.Read | Usage.Store);
        Assert.Equal("idle", await worker.Refresh(feeds.Collector, Cancel));
        await feeds.Grant(DiscoverySources.Phone, 2, DiscoveryRights);
        Assert.Equal("imported", await worker.Refresh(feeds.Collector, Cancel));
        Assert.Equal("https://factory.example/one", await Scalar(rights, "SELECT evidence FROM ingestion.review"));
        Assert.Equal("idle", await worker.Refresh(feeds.Collector, Cancel));
        await Execute(admin, "UPDATE ingestion.directory SET next_at=now()");
        Assert.Equal("unchanged", await worker.Refresh(feeds.Collector, Cancel));
        Assert.DoesNotContain((await feeds.Read()).Variants, x => x.Model == "Reference");
        await using var reader = await fixture.Connect(db, "test_reader");
        await Denied("42501", () => Scalar(reader, "SELECT * FROM ingestion.review"));
        await Execute(admin, "UPDATE ingestion.directory SET next_at=now()");
        string ticket = (await Scalar(admin, "SELECT token::text FROM ingestion.next_directory()"))!.ToString()!;
        await feeds.Grant(DiscoverySources.Phone, 3, Usage.None);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM ingestion.candidate"));
        Assert.Equal("stale", await Scalar(admin,
            $"SELECT ingestion.finish_directory('phone-path','{ticket}','unchanged',null,null,null,0)"));
    }

    [Fact]
    public async Task DirectoryRejectsPartialDuplicateAndUnlicensedData()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await feeds.Grant(DiscoverySources.Opra, 1, DiscoveryRights);
        var body = OpraRows;
        using var http = new HttpClient(new Transport(request =>
        {
            Assert.Equal("raw.githubusercontent.com", request.RequestUri!.Host);
            return DirectoryResponse(body, "text/plain");
        }));
        var worker = new DiscoverySources(http);
        Assert.Equal("imported", await worker.Refresh(feeds.Collector, Cancel));
        foreach (var invalid in new[] { OpraRows + "\n" + OpraRows, OpraRows[..35], OpraRows.Replace("headphones", "amplifier") })
        {
            body = invalid;
            await Execute(admin, "UPDATE ingestion.directory SET next_at=now()");
            Assert.Equal("invalid", await worker.Refresh(feeds.Collector, Cancel));
            Assert.Equal("Alpha", await Scalar(admin, "SELECT model FROM ingestion.candidate"));
        }
        foreach (var invalid in new[] { PhoneRow.Replace("4.0", "3.0"), PhoneRow.Replace(":1,", ":2,"),
            PhoneRow.Replace("over-ear", "cable"), PhoneRow.Replace("/test/", "/../other/"),
            PhoneRow.Replace("/test/", "/test/?private=value") })
        {
            using var phone = new HttpClient(new Transport(_ => DirectoryResponse(invalid)));
            Assert.Equal("invalid", (await new DiscoverySources(phone).Fetch(DiscoverySources.Phone, null, Cancel)).Status);
        }
        await Execute(admin, "UPDATE ingestion.directory SET next_at=now()");
        using var stopped = new HttpClient(new Transport(_ => new HttpResponseMessage(HttpStatusCode.NotModified)
            { Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } } }));
        Assert.Equal("withdrawn", await new DiscoverySources(stopped).Refresh(feeds.Collector, Cancel));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM ingestion.candidate"));
    }

    [Fact]
    public async Task WholeLineTruncationCannotRemoveCandidates()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await feeds.Grant(DiscoverySources.Opra, 1, DiscoveryRights);
        var rows = OpraRows.Split('\n');
        var payload = rows[1] + "\n" + string.Join('\n', Enumerable.Range(1, 6)
            .Select(i => rows[0].Replace("::alpha", "::alpha" + i)));
        using var http = new HttpClient(new Transport(_ => DirectoryResponse(payload, "text/plain")));
        var worker = new DiscoverySources(http);
        Assert.Equal("imported", await worker.Refresh(feeds.Collector, Cancel));
        payload = payload[..payload.LastIndexOf('\n')];
        await Execute(admin, "UPDATE ingestion.directory SET next_at=now()");
        Assert.Equal("invalid", await worker.Refresh(feeds.Collector, Cancel));
        Assert.Equal(6L, await Scalar(admin, "SELECT count(*) FROM ingestion.candidate"));
    }

    [Fact]
    public async Task DirectoryRejectsMalformedRowsAtTheDatabaseBoundary()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var collector = await fixture.Connect(db, "test_ingestion");
        await feeds.Grant(DiscoverySources.Phone, 1, DiscoveryRights);
        using var http = new HttpClient(new Transport(_ => DirectoryResponse(PhoneRow)));
        Assert.Equal("imported", await new DiscoverySources(http).Refresh(feeds.Collector, Cancel));
        foreach (var bad in new[] { "{}", """{"Brand":"","Model":"Bad","Id":"../test","Kind":"cable"}""",
            """{"Id":"https://thephonepath.com/headphones/test/","Brand":"A","Model":"B","Kind":"iem","Evidence":"file:///test"}""" })
        {
            await Execute(admin, "UPDATE ingestion.directory SET next_at=now()");
            var token = await Scalar(collector, "SELECT token FROM ingestion.next_directory()");
            Assert.Equal("invalid", await Scalar(collector,
                $"SELECT ingestion.finish_directory('phone-path','{token}','received',NULL,repeat('a',64),'[{bad}]',0)"));
            Assert.Equal("Reference", await Scalar(admin, "SELECT model FROM ingestion.candidate"));
        }
    }

    [Fact]
    public async Task ScopedReadExcludesUnrelatedHistoryAndDestinations()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        var now = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(now, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(now));
        var api = new PostgresCatalog(feeds.Reader);
        var fr = new Destination("DE", "FR", "EUR");
        var tr = fr with { ShipTo = "TR" };
        foreach (var destination in new[] { fr, tr, tr, fr })
        {
            var selected = await api.ReadAsync(new CatalogRead([Id], destination), Cancel);
            Assert.Equal(Id, Assert.Single(selected.Variants).Id);
            Assert.Empty(selected.History);
            Assert.Equal(destination == fr ? 1 : 0, selected.Listings.Length);
            var history = await api.ReadAsync(new CatalogRead([Id], destination, true), Cancel);
            Assert.Empty(history.Listings);
            Assert.Equal(destination == fr ? 1 : 0, history.History.Length);
        }
        var photo = await api.ReadAsync(new CatalogRead([Id], null), Cancel);
        Assert.Empty(photo.Listings);
        Assert.Empty(photo.History);
        await feeds.Grant("maker", 2, Usage.None);
        Assert.Empty((await api.ReadAsync(new CatalogRead([Id], fr, true), Cancel)).History);
    }
}
