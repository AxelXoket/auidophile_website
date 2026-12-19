using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Ingestion;
using Npgsql;
using Xunit;
using static FeedFixture;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static Task<bool> Rebuild(NpgsqlConnection writer, Snapshot current, Snapshot? original) =>
        RebuildCatalogAsync(writer, current.RightsVersion, current.PublicationVersion, original, liveOnly: false, Cancel);

    private static async Task StartFeeds(RefreshDb feeds, DateTimeOffset time)
    {
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(time, null));
        await feeds.Register("shop", false);
        await feeds.Import("shop", List(time));
        Assert.Contains((await feeds.Read()).Variants, product => product.Id == Id);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("older")]
    [InlineData("newer")]
    public async Task RebuildCannotTrustAnInconsistentEvidenceCursor(string damage)
    {
        var db = await WithEvidence();
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var feeds = new RefreshDb(fixture, db);
        foreach (var source in new[] { "a", "b" })
            Assert.Equal("recorded", await RecordFieldAsync(writer, Claim(source, Weight), Cancel));
        Assert.Single(await Fields(feeds.Reader));
        var last = Claim("a", Weight, 2) with { Digest = new string('d', 64) };
        Assert.Equal("recorded", await RecordFieldAsync(writer, last, Cancel));
        Assert.Equal(true, await Scalar(rights,
            $"SELECT rights.decide_field('s12-pro','weight','a',2,'{last.Digest}',false)"));
        Assert.Empty(await Fields(feeds.Reader));
        var current = await feeds.Read();
        await Execute(admin, damage switch
        {
            "missing" => "DELETE FROM projection.field_cursor WHERE source='a'",
            "older" => "UPDATE projection.field_cursor SET sequence=1 WHERE source='a'",
            _ => "UPDATE projection.field_cursor SET sequence=3 WHERE source='a'"
        });
        await Denied("P1004", () => Rebuild(writer, current, Seed));
        Assert.Equal(2L, await Scalar(admin, "SELECT sequence FROM projection.evidence_head WHERE source='a'"));
        Assert.Empty(await Fields(feeds.Reader));
        Assert.Equal(current.PublicationVersion, (await feeds.Read()).PublicationVersion);
    }

    [Fact]
    public async Task MissingFingerprintCannotTurnARealCatalogIntoAnEmptyInput()
    {
        var db = await Published();
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, "UPDATE projection.checkpoint SET fingerprint=NULL");
        await Denied("P1003", () => Rebuild(writer, Seed, null));
        Assert.Equal((long)Seed.Variants.Length, await Scalar(admin, "SELECT count(*) FROM projection.variant"));
        Assert.Equal((long)(Seed.Listings.Length + Seed.History.Length),
            await Scalar(admin, "SELECT count(*) FROM projection.listing"));
    }

    [Fact]
    public async Task RebuildRepairsOnlyTheDerivedIndexAndKeepsTheLatestRejection()
    {
        var db = await WithEvidence();
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var feeds = new RefreshDb(fixture, db);
        foreach (var source in new[] { "a", "b" })
            Assert.Equal("recorded", await RecordFieldAsync(writer, Claim(source, Weight), Cancel));
        await Execute(admin, "DELETE FROM projection.evidence_head");
        Assert.Empty(await Fields(feeds.Reader));
        Assert.True(await Rebuild(writer, await feeds.Read(), Seed));
        Assert.Single(await Fields(feeds.Reader));
        var last = Claim("a", Weight, 2) with { Digest = new string('e', 64) };
        Assert.Equal("recorded", await RecordFieldAsync(writer, last, Cancel));
        Assert.Equal(true, await Scalar(rights,
            $"SELECT rights.decide_field('s12-pro','weight','a',2,'{last.Digest}',false)"));
        await Execute(admin, "UPDATE projection.evidence_head SET sequence=1 WHERE source='a'");
        Assert.Single(await Fields(feeds.Reader));
        Assert.True(await Rebuild(writer, await feeds.Read(), Seed));
        Assert.Empty(await Fields(feeds.Reader));
        Assert.Equal(2L, await Scalar(admin, "SELECT sequence FROM projection.field_cursor WHERE source='a'"));
        Assert.Equal(false, await Scalar(admin, "SELECT accepted FROM projection.review WHERE source='a' AND sequence=2"));
        await feeds.Grant("a", 2, Usage.None);
        Assert.False(await Rebuild(writer, await feeds.Read(), Seed));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.evidence_head WHERE source='a'"));
    }

    [Fact]
    public async Task RebuildSwapsCuratedAndVerifiedProductsTogether()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await StartFeeds(feeds, FeedTime);
        var original = await feeds.Read();
        var originalPrices = await Scalar(admin, "SELECT jsonb_agg(p ORDER BY source,id,observed_at) FROM projection.price_sample p");
        Assert.IsType<string>(originalPrices);
        await Execute(admin, """
            DELETE FROM projection.listing;
            DELETE FROM projection.variant WHERE id='s12-pro';
            UPDATE projection.variant SET body=jsonb_set(body,'{Model}','"Damaged"') WHERE id='he1000se';
            DELETE FROM projection.claim WHERE source='shop'
            """);
        var damaged = await feeds.Read();
        Assert.DoesNotContain(damaged.Variants, v => v.Id == Id || v.Id == Unit.Id);
        Assert.Empty(damaged.Listings);
        Assert.Empty(damaged.History);
        await using var api = DemoServer.Create(0, TimeProvider.System, database: feeds.Reader);
        await api.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(api.Urls.Single()));
        const string product = "products/" + Id;
        const string query = "?lang=en&market=DE&shipTo=FR&currency=EUR";
        async Task Missing()
        {
            foreach (var path in new[] { product, "products/s12-pro" })
            {
                using var result = await client.GetAsync(path + query, Cancel);
                Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
            }
        }
        await Missing();
        await using (var tx = await writer.BeginTransactionAsync(Cancel))
        {
            Assert.True(await Rebuild(writer, damaged, Seed));
            await Missing();
            await tx.RollbackAsync(Cancel);
        }
        await Missing();
        await using (var tx = await writer.BeginTransactionAsync(Cancel))
        {
            Assert.True(await Rebuild(writer, damaged, Seed));
            await Missing();
            await tx.CommitAsync(Cancel);
        }
        var restored = await feeds.Read();
        Assert.Equal(original.PublicationVersion + 1, restored.PublicationVersion);
        Assert.Equal(original.RightsVersion, restored.RightsVersion);
        Assert.Equal(original.Variants.OrderBy(v => v.Id), restored.Variants.OrderBy(v => v.Id));
        Assert.Equal(original.Listings.OrderBy(l => l.Quote.VariantId), restored.Listings.OrderBy(l => l.Quote.VariantId));
        Assert.Equal(original.History.OrderBy(l => l.Quote.VariantId), restored.History.OrderBy(l => l.Quote.VariantId));
        Assert.Equal(originalPrices, await Scalar(admin, "SELECT jsonb_agg(p ORDER BY source,id,observed_at) FROM projection.price_sample p"));
        var result = await client.GetFromJsonAsync<JsonNode>(product + query, Cancel);
        Assert.Equal(515, (decimal)result!["data"]!["lowestTotal"]!);
        Assert.Single((await client.GetFromJsonAsync<JsonNode>(product + "/price-history" + query, Cancel))!["data"]!.AsArray());
        var other = query.Replace("shipTo=FR", "shipTo=DE", StringComparison.Ordinal);
        Assert.Empty((await client.GetFromJsonAsync<JsonNode>(product + "/offers" + other, Cancel))!["data"]!.AsArray());
        Assert.Empty((await client.GetFromJsonAsync<JsonNode>(product + "/price-history" + other, Cancel))!["data"]!.AsArray());
        Assert.False(await Rebuild(writer, restored, Seed));
        Assert.Equal(restored.PublicationVersion, (await feeds.Read()).PublicationVersion);
        await Denied("P1002", () => Rebuild(writer, damaged, Seed));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("revision")]
    [InlineData("license")]
    [InlineData("model")]
    [InlineData("timestamp")]
    [InlineData("missing-barrier")]
    [InlineData("clock-barrier")]
    [InlineData("digest-only")]
    [InlineData("content-key")]
    public async Task DamagedInputsCannotReplaceTheServingCopy(string fault)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await StartFeeds(feeds, FeedTime);
        var before = await feeds.Read();
        var sql = fault switch
        {
            "missing" => "DELETE FROM ingestion.current_input",
            "revision" => "UPDATE ingestion.current_input SET revision=revision+1",
            "license" => "UPDATE ingestion.current_input SET grant_version=grant_version+1",
            "model" => """UPDATE ingestion.current_input SET items=jsonb_set(items,'{0,Variant,Model}','"Wrong"')""",
            "timestamp" => """UPDATE ingestion.current_input SET items=jsonb_set(items,'{0,Quote,ObservedAt}','"2020-01-01T00:00:00Z"')""",
            "missing-barrier" => "DELETE FROM projection.last_quote",
            "clock-barrier" => "UPDATE projection.last_quote SET observed_at=observed_at+interval '1 second'",
            "digest-only" => "UPDATE projection.last_quote SET digest=sha256(digest)",
            _ => "UPDATE ingestion.feed SET content_key=NULL"
        };
        await Execute(admin, sql + " WHERE source='shop'");
        await Denied("P1004", () => Rebuild(writer, before, Seed));
        Assert.Equal(before.PublicationVersion, (await feeds.Read()).PublicationVersion);
        Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM projection.claim"));
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM projection.price_sample"));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("replica")]
    [InlineData("conflict")]
    [InlineData("old")]
    public async Task RebuildNeverUpgradesAnUnverifiedFeed(string reason)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        var now = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", List(now, null));
        await feeds.Register("shop", false, reason == "root" ? "maker" : null);
        var other = List(now, reason == "replica" ? null : 500);
        if (reason == "conflict") Product(other)["mpn"] = "D2";
        await feeds.Import("shop", other);
        if (reason == "old")
            await Execute(admin, "UPDATE ingestion.feed SET checked_at=clock_timestamp()-interval '2 days 1 minute' WHERE source='shop'");
        await Execute(admin, "DELETE FROM projection.claim");
        Assert.True(await Rebuild(writer, await feeds.Read(), null));
        Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM projection.claim"));
        var result = await feeds.Read();
        Assert.Empty(result.Variants);
        Assert.Empty(result.Listings);
        Assert.Empty(result.History);
    }

    [Theory]
    [InlineData("rights")]
    [InlineData("publication")]
    [InlineData("withdrawn")]
    [InlineData("checked")]
    public async Task RebuildRejectsChangesDuringPreparation(string change)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var monitor = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        var time = FeedTime;
        await StartFeeds(feeds, time);
        var current = await feeds.Read();
        await Due(admin, "shop");
        if (change == "publication")
            Assert.Equal("queued", await feeds.Receive("shop", List(time.AddMinutes(1), 601)));
        await using var tx = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin, "SELECT 1 FROM projection.checkpoint FOR UPDATE");
        var pending = Rebuild(writer, current, Seed);
        await WaitForBlock(monitor, admin, writer);
        switch (change)
        {
            case "rights":
                await ChangeGrantAsync(admin, "shop", new(2, Usage.None, Now.AddDays(1)), Cancel);
                break;
            case "publication":
                Assert.Equal("published", await Scalar(admin, "SELECT projection.apply_next()"));
                break;
            case "withdrawn":
                using (var http = new HttpClient(new Transport(_ => new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Headers = { ETag = new("\"v1\""), CacheControl = new() { NoStore = true } }
                })))
                    Assert.Equal("withdrawn", await feeds.Queue.CollectNext(new FeedClient(http, TimeProvider.System), Cancel));
                break;
            default:
                Assert.Equal("unchanged", await feeds.Receive("shop", List(time)));
                break;
        }
        await tx.CommitAsync(Cancel);
        await Denied("P1002", () => pending);
        var after = await feeds.Read();
        if (change is "rights" or "withdrawn")
        {
            Assert.DoesNotContain(after.Variants, v => v.Id == Id);
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM ingestion.current_input WHERE source='shop'"));
        }
        else
            Assert.Equal(change == "publication" ? 601 : 500, Assert.Single(after.Listings, l => l.Source == "shop").Quote.Price);
        Assert.Equal("idle", await feeds.Publish());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("different")]
    [InlineData("rights")]
    [InlineData("publication")]
    [InlineData("invalid-mode")]
    public async Task RebuildRequiresTheExactAuthorizedPackage(string reason)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        var current = await feeds.Read();
        await Execute(admin, "DELETE FROM projection.listing");
        var supplied = reason switch
        {
            "missing" => null,
            "different" => Seed with { Listings = [] },
            _ => Seed
        };
        if (reason == "rights") current = current with { RightsVersion = current.RightsVersion - 1 };
        if (reason == "publication") current = current with { PublicationVersion = current.PublicationVersion + 1 };
        if (reason == "invalid-mode")
            await Denied("P1003", () => Execute(writer, $"""
                SELECT projection.rebuild_catalog({Seed.RightsVersion},{Seed.PublicationVersion},NULL,NULL)
                """));
        else
            await Denied(reason is "rights" or "publication" ? "P1002" : "P1003",
                () => Rebuild(writer, current, supplied));
        Assert.Empty((await feeds.Read()).Listings);
        Assert.True(await Rebuild(writer, Seed, Seed));
        Assert.NotEmpty((await feeds.Read()).Listings);
    }

    [Fact]
    public async Task WithdrawnCuratedPricesCannotBlockAFeedOnlyRepair()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        await StartFeeds(feeds, FeedTime);
        await feeds.Grant("demo", 2, Usage.None);
        await Execute(admin, "DELETE FROM projection.claim");
        var current = await feeds.Read();
        await Denied("P1005", () => Rebuild(writer, current, Seed));
        Assert.Empty((await feeds.Read()).Listings);
        Assert.True(await RebuildCatalogAsync(writer, current.RightsVersion, current.PublicationVersion,
            original: null, liveOnly: true, Cancel));
        var result = await feeds.Read();
        Assert.Equal("shop", Assert.Single(result.Listings).Source);
        Assert.Equal("shop", Assert.Single(result.History).Source);
        Assert.Contains(result.Variants, v => v.Id == Unit.Id);
    }

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_account")]
    [InlineData("test_rights")]
    [InlineData("test_ingestion")]
    [InlineData("test_projection")]
    public async Task RebuildKeepsItsInputsPrivate(string role)
    {
        var db = await Published();
        await using var user = await fixture.Connect(db, role);
        await Denied("42501", () => Execute(user, "SELECT * FROM ingestion.current_input"));
        await Denied("42501", () => Execute(user, "DELETE FROM ingestion.current_input"));
        await Denied("42501", () => Execute(user, "SELECT * FROM ingestion.rebuild_sources"));
        if (role == "test_projection")
            Assert.False(await Rebuild(user, Seed, Seed));
        else
            await Denied("42501", () => Rebuild(user, Seed, Seed));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task RebuildPreservesRemovedOfferOrdering(int minutes)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        var time = FeedTime;
        await StartFeeds(feeds, time);
        await Due(admin, "shop");
        await feeds.Import("shop", List(time.AddMinutes(1), null));
        await Execute(admin, "DELETE FROM projection.claim WHERE source='shop'");
        Assert.True(await Rebuild(writer, await feeds.Read(), null));
        await Due(admin, "shop");
        var late = List(time.AddMinutes(2), 1);
        Product(late)["offers"]!["dateModified"] = Product(List(time.AddMinutes(minutes)))["offers"]!["dateModified"]!.DeepClone();
        Assert.Equal("queued", await feeds.Receive("shop", late));
        Assert.Equal("rejected", await feeds.Publish());
        Assert.False(await Rebuild(writer, await feeds.Read(), null));
        Assert.Equal(2L, await Scalar(admin, "SELECT revision FROM ingestion.current_input WHERE source='shop'"));
        Assert.Empty((await feeds.Read()).Listings);
    }

    [Theory]
    [InlineData("demo")]
    [InlineData("shop")]
    [InlineData("field")]
    public async Task RebuildRollsBackWhenALicenseExpiresDuringTheSwap(string grant)
    {
        var db = await WithEvidence();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var monitor = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await StartFeeds(feeds, FeedTime);
        Assert.Equal("recorded", await RecordFieldAsync(writer, Claim("a", Weight), Cancel));
        await Execute(admin, "DELETE FROM projection.claim");
        var current = await feeds.Read();
        var target = grant == "field" ? "rights.field_grant" : "rights.source";
        var condition = grant == "field" ? "source='a' AND field='weight'" : $"source='{grant}'";
        await Execute(admin, $"UPDATE {target} SET expires_at=clock_timestamp()+interval '2 seconds' WHERE {condition}");
        await using var hold = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin, "SELECT 1 FROM projection.checkpoint FOR UPDATE");
        var pending = Rebuild(writer, current, Seed);
        await WaitForBlock(monitor, admin, writer);
        var remaining = $"SELECT extract(epoch FROM expires_at-clock_timestamp()) FROM {target} WHERE {condition}";
        Assert.True((decimal)(await Scalar(monitor, remaining))! > 0);
        await Execute(monitor, $"SELECT pg_sleep(({remaining})+0.1)");
        Assert.True((decimal)(await Scalar(monitor, remaining))! < 0);
        await hold.CommitAsync(Cancel);
        await Denied("P1005", () => pending);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.claim"));
        Assert.Equal(current.PublicationVersion, (await feeds.Read()).PublicationVersion);
    }

    [Fact]
    public async Task OnlyOneConcurrentRepairCanAdvanceTheCheckpoint()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var first = await fixture.Connect(db, "test_projection");
        await using var second = await fixture.Connect(db, "test_projection");
        var time = FeedTime;
        await StartFeeds(feeds, time);
        await Execute(admin, "DELETE FROM projection.claim");
        var current = await feeds.Read();
        await Due(admin, "shop");
        Assert.Equal("queued", await feeds.Receive("shop", List(time.AddMinutes(1), 410)));
        await using var hold = await first.BeginTransactionAsync(Cancel);
        Assert.True(await Rebuild(first, current, Seed));
        var pending = Rebuild(second, current, Seed);
        await WaitForBlock(admin, first, second);
        await hold.CommitAsync(Cancel);
        await Denied("P1002", () => pending);
        Assert.Equal(current.PublicationVersion + 1, (await feeds.Read()).PublicationVersion);
        Assert.Equal("published", await feeds.Publish());
        Assert.Equal("idle", await feeds.Publish());
        var result = await feeds.Read();
        Assert.Equal(current.PublicationVersion + 2, result.PublicationVersion);
        Assert.Equal(410m, Assert.Single(result.Listings, row => row.Source == "shop").Quote.Price);
        Assert.False(await Rebuild(first, result, Seed));
    }

    [Fact]
    public async Task RebuildCannotReplaceACompetingPackageAtTheSameVersion()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var monitor = await fixture.Connect(db);
        await using var first = await fixture.Connect(db, "test_projection");
        await using var second = await fixture.Connect(db, "test_projection");
        await feeds.Grant("unrelated", 1, Usage.None);
        var current = await feeds.Read();
        var replacement = Seed with
        {
            RightsVersion = current.RightsVersion,
            Variants = Seed.Variants.Replace(Unit, Unit with { Model = "New revision" })
        };
        await using var tx = await first.BeginTransactionAsync(Cancel);
        Assert.True(await PublishAsync(first, replacement, Cancel));
        var pending = Rebuild(second, current, Seed);
        await WaitForBlock(monitor, first, second);
        Assert.Equal(Unit, Assert.Single((await feeds.Read()).Variants, product => product.Id == Unit.Id));
        await tx.CommitAsync(Cancel);
        await Denied("P1002", () => pending);
        var published = await feeds.Read();
        Assert.Equal("New revision", Assert.Single(published.Variants, product => product.Id == Unit.Id).Model);
        Assert.Equal(current.PublicationVersion, published.PublicationVersion);
        Assert.Equal(current.RightsVersion, published.RightsVersion);
        Assert.False(await PublishAsync(second, replacement, Cancel));
        Assert.False(await Rebuild(second, published, replacement));
        await Denied("P1003", () => Rebuild(second, published, Seed));
    }
}
