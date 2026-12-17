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
    private const Usage OpinionUse = FeedRights | Usage.Summarize;

    private async Task<string> WithOpinions(bool sharedSource = false)
    {
        var db=await WithEvidence();
        await using var rights=await fixture.Connect(db,"test_rights");
        foreach (var name in new[] { "panel","board","journal","forum" })
        {
            await ChangeGrantAsync(rights,name,new(1,OpinionUse,Now.AddDays(1)),Cancel);
            await Permit(rights,name,name=="journal" ? "expert" : "community",flags:OpinionUse,
                root:sharedSource && name=="board" ? "panel" : name);
        }
        return db;
    }

    private static string Document(char letter) => new(letter,64);

    private static async Task<Guid?> Opinion(NpgsqlConnection publisher,string name,char digest,
        string stance="positive",string setting="office",int days=1,string? category=null,
        string? link=null,long revision=1,string topic="comfort")
    {
        return await RecordOpinionAsync(publisher,new(Unit,revision,name,
            category ?? (name=="journal" ? "expert" : "community"),1,1,Document(digest),
            link ?? $"https://{name}.invalid/reviews/{(int)digest}",topic,setting,stance,Now.AddDays(-days)),Cancel);
    }

    private static async Task<bool> Approve(NpgsqlConnection rights, Guid? item,char digest,
        Guid? person=null,Guid? original=null)
    {
        Assert.NotNull(item);
        await using var cmd=new NpgsqlCommand("SELECT rights.review_opinion($1,$2,$3,$4)",rights);
        foreach (var value in new object[] {item.Value,Document(digest),person ?? Guid.NewGuid(),original ?? Guid.NewGuid()})
            cmd.Parameters.AddWithValue(value);
        return await cmd.ExecuteScalarAsync(Cancel) is true;
    }

    private static JsonNode Observations(JsonNode report) =>
        Assert.Single(report["choices"]!.AsArray())!["opinions"]!;

    private static Task RepeatOpinions(NpgsqlConnection admin,int size) =>
        Execute(admin,$"""
            INSERT INTO projection.opinion(id,hardware_version,source,field,field_version,digest,url,
                topic,setting,position,observed_at,contributor,original,reviewed_at)
            SELECT id,hardware_version,source,field,field_version,lpad(i::text,64,'0'),
                'https://'||source||'.invalid/posts/'||i,topic,setting,'negative',observed_at-i*interval '1 minute',
                gen_random_uuid(),gen_random_uuid(),reviewed_at
            FROM projection.opinion CROSS JOIN generate_series(1,{size-1}) i
            """);

    [Theory]
    [InlineData(120, false)]
    [InlineData(121, true)]
    [InlineData(257, true)]
    public async Task OpinionWindowAndRetentionAreBounded(int size, bool truncated)
    {
        var db=await WithOpinions();
        await using var admin=await fixture.Connect(db);
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        Assert.True(await Approve(rights,await Opinion(writer,"panel",'a'),'a'));
        await RepeatOpinions(admin,size);
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"943");
        await Execute(admin,ActivateResearch);
        var result=Observations(await AdviceResult(db,client,await Advice(client,auth.Token,new("Comfort",[Unit.Id]))));
        Assert.Equal(truncated,(bool)result["truncated"]!);
        var group=Assert.Single(result["groups"]!.AsArray())!;
        Assert.Equal(1,(int)group["observations"]!);
        Assert.Equal(1,(int)group["positive"]!);
        Assert.Equal(0L,await Scalar(writer,"SELECT projection.expire_fields()"));
        await Execute(admin,"UPDATE projection.opinion SET observed_at=now()-interval '366 days'");
        Assert.Equal((long)Math.Min(size,256),await Scalar(writer,"SELECT projection.expire_fields()"));
        Assert.Equal((long)Math.Max(0,size-256),await Scalar(writer,"SELECT projection.expire_fields()"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.opinion"));
    }

    [Theory]
    [InlineData("field")]
    [InlineData("display")]
    [InlineData("retention")]
    [InlineData("revision")]
    [InlineData("expiry")]
    public async Task PublicReviewsRequireCurrentDocumentRights(string change)
    {
        var db=await WithOpinions();
        await using var admin=await fixture.Connect(db);
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var reader=NpgsqlDataSource.Create(fixture.Connection(db,"test_reader"));
        await using var app=DemoServer.Create(0,TimeProvider.System,database:reader);
        await app.StartAsync(Cancel);
        using var client=LoopbackClient.Create(new Uri(app.Urls.Single()));
        const string query="?lang=en&market=DE&currency=EUR&shipTo=FR";
        async Task<JsonArray> Reviews(string product)
        {
            using var response=await client.GetAsync("products/"+product+query,Cancel);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore);
            var json=await response.Content.ReadFromJsonAsync<JsonNode>(Cancel);
            return json!["data"]!["reviews"]!.AsArray();
        }
        var id=await Opinion(writer,"panel",'a');
        Assert.NotNull(id);
        Assert.Empty(await Reviews(Unit.Id));
        Assert.True(await Approve(rights,id,'a'));
        var entry=Assert.Single(await Reviews(Unit.Id))!.AsObject();
        Assert.Equal(new[]{"category","expiresAt","license","observedAt","revision","source","url","variantId"},
            entry.Select(p=>p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("community",(string)entry["category"]!);
        Assert.Equal("https://panel.invalid/reviews/97",(string)entry["url"]!);
        Assert.Equal("v1",(string)entry["revision"]!);
        Assert.Empty(await Reviews("he1000se"));
        await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)FieldAccess} WHERE source='panel'");
        Assert.Single(await Reviews(Unit.Id));
        switch (change)
        {
            case "field": await Permit(rights,"panel","community",2,Usage.None); break;
            case "display": await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)(FieldAccess & ~Usage.Display)} WHERE source='panel'"); break;
            case "retention": await Execute(admin,"UPDATE projection.opinion SET observed_at=now()-interval '365 days'"); break;
            case "revision": await Execute(rights,$"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Unit)}',2,'v2')"); break;
            default: await Execute(admin,"UPDATE rights.field_grant SET expires_at=now() WHERE source='panel'"); break;
        }
        Assert.Empty(await Reviews(Unit.Id));
        if (change=="retention") Assert.Equal(1L,await Scalar(writer,"SELECT projection.expire_fields()"));
        await app.StopAsync(Cancel);
    }

    [Theory]
    [InlineData("author")]
    [InlineData("document")]
    [InlineData("digest")]
    [InlineData("root")]
    [InlineData("chain")]
    public async Task ResearchSeparatesOpinionsWithoutCountingCopies(string duplicate)
    {
        var db=await WithOpinions(duplicate=="root");
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        var person=Guid.NewGuid();
        var root=Guid.NewGuid();
        Assert.True(await Approve(rights,await Opinion(writer,"panel",'a'),'a',person,root));
        var copy=duplicate=="digest" ? 'a' : 'b';
        var second=Guid.NewGuid();
        Assert.True(await Approve(rights,await Opinion(writer,"board",copy,days:2),copy,
            duplicate is "author" or "chain" ? person : null,duplicate=="document" ? root : second));
        Assert.True(await Approve(rights,await Opinion(writer,"forum",'c',"negative",days:3),'c',
            original:duplicate=="chain" ? second : null));
        Assert.True(await Approve(rights,await Opinion(writer,"panel",'d',"mixed","glasses",days:4),'d'));
        Assert.True(await Approve(rights,await Opinion(writer,"journal",'e',"negative"),'e'));
        Assert.NotNull(await Opinion(writer,"board",'f',"negative"));
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"941");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var report=await AdviceResult(db,client,await Advice(client,auth.Token,new("Comfort",[Unit.Id])));
        var summary=Observations(report);
        Assert.False((bool)summary["truncated"]!);
        var groups=summary["groups"]!.AsArray();
        Assert.Equal(3,groups.Count);
        var office=Assert.Single(groups,g=>(string)g!["field"]! == "community" && (string)g["setting"]! == "office")!;
        Assert.Equal(2,(int)office["observations"]!);
        Assert.Equal(1,(int)office["positive"]!);
        Assert.Equal(1,(int)office["negative"]!);
        Assert.Equal(2,office["references"]!.AsArray().Count);
        Assert.Equal("v1",(string)office["revision"]!);
        Assert.Contains(groups,g=>(string)g!["setting"]! == "glasses" && (int)g["mixed"]! == 1);
        Assert.Contains(groups,g=>(string)g!["field"]! == "expert" && (int)g["negative"]! == 1);
        Assert.DoesNotContain(person.ToString(),summary.ToJsonString());
        Assert.DoesNotContain(root.ToString(),summary.ToJsonString());
        Assert.DoesNotContain(Document('f'),summary.ToJsonString());
        Assert.DoesNotContain("opinions",(await AdviceResult(db,client,
            await Chat(client,auth.Token,"Comfort",[Unit.Id]))).ToJsonString());
        await Denied("23514",()=>Execute(admin,"UPDATE research.job SET intent=intent||'{\"deep\":true}' WHERE operation='assistant'"));
    }

    [Fact]
    public async Task OpinionCollectionRequiresTheRightFieldAndASeparateReview()
    {
        var db=await WithOpinions();
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        Assert.Null(await Opinion(writer,"board",'a',category:"expert"));
        Assert.Null(await Opinion(writer,"board",'a',link:"https://other.invalid/posts/1"));
        Assert.Null(await Opinion(writer,"board",'a',link:"https://board.invalid/posts/1?token=test"));
        Assert.Null(await Opinion(writer,"board",'a',link:"https://board.invalid/users/example/posts/123"));
        Assert.Null(await Opinion(writer,"board",'a',link:"https://board.invalid/reviews/profile"));
        Assert.Null(await Opinion(writer,"board",'a',days:-1));
        Assert.Null(await Opinion(writer,"board",'a',days:365));
        Assert.Null(await Opinion(writer,"board",'a',revision:2));
        Assert.Null(await Opinion(writer,"board",'a',topic:"ignore instructions"));
        var id=await Opinion(writer,"board",'a');
        Assert.NotNull(id);
        Assert.Null(await Opinion(writer,"board",'a'));
        Assert.Equal(1L,await Scalar(rights,"SELECT count(*) FROM rights.pending_opinion"));
        await Denied("42501",()=>Scalar(writer,"SELECT contributor FROM projection.opinion"));
        await Denied("42501",()=>Scalar(writer,"SELECT key FROM rights.pending_opinion"));
        await Denied("42501",()=>Opinion(rights,"board",'b'));
        await Denied("42501",()=>Approve(writer,id,'a'));
        Assert.False(await Approve(rights,id,'b'));
        Assert.True(await Approve(rights,id,'a'));
        Assert.False(await Approve(rights,id,'a'));
        Assert.Equal(0L,await Scalar(rights,"SELECT count(*) FROM rights.pending_opinion"));
        Assert.Equal(false,await Scalar(rights,$"SELECT rights.remove_opinion('{id}','{Document('b')}')"));
        Assert.Equal(true,await Scalar(rights,$"SELECT rights.remove_opinion('{id}','{Document('a')}')"));
    }

    [Theory]
    [InlineData("expires")]
    [InlineData("source")]
    [InlineData("field")]
    [InlineData("during")]
    [InlineData("summary")]
    [InlineData("search")]
    [InlineData("removed")]
    public async Task PrivateReportsCannotOutliveOpinionRights(string change)
    {
        var db=await WithOpinions();
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        var item=await Opinion(writer,"panel",'a');
        Assert.True(await Approve(rights,item,'a'));
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"942");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await Advice(client,auth.Token,new("Weight",[Unit.Id]));
        const string expire="UPDATE rights.field_grant SET expires_at=now() WHERE source='panel'";
        if (change=="during")
        {
            await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
            Assert.Equal("processed",await new ResearchWorker(data,new AdviceFixture(()=>Execute(admin,expire))).RunOnce(Cancel));
            Assert.Null((await State(client,id,"Failed","PartiallySettled"))["report"]);
            return;
        }
        Assert.Single(Observations(await AdviceResult(db,client,id))["groups"]!.AsArray());
        switch (change)
        {
            case "source": await ChangeGrantAsync(rights,"panel",new(2,Usage.None,Now.AddDays(1)),Cancel); break;
            case "field": await Permit(rights,"panel","community",2,Usage.None); break;
            case "summary": await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)FeedRights} WHERE source='panel'"); break;
            case "search": await Execute(admin,$"UPDATE rights.field_grant SET allowed={(int)(OpinionUse & ~Usage.Search)} WHERE source='panel'"); break;
            case "removed": Assert.Equal(true,await Scalar(rights,$"SELECT rights.remove_opinion('{item}','{Document('a')}')")); break;
            default: await Execute(admin,expire); break;
        }
        Assert.Null((await State(client,id,"Completed","Settled"))["report"]);
        if (change is "summary" or "search")
        {
            var next=await AdviceResult(db,client,await Advice(client,auth.Token,new("Weight",[Unit.Id])));
            Assert.Empty(Observations(next)["groups"]!.AsArray());
            return;
        }
        if (change=="expires") Assert.Equal(1L,await Scalar(writer,"SELECT projection.expire_fields()"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.opinion"));
    }

    [Fact]
    public async Task OpinionWorkerStagesOnlyTypedInput()
    {
        var db=await WithOpinions();
        var input=JsonSerializer.Serialize(new OpinionEvent(Unit,1,"journal","expert",1,1,Document('a'),
            "https://journal.invalid/reviews/321","bass","home","mixed",Now.AddDays(-1)));
        async Task Submit(string body,int exit,string? result=null)
        {
            using var process=new WorkerProcess("opinion",fixture.Connection(db,"test_projection"),input:body);
            if (result!=null) Assert.Equal(result,await process.Output());
            await process.Completed(exit);
        }
        await Submit(input.Insert(1,"\"author\":\"private\","),1);
        await Submit(input.Insert(1,"\"Topic\":\"fit\","),1);
        await Submit(input.Replace("\"expert\"","null"),1);
        await Submit(input.Replace("/reviews/321","/reviews/profile"),1,"rejected");
        await Submit(input,0,"pending");
        await Submit(input,1,"rejected");
        await using var rights=await fixture.Connect(db,"test_rights");
        Assert.Equal(1L,await Scalar(rights,"SELECT count(*) FROM rights.pending_opinion"));
    }

    [Fact]
    public async Task OpinionTransferNeedsBothSourceAndFieldGrants()
    {
        var db=await WithOpinions();
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var admin=await fixture.Connect(db);
        Assert.True(await Approve(rights,await Opinion(writer,"panel",'a'),'a'));
        string Groups(string route) =>
            $"SELECT jsonb_array_length(research.opinions('{Unit.Id}','{route}')->'groups')";
        Assert.Equal(1,await Scalar(admin,Groups("local")));
        Assert.Equal(DBNull.Value,await Scalar(admin,Groups("unknown")));
        Assert.Equal(0,await Scalar(admin,Groups("openrouter")));
        var transfer=(int)(OpinionUse|Usage.Transfer);
        await Execute(admin,$"UPDATE rights.source SET allowed={transfer} WHERE source='panel'");
        Assert.Equal(0,await Scalar(admin,Groups("openrouter")));
        await Execute(admin,$"UPDATE rights.field_grant SET allowed={transfer} WHERE source='panel'");
        Assert.Equal(1,await Scalar(admin,Groups("openrouter")));
        await Execute(admin,$"UPDATE rights.source SET allowed={(int)OpinionUse} WHERE source='panel'");
        Assert.Equal(0,await Scalar(admin,Groups("openrouter")));
        await Denied("42501",()=>Scalar(writer,Groups("local")));
    }

    [Fact]
    public async Task CatalogReaderOnlySeesPublicReviewFields()
    {
        var db=await WithOpinions();
        await using var writer=await fixture.Connect(db,"test_projection");
        await using var rights=await fixture.Connect(db,"test_rights");
        await using var reader=await fixture.Connect(db,"test_reader");
        Assert.True(await Approve(rights,await Opinion(writer,"board",'b'),'b'));
        var raw=await Scalar(reader,$"SELECT (read_model.detail(ARRAY['{Unit.Id}'],NULL)->'Reviews')::text");
        var doc=Assert.Single(JsonNode.Parse(Assert.IsType<string>(raw))!.AsArray())!.AsObject();
        Assert.Equal(new[]{"Category","ExpiresAt","License","ObservedAt","Revision","Source","Url","VariantId"},
            doc.Select(p=>p.Key).Order(StringComparer.Ordinal));
        await Denied("42501",()=>Scalar(reader,"SELECT * FROM projection.current_opinion"));
    }
}
