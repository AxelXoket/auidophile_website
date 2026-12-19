using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Npgsql;
using Xunit;
using static Catalog.Publication.PostgresPublisher;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static async Task<JsonObject[]> CurrentClaims(NpgsqlConnection rights, string product)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT coalesce(jsonb_agg(to_jsonb(c) ORDER BY topic),'[]')::text
            FROM rights.current_claims($1,'{"Market":"DE","ShipTo":"FR","Currency":"EUR"}') c
            """, rights);
        cmd.Parameters.AddWithValue(product);
        var text = (string)(await cmd.ExecuteScalarAsync(Cancel))!;
        return JsonNode.Parse(text)!.AsArray().Select(c => c!.AsObject()).ToArray();
    }

    private static async Task<JsonObject[]> Events(NpgsqlConnection rights, string product, long? before = null)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT coalesce(jsonb_agg(to_jsonb(d)-'ordinality' ORDER BY ordinality),'[]')::text
            FROM rights.claim_history($1,$2) WITH ORDINALITY d
            """, rights);
        cmd.Parameters.AddWithValue(product);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bigint, (object?)before ?? DBNull.Value);
        return JsonNode.Parse((string)(await cmd.ExecuteScalarAsync(Cancel))!)!
            .AsArray().Select(e => e!.AsObject()).ToArray();
    }

    private static Task<object?> VersionAt(NpgsqlConnection admin) =>
        Scalar(admin, "SELECT publication+refresh_version FROM projection.checkpoint");

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_projection")]
    [InlineData("test_account")]
    [InlineData("test_checks")]
    [InlineData("test_ingestion")]
    public async Task OnlyRightsCanInspectTheDecisionRecord(string role)
    {
        var db = await WithEvidence();
        await using var client = await fixture.Connect(db, role);
        foreach (var query in new[] { "rights.current_claims('s12-pro')", "rights.claim_history('s12-pro')",
                     "projection.claim_decision", "projection.feed_receipt" })
        {
            var deniedRead = await ReadDenied(client, query);
            Assert.True(deniedRead, $"Expected denial for {query}");
        }
        await using var rights = await fixture.Connect(db, "test_rights");
        Assert.NotEmpty(await CurrentClaims(rights, Unit.Id));
        Assert.Empty(await Events(rights, Unit.Id));
        var denied = await Assert.ThrowsAsync<PostgresException>(() =>
            Execute(rights, "SELECT * FROM projection.claim_decision"));
        Assert.Equal("42501",denied.SqlState);
    }

    [Theory]
    [InlineData("independent")]
    [InlineData("conflict")]
    [InlineData("duplicate")]
    [InlineData("common-root")]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("next")]
    public async Task TechnicalDecisionsRequireCurrentEvidence(string scenario)
    {
        var db = await WithEvidence();
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        async Task<JsonObject[]> Weights() =>
            (await CurrentClaims(rights, Unit.Id)).Where(x => (string)x["topic"]! == Weight.Kind).ToArray();
        var first = Claim("a",Weight);
        var second = Claim("b",Weight);
        if (scenario == "common-root")
        {
            await Permit(rights,"b",Weight.Kind,2,root:"a");
            second = second with { FieldVersion = 2 };
        }
        if (scenario == "duplicate") second = second with { Digest = first.Digest };
        if (scenario == "conflict") second = second with { Value = Weight with { Number = 31 } };
        var version = (long)(await VersionAt(admin))!;
        await using (var tx = await writer.BeginTransactionAsync(Cancel))
        {
            Assert.Equal("recorded",await RecordFieldAsync(writer,first,Cancel));
            Assert.Equal("recorded",await RecordFieldAsync(writer,second,Cancel));
            Assert.Empty(await Events(rights,Unit.Id));
            await tx.RollbackAsync(Cancel);
        }
        Assert.Equal(version,await VersionAt(admin));
        Assert.Equal("recorded",await RecordFieldAsync(writer,first,Cancel));
        Assert.Equal("duplicate",await RecordFieldAsync(writer,first,Cancel));
        Assert.Empty(await Weights());
        Assert.Equal("recorded",await RecordFieldAsync(writer,second,Cancel));
        var history = await Events(rights,Unit.Id);
        Assert.Equal(new[]{version+2,version+1},history.Select(x=>(long)x["publication"]!));
        Assert.All(history,row=>Assert.Equal("recorded",(string)row["state"]!));
        if (scenario is "conflict" or "duplicate" or "common-root")
        {
            Assert.Empty(await Weights());
            return;
        }
        var claim = Assert.Single(await Weights());
        Assert.Equal("high",(string)claim["risk"]!);
        Assert.Equal("g",(string)claim["unit"]!);
        Assert.Equal(Weight.Number,(decimal)claim["value"]!["Number"]!);
        Assert.Equal(version+2,(long)claim["publication"]!);
        Assert.Equal(await Scalar(admin,"SELECT rights FROM projection.checkpoint"),(long)claim["policy"]!);
        Assert.Equal(2,claim["evidence"]!.AsArray().Count);
        if (scenario == "independent") return;
        if (scenario == "next")
        {
            Assert.Equal(true, await Scalar(rights,
                $"SELECT rights.decide_field('{Unit.Id}','weight','a',1,'{first.Digest}',true)"));
            Assert.NotNull(Assert.Single(await Weights())["evidence"]![0]!["ReviewedAt"]);
            Assert.Equal("recorded", await RecordFieldAsync(writer,first with { Sequence = 2 },Cancel));
            var evidence = Assert.Single(await Weights())["evidence"]![0]!;
            Assert.Null(evidence["ReviewedAt"]);
            Assert.Equal(2,(long)evidence["Sequence"]!);
            Assert.Equal<long?>(version+4,(long?)evidence["Publication"]);
            return;
        }
        if (scenario == "expired")
            await Execute(admin,"UPDATE rights.field_grant SET expires_at=now()-interval '1 minute' WHERE source='b'");
        else
            await Permit(rights,"b",Weight.Kind,2,flags:Usage.Read);
        Assert.Empty(await Weights());
        var remaining = await Events(rights,Unit.Id);
        Assert.Equal(2,remaining.Length);
        Assert.DoesNotContain("https",JsonSerializer.Serialize(remaining));
        Assert.DoesNotContain(first.Digest,JsonSerializer.Serialize(remaining));
    }

    [Fact]
    public async Task CurveApprovalDoesNotAttachToAnotherSequence()
    {
        var db = await WithEvidence();
        await using var rights = await fixture.Connect(db,"test_rights");
        await using var writer = await fixture.Connect(db,"test_projection");
        var entry = Claim("a",Response);
        async Task<JsonObject[]> Curves() =>
            (await CurrentClaims(rights, Unit.Id)).Where(x => (string)x["topic"]! == Response.Kind).ToArray();
        Assert.Equal("recorded",await RecordFieldAsync(writer,entry,Cancel));
        Assert.Empty(await Curves());
        Assert.Equal(true,await Scalar(rights,
            $"SELECT rights.decide_field('{Unit.Id}','frequency-response','a',1,'{entry.Digest}',true)"));
        var shown = Assert.Single(await Curves());
        Assert.NotNull(shown["evidence"]![0]!["ReviewedAt"]);
        Assert.Equal("dB",(string)shown["unit"]!);
        Assert.Equal("recorded",await RecordFieldAsync(writer,entry with { Sequence = 2 },Cancel));
        Assert.Empty(await Curves());
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("expire")]
    [InlineData("new-grant")]
    [InlineData("hardware")]
    public async Task TextTicketsNeverResolveToAnotherReview(string reason)
    {
        var db = await WithTextGrants();
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db,"test_rights");
        var prior = (long)(await VersionAt(admin))!;
        var keys = new List<Guid>();
        await using (var tx = await rights.BeginTransactionAsync(Cancel))
        {
            foreach (var body in new[] { "First draft", "Second draft", "Current text" })
                keys.Add(await PublishText(rights,body,previous:keys.Count==0 ? null : keys[^1]));
            await tx.CommitAsync(Cancel);
        }
        var history = await Events(rights,Unit.Id);
        Assert.Equal(keys.AsEnumerable().Reverse(),history.Select(h=>(Guid)h["ticket"]!));
        Assert.Equal(new[]{prior+3,prior+2,prior+1},history.Select(h=>(long)h["publication"]!));
        var current = Assert.Single(await CurrentClaims(rights,Unit.Id),c=>(string)c["topic"]! =="description");
        Assert.Equal(keys[^1],(Guid)current["evidence"]![0]!["Ticket"]!);
        Assert.Equal("Current text",(string)current["value"]!["Text"]!);
        if (reason=="expire")
            await Execute(admin,"UPDATE rights.field_grant SET expires_at=now()-interval '1 minute' WHERE source='editorial'");
        if (reason=="new-grant")
            await Permit(rights,TextSite,"description",2,flags:TextAccess);
        if (reason=="hardware")
            await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Unit)}',2,'v2')");
        if (reason=="remove")
            Assert.Equal(true,await Scalar(rights,
                $"SELECT rights.remove_text('{Unit.Id}','en','description','{keys[^1]}')"));
        Assert.DoesNotContain(await CurrentClaims(rights,Unit.Id),c=>(string)c["topic"]! =="description");
        await using var writer = await fixture.Connect(db,"test_projection");
        await Scalar(writer,"SELECT projection.expire_fields()");
        await Scalar(writer,"SELECT projection.expire_fields()");
        var remaining = await Events(rights,Unit.Id);
        Assert.Equal(4,remaining.Length);
        Assert.Equal("withdrawn",(string)remaining[0]["state"]!);
        Assert.DoesNotContain("draft", JsonSerializer.Serialize(remaining));
        Assert.DoesNotContain("Current text",JsonSerializer.Serialize(remaining));
        Assert.DoesNotContain(TextUrl,JsonSerializer.Serialize(remaining));
        if (reason!="remove") return;
        var tombstone = (Guid)(await Scalar(rights,
            $"SELECT ticket FROM rights.text_revision WHERE id='{Unit.Id}' AND withdrawn"))!;
        var fresh = await PublishText(rights,"New review",previous:tombstone);
        var reopened = Assert.Single(await CurrentClaims(rights,Unit.Id),c=>(string)c["topic"]! =="description");
        Assert.Equal(fresh,(Guid)reopened["evidence"]![0]!["Ticket"]!);
        Assert.DoesNotContain(fresh,keys);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("deadline")]
    [InlineData("old-source")]
    [InlineData("old-offer")]
    [InlineData("wrong-market")]
    [InlineData("withdrawn")]
    public async Task FeedReceiptsMatchThePublishedEvent(string scenario)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture,db);
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db,"test_rights");
        var prior = (long)(await VersionAt(admin))!;
        var seen = scenario=="old-offer" ? FeedTime.AddHours(-1) : FeedTime;
        foreach (var name in new[] { "maker", "shop" })
        {
            await feeds.Register(name,name=="maker");
            Assert.Equal("queued",await feeds.Receive(name,FeedFixture.List(seen,name=="maker"? null:500)));
        }
        await Execute(admin,"UPDATE ingestion.outbox SET occurred_at=now()-interval '1 second' WHERE source='maker'");
        var shop = (Guid)(await Scalar(admin,"SELECT event_id FROM ingestion.outbox WHERE source='shop'"))!;
        const string apply = "SELECT projection.apply_next()";
        await using var writer = await fixture.Connect(db,"test_projection");
        await using (var tx = await writer.BeginTransactionAsync(Cancel))
        {
            Assert.Equal("published",await Scalar(writer,apply));
            await tx.RollbackAsync(Cancel);
        }
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.feed_receipt"));
        await using (var tx = await writer.BeginTransactionAsync(Cancel))
        {
            Assert.Equal("published",await Scalar(writer,apply));
            Assert.Equal("published",await Scalar(writer,apply));
            Assert.Equal("idle",await Scalar(writer,apply));
            await tx.CommitAsync(Cancel);
        }
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM projection.feed_receipt"));
        if (scenario=="deadline")
            await Execute(admin,"UPDATE ingestion.feed SET checked_at=now()-interval '47 hours 55 minutes' WHERE source='maker'");
        var result = await CurrentClaims(rights,FeedFixture.Id);
        var identity = Assert.Single(result,r=>(string)r["topic"]! == "identity");
        Assert.Equal("high",(string)identity["risk"]!);
        var proofs = identity["evidence"]!.AsArray();
        Assert.Equal(2,proofs.Count);
        Assert.Equal<long?>(prior+1,(long?)proofs[0]!["Publication"]);
        Assert.Equal<long?>(prior+2,(long?)proofs[1]!["Publication"]);
        Assert.Equal(shop,(Guid)proofs[1]!["Event"]!);
        if (scenario=="old-offer")
        {
            Assert.Single(result);
            return;
        }
        var offer = Assert.Single(result,r=>(string)r["topic"]! == "offer");
        Assert.Equal("EUR",(string)offer["unit"]!);
        Assert.Equal("low",(string)offer["risk"]!);
        Assert.Equal(515m,(decimal)offer["value"]!["Total"]!);
        Assert.Equal(shop,(Guid)offer["evidence"]![0]!["Event"]!);
        if (scenario=="fresh")
        {
            Assert.False(await Rebuild(writer,await feeds.Read(),Seed));
            Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM projection.feed_receipt"));
            Assert.Equal(prior+2,await VersionAt(admin));
            return;
        }
        if (scenario=="deadline")
        {
            Assert.Equal((DateTimeOffset)proofs[0]!["ExpiresAt"]!,(DateTimeOffset)identity["valid_until"]!);
            Assert.Equal((DateTimeOffset)identity["valid_until"]!,(DateTimeOffset)offer["valid_until"]!);
            return;
        }
        if (scenario=="wrong-market")
        {
            Assert.Equal(0L,await Scalar(rights,$$"""
                SELECT count(*) FROM rights.current_claims('{{FeedFixture.Id}}',
                    '{"Market":"DE","ShipTo":"DE","Currency":"EUR"}') WHERE topic='offer'
                """));
            return;
        }
        if (scenario=="old-source")
            await Execute(admin,"UPDATE ingestion.feed SET checked_at=now()-interval '49 hours' WHERE source='maker'");
        else
            await feeds.Grant("maker",2,Usage.Read);
        Assert.Empty(await CurrentClaims(rights,FeedFixture.Id));
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("supersede")]
    [InlineData("reverse")]
    [InlineData("new-part")]
    [InlineData("same-part")]
    [InlineData("deadline")]
    [InlineData("gap")]
    [InlineData("expire")]
    public async Task CatalogCheckUsesBothEvidenceVersions(string mode)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture,db);
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db,"test_rights");
        await using var checks = NpgsqlDataSource.Create(fixture.Connection(db,"test_checks"));
        foreach (var source in new[] { "maker", "shop" })
        {
            await feeds.Register(source,source=="maker",rights:FeedRights | Usage.Summarize);
            await feeds.Import(source,FeedFixture.List(FeedTime,source=="maker"? null:500));
            await Execute(rights,$"""
                SELECT rights.set_field('{source}','weight',1,1,{(int)(FieldAccess | Usage.Search | Usage.Summarize)},
                    '{source}','{source}.example','test',now()+interval '1 day')
                """);
        }
        var product = Assert.Single((await feeds.Read()).Variants,v=>v.Id==FeedFixture.Id);
        await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(product)}',1,'v1')");
        await Execute(admin,$"""
            INSERT INTO projection.catalog_check(id,hardware_version,topic,decision)
            VALUES('{product.Id}',1,'weight','open')
            """);
        var first = new FieldEvent(product,1,Weight,"maker",1,1,1,
            "https://maker.example/spec",new string('a',64),(await DatabaseTime(admin)).AddMinutes(-5));
        var second = first with { Source="shop", Url="https://shop.example/test", Digest=new string('b',64),
            Sequence=mode=="gap"? 3:1 };
        var version = (long)(await VersionAt(admin))!;
        var expected = mode=="gap" ? "invalid" : "published";
        Assert.Equal(expected,await VerifyCheckAsync(checks,[first,second],Cancel));
        Assert.Equal(expected,await VerifyCheckAsync(checks,[first,second],Cancel));
        var history = await Events(rights,product.Id);
        if (mode=="gap")
        {
            Assert.Equal("open",(string)Assert.Single(history)["state"]!);
            Assert.Equal(version,await VersionAt(admin));
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.check_proof"));
            return;
        }
        Assert.Equal(4,history.Length);
        Assert.Equal("published",(string)history[0]["state"]!);
        Assert.Equal(version+2,(long)history[0]["publication"]!);
        var weight = Assert.Single(await CurrentClaims(rights,product.Id),c=>(string)c["topic"]! == Weight.Kind);
        Assert.Equal(2,weight["evidence"]!.AsArray().Count);
        Assert.All(weight["evidence"]!.AsArray(),p=>Assert.Equal<long?>(version+2,(long?)p!["CheckPublication"]));
        if (mode=="publish") return;
        await using var writer = await fixture.Connect(db,"test_projection");
        if (mode=="supersede")
        {
            Assert.Equal("recorded",await RecordFieldAsync(writer,first with { Sequence=2 },Cancel));
            Assert.Equal("withdrawn",await VerifyCheckAsync(checks,[first,second],Cancel));
            var updated = Assert.Single(await CurrentClaims(rights,product.Id),c=>(string)c["topic"]! == Weight.Kind);
            Assert.Equal(2,updated["evidence"]!.AsArray().Count);
            Assert.All(updated["evidence"]!.AsArray(),p=>Assert.Null(p!["CheckPublication"]));
            return;
        }
        if (mode=="reverse")
        {
            Assert.Equal(true,await Scalar(rights,
                $"SELECT rights.decide_field('{product.Id}','weight','maker',1,'{first.Digest}',true)"));
            var close = $"SELECT rights.close_check('{product.Id}',1,'weight')";
            Assert.Equal("withdrawn",await Scalar(rights,close));
            Assert.Equal("withdrawn",await Scalar(rights,close));
            var decisions = await Events(rights,product.Id);
            var reviews = decisions.Where(x=>(string)x["kind"]! == "review").ToArray();
            Assert.Equal(new[]{"rejected","rejected","accepted"},reviews.Select(x=>(string)x["state"]!));
            Assert.Equal(new[]{version+4,version+4,version+3},reviews.Select(x=>(long)x["publication"]!));
            Assert.Single(decisions,c=>(string)c["state"]! == "withdrawn");
            Assert.DoesNotContain(await CurrentClaims(rights,product.Id),c=>(string)c["topic"]! == Weight.Kind);
            return;
        }
        if (mode=="deadline")
        {
            await Execute(admin,"UPDATE ingestion.feed SET checked_at=now()-interval '47 hours 55 minutes' WHERE source='maker'");
            var results = await CurrentClaims(rights,product.Id);
            var identity = Assert.Single(results,c=>(string)c["topic"]! == "identity");
            var field = Assert.Single(results,c=>(string)c["topic"]! == Weight.Kind);
            Assert.Equal((DateTimeOffset)identity["valid_until"]!,(DateTimeOffset)field["valid_until"]!);
            return;
        }
        if (mode is "new-part" or "same-part")
        {
            foreach (var name in new[] { "maker", "shop" })
            {
                var doc = FeedFixture.List(FeedTime.AddMinutes(2),name=="maker" ? null : 505);
                if (mode=="new-part") FeedFixture.Product(doc)["mpn"]="A2";
                await Due(admin,name);
                await feeds.Import(name,doc);
                if (name=="maker" && mode=="new-part")
                    Assert.Empty(await CurrentClaims(rights,product.Id));
            }
            var updated = await CurrentClaims(rights,product.Id);
            Assert.Single(updated,c=>(string)c["topic"]! == "identity");
            if (mode=="same-part")
            {
                Assert.Single(updated,c=>(string)c["topic"]! == Weight.Kind);
                return;
            }
            Assert.DoesNotContain(updated,c=>(string)c["topic"]! == Weight.Kind);
            Assert.Equal("withdrawn",await VerifyCheckAsync(checks,[first,second],Cancel));
            Assert.Equal("invalid",await RecordFieldAsync(writer,first with { Sequence=2 },Cancel));
            await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(product)}',2,'v2')");
            Assert.DoesNotContain(await CurrentClaims(rights,product.Id),c=>(string)c["topic"]! == Weight.Kind);
            var current = first with { Sequence=2, HardwareVersion=2, Value=Weight with { Revision="v2" } };
            Assert.Equal("recorded",await RecordFieldAsync(writer,current,Cancel));
            return;
        }
        await Execute(admin,"UPDATE rights.field_grant SET expires_at=now()-interval '1 minute' WHERE source='shop'");
        Assert.DoesNotContain(await CurrentClaims(rights,product.Id),c=>(string)c["topic"]! == Weight.Kind);
        Assert.Equal(4,(await Events(rights,product.Id)).Length);
        await Scalar(writer,"SELECT projection.expire_fields()");
        await Scalar(writer,"SELECT projection.expire_fields()");
        Assert.Single(await Events(rights,product.Id),e=>(string)e["state"]! == "withdrawn");
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("conflict")]
    [InlineData("expire")]
    public async Task CompatibilityDecisionsRetainOnlyCurrentProof(string mode)
    {
        var db = await WithDevices();
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db,"test_rights");
        await using var writer = await fixture.Connect(db,"test_projection");
        async Task<JsonObject[]> Support() =>
            (await CurrentClaims(rights,Earbuds.Id)).Where(x=>(string)x["topic"]! == DeviceField).ToArray();
        var first = CheckDevice("a");
        var old = await ConfirmDevice(writer,rights,first);
        Assert.Empty(await Support());
        await ConfirmDevice(writer,rights,CheckDevice("b"));
        var original = Assert.Single(await Support());
        Assert.Equal(old,(Guid)original["evidence"]![0]!["Ticket"]!);
        Assert.Equal(2,original["evidence"]!.AsArray().Count);
        if (mode=="replace")
        {
            var next = first with { Sequence = 2,ObservedAt = first.ObservedAt.AddSeconds(1),Digest = new string('f',64) };
            var key = await ConfirmDevice(writer,rights,next);
            var active = Assert.Single(await Support());
            Assert.Equal(key,(Guid)active["evidence"]![0]!["Ticket"]!);
            Assert.Equal(next.Digest,(string)active["evidence"]![0]!["Digest"]!);
            Assert.DoesNotContain(old.ToString(),active.ToJsonString());
            var events = await Events(rights,Earbuds.Id);
            Assert.Single(events,e=>(Guid)e["ticket"]! == old && (string)e["state"]! == "withdrawn");
            Assert.DoesNotContain(first.Digest,JsonSerializer.Serialize(events));
            return;
        }
        if (mode=="expire")
            await Execute(admin,"UPDATE projection.compatibility SET observed_at=now()-interval '8761 hours' WHERE source='a'");
        else
            await ConfirmDevice(writer,rights,CheckDevice("c",supported:false));
        Assert.Empty(await Support());
    }

    private static async Task StageMakerReplay(RefreshDb feeds, NpgsqlConnection admin, DateTimeOffset time)
    {
        await feeds.Register("maker", true);
        Assert.Equal("queued", await feeds.Receive("maker", FeedFixture.List(time, null)));
        await Execute(admin, "CREATE TEMP TABLE delivered AS TABLE ingestion.outbox");
        Assert.Equal("published", await feeds.Publish());
        await Execute(admin, "INSERT INTO ingestion.outbox TABLE delivered");
    }

    [Theory]
    [InlineData("checkpoint")]
    [InlineData("feed")]
    [InlineData("outbox")]
    public async Task ReplayCleanupSkipsLocksAndRunsAlongsideFreshWork(string locked)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var publisher = await fixture.Connect(db, "test_projection");
        await Denied("42501", () => Scalar(publisher, "SELECT projection.apply_pending()"));
        await Execute(publisher, "SET lock_timeout='2s'");
        var time = FeedTime;
        await StageMakerReplay(feeds, admin, time);
        const string pending = "SELECT count(*) FROM ingestion.outbox WHERE source='maker'";
        await using (var tx = await admin.BeginTransactionAsync(Cancel))
        {
            var sql = locked switch
            {
                "checkpoint" => "SELECT 1 FROM projection.checkpoint FOR UPDATE",
                "feed" => "SELECT 1 FROM ingestion.feed WHERE source='maker' FOR UPDATE",
                _ => "SELECT 1 FROM ingestion.outbox WHERE source='maker' FOR UPDATE"
            };
            Assert.Equal(1, await Scalar(admin, sql));
            Assert.Equal("idle", await Scalar(publisher, "SELECT projection.apply_next()"));
            Assert.Equal(1L, await Scalar(admin, pending));
            await tx.RollbackAsync(Cancel);
        }
        await feeds.Register("shop", false);
        Assert.Equal("queued", await feeds.Receive("shop", FeedFixture.List(time, 420)));
        var prior = (long)(await VersionAt(admin))!;
        Assert.Equal("published", await feeds.Publish());
        Assert.Equal(prior + 1, await VersionAt(admin));
        Assert.Equal(420, (await feeds.Read()).Listings.Single().Quote.Price);
        Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM projection.feed_receipt"));
        await CheckQueue(publisher, "samples=2 AND published=2 AND rejected=0");
        Assert.Equal(0L, await Scalar(admin, pending));
    }

    [Theory]
    [InlineData("feed")]
    [InlineData("outbox")]
    public async Task FreshPricePublishesWhileAnotherReplayIsLocked(string locked)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var publisher = await fixture.Connect(db, "test_projection");
        await Execute(publisher, "SET lock_timeout='2s'");
        var time = FeedTime;
        await StageMakerReplay(feeds, admin, time);
        await feeds.Register("shop", false);
        Assert.Equal("queued", await feeds.Receive("shop", FeedFixture.List(time, 420)));
        var prior = (long)(await VersionAt(admin))!;
        const string pending = "SELECT count(*) FROM ingestion.outbox WHERE source='maker'";
        await using (var tx = await admin.BeginTransactionAsync(Cancel))
        {
            var sql = locked == "feed"
                ? "SELECT 1 FROM ingestion.feed WHERE source='maker' FOR UPDATE"
                : "SELECT 1 FROM ingestion.outbox WHERE source='maker' FOR UPDATE";
            Assert.Equal(1, await Scalar(admin, sql));
            Assert.Equal("published", await Scalar(publisher, "SELECT projection.apply_next()"));
            Assert.Equal(prior + 1, await VersionAt(admin));
            Assert.Equal(420, (await feeds.Read()).Listings.Single().Quote.Price);
            Assert.Equal(1L, await Scalar(admin, pending));
            await tx.RollbackAsync(Cancel);
        }
        Assert.Equal("idle", await feeds.Publish());
        Assert.Equal(0L, await Scalar(admin, pending));
        Assert.Equal(prior + 1, await VersionAt(admin));
        Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM projection.feed_receipt"));
        await CheckQueue(publisher, "samples=2 AND published=2 AND rejected=0");
    }

    [Theory]
    [InlineData("previous")]
    [InlineData("current")]
    [InlineData("wrong-event")]
    [InlineData("other-source")]
    [InlineData("wrong-grant")]
    [InlineData("wrong-schema")]
    [InlineData("wrong-revision")]
    [InlineData("gap")]
    public async Task FeedReplayRequiresAnExactReceipt(string scenario)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        var time = FeedTime;
        await feeds.Register("maker", true);
        await feeds.Import("maker", FeedFixture.List(time, null));
        await feeds.Register("shop", false);
        Assert.Equal("queued", await feeds.Receive("shop", FeedFixture.List(time, 500)));
        await Execute(admin, "CREATE TEMP TABLE first_delivery AS TABLE ingestion.outbox");
        Assert.Equal("published", await feeds.Publish());
        await Due(admin, "shop");
        Assert.Equal("queued", await feeds.Receive("shop", FeedFixture.List(time.AddMinutes(1), 480)));
        await Execute(admin, "CREATE TEMP TABLE second_delivery AS TABLE ingestion.outbox");
        Assert.Equal("published", await feeds.Publish());

        Task<object?> Snapshot() => Scalar(admin, """
            SELECT jsonb_build_array(
                (SELECT to_jsonb(c) FROM projection.checkpoint c),
                (SELECT to_jsonb(f) FROM ingestion.feed f WHERE source='shop'),
                (SELECT to_jsonb(i) FROM ingestion.current_input i WHERE source='shop'),
                (SELECT jsonb_agg(r ORDER BY revision) FROM projection.feed_receipt r WHERE source='shop'),
                (SELECT jsonb_agg(s ORDER BY slot) FROM projection.feed_sample s),
                (SELECT jsonb_agg(p ORDER BY to_jsonb(p)) FROM projection.price_sample p))::text
            """);
        var state = await Snapshot();
        Assert.NotNull(state);
        Assert.Equal(480, (await feeds.Read()).Listings.Single().Quote.Price);
        // Deliberately restore a delivered event. A normal collection always queues the next revision.
        var change = scenario switch
        {
            "wrong-event" => "event_id=gen_random_uuid()",
            "other-source" => "event_id=(SELECT event_id FROM projection.feed_receipt WHERE source='maker')",
            "wrong-grant" => "grant_version=grant_version+1",
            "wrong-schema" => "schema_version=2",
            "wrong-revision" => "revision=2",
            "gap" => "revision=4",
            _ => null
        };
        if (change != null) await Execute(admin, "UPDATE first_delivery SET " + change);
        await Execute(admin, scenario == "current" ? "INSERT INTO ingestion.outbox TABLE second_delivery" :
            "INSERT INTO ingestion.outbox TABLE first_delivery");
        const string pending = "SELECT count(*) FROM ingestion.outbox WHERE source='shop'";
        Assert.Equal(1L, await Scalar(admin, pending));
        Assert.Equal("idle", await feeds.Publish());
        Assert.Equal(state, await Snapshot());
        Assert.Equal(480, (await feeds.Read()).Listings.Single().Quote.Price);
        await Due(admin, "shop");
        var next = await feeds.Receive("shop", FeedFixture.List(time.AddMinutes(2), 460));
        if (change != null)
        {
            Assert.Equal("idle", next);
            Assert.Equal(1L, await Scalar(admin, pending));
            return;
        }
        Assert.Equal("queued", next);
        Assert.Equal(3L, await Scalar(admin, "SELECT revision FROM ingestion.outbox WHERE source='shop'"));
        Assert.Equal("published", await feeds.Publish());
        Assert.Equal(460, (await feeds.Read()).Listings.Single().Quote.Price);
        Assert.Equal(3L, await Scalar(admin, "SELECT count(*) FROM projection.feed_receipt WHERE source='shop'"));
        Assert.Equal(0L, await Scalar(admin, pending));
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("gap")]
    [InlineData("replayed")]
    public async Task SkippedDocumentsCannotCreateReceipts(string scenario)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture,db);
        await using var admin = await fixture.Connect(db);
        await feeds.Register("maker",true);
        Assert.Equal("queued",await feeds.Receive("maker",FeedFixture.List(FeedTime,null)));
        var prior = await VersionAt(admin);
        if (scenario=="rejected")
            await Execute(admin,"UPDATE ingestion.outbox SET document=jsonb_set(document,'{Items,0,Variant,Brand}',to_jsonb('Other'::text))");
        if (scenario=="gap")
            await Execute(admin,"UPDATE ingestion.outbox SET revision=revision+1");
        if (scenario=="replayed")
        {
            await Execute(admin,"CREATE TEMP TABLE replay AS TABLE ingestion.outbox");
            Assert.Equal("published",await feeds.Publish());
            Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM projection.feed_receipt"));
            await Execute(admin,"INSERT INTO ingestion.outbox TABLE replay");
            prior=await VersionAt(admin);
        }
        Assert.Equal(scenario=="rejected"?"rejected":"idle",await feeds.Publish());
        Assert.Equal(prior,await VersionAt(admin));
        Assert.Equal(scenario=="replayed"?1L:0L,await Scalar(admin,"SELECT count(*) FROM projection.feed_receipt"));
    }

    [Fact]
    public async Task DiscoveryCannotBorrowHardwareFromAnOlderPart()
    {
        var db = await SearchCatalog("valid");
        await using var feeds = new RefreshDb(fixture,db);
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db,"test_rights");
        var allowed = $"SELECT projection.search_scope('{FeedFixture.Id}','weight') IS NOT NULL";
        Assert.Equal(true,await Scalar(admin,allowed));
        foreach (var name in new[] { "maker", "shop" })
        {
            var doc = FeedFixture.List(FeedTime.AddMinutes(2),name=="maker" ? null : 505);
            FeedFixture.Product(doc)["mpn"]="A2";
            await Due(admin,name);
            await feeds.Import(name,doc);
            Assert.Equal(false,await Scalar(admin,allowed));
        }
        await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(LookupStub.Item)}',2,'v2')");
        Assert.Equal(true,await Scalar(admin,allowed));
    }

    [Fact]
    public async Task DecisionPagesAreBoundedAndScopedToOneProduct()
    {
        var db = await WithTextGrants();
        await using var rights = await fixture.Connect(db,"test_rights");
        Guid? previous = null;
        for (var i=0;i<51;i++)
            previous=await PublishText(rights,$"Approved text {i}",previous:previous);
        await PublishText(rights,"Other variant",product:Earbuds.Id);
        var page = await Events(rights,Unit.Id);
        Assert.Equal(50,page.Length);
        Assert.Equal(previous,(Guid)page[0]["ticket"]!);
        Assert.True(page.Zip(page.Skip(1)).All(pair => (long)pair.First["number"]! > (long)pair.Second["number"]!));
        await PublishText(rights,"Another revision",previous:previous);
        var last = Assert.Single(await Events(rights,Unit.Id,(long)page[^1]["number"]!));
        Assert.DoesNotContain(page,e=>(long)e["number"]! == (long)last["number"]!);
        Assert.Single(await Events(rights,Earbuds.Id));
        Assert.Empty(await Events(rights,"unknown"));
    }

    private static async Task<bool> ReadDenied(NpgsqlConnection client, string query)
    {
        try
        {
            await Execute(client, "SELECT * FROM " + query);
            return false;
        }
        catch (PostgresException error) when (error.SqlState == "42501")
        {
            return true;
        }
    }

    [Fact]
    public async Task RightsReadsMustGoThroughTheCurrentClaimsFunction()
    {
        var db = await WithEvidence();
        await using var rights = await fixture.Connect(db, "test_rights");
        Assert.NotEmpty(await CurrentClaims(rights, Unit.Id));
        Assert.True(await ReadDenied(rights, $"rights.product_claims('{Unit.Id}',NULL)"));
    }
}
