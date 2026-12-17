using System.Text.Json;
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
    [InlineData("match", "selected")]
    [InlineData("maximum", "over-budget")]
    [InlineData("wireless", "requires-wireless")]
    [InlineData("target", "unverified-total")]
    [InlineData("stock", "unverified-total")]
    [InlineData("tax", "unverified-total")]
    [InlineData("permission", "unverified-total")]
    public async Task DecisionEvalExplainsEachRequestedProduct(string scenario, string reason)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"961");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        if (scenario!="permission")
            await Execute(admin,$"UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source='demo'");
        if (scenario=="stock") await Execute(admin,"UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Stock}','0')");
        if (scenario=="tax") await Execute(admin,"UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Tax}','null')");
        var destination=scenario=="target" ? new Destination("DE","TR","EUR") : France;
        decimal maximum=scenario=="maximum" ? 514.99m : 515;
        var id=await Advice(client,auth.Token,new(scenario=="wireless" ? "Wireless" : "Price",
            ["ananda-stealth",Unit.Id],Destination:destination,Maximum:maximum));
        var report=await AdviceResult(db,client,id);
        var brief=report["brief"]!;
        Assert.Equal(1,(int)brief["version"]!);
        Assert.Equal(maximum,(decimal)brief["maximum"]!);
        Assert.Equal(destination,brief["destination"]!.Deserialize<Destination>(ResearchJson.Options));
        Assert.Equal(new[]{"ananda-stealth",Unit.Id},brief["requested"]!.Deserialize<string[]>());
        var excluded=brief["excluded"]!.AsArray();
        var candidates=brief["candidates"]!.AsArray();
        Assert.Equal(2,excluded.Count+candidates.Count);
        Assert.Equal(candidates.Count,report["choices"]!.AsArray().Count);
        if (reason=="selected")
        {
            Assert.Empty(excluded);
            Assert.Equal(Unit.Id,(string)candidates[0]!["id"]!);
            Assert.Equal(2,(int)candidates[1]!["rank"]!);
            Assert.Equal(515,(decimal)candidates[1]!["offer"]!["total"]!);
            return;
        }
        Assert.NotEmpty(excluded);
        Assert.Equal("ananda-stealth",(string)excluded[0]!["variantId"]!);
        Assert.All(excluded,item=>Assert.Equal(reason,(string)item!["reason"]!));
        if (reason=="over-budget")
        {
            Assert.Single(excluded);
            var offer=excluded[0]!["offer"]!;
            Assert.Equal(515,(decimal)offer["total"]!);
            Assert.Equal(France,offer["destination"]!.Deserialize<Destination>(ResearchJson.Options));
            Assert.Equal("demo",(string)offer["source"]!);
            Assert.True((DateTimeOffset)offer["observedAt"]! < (DateTimeOffset)offer["validUntil"]!);
            await Execute(admin,"UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Price}','1') WHERE variant_id='ananda-stealth'");
            Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
            return;
        }
        Assert.Empty(candidates);
        Assert.All(excluded,item=>Assert.Null(item!["offer"]));
        Assert.DoesNotContain("demo",brief.ToJsonString());
    }

    [Fact]
    public async Task ResearchChoicesKeepAlternativesAndCollectionPrivate()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var first=await SignIn(host,a,"962");
        var second=await SignIn(host,b,"963");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,"""
            INSERT INTO projection.variant(id,body)
            SELECT 'zz-'||n,jsonb_build_object('Id','zz-'||n,'Brand','Test','Model','Pair '||n,'Form','in-ear')
            FROM generate_series(1,45) n
            """);
        var id=await Advice(a,first.Token,new(JobQuestion,[]));
        var report=await AdviceResult(db,a,id);
        var brief=report["brief"]!;
        Assert.DoesNotContain("private",brief.ToJsonString());
        Assert.Contains("comfort",brief["topics"]!.Deserialize<string[]>()!);
        var options=brief["candidates"]!.AsArray();
        Assert.Equal(40,options.Count);
        var selected=report["choices"]!.AsArray().Select(c=>(string)c!["variantId"]!).ToArray();
        Assert.Equal(5,selected.Length);
        Assert.Equal(selected,options.Where(c=>c!["rank"]!=null).OrderBy(c=>(int)c!["rank"]!)
            .Select(c=>(string)c!["id"]!));
        Assert.Null(options[5]!["rank"]);
        Assert.Empty(brief["inCollection"]!.AsArray());
        await Request(b,HttpMethod.Get,$"research/{id}",404);
        await Request(a,HttpMethod.Put,$"collection/{selected[1]}",204,first.Token);
        await Request(a,HttpMethod.Put,"collection/"+(string)options[5]!["id"]!,204,first.Token);
        var own=(await State(a,id,"Completed","Settled"))["report"]!["brief"]!;
        Assert.Equal(selected[1],(string)Assert.Single(own["inCollection"]!.AsArray())!);
        var peerId=await Advice(b,second.Token,new(JobQuestion,[]));
        var peer=await AdviceResult(db,b,peerId);
        Assert.Empty(peer["brief"]!["inCollection"]!.AsArray());
        // Check the report predicate separately from the account session's row policy.
        async Task<string[]> Matches(Guid task) => (string[])(await Scalar(admin,$"""
            SELECT ARRAY(SELECT jsonb_array_elements_text(
                research.brief(intent,jsonb_build_object('variants','[]'::jsonb),report->'choices',member_id)->'inCollection'))
            FROM research.job WHERE id='{task}'
            """))!;
        Assert.Equal(new[]{selected[1]},await Matches(id));
        Assert.Empty(await Matches(peerId));
        Assert.Equal(false,await Scalar(admin,"SELECT bool_or(report ? 'brief') FROM research.job"));
        Assert.DoesNotContain("inCollection",(await Request(a,HttpMethod.Get,"research",200))!.ToJsonString());
        await Request(a,HttpMethod.Delete,$"collection/{selected[1]}",204,first.Token);
        Assert.Empty((await State(a,id,"Completed","Settled"))["report"]!["brief"]!["inCollection"]!.AsArray());
        await Execute(admin,"UPDATE accounts.member SET premium_until=now()");
        await Request(a,HttpMethod.Get,$"research/{id}",403);
    }

    private static async Task ReviewedCurve(NpgsqlConnection rights, NpgsqlConnection writer,
        string source, Variant product, string calibration, decimal frequency=100)
    {
        var curve=Response with { Curve=Response.Curve! with { Calibration=calibration,
            Points=[new(20,0),new(frequency,-1.3m)] } };
        var item=Claim(source,curve) with { Variant=product };
        Assert.Equal("recorded",await RecordFieldAsync(writer,item,Cancel));
        Assert.Equal(true,await Scalar(rights,
            $"SELECT rights.decide_field('{product.Id}','{curve.Kind}','{source}',1,'{item.Digest}',true)"));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("different")]
    [InlineData("absent")]
    [InlineData("disjoint")]
    [InlineData("empty")]
    public async Task DecisionChecksMeasurementSetupAndKeepsSourceBoundSamples(string setup)
    {
        var db=await WithOpinions();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"964");
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,$"""
            UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source IN ('a','b');
            UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source IN ('a','b')
            """);
        var other=Seed.Variants.Single(v=>v.Id=="ananda-stealth");
        await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(other)}',1,'v1')");
        await ReviewedCurve(rights,writer,"a",Unit,"standard");
        if (setup!="absent")
            await ReviewedCurve(rights,writer,"b",other,setup=="different" ? "another" : "standard",
                setup switch { "disjoint" => 60,"empty" => 50,_ => 100 });
        foreach (var name in new[]{"a","b"})
            Assert.Equal("recorded",await RecordFieldAsync(writer,Claim(name,Weight),Cancel));
        Assert.True(await Approve(rights,await Opinion(writer,"board",'c',"negative",topic:"issue"),'c'));
        Assert.True(await Approve(rights,await Opinion(writer,"journal",'d',"mixed"),'d'));
        var id=await Advice(client,auth.Token,new("Compare measurements",[Unit.Id,other.Id]));
        var report=await AdviceResult(db,client,id);
        var choice=Assert.Single(report["choices"]!.AsArray(),row=>(string)row!["variantId"]! == Unit.Id)!;
        Assert.Equal(25m,(decimal)Assert.Single(choice["facts"]!.AsArray())!["number"]!);
        var summary=choice["measurements"]!;
        Assert.False((bool)summary["truncated"]!);
        var series=Assert.Single(summary["series"]!.AsArray())!;
        Assert.Equal("standard",(string)series["setup"]!["calibration"]!);
        Assert.Null(series["setup"]!["points"]);
        Assert.Equal(2,(int)series["pointCount"]!);
        var sample=Assert.Single(series["samples"]!.AsArray())!;
        Assert.Equal(100m,(decimal)sample["hz"]!);
        Assert.Equal(-1.3m,(decimal)sample["value"]!);
        Assert.Equal("https://a.invalid/product",(string)Assert.Single(series["proofs"]!.AsArray())!["url"]!);
        var limits=series["incompatibleWith"]!.AsArray();
        if (setup=="same") Assert.Empty(limits);
        else Assert.Equal(other.Id,(string)Assert.Single(limits)!);
        var groups=choice["opinions"]!["groups"]!.AsArray();
        var issue=groups[(int)Assert.Single(choice["issueGroups"]!.AsArray())!]!;
        Assert.Equal("issue",(string)issue["topic"]!);
        Assert.Equal("community",(string)issue["field"]!);
        Assert.Equal(1,(int)issue["negative"]!);
        Assert.Equal(1,(int)Assert.Single(groups,g=>(string)g!["field"]! == "expert")!["mixed"]!);
        var request="SELECT research.measurements(ARRAY['s12-pro'],'openrouter')::text";
        Assert.Equal("{}",await Scalar(admin,request));
        var transfer=(int)(OpinionUse|Usage.Transfer);
        await Execute(admin,$"UPDATE rights.source SET allowed={transfer} WHERE source='a'");
        Assert.Equal("{}",await Scalar(admin,request));
        await Execute(admin,$"UPDATE rights.field_grant SET allowed={transfer} WHERE source='a'");
        Assert.Contains("standard",(string)(await Scalar(admin,request))!);
        await Denied("42501",()=>Scalar(writer,request));
        await Execute(admin,"UPDATE rights.field_grant SET expires_at=now() WHERE source='a' AND field='frequency-response'");
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
    }

    [Fact]
    public async Task OldReportsAndChatNeverInheritNewResearchFields()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"965");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(client,auth.Token);
        await Execute(admin,"UPDATE research.job SET intent=intent-'brief'");
        var old=await AdviceResult(db,client,id);
        Assert.Null(old["brief"]);
        Assert.Null(old["choices"]![0]!["measurements"]);
        var chat=await AdviceResult(db,client,await Chat(client,auth.Token,"Compare",[Unit.Id]));
        Assert.Null(chat["brief"]);
        Assert.Null(chat["choices"]![0]!["measurements"]);
        var refresh=await RefreshReport(client,auth.Token,id,JobKey+"2");
        Assert.Equal(202,refresh.Status);
        var next=await AdviceResult(db,client,refresh.Id!.Value);
        Assert.Equal(1,(int)next["brief"]!["version"]!);
        Assert.Empty(next["choices"]![0]!["measurements"]!["series"]!.AsArray());
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]!["brief"]);
    }

    [Theory]
    [InlineData("measurement","before")]
    [InlineData("measurement","during")]
    [InlineData("measurement","after")]
    [InlineData("price","before")]
    [InlineData("price","during")]
    [InlineData("price","after")]
    [InlineData("stock","before")]
    [InlineData("stock","during")]
    [InlineData("stock","after")]
    [InlineData("target","before")]
    [InlineData("target","during")]
    [InlineData("target","after")]
    [InlineData("rights","before")]
    [InlineData("rights","during")]
    [InlineData("rights","after")]
    public async Task ResearchEvidenceChangePreventsStaleDecisions(string input,string stage)
    {
        var db=await WithEvidence();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"966");
        await using var admin=await fixture.Connect(db);
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var writer=await fixture.Connect(db,"test_projection");
        await Execute(admin,ActivateResearch);
        await Execute(admin,$"""
            UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source IN ('demo','a');
            UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source='a'
            """);
        await ReviewedCurve(rights,writer,"a",Unit,"standard");
        var id=await Advice(client,auth.Token,new("Weight",[Unit.Id],Destination:France));
        Task Change() => Execute(admin,input switch
        {
            "measurement" => "UPDATE projection.evidence SET body=jsonb_set(body,'{Curve,Points,1,Value}','-2')",
            "price" => "UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Price}','1')",
            "stock" => "UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Stock}','0')",
            "target" => "UPDATE projection.listing SET destination=jsonb_set(destination,'{ShipTo}','\"ZZ\"') WHERE destination->>'ShipTo'='FR'",
            "rights" => $"UPDATE rights.field_grant SET allowed={(int)FieldAccess} WHERE source='a'",
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        });
        if (stage=="after")
        {
            var current=await AdviceResult(db,client,id);
            Assert.NotNull(current["brief"]);
            await Change();
            Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
            return;
        }
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        if (stage=="during")
        {
            var provider=new AdviceFixture(Change);
            Assert.Equal("processed",await new ResearchWorker(data,provider).RunOnce(Cancel));
            Assert.Equal(1,provider.Calls);
            var rejected=await State(client,id,"Failed","PartiallySettled");
            Assert.Null(rejected["report"]);
            Assert.Equal(12,(int)rejected["cost"]!["spentMicros"]!);
            return;
        }
        var job=await new ResearchWorker(data,new LocalResearch()).Claim(Cancel);
        Assert.NotNull(job);
        await using var worker=await data.OpenConnectionAsync(Cancel);
        var context=(string)(await Scalar(worker,$"SELECT research.context('{id}',{job.Generation})::text"))!;
        Assert.DoesNotContain("standard",context);
        Assert.DoesNotContain("inCollection",context);
        await Change();
        await using var dispatch=new NpgsqlCommand($"""
            SELECT research.dispatch('{id}',{job.Generation},(v->>'rights')::bigint,
                (v->>'version')::bigint,v->>'proof') FROM (SELECT $1::jsonb AS v) snapshot
            """,worker);
        dispatch.Parameters.AddWithValue(context);
        Assert.Equal(false,await dispatch.ExecuteScalarAsync(Cancel));
        await State(client,id,"Failed","Released");
        Assert.Equal(true,await Scalar(admin,"SELECT dispatched_at IS NULL FROM billing.reservation"));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("unsettled")]
    [InlineData("events")]
    [InlineData("collection")]
    public async Task PrivateDecisionChecksTheSessionAfterAWait(string scenario)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"967");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        const string product="airpods-pro-3";
        await Request(client,HttpMethod.Put,"collection/"+product,204,auth.Token);
        var id=await Advice(client,auth.Token,new("Wireless",[product]));
        var saved=await AdviceResult(db,client,id);
        Assert.Equal(product,(string)saved["existingMatch"]!);
        if (scenario=="changed") await Execute(admin,"UPDATE research.job SET evidence_key='changed'");
        if (scenario=="unsettled")
            await Execute(admin,"UPDATE billing.reservation SET status='ReconciliationRequired',spent=NULL");
        await using var member=await fixture.Connect(db,"test_account");
        await using var monitor=await fixture.Connect(db);
        var token=(byte[])(await Scalar(admin,"SELECT digest FROM accounts.session"))!;
        await using var session=await member.BeginTransactionAsync(Cancel);
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1)",member);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(true,await enter.ExecuteScalarAsync(Cancel));
        await using var hold=await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,scenario switch
        {
            "collection" => "LOCK TABLE accounts.collection IN ACCESS EXCLUSIVE MODE",
            "changed" => "LOCK TABLE projection.evidence IN ACCESS EXCLUSIVE MODE",
            "events" => "LOCK TABLE research.event IN ACCESS EXCLUSIVE MODE",
            _ => "LOCK TABLE projection.checkpoint IN ACCESS EXCLUSIVE MODE"
        });
        string cursor=scenario=="events" ? "0" : "NULL";
        await using var read=new NpgsqlCommand($"SELECT research.read_job($1,$2,{cursor})::text",member);
        read.Parameters.AddWithValue(token);
        read.Parameters.AddWithValue(id);
        var pending=read.ExecuteScalarAsync(Cancel);
        await WaitForBlock(monitor,admin,member);
        var jobLocked=await Scalar(monitor,$"""
            SELECT EXISTS (SELECT FROM pg_locks WHERE pid={member.ProcessID} AND granted
                AND relation='research.job'::regclass AND mode='RowShareLock')
            """);
        if (scenario=="collection") await Execute(admin,"DELETE FROM accounts.collection");
        else await Execute(monitor,"UPDATE accounts.session SET expires_at=now()");
        await hold.CommitAsync(Cancel);
        var result=JsonNode.Parse((string)(await pending)!)!;
        Assert.Equal(true,jobLocked);
        if (scenario=="collection")
        {
            var report=result["report"]!;
            var matches=report["brief"]!["inCollection"]!.Deserialize<string[]>()!;
            Assert.Equal(matches.SingleOrDefault(),(string?)report["existingMatch"]);
            var latest=(await State(client,id,"Completed","Settled"))["report"]!;
            Assert.Empty(latest["brief"]!["inCollection"]!.AsArray());
            Assert.Null(latest["existingMatch"]);
            return;
        }
        Assert.Equal(403,(int?)result["code"]);
        Assert.Single(result.AsObject());
    }

    [Theory]
    [InlineData(3,false)]
    [InlineData(4,true)]
    public async Task DecisionBoundsSeriesAndShowsWhenTheSampleIsIncomplete(int count,bool truncated)
    {
        var db=await WithEvidence();
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var admin=await fixture.Connect(db);
        await ChangeGrantAsync(rights,"d",new(1,OpinionUse,Now.AddDays(1)),Cancel);
        await Permit(rights,"d",Response.Kind,flags:OpinionUse);
        await Execute(admin,$"""
            UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source IN ('a','b','c');
            UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source IN ('a','b','c')
            """);
        foreach (var name in new[]{"a","b","c","d"}.Take(count).Reverse())
            await ReviewedCurve(rights,writer,name,Unit,"setup-"+name);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"968");
        await Execute(admin,ActivateResearch);
        var report=await AdviceResult(db,client,await CreatedJob(client,auth.Token));
        var result=Assert.Single(report["choices"]!.AsArray())!["measurements"]!;
        Assert.Equal(truncated,(bool)result["truncated"]!);
        var series=result["series"]!.AsArray();
        Assert.Equal(3,series.Count);
        Assert.Equal(new[]{"setup-a","setup-b","setup-c"},series.Select(x=>(string)x!["setup"]!["calibration"]!));
        Assert.DoesNotContain("setup-d",report.ToJsonString());
    }
}
