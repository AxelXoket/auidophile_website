using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Intelligence;
using Catalog.PublicApi;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static async Task<Guid> Chat(HttpClient client, string token, string question, string[] ids,
        string key = JobKey, int status = 202)
    {
        using var response = await SubmitJob(client, token, key, question, "assistant/messages", ids);
        Assert.Equal(status, (int)response.StatusCode);
        return (Guid)(await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
    }

    [Theory]
    [InlineData("New weight is 44 g. private@example.invalid", "weight", "open")]
    [InlineData("Ağırlığı değişti", "weight", "open")]
    [InlineData("Updated impedance", "impedance", "open")]
    [InlineData("Driver changed", "driver", "open")]
    [InlineData("New firmware", "firmware", "review")]
    [InlineData("Price dropped", "price", "review")]
    [InlineData("New hardware revision", "revision", "review")]
    [InlineData("New safety recall", "safety", "review")]
    [InlineData("Recurring fault", "issue", "review")]
    [InlineData("I prefer less weight", null, null)]
    [InlineData("What's the price?", null, null)]
    [InlineData("New driver and impedance", null, null)]
    [InlineData("Sponsored new driver", null, null)]
    [InlineData("New driver https://shop.invalid/spec", null, null)]
    [InlineData("New driver (https://shop.invalid/spec)", null, null)]
    [InlineData("[Sponsored] new driver", null, null)]
    [InlineData("New (driver)", "driver", "open")]
    public async Task OnlyCompletedChatCanSuggestOneCatalogTopic(string question, string? topic, string? expected)
    {
        var db = await WithEvidence();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "932");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        using var forged = await SubmitJob(client, auth.Token, question: question,
            route: "assistant/messages", ids: ["private_marker"]);
        Assert.Equal(422, (int)forged.StatusCode);
        var first = await Chat(client, auth.Token, question, [Unit.Id]);
        Assert.Equal(first, await Chat(client, auth.Token, question, [Unit.Id], status: 200));
        const string count = "SELECT count(*) FROM projection.catalog_check";
        Assert.Equal(0L, await Scalar(admin, count));
        await AdviceResult(db, client, first);
        await AdviceResult(db, client, await Chat(client, auth.Token, question, [Unit.Id], JobKey+"2"));
        Assert.Equal(topic == null ? 0L : 1L, await Scalar(admin, count));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.evidence"));
        Assert.DoesNotContain("private", (string)(await Scalar(admin,
            "SELECT jsonb_agg(intent)::text FROM research.job"))!);
        if (topic == null) return;
        var record = JsonNode.Parse((string)(await Scalar(admin,
            "SELECT to_jsonb(c)::text FROM projection.catalog_check c"))!)!.AsObject();
        Assert.Equal(new[] { "decision", "hardware_version", "id", "opened", "topic" },
            record.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(Unit.Id, (string)record["id"]!);
        Assert.Equal(topic, (string)record["topic"]!);
        Assert.Equal(expected, (string)record["decision"]!);
        Assert.Equal(1L, (long)record["hardware_version"]!);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("many")]
    [InlineData("research")]
    [InlineData("unbound")]
    public async Task UncertainOrCancelledAdviceNeverStartsACheck(string scenario)
    {
        var db = scenario == "unbound" ? await Published() : await WithEvidence();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "935");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        const string question = "New weight";
        var id = scenario == "research"
            ? await Advice(client, auth.Token, new(question, [Unit.Id]))
            : await Chat(client, auth.Token, question, scenario == "many"
                ? [Unit.Id, Seed.Variants.First(v=>v!=Unit).Id] : [Unit.Id]);
        if (scenario == "expired")
        {
            await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
            var model = new AdviceFixture(async () =>
            {
                await Execute(admin, "UPDATE accounts.member SET premium_until=now()");
                Assert.Equal("Cancelled",await Scalar(admin,"SELECT state FROM research.job"));
            });
            var worker = new ResearchWorker(data,model);
            Assert.Equal("stale", await worker.RunOnce(Cancel));
            Assert.Equal("idle", await worker.RunOnce(Cancel));
            Assert.Equal(1, model.Calls);
            Assert.Equal("Cancelled", await Scalar(admin, "SELECT state FROM research.job"));
            Assert.Equal("ReconciliationRequired",await Scalar(admin,"SELECT status FROM billing.reservation"));
            Assert.Equal(true,await Scalar(admin,"SELECT report IS NULL FROM research.job"));
        }
        else await AdviceResult(db, client, id);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.catalog_check"));
    }

    [Theory]
    [InlineData("publish", "published")]
    [InlineData("concurrent", "published")]
    [InlineData("withdraw", "published")]
    [InlineData("rebind", "published")]
    [InlineData("expire-after", "published")]
    [InlineData("clone", "invalid")]
    [InlineData("wrong-model", "invalid")]
    [InlineData("other-product", "invalid")]
    [InlineData("old-hardware", "invalid")]
    [InlineData("wrong-url", "invalid")]
    [InlineData("same-root", "invalid")]
    [InlineData("old-proof", "invalid")]
    [InlineData("future", "invalid")]
    [InlineData("no-display", "invalid")]
    [InlineData("expired", "invalid")]
    [InlineData("no-maker", "invalid")]
    [InlineData("gap", "invalid")]
    [InlineData("disagree", "review")]
    [InlineData("existing", "review")]
    [InlineData("dismissed", "dismissed")]
    [InlineData("other-topic", "unknown")]
    public async Task TechnicalCheckPreservesPreviousEvidence(string scenario, string outcome)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture, db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var checks = NpgsqlDataSource.Create(fixture.Connection(db, "test_checks"));
        await using var processor = await checks.OpenConnectionAsync(Cancel);
        foreach (string name in new[] { "maker", "shop" })
        {
            await feeds.Register(name, name == "maker", rights: FeedRights | Usage.Summarize);
            await feeds.Import(name, FeedFixture.List(FeedTime, name == "maker" ? null : 500));
            string root = name == "shop" && scenario == "same-root" ? "maker" : name;
            var allowed = name == "shop" && scenario == "no-display" ? FieldAccess & ~Usage.Display : FieldAccess;
            await Execute(rights, $"""
                SELECT rights.set_field('{name}','weight',1,1,{(int)(allowed | Usage.Search | Usage.Summarize)},
                    '{root}','{name}.example','test',now()+interval '1 day')
                """);
        }
        var product = Assert.Single((await feeds.Read()).Variants, v=>v.Id==FeedFixture.Id);
        await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(product)}',1,'v1')");
        var first = new FieldEvent(product, 1, Weight, "maker", 1, 1, 1,
            "https://maker.example/spec", new string('a',64), (await DatabaseTime(admin)).AddMinutes(-5));
        var second = first with { Source="shop", Url="https://shop.example/test", Digest=new string('b',64) };
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"936");
        await Execute(admin, ActivateResearch);
        var id = await Chat(client, auth.Token, scenario=="other-topic" ? "New driver" : "Weight changed", [product.Id]);
        await AdviceResult(db,client,id);
        Assert.Equal(1L,await Scalar(processor,"SELECT count(*) FROM projection.pending_checks"));
        string close = $"SELECT rights.close_check('{product.Id}',1,'weight')";
        switch (scenario)
        {
            case "clone": second=second with { Digest=first.Digest }; break;
            case "wrong-model":
                first=first with { Variant=product with { Model="Other" } };
                second=second with { Variant=first.Variant };
                break;
            case "other-product": second=second with { Variant=Unit }; break;
            case "old-hardware":
                await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(product)}',2,'v2')");
                break;
            case "wrong-url": second=second with { Url="https://other.example/spec" }; break;
            case "old-proof": second=second with { ObservedAt=(await DatabaseTime(admin)).AddDays(-2).AddMinutes(-1) }; break;
            case "publish": second=second with { ObservedAt=(await DatabaseTime(admin)).AddDays(-2).AddMinutes(1) }; break;
            case "future": second=second with { ObservedAt=(await DatabaseTime(admin)).AddHours(1) }; break;
            case "expired": await Execute(admin,"UPDATE rights.field_grant SET expires_at=now() WHERE source='shop'"); break;
            case "no-maker": (first,second)=(second,first); break;
            case "gap": second=second with { Sequence=2 }; break;
            case "disagree": second=second with { Value=Weight with { Number=30 } }; break;
            case "existing":
                Assert.Equal("recorded",await RecordFieldAsync(writer,first with { Value=Weight with { Number=30 } },Cancel));
                break;
            case "dismissed": Assert.Equal("dismissed",await Scalar(rights,close)); break;
        }
        Task<string> Verify() => VerifyCheckAsync(checks,[first,second],Cancel);
        if (scenario=="publish")
        {
            using var worker = new WorkerProcess("verify",fixture.Connection(db,"test_checks"),
                input:JsonSerializer.Serialize(new[]{ first, second }));
            Assert.Equal(outcome,await worker.Output());
            await worker.Completed();
        }
        else if (scenario=="concurrent")
            Assert.All(await Task.WhenAll(Verify(),Verify()), result=>Assert.Equal("published",result));
        else Assert.Equal(outcome,await Verify());
        Assert.Equal(outcome,await Verify());
        var count = await Scalar(admin,"SELECT count(*) FROM projection.evidence");
        async Task<VerifiedField[]> Current() =>
            [.. (await new PostgresCatalog(feeds.Reader).ReadAsync(new([product.Id],null,Fields:true),Cancel)).Fields];
        if (outcome!="published")
        {
            Assert.Equal(scenario=="existing" ? 1L : 0L,count);
            if (scenario=="existing") Assert.Equal("30",await Scalar(admin,"SELECT body->>'Number' FROM projection.evidence"));
            Assert.Empty(await Current());
            return;
        }
        Assert.Equal(2L,count);
        Assert.Equal("conflict",await VerifyCheckAsync(checks,[first,second with { Digest=new string('f',64) }],Cancel));
        Assert.Equal("conflict",await VerifyCheckAsync(checks,[first,first],Cancel));
        Assert.Equal("conflict",await VerifyCheckAsync(checks,[first,second with { Value=Weight with { Number=34 } }],Cancel));
        var field=Assert.Single(await Current());
        Assert.Equal(Weight,field.Value);
        Assert.Equal(2,field.Proofs.Length);
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
        if (scenario=="rebind")
        {
            await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(product)}',2,'v2')");
            Assert.Empty(await Current());
            await AdviceResult(db,client,await Chat(client,auth.Token,"New weight",[product.Id],JobKey+"2"));
            Assert.Equal("open",await Scalar(processor,"SELECT decision FROM projection.pending_checks"));
            var revised=Weight with { Revision="v2", Number=32 };
            first=first with { HardwareVersion=2, Value=revised, Sequence=2, Digest=new string('c',64) };
            second=second with { HardwareVersion=2, Value=revised, Sequence=2, Digest=new string('d',64) };
            Assert.Equal("published",await Verify());
            Assert.Equal(revised,Assert.Single(await Current()).Value);
            await Scalar(rights,close);
            Assert.Equal(revised,Assert.Single(await Current()).Value);
            return;
        }
        if (scenario=="withdraw")
        {
            await Execute(rights,"SELECT rights.set_field('shop','weight',1,2,0,'shop','shop.example','test',now())");
            Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM projection.check_proof"));
            Assert.Equal("withdrawn",await Verify());
        }
        else if (scenario=="expire-after")
        {
            await Execute(admin,"UPDATE rights.field_grant SET expires_at=now() WHERE source='maker'");
            Assert.Equal("withdrawn",await Verify());
        }
        else
        {
            Assert.Equal("withdrawn",await Scalar(rights,close));
            Assert.Equal("withdrawn",await Verify());
        }
        Assert.Empty(await Current());
        if (scenario=="expire-after") await ExpireCheck(db,admin);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM projection.check_history WHERE decision='withdrawn'"));
    }

    [Fact]
    public async Task VerificationWorkerRejectsUntrustedPayloads()
    {
        var db=await WithEvidence();
        await using var admin=await fixture.Connect(db);
        foreach (var (input,exit) in new[] { ("[null,null]",1), ("[]",1), ("[{\"injected\":1}]",1),
                     ("[{\"Value\":null,\"Value\":null}]",1), (new string(' ',16385),2) })
        {
            using var worker=new WorkerProcess("verify",fixture.Connection(db,"test_checks"),input:input);
            await worker.Completed(exit);
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.evidence"));
        }
    }

    [Fact]
    public async Task CheckProcessorCannotBypassApprovalWithDirectWrites()
    {
        var db=await WithEvidence();
        await using var writer=await fixture.Connect(db,"test_checks");
        await using var reader=NpgsqlDataSource.Create(fixture.Connection(db,"test_reader"));
        Assert.Equal("unknown",await Scalar(writer,"SELECT projection.verify_check('{}','{}')"));
        foreach (var name in new[] { "a","b" })
        {
            var error=await Assert.ThrowsAsync<PostgresException>(()=>RecordFieldAsync(writer,Claim(name,Weight),Cancel));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
        }
        Assert.Empty(await Fields(reader));
    }

    [Theory]
    [InlineData("test_account")]
    [InlineData("test_intelligence")]
    [InlineData("test_reader")]
    [InlineData("test_projection")]
    public async Task CatalogCheckRequiresSeparatePublicationRights(string role)
    {
        var db=await WithEvidence();
        await using var user=await fixture.Connect(db,role);
        foreach (var sql in new[] { "SELECT * FROM projection.pending_checks", "SELECT projection.verify_check('{}','{}')",
            "SELECT rights.close_check('example',1,'weight')", "SELECT * FROM projection.catalog_check" })
        {
            var error=await Assert.ThrowsAsync<PostgresException>(()=>Execute(user,sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
        }
    }

    // The publication window is evaluated by PostgreSQL, which may run on a different host.
    private static async Task<DateTimeOffset> DatabaseTime(NpgsqlConnection admin) =>
        new((DateTime)(await Scalar(admin,"SELECT clock_timestamp()"))!);

    private async Task ExpireCheck(string db,NpgsqlConnection admin)
    {
        const string status="SELECT decision FROM projection.catalog_check";
        const string history="SELECT count(*) FROM projection.check_history WHERE decision='withdrawn'";
        Assert.Equal("published",await Scalar(admin,status));
        Assert.Equal(0L,await Scalar(admin,history));
        foreach (var expected in new[] { "expired","idle" })
        {
            using var worker=new WorkerProcess("expire",fixture.Connection(db,"test_projection"),once:true);
            Assert.Equal(expected,await worker.Output());
            await worker.Completed();
            Assert.Equal("withdrawn",await Scalar(admin,status));
            Assert.Equal(1L,await Scalar(admin,history));
        }
    }
}
