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

public sealed class PreferenceBoundaryTests
{
    private static readonly Variant[] Ordered=Enumerable.Range(1,6)
        .Select(i=>new Variant("id-"+i,"Test","Pair "+i,"over-ear")).ToArray();

    private static ResearchTask Personal() => new(Guid.NewGuid(),1,"research",
        new ResearchIntent([],[],"en",null,null,Deep:true,Preferences:[new("form","prefer","over-ear")]),100);

    [Theory]
    [InlineData("ordered",true)]
    [InlineData("reverse",false)]
    [InlineData("omit",false)]
    [InlineData("replace",false)]
    [InlineData("none",false)]
    public void WorkerUsesExactlyTheFirstFivePrivateResults(string edit,bool accepted)
    {
        var job=Personal();
        var ids=Ordered.Take(5).Select(v=>v.Id).ToArray();
        if (edit=="reverse") Array.Reverse(ids);
        if (edit=="omit") ids=ids[..4];
        if (edit=="replace") ids[4]=Ordered[5].Id;
        if (edit=="none") ids=[];
        var answer=new ResearchReport("en",ids.Select(i=>new CatalogChoice(i,"catalog")).ToArray(),["evidence"]);
        var reply=ResearchWorker.ValidateReply(job,Ordered,new("Completed",12,answer));
        Assert.Equal(accepted ? "Completed" : "Failed",reply.Outcome);
        Assert.Equal(12,reply.SpentMicros);
        Assert.Equal(accepted ? answer : null,reply.Report);
    }

    private sealed class Counter : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage { Content=JsonContent.Create(new { }) });
        }
    }

    [Fact]
    public async Task PrivateRankingNeverReachesAnExternalHandler()
    {
        var limits=new RouterControls("sample/model",["fixture/region"],"europe",true,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("sample-token"u8)),
            100,4200,0.02m,0.125m);
        var approval=new RouterApproval("eu",limits.Model,limits.Endpoints[0],"Fixture",true,true,true,100,
            DateTimeOffset.UtcNow.AddHours(1),limits);
        var counter=new Counter();
        using var provider=new OpenRouterProvider(approval,"sample-token",TimeProvider.System,counter);
        var job=Personal();
        Assert.True(provider.Allows(job.CeilingMicros,Ordered));
        var cancel=TestContext.Current.CancellationToken;
        var reply=await provider.Run(job,Ordered,cancel);
        Assert.Equal("Failed",reply.Outcome);
        Assert.Equal(0,reply.SpentMicros);
        Assert.Equal(0,counter.Calls);
        await provider.Run(job with { Intent=job.Intent with { Preferences=null } },Ordered,cancel);
        Assert.Equal(1,counter.Calls);
    }

    [Theory]
    [InlineData("weight-zero",false)]
    [InlineData("weight-negative",false)]
    [InlineData("weight-high",false)]
    [InlineData("weight-empty",false)]
    [InlineData("weight-value",false)]
    [InlineData("weight-ignore",false)]
    [InlineData("form-unit",false)]
    [InlineData("driver-kind",false)]
    [InlineData("enclosure-kind",false)]
    [InlineData("comfort-setting",false)]
    [InlineData("ignore-value",false)]
    [InlineData("unknown",false)]
    [InlineData("importance",false)]
    [InlineData("duplicate",false)]
    [InlineData("contradiction",false)]
    [InlineData("empty-entry",false)]
    [InlineData("weight-limit",true)]
    [InlineData("fraction",true)]
    [InlineData("wireless",true)]
    [InlineData("soft",true)]
    public void ParseOnlyApplicableListeningRules(string example,bool valid)
    {
        ListeningPreference[] rules=example switch
        {
            "weight-zero"=>[new("weight","must",MaximumGrams:0)],
            "weight-negative"=>[new("weight","must",MaximumGrams:-1)],
            "weight-high"=>[new("weight","prefer",MaximumGrams:5000.01m)],
            "weight-empty"=>[new("weight","prefer")],
            "weight-value"=>[new("weight","must","g",21)],
            "weight-ignore"=>[new("weight","ignore",MaximumGrams:20)],
            "form-unit"=>[new("form","prefer","on-ear",20)],
            "driver-kind"=>[new("driver","must","open")],
            "enclosure-kind"=>[new("enclosure","must","dynamic")],
            "comfort-setting"=>[new("comfort","prefer","unknown")],
            "ignore-value"=>[new("bass","ignore","studio")],
            "unknown"=>[new("artist","ignore")],
            "importance"=>[new("bass","like","studio")],
            "duplicate"=>[new("comfort","must","office"),new("comfort","prefer","office")],
            "contradiction"=>[new("form","must","over-ear")],
            "empty-entry"=>[null!],
            "weight-limit"=>[new("weight","must",MaximumGrams:5000)],
            "fraction"=>[new("weight","prefer",MaximumGrams:0.01m)],
            "wireless"=>[new("form","must","wireless-in-ear")],
            _=>[new("form","prefer","over-ear")]
        };
        var parsed=Catalog.Accounts.ListeningIntent.Parse(new("Wireless",Preferences:rules));
        Assert.Equal(valid,parsed!=null);
        if (valid) Assert.Equal(rules,parsed!.Preferences);
    }

    [Fact]
    public void IgnoredRulesNeverEnterTheProfileOrQuestionTopics()
    {
        ListeningPreference[] rules=[
            new("weight","ignore"),new("comfort","ignore"),new("bass","ignore"),
            new("fit","prefer","glasses"),new("soundstage","prefer","home"),new("leakage","prefer","studio"),
            new("treble","must","foam-tips"),new("vocals","prefer","office"),new("isolation","prefer","commute"),
            new("form","must","in-ear"),new("enclosure","prefer","closed"),new("driver","prefer","dynamic")];
        var parsed=Catalog.Accounts.ListeningIntent.Parse(new("Compare weight comfort bass",Preferences:rules));
        Assert.NotNull(parsed);
        Assert.Equal(new[]{"compare"},parsed.Topics);
        Assert.Equal(rules.Skip(3).OrderBy(r=>r.Field,StringComparer.Ordinal),parsed.Preferences!);
        var ignored=Catalog.Accounts.ListeningIntent.Parse(new("Weight",Preferences:rules[..3]));
        Assert.NotNull(ignored);
        Assert.Empty(ignored.Topics);
        Assert.Null(ignored.Preferences);
        Assert.Null(Catalog.Accounts.ListeningIntent.Parse(new("Compare",Preferences:[..rules,rules[0]])));
    }
}

public sealed partial class CatalogTests
{
    private static async Task<HttpResponseMessage> AskWithPreferences(HttpClient client,string csrf,
        ListeningPreference[] rules,string key=JobKey,string question="Compare",string route="research")
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,route)
        {
            Content=JsonContent.Create(new ResearchRequest(question,Preferences:rules))
        };
        request.Headers.Add("X-CSRF-Token",csrf);
        request.Headers.Add("Idempotency-Key",key);
        return await client.SendAsync(request,Cancel);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("importance")]
    [InlineData("setting")]
    [InlineData("duplicate")]
    [InlineData("zero")]
    [InlineData("excess")]
    [InlineData("mixed-fields")]
    [InlineData("null")]
    [InlineData("conflict")]
    [InlineData("ignore")]
    [InlineData("free")]
    [InlineData("remote")]
    public async Task PrivatePreferencesAreValidatedBeforeReservation(string scenario)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"971");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        if (scenario=="free") await Execute(admin,"UPDATE accounts.member SET premium_until=NULL");
        if (scenario=="remote") await Execute(admin,"UPDATE billing.policy SET provider='openrouter'");
        ListeningPreference[] rules=scenario switch
        {
            "unknown" => [new("artist","prefer","unknown")],
            "importance" => [new("comfort","sometimes","studio")],
            "setting" => [new("comfort","must","unrecognized")],
            "duplicate" => [new("form","prefer","in-ear"),new("form","must","over-ear")],
            "zero" => [new("weight","must",MaximumGrams:0)],
            "excess" => [new("weight","must",MaximumGrams:5001)],
            "mixed-fields" => [new("driver","must","dynamic",12)],
            "null" => [null!],
            "ignore" => [new("weight","ignore",MaximumGrams:230)],
            _ => [new("form","must","over-ear")]
        };
        using var result=await AskWithPreferences(client,auth.Token,rules,
            question:scenario=="conflict" ? "Wireless" : "Compare");
        Assert.Equal(scenario switch { "free"=>403,"remote"=>503,_=>422 },(int)result.StatusCode);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
    }

    [Theory]
    [InlineData("must")]
    [InlineData("prefer")]
    [InlineData("ignore")]
    public async Task PreferenceEvalRanksBeforeBothCandidateLimits(string importance)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"972");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,"""
            INSERT INTO projection.variant(id,body)
            SELECT 'aa-'||n,jsonb_build_object('Id','aa-'||n,'Brand','Test','Model','Pair '||n,'Form','over-ear')
            FROM generate_series(1,45) n ORDER BY n DESC
            """);
        ListeningPreference[] rules=[new("form",importance,importance=="ignore" ? null : "in-ear")];
        using var start=await AskWithPreferences(client,auth.Token,rules);
        Assert.Equal(202,(int)start.StatusCode);
        var id=(Guid)(await start.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
        using var repeat=await AskWithPreferences(client,auth.Token,rules);
        Assert.Equal(200,(int)repeat.StatusCode);
        using var conflict=await AskWithPreferences(client,auth.Token,[new("form","must","over-ear")]);
        Assert.Equal(409,(int)conflict.StatusCode);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        var result=await AdviceResult(db,client,id);
        var brief=result["brief"]!;
        var candidates=brief["candidates"]!.AsArray();
        var chosen=result["choices"]!.AsArray();
        Assert.Equal(importance=="must" ? 1 : 40,candidates.Count);
        Assert.Equal(importance=="must" ? 1 : 5,chosen.Count);
        Assert.Equal(importance=="ignore" ? "aa-1" : Unit.Id,(string)candidates[0]!["id"]!);
        Assert.Equal(candidates.Take(5).Select(c=>(string)c!["id"]!),chosen.Select(c=>(string)c!["variantId"]!));
        if (importance=="ignore")
        {
            Assert.Null(brief["preferences"]);
            Assert.All(chosen,c=>Assert.Null(c!["fit"]));
            return;
        }
        Assert.Equal("match",(string)chosen[0]!["fit"]!["form"]!);
        Assert.Equal(importance,(string)brief["preferences"]![0]!["importance"]!);
        if (importance=="prefer") Assert.Equal("different",(string)candidates[1]!["fit"]!["form"]!);
        var refresh=await RefreshReport(client,auth.Token,id,JobKey+"2");
        Assert.Equal(202,refresh.Status);
        var updated=await AdviceResult(db,client,refresh.Id!.Value);
        Assert.True(JsonNode.DeepEquals(brief,updated["brief"]));
    }

    [Theory]
    [InlineData("weight",250,"match")]
    [InlineData("weight",249,"different")]
    [InlineData("weight",251,"match")]
    [InlineData("driver",0,"match")]
    [InlineData("enclosure",0,"match")]
    public async Task RequiredSpecificationsUseIndependentEvidence(string field,int grams,string expected)
    {
        var db=await WithEvidence();
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,$"UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source IN ('a','b')");
        string? value=field switch { "driver"=>"planar","enclosure"=>"open",_=>null };
        var actual=value==null ? Weight with { Number=250 } : new FieldValue("v1",field,"category",Label:value);
        foreach (var source in new[]{"a","b"})
        {
            if (value==null)
                await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source='{source}' AND field='weight'");
            else await Permit(rights,source,field,flags:OpinionUse);
            Assert.Equal("recorded",await RecordFieldAsync(writer,Claim(source,actual),Cancel));
        }
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"973");
        await Execute(admin,ActivateResearch);
        var id=await Advice(client,auth.Token,new("Compare",[Unit.Id,"he1000se"],
            Preferences:[new(field,"must",value,grams==0 ? null : grams)]));
        var report=await AdviceResult(db,client,id);
        var excluded=report["brief"]!["excluded"]!.AsArray();
        Assert.Equal("unknown",(string)excluded.Last()!["fit"]![field]!);
        Assert.Equal("required-preference",(string)excluded.Last()!["reason"]!);
        if (expected=="different")
        {
            Assert.Empty(report["choices"]!.AsArray());
            Assert.Equal(expected,(string)excluded.First()!["fit"]![field]!);
            return;
        }
        var pick=Assert.Single(report["choices"]!.AsArray())!;
        Assert.Equal(Unit.Id,(string)pick["variantId"]!);
        Assert.Equal(expected,(string)pick["fit"]![field]!);
        Assert.Equal(2,Assert.Single(pick["facts"]!.AsArray())!["proofs"]!.AsArray().Count);
        await ChangeGrantAsync(rights,"a",new(2,Usage.None,Now.AddHours(1)),Cancel);
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
    }

    [Theory]
    [InlineData("silicone-tips","positive","silicone-tips","match")]
    [InlineData("foam-tips","positive","silicone-tips","unknown")]
    [InlineData("silicone-tips","mixed","silicone-tips","mixed")]
    [InlineData("commute","positive","commute","match")]
    [InlineData("home","positive","commute","unknown")]
    [InlineData("commute","negative","commute","different")]
    [InlineData("commute","split","commute","mixed")]
    [InlineData("commute","cut","commute","incomplete")]
    public async Task PrivateListeningUsesExactReviewConditions(string observed,string stance,string wanted,string expected)
    {
        var db=await WithOpinions();
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var admin=await fixture.Connect(db);
        string field=wanted=="commute" ? "isolation" : "comfort";
        Assert.True(await Approve(rights,await Opinion(writer,"board",'c',stance is "split" or "cut" ? "positive" : stance,
            setting:observed,topic:field),'c'));
        if (stance=="split")
            Assert.True(await Approve(rights,await Opinion(writer,"journal",'d',"negative",setting:observed,topic:field),'d'));
        if (stance=="cut") await RepeatOpinions(admin,121);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"974");
        await Execute(admin,ActivateResearch);
        var task=await Advice(client,auth.Token,new("Compare",[Unit.Id],Preferences:[new(field,"must",wanted)]));
        var report=await AdviceResult(db,client,task);
        if (expected=="match")
        {
            var choice=Assert.Single(report["choices"]!.AsArray())!;
            Assert.Equal(Unit.Id,(string)choice["variantId"]!);
            Assert.Equal("match",(string)choice["fit"]![field]!);
            Assert.Equal(wanted,(string)choice["opinions"]!["groups"]![0]!["setting"]!);
        }
        else
        {
            Assert.Empty(report["choices"]!.AsArray());
            Assert.Equal(expected,(string)Assert.Single(report["brief"]!["excluded"]!.AsArray())!["fit"]![field]!);
        }
    }

    [Theory]
    [InlineData("earpiece","b,a")]
    [InlineData("limit","a,b")]
    [InlineData("unverified","b")]
    [InlineData("too-heavy","")]
    [InlineData("ties","a,b")]
    [InlineData("conflict","b")]
    public async Task PrivateRankingEvalMatchesTheListenerInsteadOfInputOrder(string scenario,string order)
    {
        var db=await Published();
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var admin=await fixture.Connect(db);
        foreach (var source in new[]{"a","b","c"})
        {
            await ChangeGrantAsync(rights,source,new(1,OpinionUse,Now.AddDays(1)),Cancel);
            await Permit(rights,source,"driver",flags:OpinionUse);
            await Permit(rights,source,"weight",flags:OpinionUse);
        }
        async Task Add(string code,string form,decimal grams,string driver)
        {
            var item=new Variant(code,"Fixture","Pair "+code,form);
            var json=JsonSerializer.Serialize(item);
            await Execute(admin,$"INSERT INTO projection.variant(id,body) VALUES('{code}','{json}')");
            await Execute(rights,$"SELECT rights.bind_hardware('{json}',1,'v1')");
            foreach (var source in new[]{"a","b"})
            {
                if (scenario=="unverified" && code=="a" && source=="b") continue;
                if (scenario=="too-heavy" && code=="b") continue;
                var type=new FieldValue("v1","driver","category",Label:driver);
                Assert.Equal("recorded",await RecordFieldAsync(writer,Claim(source,type) with { Variant=item },Cancel));
                Assert.Equal("recorded",await RecordFieldAsync(writer,Claim(source,Weight with { Number=grams })
                    with { Variant=item },Cancel));
            }
            if (scenario=="conflict" && code=="a")
                Assert.Equal("recorded",await RecordFieldAsync(writer,Claim("c",Weight with { Number=270 })
                    with { Variant=item },Cancel));
        }
        await Add("a","in-ear",250,scenario=="unverified" ? "dynamic" : "planar");
        await Add("b","in-ear",240,"dynamic");
        await Add("c","over-ear",251,scenario=="earpiece" ? "dynamic" : "planar");
        ListeningPreference[] rules=scenario switch
        {
            "earpiece" => [new("form","must","in-ear"),new("driver","prefer","dynamic")],
            "limit" => [new("weight","must",MaximumGrams:250),new("driver","prefer","planar")],
            "unverified" => [new("driver","must","dynamic"),new("weight","ignore")],
            "too-heavy" => [new("weight","must",MaximumGrams:200)],
            "ties" => [new("form","must","in-ear"),new("driver","ignore")],
            _ => [new("weight","must",MaximumGrams:250)]
        };
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"975");
        await Execute(admin,ActivateResearch);
        var reference=await AdviceResult(db,client,await Advice(client,auth.Token,new("Compare",["c","a","b"])));
        var result=await AdviceResult(db,client,await Advice(client,auth.Token,new("Compare",["c","b","a"],Preferences:rules)));
        static string[] Picks(JsonNode report) =>
            report["choices"]!.AsArray().Select(c=>(string)c!["variantId"]!).ToArray();
        Assert.Equal(new[]{"a","b","c"},Picks(reference));
        var wanted=order.Split(',',StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(wanted,Picks(result));
        Assert.Equal(wanted,result["brief"]!["candidates"]!.AsArray().Select(v=>(string)v!["id"]!));
        var rejected=result["brief"]!["excluded"]!.AsArray();
        Assert.Equal(3-wanted.Length,rejected.Count);
        if (scenario=="too-heavy")
        {
            Assert.Equal("unknown",(string)rejected[1]!["fit"]!["weight"]!);
            Assert.Equal("different",(string)rejected[2]!["fit"]!["weight"]!);
        }
    }

    private sealed class ReversedRanking : IResearchProvider
    {
        public string Route => "local";
        public Task<ProviderReply> Run(ResearchTask task,Variant[] variants,CancellationToken cancel)
        {
            Assert.Null(task.Intent.Preferences);
            Assert.Equal(Unit.Id,variants[0].Id);
            return Task.FromResult(new ProviderReply("Completed",12,Reverse(variants)));
        }

        public static ResearchReport Reverse(Variant[] variants) =>
            new("en",variants.Reverse().Select(v=>new CatalogChoice(v.Id,"catalog")).ToArray(),[]);
    }

    [Theory]
    [InlineData("sql")]
    [InlineData("worker")]
    public async Task PrivateOrderIsCheckedIndependentlyAtCompletion(string layer)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"976");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await Advice(client,auth.Token,new("Compare",[Unit.Id,"he1000se"],Preferences:[new("form","prefer","in-ear")]));
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var worker=new ResearchWorker(data,new ReversedRanking());
        var task=Assert.IsType<ResearchTask>(await worker.Claim(Cancel));
        if (layer=="worker") Assert.Equal("processed",await worker.Execute(task,Cancel));
        else
        {
            await using var connection=await data.OpenConnectionAsync(Cancel);
            Assert.Equal(true,await Scalar(connection,$"""
                SELECT research.dispatch('{id}',1,(v->>'rights')::bigint,
                    (v->>'version')::bigint,v->>'proof') FROM research.context('{id}',1) v
                """));
            var wrong=ReversedRanking.Reverse([Unit,Seed.Variants.Single(v=>v.Id=="he1000se")]);
            await using var finish=new NpgsqlCommand("SELECT research.finish($1,1,'Completed',12,$2::jsonb)",connection);
            finish.Parameters.AddWithValue(id);
            finish.Parameters.AddWithValue(JsonSerializer.Serialize(wrong,ResearchJson.Options));
            Assert.Equal(true,await finish.ExecuteScalarAsync(Cancel));
        }
        Assert.Equal("Failed",await Scalar(admin,"SELECT state FROM research.job"));
        var result=await State(client,id,"Failed","PartiallySettled");
        Assert.Null(result["report"]);
        Assert.Equal(12,(int)result["cost"]!["spentMicros"]!);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("summary")]
    [InlineData("search")]
    public async Task UnapprovedReviewsCannotChangePrivateFit(string scenario)
    {
        var db=await WithOpinions();
        await using var admin=await fixture.Connect(db);
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        Assert.True(await Approve(rights,await Opinion(writer,"board",'c',topic:"isolation"),'c'));
        await RepeatOpinions(admin,121);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"977");
        await Execute(admin,ActivateResearch);
        var item=await Opinion(writer,"panel",'d');
        Assert.NotNull(item);
        if (scenario!="pending")
        {
            Assert.True(await Approve(rights,item,'d'));
            var flags=scenario=="summary" ? FeedRights : OpinionUse & ~Usage.Search;
            await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)flags} WHERE source='panel'");
        }
        var id=await Advice(client,auth.Token,new("Compare",[Unit.Id],Preferences:[new("comfort","prefer","office")]));
        var saved=await AdviceResult(db,client,id);
        Assert.Equal("unknown",(string)saved["choices"]![0]!["fit"]!["comfort"]!);
        Assert.NotNull(await Opinion(writer,"panel",'e'));
        var fresh=await State(client,id,"Completed","Settled");
        Assert.True(JsonNode.DeepEquals(saved,fresh["report"]));
        if (scenario=="pending") Assert.True(await Approve(rights,item,'d'));
        else await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source='panel'");
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
    }

    [Theory]
    [InlineData("review")]
    [InlineData("weight")]
    public async Task RejectedEvidenceExpiresEvenWhenTheVerdictStaysTheSame(string field)
    {
        var db=await WithOpinions();
        await using var admin=await fixture.Connect(db);
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        var review=field=="review";
        if (review)
        {
            Assert.True(await Approve(rights,await Opinion(writer,"board",'c',"negative"),'c'));
            Assert.True(await Approve(rights,await Opinion(writer,"panel",'d',"negative"),'d'));
        }
        else
        {
            foreach (var source in new[]{"a","b","c"})
            {
                await Execute(admin,$"UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source='{source}'");
                await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)OpinionUse} WHERE source='{source}' AND field='weight'");
                Assert.Equal("recorded",await RecordFieldAsync(writer,Claim(source,Weight with { Number=250 }),Cancel));
            }
        }
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"978");
        await Execute(admin,ActivateResearch);
        ListeningPreference rule=review ? new("comfort","must","office") : new("weight","must",MaximumGrams:249);
        ResearchRequest query=new("Compare",[Unit.Id],Preferences:[rule]);
        var id=await Advice(client,auth.Token,query);
        var first=await AdviceResult(db,client,id);
        Assert.Equal("different",(string)first["brief"]!["excluded"]![0]!["fit"]![rule.Field]!);
        string expired=review ? "panel" : "c";
        await Execute(admin,$"UPDATE rights.field_grant SET expires_at=statement_timestamp()-interval '1 day' WHERE source='{expired}'");
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
        var second=await AdviceResult(db,client,await Advice(client,auth.Token,query));
        Assert.True(JsonNode.DeepEquals(first,second));
    }

    [Theory]
    [InlineData("sixth")]
    [InlineData("form")]
    [InlineData("unknown")]
    [InlineData("different")]
    public async Task ExistingMatchRequiresEveryActivePreference(string scenario)
    {
        var db=await Published();
        await using var admin=await fixture.Connect(db);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"979");
        await Execute(admin,ActivateResearch);
        await Execute(admin,"""
            INSERT INTO projection.variant(id,body)
            SELECT 'aa-'||n,jsonb_build_object('Id','aa-'||n,'Brand','Test','Model','Pair '||n,'Form','wireless-in-ear')
            FROM generate_series(1,5) n
            """);
        const string product="airpods-pro-3";
        await Request(client,HttpMethod.Put,"collection/"+product,204,auth.Token);
        ListeningPreference rule=scenario switch
        {
            "unknown"=>new("weight","prefer",MaximumGrams:200),
            "different"=>new("form","prefer","over-ear"),
            _=>new("form","must","wireless-in-ear")
        };
        var id=await Advice(client,auth.Token,new(scenario=="form" ? "Compare" : "Wireless",
            scenario=="sixth" ? [] : [product],Preferences:[rule]));
        var report=await AdviceResult(db,client,id);
        var candidates=report["brief"]!["candidates"]!.AsArray();
        Assert.Equal(product,(string)candidates.Last()!["id"]!);
        if (scenario=="sixth")
        {
            Assert.Equal(6,candidates.Count);
            Assert.Null(candidates.Last()!["rank"]);
            Assert.Empty(report["brief"]!["inCollection"]!.AsArray());
        }
        Assert.Equal(scenario is "unknown" or "different" ? null : product,(string?)report["existingMatch"]);
        Assert.True((bool)candidates.Last()!["saved"]!);
        await Request(client,HttpMethod.Delete,"collection/"+product,204,auth.Token);
        var fresh=(await State(client,id,"Completed","Settled"))["report"]!;
        Assert.Null(fresh["existingMatch"]);
        Assert.False((bool)fresh["brief"]!["candidates"]!.AsArray().Last()!["saved"]!);
    }

    [Fact]
    public async Task RemotePolicyCannotRefreshAPrivateRanking()
    {
        var db=await Published();
        await using var admin=await fixture.Connect(db);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"980");
        await Execute(admin,ActivateResearch);
        var source=await Advice(client,auth.Token,new("Compare",Preferences:[new("form","prefer","in-ear")]));
        Assert.NotNull(await AdviceResult(db,client,source));
        await Execute(admin,"UPDATE billing.policy SET provider='openrouter'");
        Assert.Equal(503,(await RefreshReport(client,auth.Token,source,JobKey+"3")).Status);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job WHERE provider='openrouter'"));
    }

    [Theory]
    [InlineData("match")]
    [InlineData("unknown")]
    [InlineData("different")]
    public async Task PrivateChatKeepsCollectionAndFitSeparate(string expected)
    {
        var db=await Published();
        await using var admin=await fixture.Connect(db);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"981");
        await Execute(admin,ActivateResearch);
        const string product="airpods-pro-3";
        await Request(client,HttpMethod.Put,"collection/"+product,204,auth.Token);
        ListeningPreference rule=expected switch
        {
            "unknown"=>new("driver","prefer","dynamic"),
            "different"=>new("form","prefer","in-ear"),
            _=>new("form","prefer","wireless-in-ear")
        };
        using var start=await AskWithPreferences(client,auth.Token,[rule],question:"Wireless",route:"assistant/messages");
        Assert.Equal(202,(int)start.StatusCode);
        var id=(Guid)(await start.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
        var report=await AdviceResult(db,client,id);
        Assert.Null(report["brief"]);
        Assert.Equal(expected,(string)report["choices"]![0]!["fit"]![rule.Field]!);
        Assert.Equal(expected=="match" ? product : null,(string?)report["existingMatch"]);
    }

    [Theory]
    [InlineData("selected")]
    [InlineData("excluded")]
    [InlineData("plain")]
    [InlineData("unlicensed")]
    [InlineData("chat")]
    public async Task PrivateIdentityTracksEachPermittedSource(string scenario)
    {
        var db=await Published();
        await using var feeds=new RefreshDb(fixture,db);
        await feeds.Register("maker",true,rights:OpinionUse);
        await feeds.Import("maker",FeedFixture.List(FeedTime,null));
        await feeds.Register("shop",false,rights:OpinionUse);
        await feeds.Import("shop",FeedFixture.List(FeedTime));
        await feeds.Register("seller",false,rights:scenario=="unlicensed" ? FeedRights : OpinionUse);
        await feeds.Import("seller",FeedFixture.List(FeedTime,520,"seller"));
        await using var admin=await fixture.Connect(db);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"982");
        await Execute(admin,ActivateResearch);
        ListeningPreference[]? rules=scenario=="plain" ? null :
            [new("form","must",scenario=="excluded" ? "in-ear" : "over-ear")];
        var id=scenario=="chat" ? await Chat(client,auth.Token,"Compare",[FeedFixture.Id]) :
            await Advice(client,auth.Token,new("Compare",[FeedFixture.Id],Preferences:rules));
        var first=await AdviceResult(db,client,id);
        Assert.Equal(scenario=="excluded" ? 0 : 1,first["choices"]!.AsArray().Count);
        Assert.Equal(3L,await Scalar(admin,"SELECT count(*) FROM projection.live_claim"));
        // Natural expiry leaves the global rights and publication counters unchanged.
        await Execute(admin,"UPDATE ingestion.feed SET checked_at=statement_timestamp()-interval '3 days' WHERE source='seller'");
        Assert.Equal(true,await Scalar(admin,"""
            SELECT rights_version=rights AND publication_version=publication+refresh_version
            FROM research.job CROSS JOIN projection.checkpoint
            """));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM projection.live_claim"));
        Assert.Contains((await feeds.Read()).Variants,v=>v.Id==FeedFixture.Id);
        var fresh=await State(client,id,"Completed","Settled");
        if (scenario=="unlicensed") Assert.True(JsonNode.DeepEquals(first,fresh["report"]));
        else Assert.Null(fresh["report"]);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(41)]
    public async Task SavedMatchStopsAtTheVisibleShortlist(int position)
    {
        var db=await Published();
        await using var admin=await fixture.Connect(db);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"983");
        await Execute(admin,ActivateResearch);
        await Execute(admin,$"""
            INSERT INTO projection.variant(id,body)
            SELECT 'aa-'||n,jsonb_build_object('Id','aa-'||n,'Brand','Test','Model','Pair '||n,'Form','wireless-in-ear')
            FROM generate_series(1,{position-1}) n
            """);
        const string product="airpods-pro-3";
        await Request(client,HttpMethod.Put,"collection/"+product,204,auth.Token);
        var id=await Advice(client,auth.Token,new("Compare",Preferences:[new("form","must","wireless-in-ear")]));
        var report=await AdviceResult(db,client,id);
        var candidates=report["brief"]!["candidates"]!.AsArray();
        Assert.Equal(40,candidates.Count);
        Assert.Equal(position==40 ? product : null,(string?)report["existingMatch"]);
        Assert.Equal(position==40,candidates.Any(v=>(bool)v!["saved"]!));
        Assert.Empty(report["brief"]!["inCollection"]!.AsArray());
    }

    [Theory]
    [InlineData(64,"must")]
    [InlineData(65,"must")]
    [InlineData(65,"prefer")]
    [InlineData(129,"must")]
    public async Task VerifiedWeightRanksAcrossBatchBoundaries(int position,string importance)
    {
        var db=await Published();
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var admin=await fixture.Connect(db);
        await using var writer=await fixture.Connect(db,"test_projection");
        foreach (var source in new[]{"a","b"})
        {
            await ChangeGrantAsync(rights,source,new(1,OpinionUse,Now.AddDays(1)),Cancel);
            await Permit(rights,source,"weight",flags:OpinionUse);
        }
        // Every earlier product has a lighter claim from just one source.
        await Execute(admin,$"""
            INSERT INTO projection.variant(id,body)
            SELECT code,jsonb_build_object('Id',code,'Brand','Fixture','Model','Pair '||n,'Form','in-ear')
            FROM generate_series(1,{position}) n CROSS JOIN LATERAL
                (SELECT 'pair-'||lpad(n::text,3,'0') AS code) v;
            INSERT INTO projection.hardware SELECT id,body,1,'v1' FROM projection.variant WHERE id LIKE 'pair-%';
            """);
        foreach (var index in Enumerable.Range(1,position))
        {
            var item=new Variant($"pair-{index:000}","Fixture",$"Pair {index}","in-ear");
            var value=Weight with { Number=index==position ? 25 : 20 };
            Assert.Equal("recorded",await RecordFieldAsync(writer,Claim("a",value) with { Variant=item },Cancel));
        }
        var leader=new Variant($"pair-{position:000}","Fixture",$"Pair {position}","in-ear");
        Assert.Equal("recorded",await RecordFieldAsync(writer,Claim("b",Weight) with { Variant=leader },Cancel));
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"984");
        await Execute(admin,ActivateResearch);
        var task=await Advice(client,auth.Token,new("Compare",Preferences:[
            new("form","must","in-ear"),new("weight",importance,MaximumGrams:25)]));
        var report=await AdviceResult(db,client,task);
        var candidates=report["brief"]!["candidates"]!.AsArray();
        Assert.Equal(importance=="must" ? 1 : 40,candidates.Count);
        Assert.Equal(leader.Id,(string)candidates[0]!["id"]!);
        var pick=report["choices"]![0]!;
        Assert.Equal(leader.Id,(string)pick["variantId"]!);
        var proofs=Assert.Single(pick["facts"]!.AsArray())!["proofs"]!.AsArray();
        Assert.Equal(new[]{"a","b"},proofs.Select(p=>(string)p!["source"]!));
        if (importance=="prefer") Assert.Equal("unknown",(string)candidates[1]!["fit"]!["weight"]!);
    }

    [Fact]
    public async Task NamedProductRetainsEveryExclusionReasonAfterFormFiltering()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"985");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await Advice(client,auth.Token,new("Compare",[Unit.Id],
            Preferences:[new("form","must","over-ear"),new("weight","must",MaximumGrams:20)]));
        var report=await AdviceResult(db,client,id);
        Assert.Empty(report["choices"]!.AsArray());
        var omitted=Assert.Single(report["brief"]!["excluded"]!.AsArray())!;
        Assert.Equal(Unit.Id,(string)omitted["variantId"]!);
        Assert.Equal("required-preference",(string)omitted["reason"]!);
        Assert.Equal("different",(string)omitted["fit"]!["form"]!);
        Assert.Equal("unknown",(string)omitted["fit"]!["weight"]!);
        Assert.Null(omitted["proof"]);
    }
}
