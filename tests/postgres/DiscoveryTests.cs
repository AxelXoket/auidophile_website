using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Intelligence;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

internal sealed class LookupStub(string scenario, Func<Task>? during = null) : HttpMessageHandler
{
    internal const string First = "https://maker.example/support/51";
    internal const string Second = "https://shop.example/manuals/82";
    internal static readonly Variant Item = new(FeedFixture.Id,"Sample","Aurora 1","over-ear");
    internal static SearchApproval Grant => new(Item,"v1","weight","maker.example","shop.example","eu",
        true,true,true,7000,DateTimeOffset.UtcNow.AddHours(1));

    internal OpenRouterProvider Provider(SearchApproval? scope)
    {
        var controls = new RouterControls("sample/model",["fixture/region"],"europe",true,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fixture-token"u8)),
            8000,16000,0.06m,0.3125m);
        var approval = new RouterApproval("eu","sample/model","fixture/region","Fixture",
            true,true,true,8000,DateTimeOffset.UtcNow.AddHours(1),controls);
        return new OpenRouterProvider(approval,"fixture-token",TimeProvider.System,this,scope);
    }

    private int calls;
    internal int Calls => calls;
    internal int Searches { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal(1,Interlocked.Increment(ref calls));
        Assert.Equal(HttpMethod.Post,request.Method);
        Assert.Equal("https://eu.openrouter.ai/api/v1/chat/completions",request.RequestUri!.AbsoluteUri);
        var body=(await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!;
        var raw=body.ToJsonString();
        Assert.DoesNotContain("private",raw);
        Assert.DoesNotContain(FeedFixture.Id,raw);
        Assert.DoesNotContain("vault",raw);
        Assert.DoesNotContain("destination",raw);
        Assert.False(body.ContainsKey("tools"));
        Assert.False((bool)body["provider"]!["allow_fallbacks"]!);
        Assert.True((bool)body["provider"]!["zdr"]!);
        Assert.Equal("deny",(string)body["provider"]!["data_collection"]!);
        Assert.Equal("fixture/region",(string)Assert.Single(body["provider"]!["only"]!.AsArray())!);
        if (body["plugins"] is JsonArray plugins)
        {
            Searches++;
            var user=Assert.Single(body["messages"]!.AsArray());
            Assert.Equal("""{"role":"user","content":"Sample Aurora 1 weight"}""",user!.ToJsonString());
            var plugin=Assert.Single(plugins)!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
                {"id":"web","engine":"exa","mode":"auto","max_results":2,
                 "include_domains":["maker.example","shop.example"]}
                """),plugin));
        }
        else
        {
            Assert.DoesNotContain(Item.Model,raw);
            Assert.Equal(2,body["messages"]!.AsArray().Count);
        }
        if (during!=null) await during();
        if (scenario=="lost") throw new HttpRequestException();
        static JsonObject Note(string url) => new()
        {
            ["type"]="url_citation",
            ["url_citation"]=new JsonObject { ["url"]=url, ["title"]="private", ["content"]="not a product fact" }
        };
        var notes=new JsonArray(Note(scenario=="replacement" ? First+"2" : First),Note(scenario switch
        {
            "foreign" => "https://shop.example.invalid/manuals/82",
            "query" => Second+"?private=1",
            "fragment" => Second+"#private",
            "path" => "https://shop.example/support/../manuals/82",
            "zero" => "https://shop.example/support/0",
            "leading" => "https://shop.example/support/01",
            "limit" => "https://shop.example/support/1234567890",
            "long" => "https://shop.example/support/12345678901",
            "user" => "https://example.invalid@shop.example/support/82",
            "http" => "http://shop.example/support/82",
            "upper" => "https://SHOP.example/support/82",
            "other-path" => "https://shop.example/items/82",
            "duplicate" => First,
            "same-host" => First+"2",
            _ => Second
        }));
        if (scenario=="many") notes.Add(Note(First));
        if (scenario=="none") notes.Clear();
        if (scenario=="malformed") notes[0]!["url_citation"]!["url"]=null;
        if (scenario=="kind") notes[0]!["type"]="document";
        if (scenario=="shape") notes[0]!["url_citation"]=false;
        if (scenario=="maker") notes.RemoveAt(1);
        if (scenario=="shop") notes.RemoveAt(0);
        var message=new JsonObject { ["role"]="assistant", ["content"]="""{"slots":[0]}""", ["annotations"]=notes };
        var result=new JsonObject
        {
            ["model"]="sample/model", ["provider"]="Fixture",
            ["choices"]=new JsonArray(new JsonObject { ["message"]=message, ["finish_reason"]="stop" }),
            ["usage"]=new JsonObject
            {
                ["cost"]=scenario switch { "over"=>0.008001m, "low"=>0.006999m, _=>0.0075m },
                ["cost_details"]=new JsonObject { ["upstream_inference_cost"]=0.0005m }
            }
        };
        if (scenario=="unpriced") result.Remove("usage");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content=JsonContent.Create(result) };
    }
}

public sealed class SearchApprovalTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("plan")]
    [InlineData("region")]
    [InlineData("retention")]
    [InlineData("processing")]
    [InlineData("budget")]
    [InlineData("fee")]
    [InlineData("expiry")]
    [InlineData("field")]
    [InlineData("revision")]
    [InlineData("host")]
    [InlineData("label")]
    [InlineData("unknown")]
    [InlineData("preferences")]
    [InlineData("many")]
    [InlineData("assistant")]
    [InlineData("multiple-topics")]
    [InlineData("source-expiry")]
    [InlineData("shallow")]
    [InlineData("product-count")]
    [InlineData("bad-domain")]
    [InlineData("same-domain")]
    [InlineData("other-id")]
    [InlineData("maker")]
    [InlineData("topic")]
    public async Task DiscoveryNeedsIndependentApprovalAndRoomForBothCharges(string reason)
    {
        var grant=LookupStub.Grant;
        grant=reason switch
        {
            "plan"=>grant with { RegionalPlan=false },
            "region"=>grant with { Region="us" },
            "retention"=>grant with { RetentionApproved=false },
            "processing"=>grant with { ProcessingApproved=false },
            "budget"=>grant with { SearchMicros=7001 },
            "fee"=>grant with { SearchMicros=0 },
            "expiry"=>grant with { ExpiresAt=DateTimeOffset.UtcNow.AddSeconds(55) },
            "field"=>grant with { Topic="driver" },
            "revision"=>grant with { Revision="v2" },
            "host"=>grant with { Other="shop.other" },
            "maker"=>grant with { Maker="maker.other" },
            "bad-domain"=>grant with { Maker="bad.example/path" },
            "same-domain"=>grant with { Maker="shop.example" },
            "label"=>grant with { Product=grant.Product with { Model="Aurora 2" } },
            "unknown"=>grant with { Product=grant.Product with { Model="private@example.invalid" } },
            _=>grant
        };
        var item=reason=="unknown" ? grant.Product : LookupStub.Item;
        var scope=new SearchScope(item.Id,"weight","v1",reason is "same-domain" or "bad-domain" ? grant.Maker : "maker.example","shop.example","fixture",
            DateTimeOffset.UtcNow.AddSeconds(reason=="source-expiry" ? 30 : 120));
        var request=new ResearchIntent(reason=="many" ? [item.Id,"other"] : [reason=="other-id" ? "other" : item.Id],
            reason=="multiple-topics" ? ["weight","driver"] : [reason=="topic" ? "driver" : "weight"],
            "en",new("DE","FR","EUR"),null,Deep:reason!="shallow",
            Preferences:reason=="preferences" ? [new("weight","must",MaximumGrams:20)] : null);
        var task=new ResearchTask(Guid.NewGuid(),1,reason=="assistant" ? "assistant" : "research",request,8000);
        var stub=new LookupStub("valid");
        using var provider=stub.Provider(grant);
        var reply=await provider.Send(task,reason=="product-count" ? [item,item] : [item],scope,TestContext.Current.CancellationToken);
        Assert.Equal(reason=="valid" ? 1 : 0,stub.Calls);
        Assert.Equal(stub.Calls,stub.Searches);
        Assert.Equal(reason=="valid" ? 7500L : 0L,reply.SpentMicros);
        Assert.Equal(reason=="valid" ? "Completed" : "Failed",reply.Outcome);
    }

    [Theory]
    [InlineData("valid",2)]
    [InlineData("limit",2)]
    [InlineData("same-host",2)]
    [InlineData("none",0)]
    [InlineData("duplicate",1)]
    [InlineData("zero",-1)]
    [InlineData("leading",-1)]
    [InlineData("long",-1)]
    [InlineData("user",-1)]
    [InlineData("http",-1)]
    [InlineData("upper",-1)]
    [InlineData("other-path",-1)]
    [InlineData("many",-1)]
    [InlineData("malformed",-1)]
    [InlineData("kind",-1)]
    [InlineData("shape",-1)]
    [InlineData("foreign",-1)]
    [InlineData("query",-1)]
    [InlineData("fragment",-1)]
    [InlineData("low",-1)]
    [InlineData("over",-1)]
    public async Task DiscoveryAcceptsOnlyDocumentLinksAndUsesTheTotalCharge(string scenario,int count)
    {
        var product=LookupStub.Item;
        var scope=new SearchScope(product.Id,"weight","v1","maker.example","shop.example","fixture",DateTimeOffset.UtcNow.AddHours(1));
        var request=new ResearchIntent([product.Id],["weight"],"en",null,null,Deep:true);
        var task=new ResearchTask(Guid.NewGuid(),1,"research",request,8000);
        var stub=new LookupStub(scenario);
        using var provider=stub.Provider(LookupStub.Grant);
        var reply=await provider.Send(task,[product],scope,TestContext.Current.CancellationToken);
        Assert.Equal(1,stub.Searches);
        Assert.Equal(scenario switch { "low"=>6999L, "over"=>8001L, _=>7500L },reply.SpentMicros);
        Assert.Equal(count<0 ? "Failed" : "Completed",reply.Outcome);
        Assert.Equal(count,reply.Links?.Length ?? -1);
        if (count<0) Assert.Null(reply.Report);
        else
        {
            Assert.Equal("evidence",Assert.Single(reply.Report!.Gaps));
            Assert.DoesNotContain("private",JsonSerializer.Serialize(reply));
            if (count>0) Assert.Equal(LookupStub.First,reply.Links![0]);
        }
    }
}

public sealed partial class CatalogTests
{
    private const string ActivateLookup = ActivateResearch + """
        UPDATE billing.policy SET provider='openrouter',research=8000,daily=64000,monthly=64000;
        """;
    private const string Lookups = "SELECT count(*) FROM projection.search_inbox()";
    private const string LookupTopic = "weight vault private@example.invalid";

    private async Task<string> SearchCatalog(string scenario)
    {
        var db=await Published();
        await using var feeds=new RefreshDb(fixture,db);
        await using var rights=await fixture.Connect(db,"test_rights");
        var flags=FeedRights|Usage.Summarize|Usage.Transfer;
        foreach (var name in new[] { "maker", "shop" })
        {
            await feeds.Register(name,name=="maker",rights:flags);
            await feeds.Import(name,FeedFixture.List(FeedTime,name=="maker" ? null : 500));
            if (scenario=="single" && name=="shop") continue;
            var grant=name=="maker" ? flags : scenario switch
            {
                "transfer"=>flags & ~Usage.Transfer,
                "summary"=>flags & ~Usage.Summarize,
                "search"=>flags & ~Usage.Search,
                _=>flags
            };
            var root=scenario=="root" ? "maker" : name;
            var host=scenario=="host" ? "other" : name;
            var ttl=scenario=="short" ? "30 seconds" : "1 day";
            await Execute(rights,$"""
                SELECT rights.set_field('{name}','weight',1,1,{(int)grant},
                    '{root}','{host}.example','fixture',clock_timestamp()+interval '{ttl}')
                """);
        }
        var product=Assert.Single((await feeds.Read()).Variants,v=>v.Id==FeedFixture.Id);
        Assert.Equal(LookupStub.Item,product);
        if (scenario=="hardware") return db;
        await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(product)}',1,'v1')");
        if (scenario=="known")
        {
            await using var writer=await fixture.Connect(db,"test_projection");
            foreach (var source in new[] { "maker", "shop" })
            {
                var value=new FieldEvent(product,1,Weight,source,1,1,1,$"https://{source}.example/spec",
                    source=="maker" ? Document('a') : Document('b'),FeedTime);
                Assert.Equal("recorded",await RecordFieldAsync(writer,value,Cancel));
            }
        }
        return db;
    }

    [Theory]
    [InlineData("valid",1,1,"Completed","Settled",7500L)]
    [InlineData("single",1,0,"Completed","Settled",7500L)]
    [InlineData("summary",1,0,"Completed","Settled",7500L)]
    [InlineData("transfer",1,0,"Completed","Settled",7500L)]
    [InlineData("search",1,0,"Completed","Settled",7500L)]
    [InlineData("host",1,0,"Completed","Settled",7500L)]
    [InlineData("root",1,0,"Completed","Settled",7500L)]
    [InlineData("hardware",1,0,"Completed","Settled",7500L)]
    [InlineData("known",1,0,"Completed","Settled",7500L)]
    [InlineData("no-policy",1,0,"Completed","Settled",7500L)]
    [InlineData("short",0,0,"Failed","Released",0L)]
    [InlineData("lease",0,0,"Failed","Released",0L)]
    [InlineData("none",1,1,"Completed","Settled",7500L)]
    [InlineData("duplicate",1,1,"Completed","Settled",7500L)]
    [InlineData("foreign",1,1,"Failed","PartiallySettled",7500L)]
    [InlineData("query",1,1,"Failed","PartiallySettled",7500L)]
    [InlineData("fragment",1,1,"Failed","PartiallySettled",7500L)]
    [InlineData("path",1,1,"Failed","PartiallySettled",7500L)]
    [InlineData("many",1,1,"Failed","PartiallySettled",7500L)]
    [InlineData("lost",1,1,"Interrupted","ReconciliationRequired",null)]
    [InlineData("unpriced",1,1,"Interrupted","ReconciliationRequired",null)]
    [InlineData("over",1,1,"Failed","ReconciliationRequired",null)]
    [InlineData("low",1,1,"Failed","PartiallySettled",6999L)]
    [InlineData("cancel",1,1,"Cancelled","ReconciliationRequired",null)]
    [InlineData("membership",1,1,"Cancelled","ReconciliationRequired",null)]
    [InlineData("late",1,1,"Interrupted","ReconciliationRequired",null)]
    [InlineData("erasure",1,1,null,"ReconciliationRequired",null)]
    [InlineData("natural",1,1,"Failed","PartiallySettled",7500L)]
    [InlineData("revoked",1,1,"Failed","PartiallySettled",7500L)]
    public async Task DiscoveryNeverPublishesSearchTextOrRetriesCharges(string scenario,int calls,int searches,
        string? outcome,string settlement,long? amount)
    {
        var db=await SearchCatalog(scenario);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"843");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var checks=await fixture.Connect(db,"test_checks");
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        async Task<Guid> Submit(int expected)
        {
            using var response=await SubmitJob(client,auth.Token,question:LookupTopic,ids:[FeedFixture.Id]);
            Assert.Equal(expected,(int)response.StatusCode);
            return (Guid)(await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
        }
        var id=await Submit(202);
        Assert.Equal(id,await Submit(200));
        using var conflict=await SubmitJob(client,auth.Token,question:"driver",ids:[FeedFixture.Id]);
        Assert.Equal(409,(int)conflict.StatusCode);
        var stub=new LookupStub(scenario,async () =>
        {
            if (scenario=="cancel") await Request(client,HttpMethod.Delete,$"research/{id}",204,auth.Token);
            if (scenario=="membership") await Execute(admin,"UPDATE accounts.member SET premium_until=NULL");
            if (scenario=="erasure") await Request(client,HttpMethod.Delete,"me",204,auth.Token);
            if (scenario=="late") await Execute(admin,"UPDATE research.job SET lease_end=now()-interval '1 day'");
            if (scenario=="natural") await Execute(admin,"UPDATE rights.field_grant SET expires_at=now()-interval '1 day' WHERE source='shop'");
            if (scenario=="revoked") await Execute(rights,"SELECT rights.set_field('shop','weight',1,2,0,'shop','shop.example','fixture',now())");
        });
        using var provider=stub.Provider(scenario=="no-policy" ? null : LookupStub.Grant);
        var worker=new ResearchWorker(data,provider);
        var task=await worker.Claim(Cancel);
        Assert.NotNull(task);
        if (scenario=="lease")
            await Execute(admin,"UPDATE research.job SET lease_end=clock_timestamp()+interval '55 seconds'");
        var results=await Task.WhenAll(worker.Execute(task,Cancel),worker.Execute(task,Cancel));
        Assert.Contains("stale",results);
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(calls,stub.Calls);
        Assert.Equal(searches,stub.Searches);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        if (scenario is "cancel" or "membership" or "late" or "erasure")
        {
            Assert.Equal(7500L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
            Assert.Equal(settlement,await Scalar(admin,"SELECT status FROM billing.reservation"));
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job WHERE report IS NOT NULL"));
        }
        if (scenario=="erasure")
        {
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
            return;
        }
        if (scenario=="membership")
        {
            await Request(client,HttpMethod.Get,$"research/{id}",403);
            await Execute(admin,"UPDATE accounts.member SET premium_until=now()+interval '1 hour'");
        }
        var info=await State(client,id,outcome!,settlement);
        Assert.Equal(amount,(long?)info["cost"]!["spentMicros"]);
        Assert.DoesNotContain("private",info.ToJsonString());
        Assert.DoesNotContain("/support/",info.ToJsonString());
        bool lead=scenario is "valid" or "duplicate";
        Assert.Equal(lead ? 1L : 0L,await Scalar(checks,Lookups));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.catalog_check"));
        if (!lead) return;
        Assert.Contains("evidence",info["report"]!["gaps"]!.AsArray().Select(v=>(string)v!));
        var urls=(string[])(await Scalar(checks,"SELECT urls FROM projection.search_inbox()"))!;
        Assert.Equal(scenario=="duplicate" ? [LookupStub.First] : new[] { LookupStub.First,LookupStub.Second },urls);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.evidence"));
        await using var reader=await fixture.Connect(db,"test_reader");
        await Denied("42501",()=>Scalar(reader,Lookups));
        await Denied("42501",()=>Scalar(checks,"SELECT * FROM projection.search_lead"));
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("withdraw")]
    [InlineData("revision")]
    [InlineData("content")]
    [InlineData("expiry")]
    [InlineData("capacity")]
    [InlineData("new-scope")]
    public async Task DiscoveredDocumentsKeepTheirOriginalSourceVersions(string mode)
    {
        var db=await SearchCatalog(mode);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"844");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        await using var checks=await fixture.Connect(db,"test_checks");
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        Task Discover(string source) => RunDiscovery(client,auth.Token,data,source);
        await Discover("maker");
        Assert.Equal(1L,await Scalar(checks,Lookups));
        if (mode is "capacity" or "new-scope")
        {
            const string close="SELECT projection.close_search(ticket) FROM projection.search_inbox()";
            Assert.Equal(true,await Scalar(checks,close));
            Assert.Equal(0,await Scalar(admin,"SELECT cardinality(urls) FROM projection.search_lead"));
            if (mode=="capacity")
            {
                await Execute(admin,"""
                    UPDATE projection.search_lead SET reviewed=reviewed||
                        ARRAY(SELECT research.proof(to_jsonb(n)) FROM generate_series(1,62) n)
                    """);
                await Discover("shop");
                Assert.Equal(1L,await Scalar(checks,Lookups));
                Assert.Equal(true,await Scalar(checks,close));
                Assert.Equal(64,await Scalar(admin,"SELECT cardinality(reviewed) FROM projection.search_lead"));
                await Discover("replacement");
                Assert.Equal(0L,await Scalar(checks,Lookups));
            }
            else
            {
                await using var feeds=new RefreshDb(fixture,db);
                await Due(admin,"shop");
                await feeds.Import("shop",FeedFixture.List(FeedTime.AddMinutes(1),501));
                await Discover("maker");
                Assert.Equal(1L,await Scalar(checks,Lookups));
                Assert.Equal(0,await Scalar(admin,"SELECT cardinality(reviewed) FROM projection.search_lead"));
            }
            return;
        }
        if (mode=="merge")
        {
            const string ticket="SELECT ticket FROM projection.search_inbox()";
            var first=(Guid)(await Scalar(checks,ticket))!;
            await Discover("shop");
            var second=(Guid)(await Scalar(checks,ticket))!;
            Assert.NotEqual(first,second);
            await Discover("maker");
            Assert.Equal(second,await Scalar(checks,ticket));
            Assert.Equal(false,await Scalar(checks,$"SELECT projection.close_search('{first}')"));
            var urls=(string[])(await Scalar(checks,"SELECT urls FROM projection.search_inbox()"))!;
            Assert.Equal(new[]{ LookupStub.First,LookupStub.Second },urls);
            await using var reviewer=await fixture.Connect(db,"test_checks");
            await using var writer=await fixture.Connect(db,"test_projection");
            string close=$"SELECT projection.close_search('{second}')";
            await Denied("42501",()=>Scalar(writer,close));
            var decisions=await Task.WhenAll(Scalar(checks,close),Scalar(reviewer,close));
            Assert.Single(decisions,value=>value is true);
            Assert.Equal(0L,await Scalar(checks,Lookups));
            await Discover("valid");
            Assert.Equal(0L,await Scalar(checks,Lookups));
            await Discover("replacement");
            var third=(Guid)(await Scalar(checks,ticket))!;
            Assert.NotEqual(second,third);
            Assert.Equal(new[]{ LookupStub.First+"2" },(string[])(await Scalar(checks,"SELECT urls FROM projection.search_inbox()"))!);
            Assert.Equal(false,await Scalar(checks,close));
            Assert.Equal(true,await Scalar(checks,$"SELECT projection.close_search('{third}')"));
            await Discover("maker");
            Assert.Equal(0L,await Scalar(checks,Lookups));
            await Execute(rights,"SELECT rights.set_field('maker','weight',1,2,0,'maker','maker.example','fixture',now())");
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.evidence"));
            return;
        }
        if (mode=="withdraw")
        {
            await Execute(rights,"SELECT rights.set_field('shop','weight',1,2,0,'shop','shop.example','fixture',now())");
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
        }
        if (mode=="revision")
            await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(LookupStub.Item)}',2,'v2')");
        if (mode=="content")
        {
            await using var feeds=new RefreshDb(fixture,db);
            var time=FeedTime.AddMinutes(1);
            foreach (var price in new[] { 501,500 })
            {
                await Due(admin,"shop");
                await feeds.Import("shop",FeedFixture.List(time,price));
                time=time.AddMinutes(1);
                Assert.Equal(0L,await Scalar(checks,Lookups));
            }
        }
        if (mode=="expiry")
        {
            await Execute(admin,"UPDATE projection.search_lead SET expires_at=now()-interval '1 day'");
            Assert.Equal(0L,await Scalar(checks,Lookups));
            await using var writer=await fixture.Connect(db,"test_projection");
            Assert.Equal(1L,await Scalar(writer,"SELECT projection.expire_fields()"));
            Assert.Equal(0L,await Scalar(writer,"SELECT projection.expire_fields()"));
        }
        Assert.Equal(0L,await Scalar(checks,Lookups));
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("wrong-key")]
    [InlineData("revision")]
    [InlineData("premium")]
    public async Task DiscoveryRechecksEvidenceAfterTheLastLock(string change)
    {
        var db=await SearchCatalog("valid");
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"845");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        await Advice(client,auth.Token,new(LookupTopic,[FeedFixture.Id]));
        await using var worker=await fixture.Connect(db,"test_intelligence");
        await using var monitor=await fixture.Connect(db);
        var id=(Guid)(await Scalar(worker,"SELECT task FROM research.claim('openrouter')"))!;
        var initial=JsonNode.Parse((string)(await Scalar(worker,$"SELECT research.context('{id}',1)::text"))!)!;
        var key=(string)(await Scalar(worker,$"SELECT research.lookup('{id}',1)->>'key'"))!;
        await using var tx=await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,"SELECT 1 FROM projection.checkpoint FOR UPDATE");
        if (change=="wrong-key") key="different";
        if (change=="expiry") await Execute(admin,"UPDATE rights.field_grant SET expires_at=now()-interval '1 day' WHERE source='maker'");
        if (change=="revision") await Execute(admin,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(LookupStub.Item)}',2,'v2')");
        if (change=="premium") await Execute(admin,"UPDATE accounts.member SET premium_until=now()+interval '30 seconds'");
        var result=Scalar(worker,$"""
            SELECT research.dispatch_lookup('{id}',1,{initial["rights"]},{initial["version"]},'{initial["proof"]}','{key}')
            """);
        await WaitForBlock(monitor,admin,worker);
        await tx.CommitAsync(Cancel);
        Assert.Equal(false,await result);
        Assert.Equal("Released",await Scalar(admin,"SELECT status FROM billing.reservation"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
    }

    [Theory]
    [InlineData("wait")]
    [InlineData("first-insert")]
    [InlineData("rollback")]
    [InlineData("grant-expiry")]
    [InlineData("unfunded")]
    [InlineData("receipt")]
    [InlineData("valid")]
    [InlineData("foreign")]
    [InlineData("path")]
    [InlineData("repeated")]
    [InlineData("null")]
    [InlineData("many")]
    [InlineData("changed")]
    public async Task DiscoverySettlementChecksTheFinalScopeAndFirstReceipt(string mode)
    {
        var db=await SearchCatalog("valid");
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"846");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        await Advice(client,auth.Token,new(LookupTopic,[FeedFixture.Id]));
        await using var worker=await fixture.Connect(db,"test_intelligence");
        await using var monitor=await fixture.Connect(db);
        var id=(Guid)(await Scalar(worker,"SELECT task FROM research.claim('openrouter')"))!;
        var initial=JsonNode.Parse((string)(await Scalar(worker,$"SELECT research.context('{id}',1)::text"))!)!;
        Assert.Equal(true,await Scalar(worker,$"""
            SELECT research.dispatch_lookup('{id}',1,{initial["rights"]},{initial["version"]},'{initial["proof"]}',
                research.lookup('{id}',1)->>'key')
            """));
        var urls=mode switch
        {
            "foreign"=>"'https://third.example/manuals/12'",
            "path"=>"'https://shop.example/manuals/0'",
            "repeated"=>$"'{LookupStub.First}','{LookupStub.First}'",
            "null"=>"NULL",
            "many"=>$"'{LookupStub.First}','{LookupStub.Second}','{LookupStub.Second}2'",
            _=>$"'{LookupStub.First}','{LookupStub.Second}'"
        };
        Task<object?> Finish(string outcome,long cost,int generation=1) => Scalar(worker,$$"""
            SELECT research.finish_lookup('{{id}}',{{generation}},'{{outcome}}',{{cost}},
                '{"lang":"en","choices":[],"gaps":["evidence"]}',ARRAY[{{urls}}]::text[])
            """);
        if (mode=="receipt")
        {
            await Request(client,HttpMethod.Delete,$"research/{id}",204,auth.Token);
            Assert.Equal(false,await Finish("Completed",11,2));
            Assert.Equal(false,await Finish("invalid",22));
            Assert.Equal(false,await Finish("Failed",-1));
            Assert.Equal(true,await Scalar(admin,"SELECT observed IS NULL FROM billing.reservation"));
            Assert.Equal(false,await Finish("Completed",8001));
            Assert.Equal(false,await Finish("Failed",1));
            Assert.Equal(8001L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
            Assert.Equal("ReconciliationRequired",await Scalar(admin,"SELECT status FROM billing.reservation"));
            await using var billing=await fixture.Connect(db,"test_billing");
            Assert.Equal(true,await Scalar(billing,$"SELECT billing.reconcile('{id}',7999)"));
            Assert.Equal(false,await Finish("Completed",7500));
            Assert.Equal(7999L,await Scalar(admin,"SELECT spent FROM billing.reservation"));
            Assert.Equal(8001L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
            return;
        }
        if (mode is "wait" or "first-insert" or "rollback" or "grant-expiry")
        {
            var deadline=mode=="grant-expiry";
            if (deadline)
                await Execute(admin,"UPDATE rights.field_grant SET expires_at=clock_timestamp()+interval '2 seconds' WHERE source='shop'");
            else
                await Execute(admin,"UPDATE accounts.member SET premium_until=clock_timestamp()+interval '2 seconds'");
            await using var block=await admin.BeginTransactionAsync(Cancel);
            if (mode=="wait") await Execute(admin,"SELECT 1 FROM projection.checkpoint FOR UPDATE");
            else await Execute(admin,$"""
                INSERT INTO projection.search_lead
                    SELECT '{FeedFixture.Id}','weight','maker','shop',search_key,
                        ARRAY['{LookupStub.First}'],clock_timestamp()+interval '1 hour' FROM research.job
                """);
            var pending=Finish("Completed",7500);
            await WaitForBlock(monitor,admin,worker);
            await Execute(monitor,deadline
                ? "SELECT pg_sleep(greatest(0,extract(epoch from expires_at-clock_timestamp()))+0.1) FROM rights.field_grant WHERE source='shop'"
                : "SELECT pg_sleep(greatest(0,extract(epoch from premium_until-clock_timestamp()))+0.1) FROM accounts.member");
            if (mode is "rollback" or "grant-expiry") await block.RollbackAsync(Cancel);
            else await block.CommitAsync(Cancel);
            Assert.Equal(true,await pending);
            Assert.Equal(deadline ? "Failed" : "Cancelled",await Scalar(admin,"SELECT state FROM research.job"));
            Assert.Equal("PartiallySettled",await Scalar(admin,"SELECT status FROM billing.reservation"));
            Assert.Equal(true,await Scalar(admin,"SELECT report IS NULL FROM research.job"));
            if (mode=="first-insert")
            {
                Assert.Equal(7500L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
                await using var checks=await fixture.Connect(db,"test_checks");
                Assert.Equal(new[]{ LookupStub.First },(string[])(await Scalar(checks,"SELECT urls FROM projection.search_inbox()"))!);
                return;
            }
        }
        else
        {
            if (mode=="changed") await Execute(admin,"UPDATE rights.field_grant SET expires_at=now()-interval '1 day' WHERE source='shop'");
            if (mode=="unfunded")
            {
                Assert.Equal(true,await Finish("Completed",8001));
                Assert.Equal("Failed",await Scalar(admin,"SELECT state FROM research.job"));
                Assert.Equal("ReconciliationRequired",await Scalar(admin,"SELECT status FROM billing.reservation"));
                Assert.Equal(8001L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
                Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
                return;
            }
            Assert.Equal(true,await Finish("Completed",7500));
            Assert.Equal(false,await Finish("Completed",1));
            Assert.Equal(mode=="changed" ? "Failed" : "Completed",await Scalar(admin,"SELECT state FROM research.job"));
            Assert.Equal(mode=="changed" ? "PartiallySettled" : "Settled",await Scalar(admin,"SELECT status FROM billing.reservation"));
        }
        Assert.Equal(7500L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        Assert.Equal(mode=="valid" ? 1L : 0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
    }

    [Fact]
    public async Task ExpiredDiscoverySharesTheExistingCleanupLimit()
    {
        var db=await SearchCatalog("valid");
        await using var admin=await fixture.Connect(db);
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var checks=await fixture.Connect(db,"test_checks");
        var doc=new FieldEvent(LookupStub.Item,1,Weight,"maker",1,1,1,
            "https://maker.example/spec",Document('a'),FeedTime);
        Assert.Equal("recorded",await RecordFieldAsync(writer,doc,Cancel));
        await Execute(admin,"""
            UPDATE rights.field_grant SET expires_at=now()-interval '1 day' WHERE source='maker';
            INSERT INTO projection.search_lead
                SELECT 'old-'||n,'weight','maker','shop','obsolete',
                       ARRAY['https://maker.example/manuals/10'],now()-interval '1 day'
                FROM generate_series(1,256) n
            """);
        Assert.Equal(0L,await Scalar(checks,Lookups));
        Assert.Equal(256L,await Scalar(writer,"SELECT projection.expire_fields()"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
        Assert.Equal(1L,await Scalar(writer,"SELECT projection.expire_fields()"));
        Assert.Equal(0L,await Scalar(writer,"SELECT projection.expire_fields()"));
    }

    [Fact]
    public async Task DiscoverySkipsReviewedDocumentsBeforeSelectingOnePerSource()
    {
        var db=await SearchCatalog("valid");
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"847");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        await using var checks=await fixture.Connect(db,"test_checks");
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        Task Search(string source) => RunDiscovery(client,auth.Token,data,source);
        const string ticket="SELECT ticket FROM projection.search_inbox()";
        foreach (var expected in new[] { LookupStub.First,LookupStub.First+"2",null })
        {
            var source=expected==LookupStub.First ? "maker" : "same-host";
            await Search(source);
            Assert.Equal(expected==null ? 0L : 1L,await Scalar(checks,Lookups));
            if (expected==null) continue;
            var before=(Guid)(await Scalar(checks,ticket))!;
            await Search(source);
            Assert.Equal(before,await Scalar(checks,ticket));
            var urls=(string[])(await Scalar(checks,"SELECT urls FROM projection.search_inbox()"))!;
            Assert.Equal(expected,Assert.Single(urls));
            Assert.Equal(true,await Scalar(checks,"SELECT projection.close_search(ticket) FROM projection.search_inbox()"));
        }
        Assert.Equal(2,await Scalar(admin,"SELECT cardinality(reviewed) FROM projection.search_lead"));
        await using var feeds=new RefreshDb(fixture,db);
        await Due(admin,"shop");
        await feeds.Import("shop",FeedFixture.List(FeedTime.AddMinutes(1),501));
        await Search("same-host");
        var fresh=(string[])(await Scalar(checks,"SELECT urls FROM projection.search_inbox()"))!;
        Assert.Equal(LookupStub.First,Assert.Single(fresh));
        Assert.Equal(0,await Scalar(admin,"SELECT cardinality(reviewed) FROM projection.search_lead"));
    }

    [Theory]
    [InlineData("initial")]
    [InlineData("open")]
    [InlineData("refresh")]
    [InlineData("last-slot")]
    [InlineData("withdrawn")]
    [InlineData("expired")]
    [InlineData("superseded")]
    public async Task DiscoveryAdvancesPendingDocumentsWithoutAnotherSearch(string mode)
    {
        var db=await SearchCatalog("valid");
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"848");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        await using var checks=await fixture.Connect(db,"test_checks");
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        Task<LookupStub> Search(string source) => RunDiscovery(client,auth.Token,data,source);
        const string ticket="SELECT ticket FROM projection.search_inbox()";
        const string visible="SELECT urls FROM projection.search_inbox()";
        const string close="SELECT projection.close_search(ticket) FROM projection.search_inbox()";
        Guid? previous=null;
        if (mode is "refresh" or "open" or "last-slot")
        {
            await Search(mode=="open" ? "maker" : "shop");
            previous=(Guid)(await Scalar(checks,ticket))!;
            if (mode=="refresh")
            {
                await using var feeds=new RefreshDb(fixture,db);
                await Due(admin,"shop");
                await feeds.Import("shop",FeedFixture.List(FeedTime.AddMinutes(1),501));
            }
            if (mode=="last-slot")
            {
                Assert.Equal(true,await Scalar(checks,close));
                await Execute(admin,"""
                    UPDATE projection.search_lead SET reviewed=reviewed||
                        ARRAY(SELECT research.proof(to_jsonb(n)) FROM generate_series(1,62) n)
                    """);
            }
        }
        var provider=await Search("same-host");
        Assert.Equal(1L,await Scalar(checks,Lookups));
        var first=(Guid)(await Scalar(checks,ticket))!;
        if (mode=="open")
        {
            Assert.Equal(previous,first);
            await Search("same-host");
            Assert.Equal(first,await Scalar(checks,ticket));
            Assert.Equal(2,await Scalar(admin,"SELECT cardinality(urls) FROM projection.search_lead"));
        }
        if (mode=="refresh") Assert.NotEqual(previous,first);
        Assert.Equal(LookupStub.First,Assert.Single((string[])(await Scalar(checks,visible))!));
        string finish=$"SELECT projection.close_search('{first}')";
        if (mode is "withdrawn" or "expired" or "superseded")
        {
            await using var rights=await fixture.Connect(db,"test_rights");
            if (mode=="withdrawn")
                await Execute(rights,"SELECT rights.set_field('shop','weight',1,2,0,'shop','shop.example','fixture',now())");
            if (mode=="expired")
                await Execute(admin,"UPDATE projection.search_lead SET expires_at=now()-interval '1 minute'");
            if (mode=="superseded")
                await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(LookupStub.Item)}',2,'v2')");
            Assert.Equal(0L,await Scalar(checks,Lookups));
            Assert.Equal(false,await Scalar(checks,finish));
            Assert.Equal(0L,await Scalar(checks,Lookups));
            Assert.Equal(1,provider.Calls);
            return;
        }
        await using var other=await fixture.Connect(db,"test_checks");
        var decisions=await Task.WhenAll(Scalar(checks,finish),Scalar(other,finish));
        Assert.Single(decisions,result=>result is true);
        Assert.Single(decisions,result=>result is false);
        Assert.Equal(1,provider.Calls);
        if (mode=="last-slot")
        {
            Assert.Equal(0L,await Scalar(checks,Lookups));
            Assert.Equal(64,await Scalar(admin,"SELECT cardinality(reviewed) FROM projection.search_lead"));
            return;
        }
        Assert.Equal(1L,await Scalar(checks,Lookups));
        var second=(Guid)(await Scalar(checks,ticket))!;
        Assert.NotEqual(first,second);
        Assert.Equal(false,await Scalar(checks,finish));
        Assert.Equal(LookupStub.First+"2",Assert.Single((string[])(await Scalar(checks,visible))!));
        Assert.Equal(true,await Scalar(checks,close));
        Assert.Equal(0L,await Scalar(checks,Lookups));
        await Search("same-host");
        Assert.Equal(0L,await Scalar(checks,Lookups));
        Assert.Equal(2,await Scalar(admin,"SELECT cardinality(reviewed) FROM projection.search_lead"));
    }

    private static async Task<LookupStub> RunDiscovery(HttpClient client,string token,NpgsqlDataSource data,string source)
    {
        var id=await Advice(client,token,new(LookupTopic,[FeedFixture.Id]));
        var stub=new LookupStub(source);
        using var provider=stub.Provider(LookupStub.Grant);
        Assert.Equal("processed",await new ResearchWorker(data,provider).RunOnce(Cancel));
        Assert.Equal(1,stub.Searches);
        await State(client,id,"Completed","Settled");
        return stub;
    }
}
