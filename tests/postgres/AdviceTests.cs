using System.Net.Http.Json;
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
    private sealed class AdviceFixture(Func<Task>? during = null) : IResearchProvider
    {
        public string Route => "local";
        public int Calls { get; private set; }

        public async Task<ProviderReply> Run(ResearchTask task, Variant[] variants, CancellationToken ct)
        {
            Calls++;
            if (during != null)
            {
                Assert.Equal(Unit.Id,Assert.Single(variants).Id);
                Assert.Equal("weight",Assert.Single(task.Intent.Topics));
                await during();
            }
            else Assert.DoesNotContain(variants,v=>v.Id==Unit.Id);
            return new("Completed",12,new ResearchReport("en",[new(Unit.Id,"catalog")],[]));
        }
    }

    private static async Task<Guid> Advice(HttpClient client, string csrf, ResearchRequest body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "research") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-CSRF-Token",csrf);
        request.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request,Cancel);
        Assert.Equal(202,(int)response.StatusCode);
        return (Guid)(await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
    }

    private async Task<JsonNode> AdviceResult(string db, HttpClient client, Guid id)
    {
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        Assert.Equal("processed",await new ResearchWorker(data,new LocalResearch()).RunOnce(Cancel));
        return (await State(client,id,"Completed","Settled"))["report"]!;
    }

    [Fact]
    public async Task PriceQuestionDistinguishesUnavailableAndCompleteOffersWithoutABudget()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"832");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var mask = FeedRights | Usage.Summarize;
        await Execute(admin,$"UPDATE rights.source SET allowed={(int)mask} WHERE source='demo'");
        foreach (var id in new[] { "s12-pro","he1000se" })
        {
            var task = await Advice(client,auth.Token,new("Price",[id],Destination:France));
            var answer = await AdviceResult(db,client,task);
            var choice = Assert.Single(answer["choices"]!.AsArray())!;
            Assert.Equal(id,(string)choice["variantId"]!);
            Assert.Equal(id=="he1000se",choice["offer"]==null);
            Assert.Equal(id=="he1000se",answer["gaps"]!.AsArray().Any(x=>(string)x! == "price"));
        }
        await Execute(admin,$"UPDATE rights.source SET allowed={(int)FeedRights} WHERE source='demo'");
        var noPermit = await Advice(client,auth.Token,new("Price",["s12-pro"],Destination:France,Maximum:135));
        var response = await AdviceResult(db,client,noPermit);
        Assert.Empty(response["choices"]!.AsArray());
        Assert.Equal("price",(string)Assert.Single(response["gaps"]!.AsArray())!);
    }

    [Fact]
    public async Task RecommendationEvalKeepsEveryHardRequirement()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"831");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,$"UPDATE rights.source SET allowed={(int)(FeedRights|Usage.Summarize)} WHERE source='demo'");
        (ResearchRequest Ask, string[] Expected)[] cases =
        [
            (new("Price", Destination:France, Maximum:135), ["s12-pro"]),
            (new("Fiyat", Lang:"tr", Destination:France, Maximum:134.99m), []),
            (new("Price", Destination:France, Maximum:515), ["s12-pro","ananda-stealth"]),
            (new("Price", Destination:new("FR","FR","EUR"), Maximum:515), []),
            (new("Price", Destination:new("DE","TR","EUR"), Maximum:1000), []),
            (new("Price", Destination:new("DE","FR","USD"), Maximum:1000), []),
            (new("Kablosuz", Lang:"tr"), ["airpods-pro-3"]),
            (new("Wireless", Destination:France, Maximum:1000), []),
            (new("Bluetooth", ["s12-pro","airpods-pro-3"]), ["airpods-pro-3"]),
            (new("Price", ["he1000se"], Destination:France, Maximum:100000), [])
        ];
        foreach (var (ask,expected) in cases)
        {
            var id = await Advice(client,auth.Token,ask);
            var report = await AdviceResult(db,client,id);
            Assert.Equal(ask.Lang,(string)report["lang"]!);
            Assert.Equal(expected,report["choices"]!.AsArray().Select(x=>(string)x!["variantId"]!));
            if (expected.Length==0) Assert.NotEmpty(report["gaps"]!.AsArray());
        }
    }

    [Fact]
    public async Task WirelessRequirementAppliesBeforeLimitingTheCatalog()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"821");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,"""
            INSERT INTO projection.variant(id,body)
            SELECT '00-'||n,jsonb_build_object('Id','00-'||n,'Brand','Test','Model','Wired '||n,'Form','in-ear')
            FROM generate_series(1,40) n
            """);
        var id = await Advice(client,auth.Token,new("Wireless"));
        var report = await AdviceResult(db,client,id);
        Assert.Equal("airpods-pro-3",(string)Assert.Single(report["choices"]!.AsArray())!["variantId"]!);
        var fixedIds = await Advice(client,auth.Token,new("Wireless",[Unit.Id]));
        var empty = await AdviceResult(db,client,fixedIds);
        Assert.Empty(empty["choices"]!.AsArray());
        Assert.Contains(empty["gaps"]!.AsArray(),x=>(string)x! == "availability");
        var forged = await Advice(client,auth.Token,new("Wireless",[Unit.Id,"airpods-pro-3"]));
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        Assert.Equal("processed",await new ResearchWorker(data,new AdviceFixture()).RunOnce(Cancel));
        Assert.Null((await State(client,forged,"Failed","PartiallySettled"))["report"]);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("over")]
    [InlineData("tax")]
    [InlineData("stock")]
    [InlineData("stale")]
    [InlineData("rights")]
    [InlineData("destination")]
    public async Task BudgetUsesOnlyCompleteAuthorizedTotalsForThisDestination(string scenario)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"822");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        if (scenario != "rights")
            await Execute(admin,$"UPDATE rights.source SET allowed={(int)(FeedRights|Usage.Summarize)} WHERE source='demo'");
        if (scenario is "tax" or "stock")
            await Execute(admin,scenario=="tax"
                ? "UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Tax}','null')"
                : "UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Stock}','0')");
        if (scenario=="stale")
            await Execute(admin,"UPDATE projection.listing SET observed_at=now()-interval '31 minutes' WHERE NOT history");
        var id = await Advice(client,auth.Token,new("Price",["ananda-stealth"],Destination:
            scenario=="destination" ? new("DE","TR","EUR") : France, Maximum:scenario=="over" ? 514.99m : 515m));
        var report = await AdviceResult(db,client,id);
        if (scenario!="exact")
        {
            Assert.Empty(report["choices"]!.AsArray());
            Assert.Equal("price",(string)Assert.Single(report["gaps"]!.AsArray())!);
            return;
        }
        var item = Assert.Single(report["choices"]!.AsArray())!;
        Assert.Equal("within-budget",(string)item["reason"]!);
        Assert.Equal(515m,(decimal)item["offer"]!["total"]!);
        Assert.Equal("demo",(string)item["offer"]!["source"]!);
        Assert.Equal("FR",(string)item["offer"]!["destination"]!["shipTo"]!);
        await Execute(admin,"UPDATE rights.source SET expires_at=clock_timestamp() WHERE source='demo'");
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
    }

    [Fact]
    public async Task OnlyTheRequestingListenerCanSeeTheirExistingMatch()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var mine = await host.Client();
        using var peer = await host.Client();
        var me = await SignIn(host,mine,"823");
        var other = await SignIn(host,peer,"824");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,$"UPDATE rights.source SET allowed={(int)(FeedRights|Usage.Summarize)} WHERE source='demo'");
        await Execute(admin,"""
            INSERT INTO projection.variant(id,body)
                SELECT 'unit-'||n,jsonb_build_object('Id','unit-'||n,'Brand','Test','Model','Wireless '||n,
                    'Form','wireless-in-ear') FROM generate_series(1,5) n;
            INSERT INTO projection.listing(source,grant_version,variant_id,destination,observed_at,history,body)
                SELECT source,grant_version,'unit-'||n,destination,observed_at,false,
                    jsonb_set(body,'{Quote,VariantId}',to_jsonb('unit-'||n))
                FROM projection.listing CROSS JOIN generate_series(1,5) n
                WHERE variant_id='ananda-stealth' AND NOT history AND destination->>'ShipTo'='FR'
            """);
        await Request(mine,HttpMethod.Put,"collection/unit-5",204,me.Token);
        var request = new ResearchRequest("Wireless",["unit-4","unit-3","unit-5","unit-1","unit-2"],
            Destination: France, Maximum: 515m);
        var id = await Advice(mine,me.Token,request);
        var saved = await AdviceResult(db,mine,id);
        Assert.Equal("unit-5",(string)saved["existingMatch"]!);
        var second = await Advice(peer,other.Token,request);
        var independent = await AdviceResult(db,peer,second);
        Assert.Null(independent["existingMatch"]);
        string[] ids = ["unit-1","unit-2","unit-3","unit-4","unit-5"];
        foreach (var answer in new[] { saved,independent })
            Assert.Equal(ids,answer["choices"]!.AsArray().Select(item=>(string)item!["variantId"]!));
        await Request(mine,HttpMethod.Delete,"collection/unit-5",204,me.Token);
        Assert.Null((await State(mine,id,"Completed","Settled"))["report"]!["existingMatch"]);
    }

    [Theory]
    [InlineData("reason")]
    [InlineData("document")]
    [InlineData("duplicate")]
    [InlineData("language")]
    [InlineData("gap")]
    [InlineData("amount")]
    public async Task WorkerCannotPublishUnverifiedReportFields(string fault)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"827");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id = await Advice(client,auth.Token,new("Weight",[Unit.Id]));
        await using var worker = await fixture.Connect(db,"test_intelligence");
        await Denied("42501",()=>Execute(worker,"SELECT research.mark_dispatch(NULL,1,1,1)"));
        await Denied("42501",()=>Execute(worker,"SELECT research.settle_result(NULL,1,'Failed',0,NULL)"));
        Assert.Equal(id,await Scalar(worker,"SELECT task FROM research.claim('local')"));
        Assert.Equal(true,await Scalar(worker,$"""
            SELECT research.dispatch('{id}',1,(value->>'rights')::bigint,
                (value->>'version')::bigint,value->>'proof') FROM research.context('{id}',1) value
            """));
        JsonNode choice = new JsonObject { ["variantId"]=Unit.Id, ["reason"]="reference" };
        var rows = new JsonArray(choice);
        var report = new JsonObject { ["lang"]="en", ["choices"]=rows, ["gaps"]=new JsonArray() };
        switch (fault)
        {
            case "reason": choice["reason"]="wireless"; break;
            case "document": choice["url"]="https://unverified.invalid/"; break;
            case "duplicate": rows.Add(choice.DeepClone()); break;
            case "language": report["lang"]="tr"; break;
            case "gap": report["gaps"]=new JsonArray("made-up"); break;
            case "amount": choice["reason"]="within-budget"; break;
        }
        await using var submit = new NpgsqlCommand("SELECT research.finish($1,1,'Completed',12,$2::jsonb)",worker);
        submit.Parameters.AddWithValue(id);
        submit.Parameters.AddWithValue(report.ToJsonString());
        Assert.Equal(true,await submit.ExecuteScalarAsync(Cancel));
        var rejected = await State(client,id,"Failed","PartiallySettled");
        Assert.Null(rejected["report"]);
        Assert.Equal(12,(int)rejected["cost"]!["spentMicros"]!);
        Assert.Equal(true,await Scalar(admin,"SELECT report IS NULL FROM research.job"));
    }

    [Theory]
    [InlineData("maker")]
    [InlineData("merchant")]
    [InlineData("both")]
    public async Task DisplayAloneDoesNotPermitLiveIdentitySummaries(string permit)
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture,db);
        var summary = FeedRights | Usage.Summarize;
        await feeds.Register("maker",true,rights:permit=="merchant" ? FeedRights : summary);
        await feeds.Register("shop",false,rights:permit=="maker" ? FeedRights : summary);
        await feeds.Import("maker",FeedFixture.List(FeedTime,null));
        await feeds.Import("shop",FeedFixture.List(FeedTime));
        Assert.Contains((await feeds.Read()).Variants,v=>v.Id==FeedFixture.Id);
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"828");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id = await Advice(client,auth.Token,new("Driver",[FeedFixture.Id]));
        var result = await AdviceResult(db,client,id);
        var choices = result["choices"]!.AsArray();
        if (permit=="both")
        {
            Assert.Equal(FeedFixture.Id,(string)Assert.Single(choices)!["variantId"]!);
            Assert.Contains(result["gaps"]!.AsArray(),x=>(string)x! == "evidence");
        }
        else Assert.Empty(choices);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("after")]
    public async Task ExpiredProofHidesTheReportWhileTheVariantIsStillListed(string whenExpired)
    {
        var db = await WithEvidence();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"825");
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db,"test_projection");
        await Execute(admin,ActivateResearch);
        var mask=(int)(FeedRights|Usage.Summarize);
        await Execute(admin,$"""
            UPDATE rights.source SET allowed={mask} WHERE source IN ('a','b');
            UPDATE rights.field_grant SET allowed={mask} WHERE source IN ('a','b')
            """);
        foreach (string name in new[]{"a","b"})
            Assert.Equal("recorded",await RecordFieldAsync(writer,Claim(name,Weight),Cancel));
        var id = await Advice(client,auth.Token,new("Weight",[Unit.Id]));
        const string expire = "UPDATE rights.field_grant SET expires_at=now() WHERE source='a'";
        if (whenExpired=="before")
        {
            await using var data = NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
            var job = await new ResearchWorker(data,new LocalResearch()).Claim(Cancel);
            Assert.NotNull(job);
            await using var context = data.CreateCommand("SELECT research.context($1,$2)::text");
            context.Parameters.AddWithValue(job.Id);
            context.Parameters.AddWithValue(job.Generation);
            var snapshot = JsonNode.Parse((string)(await context.ExecuteScalarAsync(Cancel))!)!;
            await Execute(admin,expire);
            await using var send = data.CreateCommand("SELECT research.dispatch($1,$2,$3,$4,$5)");
            send.Parameters.AddWithValue(job.Id);
            send.Parameters.AddWithValue(job.Generation);
            send.Parameters.AddWithValue((long)snapshot["rights"]!);
            send.Parameters.AddWithValue((long)snapshot["version"]!);
            send.Parameters.AddWithValue((string)snapshot["proof"]!);
            Assert.Equal(false,await send.ExecuteScalarAsync(Cancel));
            await State(client,id,"Failed","Released");
            Assert.Equal(true,await Scalar(admin,"SELECT dispatched_at IS NULL FROM billing.reservation"));
            return;
        }
        if (whenExpired=="during")
        {
            await using var data = NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
            var provider = new AdviceFixture(()=>Execute(admin,expire));
            Assert.Equal("processed",await new ResearchWorker(data,provider).RunOnce(Cancel));
            Assert.Equal(1,provider.Calls);
            var declined = await State(client,id,"Failed","PartiallySettled");
            Assert.Null(declined["report"]);
            Assert.Equal(12,(int)declined["cost"]!["spentMicros"]!);
            return;
        }
        var result = await AdviceResult(db,client,id);
        var choice = Assert.Single(result["choices"]!.AsArray())!;
        var fact = Assert.Single(Assert.IsType<JsonArray>(choice["facts"]))!;
        Assert.Equal("weight",(string)fact["kind"]!);
        Assert.Equal("g",(string)fact["unit"]!);
        Assert.Equal(25m,(decimal)fact["number"]!);
        Assert.Equal(2,fact["proofs"]!.AsArray().Count);
        await Execute(admin,expire);
        Assert.Equal(true,await Scalar(admin,"SELECT EXISTS(SELECT FROM read_model.variant_ids WHERE id='s12-pro')"));
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
    }

    private sealed class PricedResponse(long? cost) : IResearchProvider
    {
        public int Calls { get; private set; }
        public string Route => "local";
        public static ResearchReport Report => new("en", [new(Unit.Id, "reference")], []);

        public Task<ProviderReply> Run(ResearchTask task, Variant[] variants, CancellationToken ct)
        {
            Assert.Equal(Unit,Assert.Single(variants));
            Assert.Equal(100,task.CeilingMicros);
            Calls++;
            return Task.FromResult(new ProviderReply("Completed",cost,Report));
        }
    }

    [Theory]
    [InlineData("sql",null,false)]
    [InlineData("sql",101L,false)]
    [InlineData("sql",100L,true)]
    [InlineData("sql",0L,true)]
    [InlineData("worker",null,false)]
    [InlineData("worker",101L,false)]
    [InlineData("worker",100L,true)]
    [InlineData("worker",0L,true)]
    public async Task OnlySettledChargesCanPublishAValidReport(string route, long? amount, bool accepted)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"879");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(client,auth.Token);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var model=new PricedResponse(amount);
        var worker=new ResearchWorker(data,model);
        var task=Assert.IsType<ResearchTask>(await worker.Claim(Cancel));
        if (route=="sql")
        {
            await using var sql=await data.OpenConnectionAsync(Cancel);
            Assert.Equal(true,await Scalar(sql,$"""
                SELECT research.dispatch('{id}',1,(value->>'rights')::bigint,
                    (value->>'version')::bigint,value->>'proof') FROM research.context('{id}',1) value
                """));
            await using var finish=new NpgsqlCommand("SELECT research.finish($1,1,'Completed',$2,$3::jsonb)",sql);
            finish.Parameters.AddWithValue(id);
            finish.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bigint,(object?)amount ?? DBNull.Value);
            finish.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(PricedResponse.Report,ResearchJson.Options));
            Assert.Equal(true,await finish.ExecuteScalarAsync(Cancel));
            finish.Parameters[1].Value=1L;
            Assert.Equal(false,await finish.ExecuteScalarAsync(Cancel));
        }
        else Assert.Equal("processed",await worker.Execute(task with { CeilingMicros=1000 },Cancel));
        Assert.Equal("stale",await worker.Execute(task,Cancel));
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(route=="sql" ? 0 : 1,model.Calls);
        Assert.Equal(accepted,await Scalar(admin,"SELECT report IS NOT NULL FROM research.job"));
        Assert.Equal((object?)amount ?? DBNull.Value,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        var state=await State(client,id,accepted ? "Completed" : "Failed",
            accepted ? "Settled" : "ReconciliationRequired");
        Assert.Equal(accepted ? amount : null,(long?)state["cost"]!["spentMicros"]);
        if (accepted)
        {
            Assert.Equal(Unit.Id,(string)Assert.Single(state["report"]!["choices"]!.AsArray())!["variantId"]!);
            return;
        }
        Assert.Null(state["report"]);
        await using var billing=await fixture.Connect(db,"test_billing");
        Assert.Equal(true,await Scalar(billing,$"SELECT billing.reconcile('{id}',100)"));
        Assert.Equal(false,await Scalar(billing,$"SELECT billing.reconcile('{id}',0)"));
        Assert.Null((await State(client,id,"Failed","Settled"))["report"]);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("over")]
    [InlineData("released")]
    public async Task StoredReportStillRequiresConfirmedCost(string change)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"880");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(client,auth.Token);
        Assert.NotNull(await AdviceResult(db,client,id));
        await Execute(admin,change switch
        {
            "pending" => "UPDATE billing.reservation SET status='ReconciliationRequired',spent=NULL",
            "over" => "UPDATE billing.reservation SET spent=ceiling+1",
            _ => "UPDATE billing.reservation SET status='Released',spent=0"
        });
        var result=await Request(client,HttpMethod.Get,$"research/{id}",200);
        Assert.Null(result!["report"]);
    }

    [Theory]
    [InlineData(null,false)]
    [InlineData(-1L,false)]
    [InlineData(0L,true)]
    [InlineData(100L,true)]
    [InlineData(101L,false)]
    public void WorkerChecksTheAmountBeforeSubmittingAnyReport(long? amount, bool accepted)
    {
        var task=new ResearchTask(Guid.Empty,1,"research",new([Unit.Id],[],"en",null,null),100);
        var result=ResearchWorker.ValidateReply(task,[Unit],new("Completed",amount,PricedResponse.Report));
        Assert.Equal(accepted ? "Completed" : "Failed",result.Outcome);
        Assert.Equal(amount is < 0 ? null : amount,result.SpentMicros);
        Assert.Equal(accepted,result.Report != null);
    }
}
