using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    [Theory]
    [InlineData("repeat")]
    [InlineData("new-review")]
    [InlineData("remove")]
    [InlineData("withdraw")]
    [InlineData("expires")]
    [InlineData("hardware")]
    [InlineData("missing-summary")]
    [InlineData("separate")]
    public async Task OpinionRowsRemainSubjectiveAndPrivate(string change)
    {
        var db = await WithOpinions();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        var person = Guid.NewGuid();
        var original = Guid.NewGuid();
        async Task<JsonObject[]> Views() => (await CurrentClaims(rights, Unit.Id))
            .Where(item => (string)item["topic"]! == "opinion-comfort").ToArray();

        var entry = await Opinion(writer, "panel", 'a');
        Assert.Empty(await Views());
        Assert.Empty(await Events(rights, Unit.Id));
        var version = (long)(await VersionAt(admin))!;
        Assert.True(await Approve(rights, entry, 'a', person, original));
        Assert.False(await Approve(rights, entry, 'a'));
        var first = Assert.Single(await Views());
        var log = Assert.Single(await Events(rights, Unit.Id));
        Assert.Equal("opinion", (string)log["kind"]!);
        Assert.Equal("accepted", (string)log["state"]!);
        Assert.Equal(entry, (Guid?)log["ticket"]);
        Assert.Equal<long?>(version + 1, (long?)log["publication"]);
        Assert.Equal("subjective", (string)first["risk"]!);
        Assert.Equal(1, (int)first["value"]!["positive"]!);
        var reference = Assert.Single(first["evidence"]!.AsArray());
        Assert.Equal("panel", (string)reference!["source"]!);
        Assert.Equal((DateTimeOffset)reference["expiresAt"]!, (DateTimeOffset)first["valid_until"]!);
        Assert.DoesNotContain(person.ToString(), first.ToJsonString());
        Assert.DoesNotContain(original.ToString(), first.ToJsonString());
        if (change is "repeat" or "separate")
        {
            var next = await Opinion(writer, "board", 'b', "negative", days: 2);
            Assert.True(await Approve(rights, next, 'b', change == "repeat" ? person : Guid.NewGuid()));
            var summary = Assert.Single(await Views());
            Assert.Equal(change == "repeat" ? 1 : 2, summary["evidence"]!.AsArray().Count);
            Assert.Equal(change == "repeat" ? 0 : 1, (int)summary["value"]!["negative"]!);
            return;
        }
        if (change is "remove" or "new-review")
            Assert.Equal(true, await Scalar(rights, $"SELECT rights.remove_opinion('{entry}','{Document('a')}')"));
        if (change == "withdraw")
            await Permit(rights, "panel", "community", 2, flags: OpinionUse);
        if (change == "expires")
            await Execute(admin, "UPDATE rights.field_grant SET expires_at=now()-interval '1 minute' WHERE source='panel'");
        if (change == "hardware")
            await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Unit)}',2,'v2')");
        if (change == "missing-summary")
            await Execute(admin, $"UPDATE rights.field_grant SET allowed={(int)FeedRights} WHERE source='panel'");
        Assert.Empty(await Views());
        var history = await Events(rights, Unit.Id);
        if (change is "remove" or "withdraw" or "new-review")
        {
            Assert.Equal(2, history.Length);
            Assert.Equal("withdrawn", (string)history[0]["state"]!);
            Assert.Equal(entry, (Guid?)history[0]["ticket"]);
        }
        var body = JsonSerializer.Serialize(history);
        Assert.DoesNotContain("https", body);
        Assert.DoesNotContain(person.ToString(), body);
        Assert.DoesNotContain(original.ToString(), body);
        if (change == "new-review")
        {
            var next = await Opinion(writer, "panel", 'c', "negative");
            Assert.NotEqual(entry, next);
            Assert.True(await Approve(rights, next, 'c'));
            var visible = Assert.Single(await Views());
            Assert.Equal(1, (int)visible["value"]!["negative"]!);
            Assert.DoesNotContain(Document('a'), visible.ToJsonString());
        }
    }

    [Theory]
    [InlineData("current")]
    [InlineData("future")]
    [InlineData("expired")]
    [InlineData("permission")]
    [InlineData("changed-feed")]
    [InlineData("stale")]
    [InlineData("expired-proof")]
    public async Task NoticeClaimsRequireBothDocumentsAtThisDestination(string stage)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        async Task<JsonObject[]> Notices() => (await CurrentClaims(rights, FeedFixture.Id))
            .Where(item => (string)item["topic"]! == "notice-firmware").ToArray();
        foreach (var name in new[] { "maker", "shop" })
        {
            await feeds.Register(name, name == "maker", rights: FeedRights | Usage.Notify);
            await feeds.Import(name, FeedFixture.List(FeedTime, name == "maker" ? null : 500));
        }
        var start = stage == "future" ? "1 hour" : "-1 hour";
        var approve = $"""
            SELECT rights.approve_notice('{FeedFixture.Id}','firmware','maker','shop',
                sha256('maker-proof'),sha256('shop-proof'),date_trunc('minute',now())+interval '{start}',
                now()+interval '2 hours')
            """;
        foreach (var name in new[] { "maker", "shop" })
        {
            Assert.Equal(false, await Scalar(rights, approve));
            Assert.Empty(await Notices());
            Assert.Equal(true, await Scalar(writer, $"""
                SELECT projection.record_receipt('{FeedFixture.Id}','firmware','{name}',1,
                    sha256('{name}-proof'),now()+interval '20 minutes')
                """));
        }
        Assert.Empty(await Notices());
        Assert.Equal(true, await Scalar(rights, approve));
        var approval = Assert.Single(await Events(rights, FeedFixture.Id));
        Assert.Equal("notice", (string)approval["kind"]!);
        Assert.Equal("accepted", (string)approval["state"]!);
        Assert.Null(approval["hardware"]);
        Assert.Null(approval["publication"]);
        if (stage == "future")
        {
            Assert.Empty(await Notices());
            return;
        }
        var notice = Assert.Single(await Notices());
        Assert.Equal("high", (string)notice["risk"]!);
        Assert.Equal((Guid?)approval["ticket"], (Guid?)notice["value"]!["Ticket"]);
        Assert.Equal("FR", (string)notice["value"]!["Destination"]!["ShipTo"]!);
        Assert.Equal(new[] { "maker", "shop" }, notice["evidence"]!.AsArray().Select(p => (string)p!["Source"]!));
        Assert.Equal(await Scalar(admin, "SELECT min(expires_at) FROM alerts.receipt"),
            ((DateTimeOffset)notice["valid_until"]!).UtcDateTime);
        Assert.Equal(0L, await Scalar(rights, $$"""
            SELECT count(*) FROM rights.current_claims('{{FeedFixture.Id}}',
                '{"Market":"DE","ShipTo":"DE","Currency":"EUR"}') WHERE topic='notice-firmware'
            """));
        if (stage == "current") return;
        if (stage is "permission" or "stale")
        {
            await feeds.Register("backup", true, rights: FeedRights);
            await feeds.Import("backup", FeedFixture.List(FeedTime, null));
            Assert.Single(await Notices());
        }
        if (stage == "expired")
            await Execute(admin, "UPDATE alerts.notice SET ends_at=now()-interval '5 minutes'");
        if (stage == "permission")
            await feeds.Grant("maker", 2, FeedRights);
        if (stage == "stale")
            await Execute(admin, "UPDATE ingestion.feed SET checked_at=now()-interval '49 hours' WHERE source='maker'");
        if (stage == "expired-proof")
            await Execute(admin, "UPDATE alerts.receipt SET expires_at=now()-interval '1 minute' WHERE source='shop'");
        if (stage == "changed-feed")
        {
            await Due(admin, "shop");
            await feeds.Import("shop", FeedFixture.List(FeedTime.AddMinutes(2), 510));
            Assert.Equal(true, await Scalar(writer, $"""
                SELECT projection.record_receipt('{FeedFixture.Id}','firmware','shop',1,
                    sha256('shop-replacement'),now()+interval '20 minutes')
                """));
            Assert.Equal(1L, await Scalar(admin, $"""
                SELECT count(*) FROM alerts.documents
                WHERE id='{FeedFixture.Id}' AND topic='firmware' AND merchant_digest=sha256('shop-replacement')
                """));
        }
        Assert.Single(await CurrentClaims(rights, FeedFixture.Id), row => (string)row["topic"]! == "identity");
        Assert.Empty(await Notices());
        if (stage == "changed-feed")
        {
            Assert.Equal(true, await Scalar(rights, approve.Replace("shop-proof", "shop-replacement")));
            var updated = Assert.Single(await Notices());
            Assert.NotEqual((Guid?)approval["ticket"], (Guid?)updated["value"]!["Ticket"]);
        }
        if (stage == "permission")
        {
            var removed = Assert.Single(await Events(rights, FeedFixture.Id), row => (string)row["state"]! == "withdrawn");
            Assert.Equal((Guid?)approval["ticket"], (Guid?)removed["ticket"]);
        }
    }
}
