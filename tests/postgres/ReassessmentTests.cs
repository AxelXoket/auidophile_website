using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Intelligence;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    [Theory]
    [InlineData("test_account")]
    [InlineData("test_intelligence")]
    public async Task ReassessmentOnlyAllowsTheSessionEntryPoint(string role)
    {
        var db = await Published();
        await using var client = await fixture.Connect(db, role);
        Assert.Equal(false, await Scalar(client, "SELECT has_function_privilege('research.reassess(research.job)','EXECUTE')"));
        Assert.Equal(false, await Scalar(client, "SELECT has_function_privilege('research.evidence_deadline(jsonb)','EXECUTE')"));
        Assert.True(await ReadDenied(client, "research.reassess(NULL::research.job)"));
        Assert.True(await ReadDenied(client, "research.evidence_deadline('{}')"));
        if (role == "test_account")
            Assert.Equal(403, await Scalar(client, "SELECT (research.read_job(NULL,gen_random_uuid(),NULL)->>'code')::integer"));
    }

    private static JsonArray CurrentItems(JsonNode status)
    {
        Assert.Null(status["report"]);
        Assert.Null(status["events"]);
        var current = Assert.IsType<JsonObject>(status["reassessment"]);
        Assert.Equal("current-evidence", (string?)current["basis"]);
        Assert.Equal(2, current.Count);
        var items = Assert.IsType<JsonArray>(current["items"]);
        Assert.Distinct(items.Select(item => (string)item!["variantId"]!));
        return items;
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("expire")]
    [InlineData("summary")]
    [InlineData("replace")]
    [InlineData("document")]
    public async Task ReassessmentOnlyUsesRemainingReviews(string reason)
    {
        var db = await WithOpinions();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        using var other = await host.Client();
        var auth = await SignIn(host, client, "1810");
        await SignIn(host, other, "1811");
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await Execute(admin, ActivateResearch);
        Assert.True(await Approve(rights, await Opinion(writer, "panel", 'c'), 'c'));
        Assert.True(await Approve(rights, await Opinion(writer, "board", 'd', "negative"), 'd'));
        await Request(client, HttpMethod.Put, "collection/" + Unit.Id, 204, auth.Token);
        var id = await Advice(client, auth.Token, new("Weight", [Unit.Id]));
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        var model = new AdviceFixture(() => Task.CompletedTask);
        var worker = new ResearchWorker(source, model);
        Assert.Equal("processed", await worker.RunOnce(Cancel));
        var original = await State(client, id, "Completed", "Settled");
        Assert.False(original.AsObject().ContainsKey("reassessment"));
        var group = Assert.Single(Observations(original["report"]!)["groups"]!.AsArray())!;
        Assert.Equal(2, (int)group["observations"]!);
        Assert.Equal(12, (int)original["cost"]!["spentMicros"]!);

        switch (reason)
        {
            case "revoke":
                await Permit(rights, "panel", "community", 2, Usage.None);
                break;
            case "expire":
                await Execute(admin, "UPDATE rights.field_grant SET expires_at=now()-interval '1 minute' WHERE source='panel'");
                break;
            case "summary":
                await Execute(admin, $"UPDATE rights.source SET allowed={(int)FeedRights} WHERE source='panel'");
                break;
            case "replace":
                await Permit(rights, "panel", "community", 2, OpinionUse);
                break;
            case "document":
                await Permit(rights, "panel", "community", 2, OpinionUse);
                var update = new OpinionEvent(Unit, 1, "panel", "community", 1, 2, Document('e'),
                    "https://panel.invalid/reviews/72", "issue", "office", "negative", Now.AddMinutes(-2));
                Assert.True(await Approve(rights, await RecordOpinionAsync(writer, update, Cancel), 'e'));
                break;
        }
        async Task<object?> Ledger() => await Scalar(admin, """
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(j ORDER BY j.id) FROM research.job j),
                (SELECT jsonb_agg(e ORDER BY e.job_id,e.sequence) FROM research.event e),
                (SELECT jsonb_agg(r ORDER BY r.job_id) FROM billing.reservation r))::text
            """);
        var before = await Ledger();
        var status = await State(client, id, "Completed", "Settled");
        var item = Assert.Single(CurrentItems(status))!;
        Assert.Equal(Unit.Id, (string?)item["variantId"]);
        var groups = item["opinions"]!["groups"]!.AsArray();
        var surviving = Assert.Single(groups, g => (string?)g!["topic"] == "comfort")!;
        Assert.Equal(1, (int)surviving["observations"]!);
        Assert.Equal(1, (int)surviving["negative"]!);
        Assert.Equal(0, (int)surviving["positive"]!);
        Assert.Equal(Document('d'), (string?)Assert.Single(surviving["references"]!.AsArray())!["digest"]);
        if (reason == "document")
        {
            Assert.Equal(2, groups.Count);
            int issue = (int)Assert.Single(item["issueGroups"]!.AsArray())!;
            var fresh = groups[issue]!;
            Assert.Equal("issue", (string?)fresh["topic"]);
            var proof = Assert.Single(fresh["references"]!.AsArray())!;
            Assert.Equal(Document('e'), (string?)proof["digest"]);
            Assert.Equal(2, (long)proof["fieldVersion"]!);
        }
        else
        {
            Assert.Single(groups);
            Assert.DoesNotContain("panel", status.ToJsonString());
        }
        foreach (var forbidden in new[] { Document('c'), "choices", "reason", "rank", "inCollection", "saved" })
            Assert.DoesNotContain(forbidden, status.ToJsonString());
        Assert.True(JsonNode.DeepEquals(original["cost"], status["cost"]));
        Assert.True(JsonNode.DeepEquals(status, await State(client, id, "Completed", "Settled")));
        await Request(other, HttpMethod.Get, $"research/{id}", 404);
        var page = await Request(client, HttpMethod.Get, "research", 200);
        Assert.DoesNotContain("reassessment", page!.ToJsonString());
        Assert.Equal("idle", await worker.RunOnce(Cancel));
        Assert.Equal(1, model.Calls);
        Assert.Equal(before, await Ledger());
        if (reason == "document") await Permit(rights, "panel", "community", 3, Usage.None);
        await Permit(rights, "board", "community", 2, Usage.None);
        var empty = await State(client, id, "Completed", "Settled");
        Assert.Null(empty["report"]);
        Assert.False(empty.AsObject().ContainsKey("reassessment"));
    }

    [Theory]
    [InlineData("one-source")]
    [InlineData("disagreement")]
    [InlineData("curve")]
    [InlineData("price")]
    public async Task ReassessmentSeparatesFactsMeasurementsAndOffers(string removed)
    {
        var db = await WithEvidence();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "1812");
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await Execute(admin, ActivateResearch);
        await Execute(admin, $"""
            UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source IN ('demo','a','b');
            UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source IN ('a','b')
            """);
        foreach (var name in new[] { "a", "b" })
            Assert.Equal("recorded", await RecordFieldAsync(writer, Claim(name, Weight), Cancel));
        await ReviewedCurve(rights, writer, "a", Unit, "rig-a");
        var id = await Advice(client, auth.Token, new("Weight", [Unit.Id], Destination: France));
        var report = await AdviceResult(db, client, id);
        var selected = Assert.Single(report["choices"]!.AsArray())!;
        Assert.Single(selected["facts"]!.AsArray());
        Assert.Single(selected["measurements"]!["series"]!.AsArray());
        Assert.Equal(135, (decimal)selected["offer"]!["total"]!);
        switch (removed)
        {
            case "one-source":
                await Permit(rights, "b", Weight.Kind, 2, Usage.None);
                break;
            case "disagreement":
                Assert.Equal("recorded", await RecordFieldAsync(writer, Claim("b", Weight with { Number = 26 }, 2), Cancel));
                break;
            case "curve":
                await Permit(rights, "a", Response.Kind, 2, Usage.None);
                break;
            case "price":
                await ChangeGrantAsync(rights, "demo", new(2, Usage.None, Now.AddDays(1)), Cancel);
                break;
        }
        var status = await State(client, id, "Completed", "Settled");
        var current = Assert.Single(CurrentItems(status))!;
        Assert.Equal(Unit.Id, (string?)current["variantId"]);
        foreach (var part in new[] { "facts", "offer", "opinions", "measurements", "issueGroups" })
        {
            if (part == "facts" && removed is "one-source" or "disagreement")
                Assert.Empty(current[part]!.AsArray());
            else if (part == "measurements" && removed == "curve")
                Assert.Empty(current[part]!["series"]!.AsArray());
            else if (part == "offer" && removed == "price")
                Assert.Null(current[part]);
            else
                Assert.True(JsonNode.DeepEquals(selected[part], current[part]), part);
        }
    }

    [Theory]
    [InlineData("over")]
    [InlineData("pending")]
    [InlineData("partial")]
    [InlineData("released")]
    [InlineData("assistant")]
    [InlineData("no-id-proof")]
    [InlineData("no-brief")]
    [InlineData("no-deep")]
    [InlineData("no-key")]
    [InlineData("short-key")]
    [InlineData("missing-report-shape")]
    [InlineData("extra-destination")]
    [InlineData("invalid-topic")]
    [InlineData("expired")]
    [InlineData("logout")]
    [InlineData("removed")]
    [InlineData("equal")]
    public async Task ReassessmentNeedsTheOriginalAuthority(string reason)
    {
        var db = await WithOpinions();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "1813");
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await Execute(admin, ActivateResearch);
        Assert.True(await Approve(rights, await Opinion(writer, "board", 'e'), 'e'));
        Assert.True(await Approve(rights, await Opinion(writer, "panel", 'd'), 'd'));
        var id = reason == "assistant"
            ? await CreatedJob(client, auth.Token, route: "assistant/messages")
            : await Advice(client, auth.Token, new("Comfort", [Unit.Id], Destination: France));
        Assert.NotNull(await AdviceResult(db, client, id));
        await Permit(rights, "panel", "community", 2, Usage.None);
        if (reason == "removed")
            await Request(client, HttpMethod.Delete, "history/" + id, 204, auth.Token);
        else
            await Execute(admin, reason switch
            {
                "expired" => "UPDATE accounts.member SET premium_until=now()-interval '1 minute'",
                "logout" => "DELETE FROM accounts.session",
                "over" => "UPDATE billing.reservation SET spent=ceiling+1",
                "pending" => "UPDATE billing.reservation SET status='ReconciliationRequired',spent=NULL",
                "partial" => "UPDATE billing.reservation SET status='PartiallySettled',spent=1",
                "released" => "UPDATE billing.reservation SET status='Released',spent=0",
                "no-id-proof" => "UPDATE research.job SET intent=intent-'identityProof'",
                "no-brief" => "UPDATE research.job SET intent=intent-'brief'",
                "no-deep" => "UPDATE research.job SET intent=intent-'deep'",
                "no-key" => "UPDATE research.job SET evidence_key=NULL",
                "short-key" => "UPDATE research.job SET evidence_key='changed'",
                "missing-report-shape" => "UPDATE research.job SET report='{}'",
                "extra-destination" => """UPDATE research.job SET intent=jsonb_set(intent,'{destination,extra}','"text"')""",
                "invalid-topic" => """UPDATE research.job SET intent=jsonb_set(intent,'{topics}','["text"]')""",
                "equal" or "assistant" => "UPDATE billing.reservation SET spent=ceiling",
                _ => throw new ArgumentOutOfRangeException(nameof(reason))
            });
        var code = reason switch { "expired" => 403, "logout" => 401, "removed" => 404, _ => 200 };
        var status = await Request(client, HttpMethod.Get, "research/" + id, code);
        if (code != 200) return;
        Assert.Null(status!["report"]);
        if (reason == "equal")
        {
            Assert.Single(CurrentItems(status));
            using var stream = await client.GetAsync($"research/{id}/events", Cancel);
            stream.EnsureSuccessStatusCode();
            var events = await stream.Content.ReadAsStringAsync(Cancel);
            Assert.Contains("event: status", events);
            Assert.DoesNotContain("reassessment", events);
            Assert.DoesNotContain("board", events);
            return;
        }
        Assert.False(status.AsObject().ContainsKey("reassessment"));
    }

    [Theory]
    [InlineData("current")]
    [InlineData("budget")]
    [InlineData("destination")]
    [InlineData("stock")]
    [InlineData("required")]
    [InlineData("duplicate")]
    public async Task ReassessmentPreservesTheOriginalLimits(string change)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "1814");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        await Execute(admin, $"UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source='demo'");
        var id = await Advice(client, auth.Token, new("Price", [Unit.Id, "ananda-stealth"],
            Destination: France, Maximum: 515, Preferences: [new("form", "must", "in-ear")]));
        var saved = await AdviceResult(db, client, id);
        Assert.Equal(Unit.Id, (string?)Assert.Single(saved["choices"]!.AsArray())!["variantId"]);
        await Execute(admin, change switch
        {
            "current" => "UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Price}','1') WHERE variant_id='s12-pro'",
            "budget" => "UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Price}','516') WHERE variant_id='s12-pro'",
            "destination" => """UPDATE projection.listing SET destination=jsonb_set(destination,'{ShipTo}','"ZZ"') WHERE destination->>'ShipTo'='FR'""",
            "stock" => "UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Stock}','0') WHERE variant_id='s12-pro'",
            "required" => """UPDATE projection.variant SET body=jsonb_set(body,'{Form}','"over-ear"') WHERE id='s12-pro'""",
            "duplicate" => "UPDATE projection.checkpoint SET rights=rights+1",
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });
        var status = await State(client, id, "Completed", "Settled");
        Assert.Null(status["report"]);
        if (change != "current")
        {
            Assert.False(status.AsObject().ContainsKey("reassessment"));
            return;
        }
        var item = Assert.Single(CurrentItems(status))!;
        Assert.Equal(Unit.Id, (string?)item["variantId"]);
        Assert.Equal("match", (string?)item["fit"]!["form"]);
        Assert.Equal("FR", (string?)item["offer"]!["destination"]!["shipTo"]);
        Assert.Equal(16m, (decimal)item["offer"]!["total"]!);
        Assert.DoesNotContain("ananda-stealth", item.ToJsonString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task ReassessmentAppliesItsLimitAfterEvidenceSelection(int count)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "1815");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        await Execute(admin, $$"""
            UPDATE rights.source SET allowed={{(int)OpinionUse}} WHERE source='demo';
            INSERT INTO projection.variant(id,body)
                SELECT id,jsonb_build_object('Id',id,'Brand','Test','Model',id,
                    'Form',CASE WHEN n<=6 THEN 'over-ear' ELSE 'in-ear' END)
                FROM generate_series(1,6+{{count}}) n, LATERAL (SELECT 'candidate-'||lpad(n::text,2,'0') id) s;
            INSERT INTO projection.listing
                SELECT source,grant_version,v.id,destination,observed_at,history,
                    jsonb_set(l.body,'{Quote,VariantId}',to_jsonb(v.id))
                FROM projection.listing l CROSS JOIN projection.variant v
                WHERE v.id LIKE 'candidate-%' AND v.body->>'Form'='in-ear'
                  AND l.variant_id='s12-pro' AND NOT l.history;
            UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Stock}','0') WHERE variant_id NOT LIKE 'candidate-%';
            INSERT INTO rights.source(source,version,allowed,expires_at)
                SELECT 'alternate',version,allowed,expires_at FROM rights.source WHERE source='demo';
            INSERT INTO projection.listing
                SELECT 'alternate',grant_version,variant_id,destination,observed_at,history,
                    jsonb_set(body,'{Quote,Price}','2')
                FROM projection.listing WHERE variant_id='candidate-07' AND NOT history
            """);
        var id = await Advice(client, auth.Token, new("Price", Destination: France,
            Preferences: [new("form", "prefer", "over-ear")]));
        var saved = await AdviceResult(db, client, id);
        Assert.Equal(5, saved["choices"]!.AsArray().Count);
        Assert.All(saved["choices"]!.AsArray(), choice => Assert.Null(choice!["offer"]));
        await Execute(admin, """
            UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Price}','1')
            WHERE variant_id LIKE 'candidate-%' AND source='demo'
            """);
        Assert.Equal(2L, await Scalar(admin, """
            SELECT count(DISTINCT body#>>'{Quote,Price}') FROM projection.listing
            WHERE variant_id='candidate-07' AND NOT history
            """));
        var items = CurrentItems(await State(client, id, "Completed", "Settled"));
        var cheapest = Assert.IsType<JsonObject>(items[0]!["offer"]);
        Assert.Equal("demo", (string?)cheapest["source"]);
        Assert.Equal(Enumerable.Range(7, Math.Min(5, count)).Select(i => $"candidate-{i:D2}"),
            items.Select(item => (string)item!["variantId"]!));
        Assert.All(items, item => Assert.Equal(16m, (decimal)item!["offer"]!["total"]!));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("price")]
    public async Task ReassessmentCannotUseAnUnconfirmedFeedIdentity(string change)
    {
        var db = await SearchCatalog("valid");
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "1816");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        await Execute(admin, $"UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source='demo'");
        var id = await Advice(client, auth.Token, new("Price", [Unit.Id, FeedFixture.Id], Destination: France));
        Assert.Equal(2, (await AdviceResult(db, client, id))["choices"]!.AsArray().Count);
        await using var feeds = new RefreshDb(fixture, db);
        if (change == "before") await feeds.Grant("maker", 2, Usage.None);
        else
        {
            var next = FeedFixture.List(FeedTime.AddMinutes(2), 510);
            if (change == "during") FeedFixture.Product(next)["mpn"] = "A2";
            await Due(admin, "shop");
            await feeds.Import("shop", next);
        }
        var result = CurrentItems(await State(client, id, "Completed", "Settled"));
        Assert.Equal(135m, (decimal)result[0]!["offer"]!["total"]!);
        Assert.Equal(Unit.Id, (string?)result[0]!["variantId"]);
        if (change == "price")
        {
            Assert.Equal(2, result.Count);
            Assert.Equal(FeedFixture.Id, (string?)result[1]!["variantId"]);
            Assert.Equal(525m, (decimal)result[1]!["offer"]!["total"]!);
        }
        else
        {
            Assert.Single(result);
            Assert.DoesNotContain(FeedFixture.Id, result.ToJsonString());
        }
    }

    [Theory]
    [InlineData("original")]
    [InlineData("recomputed")]
    [InlineData("premium")]
    [InlineData("excluded-review")]
    [InlineData("excluded-weight")]
    [InlineData("session")]
    [InlineData("still-valid")]
    [InlineData("original-valid")]
    [InlineData("excluded-review-valid")]
    [InlineData("excluded-weight-valid")]
    public async Task PrivateEvidenceChecksTimeAfterWaiting(string reason)
    {
        var valid = reason.EndsWith("-valid", StringComparison.Ordinal);
        if (valid && reason != "still-valid") reason = reason[..^6];
        var db = await WithOpinions();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "1817");
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var account = await fixture.Connect(db, "test_account");
        await using var monitor = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        Assert.True(await Approve(rights, await Opinion(writer, "board", 'e'), 'e'));
        var exclusion = reason is "excluded-review" or "excluded-weight";
        Assert.True(await Approve(rights, await Opinion(writer, "panel", 'd',
            exclusion ? "negative" : "positive"), 'd'));
        if (reason == "excluded-weight")
        {
            await Execute(admin, $"""
                UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source IN ('a','b');
                UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source IN ('a','b') AND field='weight'
                """);
            foreach (var source in new[] { "a", "b" })
                Assert.Equal("recorded", await RecordFieldAsync(writer, Claim(source, Weight), Cancel));
        }
        if (exclusion) await Permit(rights, "board", "community", 2, Usage.None);
        ListeningPreference rule = reason == "excluded-weight"
            ? new("weight", "must", MaximumGrams: 20) : new("comfort", "must", "office");
        var id = await Advice(client, auth.Token, new("Comfort", [Unit.Id], Preferences: exclusion ? [rule] : null));
        var report = Assert.IsType<JsonObject>(await AdviceResult(db, client, id));
        if (exclusion)
        {
            Assert.Empty(report["choices"]!.AsArray());
            var rejected = Assert.Single(report["brief"]!["excluded"]!.AsArray())!;
            Assert.Equal("different", (string?)rejected["fit"]![rule.Field]);
        }
        else Assert.Contains(Document('d'), report.ToJsonString());
        if (!exclusion && reason != "original") await Permit(rights, "board", "community", 2, Usage.None);
        var token = (byte[])(await Scalar(admin, "SELECT digest FROM accounts.session"))!;
        await using var session = await account.BeginTransactionAsync(Cancel);
        await using var enter = new NpgsqlCommand("SELECT accounts.enter_session($1)", account);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(true, await enter.ExecuteScalarAsync(Cancel));
        await using var read = new NpgsqlCommand("SELECT research.read_job($1,$2,NULL)::text", account);
        read.Parameters.AddWithValue(token);
        read.Parameters.AddWithValue(id);
        var membership = reason is "session" or "premium";
        await using var hold = await admin.BeginTransactionAsync(Cancel);
        if (membership)
        {
            await Execute(admin, "LOCK TABLE projection.checkpoint IN ACCESS EXCLUSIVE MODE");
            if (reason == "premium")
                await Execute(monitor, "UPDATE accounts.member SET premium_until=clock_timestamp()+interval '3 seconds'");
        }
        else await Execute(admin, "SELECT id FROM research.job FOR UPDATE");
        var pending = read.ExecuteScalarAsync(Cancel);
        await WaitForBlock(monitor, admin, account);
        if (!membership)
        {
            // Start the test license only once the real reader is blocked on this job.
            var target = reason == "excluded-weight" ? "source='a' AND field='weight'" : "source='panel'";
            var seconds = valid ? 60 : 1;
            await Execute(admin, $"""
                UPDATE rights.field_grant SET expires_at=clock_timestamp()+interval '{seconds} seconds' WHERE {target}
                """);
            // The original proof includes the precise license time. A stale report keeps its old digest.
            if (exclusion || reason == "original")
                await Execute(admin, "UPDATE research.job SET evidence_key=research.proof(research.shortlist(intent,provider))");
            var deadline = $"SELECT expires_at FROM rights.field_grant WHERE {target}";
            Assert.Equal(true, await Scalar(admin, $"SELECT ({deadline})>clock_timestamp()"));
            if (!valid)
                await Execute(admin, $"SELECT pg_sleep(greatest(0,extract(epoch FROM ({deadline})-clock_timestamp())))");
            Assert.Equal(valid, await Scalar(admin, $"SELECT ({deadline})>clock_timestamp()"));
        }
        if (reason == "premium")
        {
            const string deadline = "SELECT premium_until FROM accounts.member";
            Assert.Equal(true, await Scalar(monitor, $"SELECT ({deadline})>clock_timestamp()"));
            await Execute(monitor, $"SELECT pg_sleep(greatest(0,extract(epoch FROM ({deadline})-clock_timestamp())))");
            Assert.Equal(true, await Scalar(monitor, $"SELECT ({deadline})<=clock_timestamp()"));
        }
        if (reason == "session") await Execute(monitor, "UPDATE accounts.session SET expires_at=now()-interval '1 minute'");
        await hold.CommitAsync(Cancel);
        var result = JsonNode.Parse((string)(await pending)!)!;
        if (reason is "session" or "premium")
        {
            Assert.Equal(403, (int?)result["code"]);
            Assert.Single(result.AsObject());
        }
        else if (reason == "still-valid")
            Assert.Single(CurrentItems(result));
        else if (valid)
        {
            Assert.False(result.AsObject().ContainsKey("reassessment"));
            var fresh = Assert.IsType<JsonObject>(result["report"]);
            if (exclusion)
                Assert.True(JsonNode.DeepEquals(report["brief"]!["excluded"], fresh["brief"]!["excluded"]));
            else Assert.Contains(Document('d'), fresh.ToJsonString());
        }
        else
        {
            Assert.Null(result["report"]);
            Assert.False(result.AsObject().ContainsKey("reassessment"));
            Assert.DoesNotContain(Document('d'), result.ToJsonString());
        }
    }
}
