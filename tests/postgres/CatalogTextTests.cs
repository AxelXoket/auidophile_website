using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Npgsql;
using NpgsqlTypes;
using Xunit;
using static Catalog.Publication.PostgresPublisher;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const Usage TextAccess = FieldAccess | Usage.Search;
    private const string TextSite = "editorial";
    private const string TextUrl = "https://editorial.invalid/notes";
    private static string TextHash(string body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    private async Task<string> WithTextGrants(Usage source = TextAccess, Usage field = TextAccess)
    {
        var db = await Published();
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, TextSite, new(1, source, Now.AddDays(1)), Cancel);
        foreach (var kind in new[] { "description", "keywords", "review-excerpt" })
            await Permit(rights, TextSite, kind, flags: field);
        foreach (var variant in Seed.Variants)
            await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(variant)}',1,'v1')");
        return db;
    }

    private static async Task<Guid> PublishText(NpgsqlConnection rights, string body, string lang = "en",
        string kind = "description", string? product = null, long hardware = 1, long parent = 1,
        long revision = 1, string url = TextUrl, string? digest = null, Guid? previous = null)
    {
        await using var cmd = new NpgsqlCommand("SELECT rights.publish_text($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)", rights);
        foreach (object value in new object[] { product ?? Unit.Id, hardware, lang, kind, TextSite, parent,
            revision, url, body, digest ?? TextHash(body) })
            cmd.Parameters.AddWithValue(value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)previous ?? DBNull.Value);
        return (Guid)(await cmd.ExecuteScalarAsync(Cancel))!;
    }

    private static string TextQuery(string lang, string q) =>
        "search" + DestinationQuery.Replace("lang=tr", "lang=" + lang) + "&q=" + Uri.EscapeDataString(q);

    [Theory]
    [InlineData("en", "walking", "s12-pro")]
    [InlineData("en", "cushions walk", "s12-pro")]
    [InlineData("en", "walk & cushion", "s12-pro")]
    [InlineData("en", "commute", "s12-pro")]
    [InlineData("en", "treble", "s12-pro")]
    [InlineData("tr", "kulaklıklar", "s12-pro")]
    [InlineData("tr", "KULAKLIK", "s12-pro")]
    [InlineData("tr", "İPEKSİ", "s12-pro")]
    [InlineData("tr", "bass", null)]
    [InlineData("en", "kulaklık", null)]
    [InlineData("en", "bass comfort", null)]
    [InlineData("en", "the", null)]
    [InlineData("en", "bass | absent", null)]
    [InlineData("en", "HD 60", null)]
    [InlineData("en", "HD6000", null)]
    [InlineData("en", "HE1K Stealth", "he1000-stealth")]
    [InlineData("en", "Ananda", "ananda-stealth")]
    [InlineData("en", "Ananda Stelth", "ananda-stealth")]
    public async Task CatalogWordsRespectLanguageAndModelCodes(string lang, string q, string? expected)
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        await PublishText(rights, "Cushioned walks and bass. Ananda Ananda Stelth HD 60 HD6000.");
        await PublishText(rights, "Comfort commute", kind: "keywords");
        await PublishText(rights, "Gentle treble", kind: "review-excerpt");
        await PublishText(rights, "İpeksi kulaklık", lang: "tr");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var page = (await client.GetFromJsonAsync<JsonNode>(TextQuery(lang, q), Cancel))!;
        var rows = page["data"]!.AsArray();
        if (expected is null) Assert.Empty(rows);
        else
        {
            var match = Assert.Single(rows)!;
            Assert.Equal(expected, (string?)match["variant"]!["id"]);
            Assert.False(match.AsObject().ContainsKey("editorial"));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task CatalogTextIsAttributedAndSearchNeedsBothGrants(bool source, bool field)
    {
        var db = await WithTextGrants(source ? TextAccess : FieldAccess, field ? TextAccess : FieldAccess);
        await using var rights = await fixture.Connect(db, "test_rights");
        const string body = "Wide stage and balanced bass";
        await PublishText(rights, body);
        await PublishText(rights, "Rehearsal", kind: "keywords");
        await PublishText(rights, "Open vocals", kind: "review-excerpt");
        await PublishText(rights, "İpeksi", lang: "tr");
        await using var admin = await fixture.Connect(db);
        Assert.Equal(source && field ? 4L : 0L,
            await Scalar(admin, "SELECT count(terms) FROM projection.editorial"));
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var target = DestinationQuery.Replace("lang=tr", "lang=en");
        async Task<JsonNode> Read(string path) => (await client.GetFromJsonAsync<JsonNode>(path, Cancel))!["data"]!;
        var product = await Read($"products/{Unit.Id}" + target);
        var text = product["editorial"]!.AsArray();
        Assert.Equal(new[] { "description", "keywords", "review-excerpt" },
            text.Select(t => (string)t!["kind"]!).ToArray());
        var first = text[0]!;
        Assert.Equal(body, (string?)first["body"]);
        Assert.Equal(TextHash(body), (string?)first["digest"]);
        Assert.Equal("v1", (string?)first["revision"]);
        Assert.Equal(TextUrl, (string?)first["url"]);
        Assert.Equal(TextSite, (string?)first["source"]);
        Assert.Equal("license-v1", (string?)first["license"]);
        Assert.Equal("en", (string?)first["lang"]);
        Assert.Equal(Unit.Id, (string?)first["variantId"]);
        Assert.True(first["expiresAt"]!.GetValue<DateTimeOffset>() > first["reviewedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal("İpeksi", (string?)Assert.Single((await Read($"products/{Unit.Id}" + DestinationQuery))
            ["editorial"]!.AsArray())!["body"]);
        using var pair = await client.PostAsJsonAsync("comparisons" + target,
            new { ids = new[] { Unit.Id, "ananda-stealth" } }, Cancel);
        var items = (await pair.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["data"]!.AsArray();
        Assert.True(JsonNode.DeepEquals(text, items[0]!["editorial"]));
        Assert.False(items[1]!.AsObject().ContainsKey("editorial"));
        var hits = (await Read(TextQuery("en", "balanced bass"))).AsArray();
        Assert.Equal(source && field ? 1 : 0, hits.Count);
        Assert.Empty((await Read(TextQuery("en", "balanced bass") + "&form=over-ear")).AsArray());
        Assert.Empty((await Read(TextQuery("en", "balanced bass") + "&maxTotal=1")).AsArray());
        Assert.All((await Read("products" + target)).AsArray(), row => Assert.False(row!.AsObject().ContainsKey("editorial")));
    }

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_projection")]
    [InlineData("test_account")]
    public async Task OnlyTheRightsDeskCanPublishCatalogText(string role)
    {
        var db = await WithTextGrants();
        await using var denied = await fixture.Connect(db, role);
        await Denied("42501", () => PublishText(denied, "Hidden"));
        await Denied("42501", () => Scalar(denied, "SELECT body FROM projection.editorial"));
    }

    [Theory]
    [InlineData("hardware", "P1004")]
    [InlineData("parent", "P1004")]
    [InlineData("revision", "P1004")]
    [InlineData("host", "P1004")]
    [InlineData("http", "23514")]
    [InlineData("query", "23514")]
    [InlineData("hash", "23514")]
    [InlineData("language", "23514")]
    [InlineData("markup", "23514")]
    [InlineData("control", "23514")]
    [InlineData("blank", "23514")]
    [InlineData("overflow", "23514")]
    [InlineData("wrong-ticket", "P1001")]
    public async Task RejectedTextNeverOverwritesAnApprovedEntry(string reason, string code)
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        var first = await PublishText(rights, "Smooth vocals");
        string body = reason switch
        {
            "control" => "x\ny", "overflow" => new('a', 1401), "blank" => "  ", "markup" => "<em>New</em>",
            _ => "Changed text"
        };
        var address = reason switch
        {
            "host" => TextUrl.Replace(".invalid", ".invalid.other"),
            "http" => TextUrl.Replace("https", "http"), "query" => TextUrl + "?private=1", _ => TextUrl
        };
        await Denied(code, () => PublishText(rights, body, lang: reason == "language" ? "de" : "en",
            hardware: reason == "hardware" ? 2 : 1, parent: reason == "parent" ? 2 : 1,
            revision: reason == "revision" ? 2 : 1, url: address,
            digest: reason == "hash" ? TextHash("Earlier text") : null,
            previous: reason switch { "language" => null, "wrong-ticket" => Guid.NewGuid(), _ => first }));
        await using var admin = await fixture.Connect(db);
        Assert.Equal("Smooth vocals", await Scalar(admin, $"SELECT body FROM projection.editorial WHERE ticket='{first}'"));
    }

    [Theory]
    [InlineData(Usage.Display, true)]
    [InlineData(Usage.Display, false)]
    [InlineData(Usage.Read, true)]
    [InlineData(Usage.Read, false)]
    [InlineData(Usage.Store, true)]
    [InlineData(Usage.Store, false)]
    [InlineData(Usage.Commercial, true)]
    [InlineData(Usage.Commercial, false)]
    public async Task EachCatalogTextPermissionIsRequired(Usage bit, bool parent)
    {
        var db = await WithTextGrants(parent ? TextAccess & ~bit : TextAccess, parent ? TextAccess : TextAccess & ~bit);
        await using var rights = await fixture.Connect(db, "test_rights");
        await Denied("P1004", () => PublishText(rights, "Live text"));
    }

    [Fact]
    public async Task ParallelReviewCannotReplaceOrRemoveTheWinningText()
    {
        var db = await WithTextGrants();
        await using var first = await fixture.Connect(db, "test_rights");
        await using var second = await fixture.Connect(db, "test_rights");
        await using var monitor = await fixture.Connect(db);
        var ticket = await PublishText(first, "Original");
        await using var tx = await first.BeginTransactionAsync(Cancel);
        var next = await PublishText(first, "Winner", previous: ticket);
        var late = PublishText(second, "Stale", previous: ticket);
        await WaitForBlock(monitor, first, second);
        await tx.CommitAsync(Cancel);
        await Denied("P1001", () => late);
        Task<object?> Remove(Guid key) => Scalar(first,
            $"SELECT rights.remove_text('{Unit.Id}','en','description','{key}')");
        Assert.Equal(false, await Remove(ticket));
        Assert.Equal("Winner", await Scalar(monitor, "SELECT body FROM projection.editorial"));
        Assert.Equal(true, await Remove(next));
        Assert.Equal(0L, await Scalar(monitor, "SELECT count(*) FROM projection.editorial"));
    }

    [Theory]
    [InlineData("hardware")]
    [InlineData("field")]
    [InlineData("source")]
    [InlineData("source-expiry")]
    [InlineData("field-expiry")]
    public async Task HiddenTextLeavesNoSearchHitBeforeCleanup(string reason)
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await PublishText(rights, "Warm vocals");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var pg = new PostgresCatalog(reader);
        async Task<string[]> Hits()
        {
            BrowseRequest request = new("en", "vocals", "vocals", [], [], [], [], null, null, false, false, 5, false, null);
            var result = await pg.ReadAsync(new(null, new("DE", "FR", "EUR"), Browse: request), Cancel);
            return result.Window!.Ids;
        }
        async Task<CatalogText[]> Details() => [.. (await pg.ReadAsync(new([Unit.Id], null, Fields: true), Cancel)).Editorial];
        Assert.Equal(Unit.Id, Assert.Single(await Hits()));
        Assert.Equal("Warm vocals", Assert.Single(await Details()).Body);
        switch (reason)
        {
            case "hardware": await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Unit)}',2,'v2')"); break;
            case "field": await Permit(rights, TextSite, "description", version: 2, flags: TextAccess); break;
            case "source": await ChangeGrantAsync(rights, TextSite, new(2, TextAccess, Now.AddDays(1)), Cancel); break;
            case "source-expiry": await Execute(admin,
                $"UPDATE rights.source SET expires_at=clock_timestamp()-interval '1 hour' WHERE source='{TextSite}'"); break;
            case "field-expiry": await Execute(admin,
                $"UPDATE rights.field_grant SET expires_at=clock_timestamp()-interval '1 hour' WHERE source='{TextSite}'"); break;
        }
        Assert.Empty(await Hits());
        Assert.Empty(await Details());
        var retained = reason.EndsWith("-expiry", StringComparison.Ordinal) ? 1L : 0L;
        Assert.Equal(retained, await Scalar(admin, "SELECT count(*) FROM projection.editorial"));
        Assert.Equal(retained, await Scalar(writer, "SELECT projection.expire_fields()"));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.editorial"));
        Assert.Equal(0L, await Scalar(writer, "SELECT projection.expire_fields()"));
    }

    [Fact]
    public async Task WordSearchPagesAreUniqueAndBoundToTheFirstExpiringGrant()
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var admin = await fixture.Connect(db);
        var clock = new FixedTime();
        await Permit(rights, TextSite, "description", version: 2, flags: TextAccess, expiry: "2 minutes");
        var expiry = new DateTimeOffset((DateTime)(await Scalar(admin,
            $"SELECT expires_at FROM rights.field_grant WHERE source='{TextSite}' AND field='description'"))!);
        foreach (var id in new[] { Unit.Id, "ananda-stealth" })
        {
            await PublishText(rights, "Bass and comfort", product: id, revision: 2);
            await PublishText(rights, "Bass comfort", product: id, kind: "keywords");
        }
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, clock, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var query = TextQuery("en", "bass comfort") + "&limit=1";
        async Task<JsonNode> Page(string path) => (await client.GetFromJsonAsync<JsonNode>(path, Cancel))!;
        var first = await Page(query);
        var cursor = (string)first["nextCursor"]!;
        var anchor = JsonSerializer.Deserialize<PageAnchor>(
            Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(cursor))!;
        Assert.Equal(expiry, anchor.Until);
        var next = query + "&after=" + cursor;
        var last = await Page(next);
        Assert.Equal("ananda-stealth", (string?)Assert.Single(first["data"]!.AsArray())!["variant"]!["id"]);
        Assert.Equal(Unit.Id, (string?)Assert.Single(last["data"]!.AsArray())!["variant"]!["id"]);
        Assert.Null(last["nextCursor"]);
        foreach (var changed in new[] { next.Replace("lang=en", "lang=tr"), next.Replace("bass%20comfort", "basscomfort"),
            next.Replace("bass%20comfort", Uri.EscapeDataString("bass comfort𝟔")) })
        {
            using var invalid = await client.GetAsync(changed, Cancel);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        }
        clock.Now = expiry;
        using var timed = await client.GetAsync(next, Cancel);
        Assert.Equal(HttpStatusCode.Conflict, timed.StatusCode);
        clock.Now = DateTimeOffset.UtcNow;
        await PublishText(rights, "Bass comfort", kind: "review-excerpt");
        using var stale = await client.GetAsync(next, Cancel);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Theory]
    [InlineData("maxTotal=100")]
    [InlineData("inStock=true")]
    [InlineData("maxWeight=25")]
    public async Task WordSearchFallsBackWhenNoNamePassesTheFilters(string filter)
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        foreach (var name in new[] { "a", "b" })
        {
            await ChangeGrantAsync(rights, name, new(1, TextAccess, Now.AddDays(1)), Cancel);
            await Permit(rights, name, Weight.Kind, flags: TextAccess);
            Assert.Equal("recorded", await RecordFieldAsync(writer, Claim(name, Weight), Cancel));
        }
        var policy = await ChangeGrantAsync(rights, "demo", new(2, TextAccess, Now.AddDays(1)), Cancel);
        var target = new Destination("DE", "FR", "EUR");
        var at = DateTimeOffset.UtcNow.AddSeconds(-5);
        var named = new Listing("demo", 2, new("ananda-stealth", target, 101, 0, 0,
            filter == "inStock=true" ? 0 : 1, true, at));
        var match = new Listing("demo", 2, new(Unit.Id, target, 99, 0, 0, 1, true, at));
        Assert.True(await PublishAsync(writer, Seed with
        {
            PublicationVersion = Seed.PublicationVersion + 1, RightsVersion = policy, Listings = [named, match], History = []
        }, Cancel));
        await PublishText(rights, "Compared with Ananda");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var path = TextQuery("en", "Ananda");
        async Task<JsonArray> Rows(string query) =>
            (await client.GetFromJsonAsync<JsonNode>(query, Cancel))!["data"]!.AsArray();
        Assert.Equal("ananda-stealth", (string?)Assert.Single(await Rows(path))!["variant"]!["id"]);
        Assert.Equal(Unit.Id, (string?)Assert.Single(await Rows(path + "&" + filter))!["variant"]!["id"]);
        Assert.Empty(await Rows(path + "&" + filter + "&form=over-ear"));
        if (filter == "maxWeight=25")
        {
            await Permit(rights, "a", Weight.Kind, version: 2);
            Assert.Empty(await Rows(path + "&" + filter));
        }
    }

    [Fact]
    public async Task WithdrawnTextCannotBeReplayedAsTheFirstReview()
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        var ticket = await PublishText(rights, "Original");
        Assert.Equal(true, await Scalar(rights,
            $"SELECT rights.remove_text('{Unit.Id}','en','description','{ticket}')"));
        await Denied("P1001", () => PublishText(rights, "Original"));
        await using var admin = await fixture.Connect(db);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.editorial"));
        var tombstone = (Guid)(await Scalar(rights,
            $"SELECT ticket FROM rights.text_revision WHERE id='{Unit.Id}' AND withdrawn AND prior='{ticket}'"))!;
        var fresh = await PublishText(rights, "New text", previous: tombstone);
        Assert.Equal(fresh, await Scalar(rights,
            $"SELECT ticket FROM rights.text_revision WHERE id='{Unit.Id}' AND NOT withdrawn AND prior='{tombstone}'"));
    }

    [Theory]
    [InlineData("speaker ٦")]
    [InlineData("speaker ６")]
    [InlineData("speaker 𝟔")]
    [InlineData("speaker 6")]
    public async Task NumericQueriesCannotMatchUnrelatedCatalogText(string query)
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        var sibling = new Variant("other", "Sample", "Headset " + query.Split(' ')[1], "over-ear");
        Assert.True(await PublishAsync(writer, Seed with {
            RightsVersion = (long)(await Scalar(admin, "SELECT rights FROM projection.checkpoint"))!,
            PublicationVersion = Seed.PublicationVersion + 1, Variants = [.. Seed.Variants, sibling]
        }, Cancel));
        await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(sibling)}',1,'v1')");
        await PublishText(rights, query);
        await PublishText(rights, query, product: sibling.Id);
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        async Task<JsonArray> Search(string q) =>
            (await client.GetFromJsonAsync<JsonNode>(TextQuery("en", q), Cancel))!["data"]!.AsArray();
        Assert.Equal(sibling.Id, (string?)Assert.Single(await Search(sibling.Model))!["variant"]!["id"]);
        Assert.Empty(await Search(query));
    }

    [Theory]
    [InlineData("HE1000𝟔 Stealth", null)]
    [InlineData("HE1000𝟔 stelth", null)]
    [InlineData("HE1000 Stealth", "he1000-stealth")]
    [InlineData("HE1000 stelth", "he1000-stealth")]
    [InlineData("HD 𝟔𝟎", null)]
    [InlineData("HD 𝟔𝟎𝟎", "math")]
    [InlineData("HD ٦٠", null)]
    [InlineData("HD ٦٠٠", "arabic")]
    [InlineData("HD ６０", null)]
    [InlineData("HD ６００", "wide")]
    [InlineData("HD 60", null)]
    [InlineData("HD-600", "standard")]
    public async Task ModelSearchPreservesDecimalDigits(string query, string? expected)
    {
        var db = await Published();
        await using var writer = await fixture.Connect(db, "test_projection");
        Variant[] variants = [
            .. Seed.Variants, new("math", "Sample", "HD 𝟔𝟎𝟎", "over-ear"),
            new("arabic", "Sample", "HD ٦٠٠", "over-ear"), new("wide", "Sample", "HD ６００", "over-ear"),
            new("standard", "Sample", "HD 600", "over-ear") ];
        Assert.True(await PublishAsync(writer, Seed with {
            PublicationVersion = Seed.PublicationVersion + 1, Variants = [.. variants], Listings = [], History = []
        }, Cancel));
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var page = (await client.GetFromJsonAsync<JsonNode>(TextQuery("en", query), Cancel))!;
        var stored = page["data"]!.AsArray().Select(row => (string)row!["variant"]!["id"]!).ToArray();
        BrowseRequest request = new("en", query, CatalogQuery.SearchTerm(query), [], [], [], [],
            null, null, false, false, 24, false, null);
        var memory = CatalogQuery.Select(variants, request).Select(v => v.Id).ToArray();
        string[] wanted = expected is null ? [] : [expected];
        Assert.Multiple(() => Assert.Equal(wanted, stored), () => Assert.Equal(wanted, memory));
    }

    [Fact]
    public async Task MatchingWordsCannotUseAnotherFieldsPermission()
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var admin = await fixture.Connect(db);
        await PublishText(rights, "Vocals");
        await PublishText(rights, "Comfort", kind: "keywords");
        await PublishText(rights, "Vocals", kind: "keywords", lang: "tr");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        async Task<JsonNode> Page(string query, string extra = "") =>
            (await client.GetFromJsonAsync<JsonNode>(TextQuery("en", query) + extra, Cancel))!;
        Assert.Single((await Page("vocals"))["data"]!.AsArray());
        await Execute(admin, $"""
            UPDATE rights.field_grant SET expires_at=clock_timestamp()-interval '1 hour'
            WHERE source='{TextSite}' AND field='description'
            """);
        Assert.Equal(3L, await Scalar(admin, "SELECT count(*) FROM projection.editorial"));
        Assert.Empty((await Page("vocals"))["data"]!.AsArray());
        var filtered = await Page("vocals", "&form=" + Unit.Form + "&limit=1");
        Assert.Empty(filtered["data"]!.AsArray());
        Assert.Null(filtered["nextCursor"]);
        Assert.Equal(Unit.Id, (string?)Assert.Single((await Page("comfort"))["data"]!.AsArray())!["variant"]!["id"]);
    }
}
