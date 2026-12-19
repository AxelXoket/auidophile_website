using System.Net;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const Usage RateRights = Usage.Read | Usage.Store | Usage.Display | Usage.Commercial | Usage.History;
    private const string AllowPair = "SELECT rights.allow_rates('rates',1,'EUR','TRY',2,'https://rates.example/day')";
    private static DateTimeOffset Boundary => DateTimeOffset.FromUnixTimeSeconds(Now.AddMinutes(-3).ToUnixTimeSeconds());

    private async Task AllowRates(string db)
    {
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, "rates", new(1, RateRights, Now.AddDays(1)), Cancel);
        await Execute(rights, AllowPair);
    }

    private static Task<object?> Rate(NpgsqlConnection connection, string start, string end,
        string factor = "2", string digest = "repeat('a',64)", string source = "rates", int revision = 1,
        string from = "EUR", string to = "TRY") => Scalar(connection,
        $"SELECT projection.record_rate('{source}',{revision},'{from}','{to}',{start},{end},{factor},{digest})");

    private static string Instant(DateTimeOffset time) => $"'{time:O}'::timestamptz";

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(0, 3)]
    public async Task HistoricalRateUsesTheActualObservation(int ticks, int value)
    {
        var db = await fixture.CreateDatabase();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await ChangeGrantAsync(rights, "demo", Original, Cancel);
        var row = Seed.History.First(l => l.Quote.Destination == new Destination("DE", "FR", "EUR"));
        var observed = Boundary.AddTicks(ticks);
        var history = row with { Quote = row.Quote with { ObservedAt = observed } };
        Assert.True(await PublishAsync(writer, Seed with { History = [history] }, Cancel));
        await AllowRates(db);
        Assert.Equal("recorded", await Rate(writer, Instant(Boundary.AddHours(-1)), Instant(Boundary)));
        Assert.Equal("recorded", await Rate(writer, Instant(Boundary), Instant(Boundary.AddHours(1)), "3"));
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var snapshot = await new PostgresCatalog(reader).ReadAsync(
            new([row.Quote.VariantId], row.Quote.Destination, History: true, DisplayCurrency: "TRY"), Cancel);
        var view = new CatalogView(snapshot, new("en", "DE", "FR", "TRY") { SourceCurrency = "EUR" }, Now);
        var actual = Assert.Single(view.Offers(row.Quote.VariantId, history: true));
        Assert.Equal(observed, actual.Quote.ObservedAt);
        Assert.Equal((decimal?)value, actual.Estimate?.Rate?.Multiplier);
    }

    [Fact]
    public async Task OriginalOffersSurviveConversionGapsAndRevocation()
    {
        var db = await Published();
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var feeds = new RefreshDb(fixture, db);
        await StartFeeds(feeds, Boundary);
        await AllowRates(db);
        await using var app = DemoServer.Create(0, TimeProvider.System, database: feeds.Reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var path = $"products/{FeedFixture.Id}/";
        var converted = DestinationQuery.Replace("EUR", "TRY") + "&sourceCurrency=eur";
        async Task<JsonNode> Read(string route, string query)
        {
            using var response = await client.GetAsync(path + route + query, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var bytes = await response.Content.ReadAsByteArrayAsync(Cancel);
            var result = JsonNode.Parse(bytes)!;
            var context = result["context"]!;
            if (query == converted)
            {
                Assert.Equal("EUR", (string?)context["sourceCurrency"]);
                Assert.Equal("TRY", (string?)context["currency"]);
            }
            return result["data"]!;
        }

        var original = await Read("offers", DestinationQuery);
        var native = Assert.Single(original.AsArray())!;
        Assert.False(native.AsObject().ContainsKey("estimate"));
        Assert.Equal(515m, (decimal)native["total"]!);
        var empty = Assert.Single((await Read("offers", converted)).AsArray())!;
        Assert.Null(empty["estimate"]!["rate"]);
        Assert.Null(empty["estimate"]!["price"]);
        var start = Instant(Boundary.AddDays(-1));
        var end = Instant(Boundary.AddDays(1));
        Assert.Equal("recorded", await Rate(writer, start, end));
        Assert.Equal("recorded", await Rate(writer, Instant(Boundary.AddMinutes(1)), end, "3"));
        var live = Assert.Single((await Read("offers", converted)).AsArray())!;
        var past = Assert.Single((await Read("price-history", converted)).AsArray())!;
        foreach (var item in new[] { live, past })
        {
            Assert.True(JsonNode.DeepEquals(native["quote"], item["quote"]));
            Assert.Equal(515m, (decimal)item["total"]!);
            Assert.Equal("import", (string?)item["section"]);
            Assert.False((bool)item["alertEligible"]!);
            var proof = item["estimate"]!["rate"]!;
            Assert.Equal("https://rates.example/day", (string?)proof["url"]);
            Assert.Equal("rates", (string?)proof["source"]);
            Assert.Equal(new string('a', 64), (string?)proof["digest"]);
            Assert.Equal("EUR", (string?)proof["fromCurrency"]);
            Assert.Equal("TRY", (string?)proof["toCurrency"]);
            Assert.Equal(1, (int)proof["grantVersion"]!);
        }
        Assert.Equal(1500m, (decimal)live["estimate"]!["price"]!);
        Assert.Equal(1545m, (decimal)live["estimate"]!["total"]!);
        Assert.Equal(1030m, (decimal)past["estimate"]!["total"]!);
        Assert.Equal(Boundary.AddMinutes(1), (DateTimeOffset)live["estimate"]!["rate"]!["publishedAt"]!);
        foreach (var other in new[] { converted.Replace("FR", "US"), converted.Replace("DE", "GB"),
            converted.Replace("eur", "usd"), DestinationQuery.Replace("EUR", "TRY") })
            Assert.Empty((await Read("offers", other)).AsArray());

        Assert.Equal("recorded", await Rate(writer, Instant(Boundary.AddSeconds(90)),
            Instant(Boundary.AddSeconds(100)), "4"));
        var expired = Assert.Single((await Read("offers", converted)).AsArray())!;
        Assert.Null(expired["estimate"]!["rate"]);
        Assert.Null(expired["estimate"]!["total"]);
        Assert.True(JsonNode.DeepEquals(original, await Read("offers", DestinationQuery)));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM alerts.notice"));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM ingestion.outbox"));
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM projection.price_sample"));
        await feeds.Grant("rates", 2, Usage.None);
        var withdrawn = Assert.Single((await Read("price-history", converted)).AsArray())!;
        Assert.Null(withdrawn["estimate"]!["rate"]);
        Assert.Equal(515m, (decimal)withdrawn["total"]!);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.rate"));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM rights.rate_pair"));
        Assert.True(JsonNode.DeepEquals(original, await Read("offers", DestinationQuery)));
    }

    [Theory]
    [InlineData(Usage.Display)]
    [InlineData(Usage.History)]
    [InlineData(Usage.Commercial)]
    [InlineData(Usage.Store)]
    [InlineData(Usage.Read)]
    public async Task EveryRatePermissionIsRequired(Usage missing)
    {
        var db = await Published();
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, "rates", new(1, RateRights & ~missing, Now.AddDays(1)), Cancel);
        await Denied("P1005", () => Execute(rights, AllowPair));
        await ChangeGrantAsync(rights, "rates", new(2, RateRights, Now.AddDays(1)), Cancel);
        await Denied("P1005", () => Execute(rights, AllowPair));
        await Execute(rights, AllowPair.Replace("'rates',1", "'rates',2"));
    }

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_ingestion")]
    [InlineData("test_account")]
    [InlineData("test_projection")]
    [InlineData("test_rights")]
    public async Task RateRolesCannotAssumeEachOthersPermissions(string role)
    {
        var db = await Published();
        await AllowRates(db);
        await using var connection = await fixture.Connect(db, role);
        foreach (var table in new[] { "rights.rate_pair", "rights.active_rates", "projection.rate" })
            await Denied("42501", () => Execute(connection, $"SELECT * FROM {table}"));
        if (role != "test_rights")
            await Denied("42501", () => Execute(connection, AllowPair));
        if (role != "test_projection")
            await Denied("42501", () => Rate(connection, Instant(Boundary), Instant(Now)));
        if (role != "test_reader")
            await Denied("42501", () => Execute(connection, "SELECT read_model.priced_product('id','{}',true,'TRY')"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.01")]
    [InlineData("1000000.0000000001")]
    [InlineData("1.12345678901")]
    [InlineData("'Infinity'")]
    [InlineData("'NaN'")]
    [InlineData("NULL")]
    [InlineData("1", "NULL")]
    [InlineData("1", "repeat('a',63)")]
    [InlineData("1", "repeat('z',64)")]
    public async Task InvalidReferenceDataCannotOccupyAnInstant(string factor, string digest = "repeat('a',64)")
    {
        var db = await Published();
        await AllowRates(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        var at = Instant(Boundary);
        var end = Instant(Now);
        Assert.Equal("invalid", await Rate(writer, at, end, factor, digest));
        Assert.Equal("recorded", await Rate(writer, at, end, "1000000"));
    }

    [Fact]
    public async Task OnlyAnExactRateReplayIsIdempotent()
    {
        var db = await Published();
        await AllowRates(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        var at = Instant(Boundary);
        var end = Instant(Now);
        Assert.Equal("forbidden", await Rate(writer, at, end, source: "demo"));
        Assert.Equal("forbidden", await Rate(writer, at, end, revision: 2));
        Assert.Equal("forbidden", await Rate(writer, at, end, from: "TRY", to: "EUR"));
        Assert.Equal("forbidden", await Rate(writer, at, end, from: "GBP"));
        Assert.Equal("forbidden", await Rate(writer, at, end, to: "USD"));
        foreach (var start in new[] { "'-infinity'", "'0001-01-01 BC'", "now()+interval '1 day'", "NULL" })
            Assert.Equal("invalid", await Rate(writer, start, "now()+interval '2 days'"));
        foreach (var until in new[] { at, "'infinity'", "'10000-01-01 00:00:00+00'", "NULL" })
            Assert.Equal("invalid", await Rate(writer, at, until));
        Assert.Equal("recorded", await Rate(writer, at, end));
        Assert.Equal("duplicate", await Rate(writer, at, end, "2.0"));
        Assert.Equal("conflict", await Rate(writer, at, end, "2.0000000001"));
        Assert.Equal("conflict", await Rate(writer, at, end, digest: "repeat('b',64)"));
        Assert.Equal("conflict", await Rate(writer, at, Instant(Now.AddSeconds(1))));
        Assert.Equal("duplicate", await Rate(writer, at, end));
        Assert.Equal("recorded", await Rate(writer, "'0001-01-01 00:00:00+00'",
            "'9999-12-31 23:59:59.999999+00'", "0.0000000001"));
    }

    [Fact]
    public async Task ExpiredRatesDisappearBeforeBoundedCleanup()
    {
        var db = await Published();
        await using var admin = await fixture.Connect(db);
        await using var feeds = new RefreshDb(fixture, db);
        await AllowRates(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        Assert.Equal(257L, await Scalar(writer, """
            SELECT count(*) FROM generate_series(1,257) AS n
            WHERE projection.record_rate('rates',1,'EUR','TRY',now()-n*interval '1 minute',
                now()+interval '1 hour',2,repeat('a',64))='recorded'
            """));
        var query = new CatalogRead(["ananda-stealth"], new("DE", "FR", "EUR"), DisplayCurrency: "TRY");
        var reader = new PostgresCatalog(feeds.Reader);
        async Task<ReferenceRate?> Read() => Assert.Single((await reader.ReadAsync(query, Cancel)).Listings).Reference;
        Assert.NotNull(await Read());
        await Execute(admin, "UPDATE rights.source SET expires_at=now()-interval '1 hour' WHERE source='rates'");
        Assert.Null(await Read());
        Assert.Equal("forbidden", await Rate(writer, Instant(Boundary), Instant(Now)));
        Assert.Equal(257L, await Scalar(admin, "SELECT count(*) FROM projection.rate"));
        Assert.Equal(256L, await Scalar(writer, "SELECT projection.expire_fields()"));
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM projection.rate"));
        Assert.Equal("expired", await ExpireFieldsAsync(feeds.Publisher, Cancel));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.rate"));
        Assert.Equal("idle", await ExpireFieldsAsync(feeds.Publisher, Cancel));
    }

    [Fact]
    public async Task ABlockedRateWriterRechecksTheSourceVersion()
    {
        var db = await Published();
        await AllowRates(db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var change = await rights.BeginTransactionAsync(Cancel);
        await ChangeGrantAsync(rights, "rates", new(2, RateRights, Now.AddDays(1)), Cancel);
        await Execute(rights, AllowPair.Replace("'rates',1", "'rates',2"));
        var old = Rate(writer, Instant(Boundary), Instant(Now));
        await WaitForBlock(admin, rights, writer);
        await change.CommitAsync(Cancel);
        Assert.Equal("forbidden", await old);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.rate"));
        Assert.Equal("recorded", await Rate(writer, Instant(Boundary), Instant(Now), revision: 2));
    }
}
