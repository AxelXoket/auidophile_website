using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Catalog.Intelligence;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const string ChatSetting="preferences/chat-history";
    private const string ChatRoute="assistant/messages";

    private static async Task SaveChats(HttpClient client,string? token,bool keep,int code=200,
        string? raw=null,string media="application/json",string path=ChatSetting)
    {
        using var request=new HttpRequestMessage(HttpMethod.Put,path)
        {
            Content=raw==null ? JsonContent.Create(new { save=keep }) : new StringContent(raw,Encoding.UTF8,media)
        };
        if (token!=null) request.Headers.Add("X-CSRF-Token",token);
        using var response=await client.SendAsync(request,Cancel);
        Assert.Equal(code,(int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (code!=200)
        {
            Assert.Equal("application/problem+json",response.Content.Headers.ContentType?.MediaType);
            return;
        }
        var body=await response.Content.ReadFromJsonAsync<JsonNode>(Cancel);
        Assert.Single(body!.AsObject());
        Assert.Equal(keep,(bool)body["save"]!);
    }

    private static async Task CheckSetting(HttpClient client,bool expected)
    {
        var settings=await Request(client,HttpMethod.Get,ChatSetting,200);
        Assert.Single(settings!.AsObject());
        Assert.Equal(expected,(bool)settings["save"]!);
    }

    [Theory]
    [InlineData("guest",401)]
    [InlineData("csrf",403)]
    [InlineData("missing",422)]
    [InlineData("extra",422)]
    [InlineData("duplicate",422)]
    [InlineData("case",422)]
    [InlineData("null",422)]
    [InlineData("string",422)]
    [InlineData("media",415)]
    [InlineData("query",422)]
    public async Task ChatSettingsRequireAnExplicitPrivateChoice(string scenario,int code)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        if (scenario=="guest")
        {
            await Request(client,HttpMethod.Get,ChatSetting,401);
            await SaveChats(client,null,true,code);
            return;
        }
        var auth=await SignIn(host,client,"921");
        var raw=scenario switch
        {
            "missing"=>"{}",
            "extra"=>"""{"save":true,"member":"another"}""",
            "duplicate"=>"""{"save":false,"save":true}""",
            "case"=>"""{"Save":true}""",
            "null"=>"null",
            "string"=>"""{"save":"true"}""",
            _=>"""{"save":true}"""
        };
        await SaveChats(client,scenario=="csrf" ? null : auth.Token,true,code,raw,
            scenario=="media" ? "text/plain" : "application/json",
            scenario=="query" ? ChatSetting+"?save=true" : ChatSetting);
        await CheckSetting(client,false);
    }

    [Fact]
    public async Task SavingChatChangesOnlyFutureMessagesInThisAccount()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var auth=await SignIn(host,a,"922");
        await SignIn(host,b,"923");
        await CheckSetting(a,false);
        await SaveChats(a,auth.Token,true);
        await CheckSetting(b,false);
        await CheckSetting(a,true);
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,"UPDATE billing.policy SET concurrency=6");
        var kept=await CreatedJob(a,auth.Token,route:ChatRoute);
        await SaveChats(a,auth.Token,false);
        Assert.Equal(kept,await CreatedJob(a,auth.Token,route:ChatRoute,expected:200));
        var temporary=await CreatedJob(a,auth.Token,JobKey+"-chat",ChatRoute);
        var report=await CreatedJob(a,auth.Token);
        Assert.Equal(true,await Scalar(admin,$"""
            SELECT temporary_until-created_at=interval '24 hours' FROM research.job WHERE id='{temporary}'
            """));
        Assert.Equal(2L,await Scalar(admin,$"""
            SELECT count(*) FROM research.job WHERE id IN ('{kept}','{report}') AND temporary_until IS NULL
            """));
        await SaveChats(a,auth.Token,true);
        Assert.Equal(temporary,await CreatedJob(a,auth.Token,JobKey+"-chat",ChatRoute,200));
        Assert.Equal(true,await Scalar(admin,$"SELECT temporary_until IS NOT NULL FROM research.job WHERE id='{temporary}'"));
        await Execute(admin,"UPDATE accounts.member SET premium_until=NULL");
        await CheckSetting(a,true);
        await CheckSetting(b,false);
        await Request(a,HttpMethod.Post,"logout",204,auth.Token);
        await SignIn(host,a,"922");
        await CheckSetting(a,true);
        Assert.Equal(3L,await Scalar(admin,"SELECT count(*) FROM research.job"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredChatClosesBeforeTheWorkerRuns(bool complete)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"924");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(a,auth.Token,route:ChatRoute);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var model=new SimulatedResearch("valid");
        var worker=new ResearchWorker(data,model);
        if (complete) Assert.Equal("processed",await worker.RunOnce(Cancel));
        Assert.Single((await ExportPage(a,auth.Token,"requests",200))!["items"]!.AsArray());
        await Execute(admin,"UPDATE research.job SET temporary_until=clock_timestamp()-interval '1 second'");
        await Request(a,HttpMethod.Get,"research/"+job,404);
        await Request(a,HttpMethod.Delete,"research/"+job,404,auth.Token);
        using var resume=new HttpRequestMessage(HttpMethod.Get,$"research/{job}/events");
        resume.Headers.Add("Last-Event-ID",$"{job}:999999");
        using var result=await a.SendAsync(resume,Cancel);
        Assert.Equal(404,(int)result.StatusCode);
        Assert.Empty((await ExportPage(a,auth.Token,"requests",200))!["items"]!.AsArray());
        await ExportPage(a,auth.Token,"requests",409,job.ToString());
        using var before=await SubmitJob(a,auth.Token,route:ChatRoute);
        Assert.Equal(409,(int)before.StatusCode);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.event"));
        Assert.Equal(complete ? 1 : 0,model.Calls);
        Assert.Equal(complete ? 12L : 0L,await Scalar(admin,"SELECT spent FROM billing.reservation"));
        using var after=await SubmitJob(a,auth.Token,route:ChatRoute);
        Assert.Equal(409,(int)after.StatusCode);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        await CheckSetting(a,false);
    }

    [Fact]
    public async Task OpenChatStreamStopsWhenTheRetentionDeadlinePasses()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"925");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(a,auth.Token,route:ChatRoute);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var response=await a.GetAsync($"research/{job}/events",HttpCompletionOption.ResponseHeadersRead,timeout.Token);
        response.EnsureSuccessStatusCode();
        using var stream=new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        for (var n=1;n<=3;n++)
        {
            Assert.Equal($"id: {job}:{n}",await stream.ReadLineAsync(timeout.Token));
            Assert.Equal("event: status",await stream.ReadLineAsync(timeout.Token));
            Assert.StartsWith("data: ",await stream.ReadLineAsync(timeout.Token));
            Assert.Equal("",await stream.ReadLineAsync(timeout.Token));
        }
        await Execute(admin,$"""
            UPDATE research.job SET temporary_until=clock_timestamp()-interval '1 second',
                state='Cancelled',sequence=sequence+1 WHERE id='{job}'
            """);
        Assert.Equal("",await stream.ReadToEndAsync(timeout.Token));
        Assert.Equal(4L,await Scalar(admin,"SELECT count(*) FROM research.event"));
    }

    [Fact]
    public async Task EarlierTemporaryChatsDoNotHideTheNextReport()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"926");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var report=await CreatedJob(a,auth.Token);
        await Execute(admin,"""
            WITH pending AS (
                INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,created_at,temporary_until)
                SELECT member_id,'assistant',sha256(uuid_send(gen_random_uuid())),fingerprint,intent-'deep',provider,
                    created_at-interval '25 hours',created_at-interval '1 hour'
                    FROM research.job CROSS JOIN generate_series(1,66) WHERE operation='research'
                RETURNING id
            )
            INSERT INTO billing.reservation(job_id,ceiling) SELECT id,20 FROM pending
            """);
        Assert.Equal(25L,await Scalar(admin,$"""
            SELECT count(*) FROM (
                SELECT operation,temporary_until FROM research.job
                WHERE member_id=(SELECT member_id FROM research.job WHERE id='{report}')
                ORDER BY created_at,id LIMIT 25
            ) first_page WHERE operation='assistant' AND temporary_until<=clock_timestamp()
            """));
        var page=await ExportPage(a,auth.Token,"requests",200);
        Assert.Null(page!["next"]);
        Assert.Equal(report,(Guid)Assert.Single(page["items"]!.AsArray())!["id"]!);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var provider=new SimulatedResearch("valid");
        var worker=new ResearchWorker(data,provider);
        Assert.Equal("processed",await worker.RunOnce(Cancel));
        Assert.Equal(34L,await Scalar(admin,"SELECT count(*) FROM research.job WHERE operation='assistant'"));
        await State(a,report,"Completed","Settled");
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM research.job WHERE operation='assistant'"));
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal(66L,await Scalar(admin,"SELECT count(*) FROM billing.reservation WHERE status='Released'"));
        Assert.Equal(66L,await Scalar(admin,"SELECT count(*) FROM research.removed"));
        Assert.Equal(1,provider.Calls);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("dispatch")]
    [InlineData("result")]
    public async Task ChatDeadlineAlsoAppliesToWorkAlreadyClaimed(string stage)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"927");
        await using var admin=await fixture.Connect(db);
        await using var worker=await fixture.Connect(db,"test_intelligence");
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(a,auth.Token,route:ChatRoute);
        Assert.Equal(job,await Scalar(worker,"SELECT task FROM research.claim('local')"));
        Task Expire() => Execute(admin,"UPDATE research.job SET temporary_until=clock_timestamp()-interval '1 second'");
        if (stage=="before") await Expire();
        var json=await Scalar(worker,$"SELECT research.context('{job}',1)::text");
        if (stage=="before")
        {
            Assert.Equal(DBNull.Value,json);
            Assert.Equal(true,await Scalar(admin,"SELECT dispatched_at IS NULL FROM billing.reservation"));
            return;
        }
        var context=JsonNode.Parse((string)json!)!;
        if (stage=="dispatch") await Expire();
        var sent=await Scalar(worker,$"""
            SELECT research.dispatch('{job}',1,{context["rights"]},{context["version"]},'{context["proof"]}')
            """);
        Assert.Equal(stage=="result",sent);
        if (stage=="result")
        {
            await Expire();
            Assert.Equal(true,await Scalar(worker,$"SELECT research.finish('{job}',1,'Failed',7,NULL)"));
            Assert.Equal("Cancelled",await Scalar(admin,"SELECT state FROM research.job"));
            Assert.Equal(7L,await Scalar(admin,"SELECT spent FROM billing.reservation"));
        }
        else Assert.Equal(true,await Scalar(admin,"SELECT dispatched_at IS NULL FROM billing.reservation"));
        await Request(a,HttpMethod.Get,"research/"+job,404);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("cursor")]
    public async Task ChatDeadlineIsRecheckedAfterWaitingForALock(string path)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"928");
        await using var admin=await fixture.Connect(db);
        await using var monitor=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(a,auth.Token,route:ChatRoute);
        if (path=="cursor")
        {
            await Execute(admin,"""
                INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,created_at,temporary_until)
                SELECT member_id,operation,sha256(uuid_send(gen_random_uuid())),fingerprint,intent,provider,
                    created_at+n*interval '1 second',temporary_until
                    FROM research.job CROSS JOIN generate_series(1,25) n
                """);
            var first=await ExportPage(a,auth.Token,"requests",200);
            Assert.Equal(25,first!["items"]!.AsArray().Count);
            id=Guid.Parse((string)first["next"]!);
            Assert.Equal(id.ToString(),(string)first["items"]![24]!["id"]!);
            Assert.Single((await ExportPage(a,auth.Token,"requests",200,id.ToString()))!["items"]!.AsArray());
        }
        await using var held=await admin.BeginTransactionAsync(Cancel);
        if (path=="cursor") await Execute(admin,"SELECT id FROM accounts.member FOR UPDATE");
        await Execute(admin,$"UPDATE research.job SET temporary_until=clock_timestamp()-interval '1 second' WHERE id='{id}'");
        Task<JsonNode?> pending=path=="cursor"
            ? ExportPage(a,auth.Token,"requests",409,id.ToString())
            : Request(a,HttpMethod.Delete,"research/"+id,404,auth.Token);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        while (await Scalar(monitor,$"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE {admin.ProcessID}=ANY(pg_blocking_pids(pid)))") is not true)
            await Task.Delay(10,limit.Token);
        await held.CommitAsync(Cancel);
        await pending;
        Assert.Equal("Queued",await Scalar(admin,$"SELECT state FROM research.job WHERE id='{id}'"));
    }

    [Fact]
    public async Task ChatExpiryDuringSelectionPreventsDispatch()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"929");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await CreatedJob(a,auth.Token,route:ChatRoute);
        // Advance the deadline only on the second selection, after dispatch has been marked.
        await Execute(admin,"""
            ALTER FUNCTION research.shortlist(jsonb,text) RENAME TO original_selection;
            CREATE FUNCTION research.shortlist(request jsonb,route text) RETURNS jsonb
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
            DECLARE result jsonb;
            BEGIN
                result:=research.original_selection(request,route);
                UPDATE research.job j SET temporary_until=clock_timestamp()-interval '1 second'
                    FROM billing.reservation r WHERE j.id=r.job_id AND r.dispatched_at IS NOT NULL;
                RETURN result;
            END $$;
            """);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var model=new SimulatedResearch("valid");
        var result=await new ResearchWorker(data,model).RunOnce(Cancel);
        Assert.Equal(true,await Scalar(admin,"SELECT temporary_until<=clock_timestamp() FROM research.job"));
        Assert.Equal(0,model.Calls);
        Assert.Equal("stale",result);
        Assert.Equal("Cancelled",await Scalar(admin,"SELECT state FROM research.job"));
        Assert.Equal(true,await Scalar(admin,"SELECT dispatched_at IS NULL AND status='Released' AND spent=0 FROM billing.reservation"));
    }

    [Fact]
    public async Task ExpiredChatKeepsTheFirstReceiptAcrossCleanup()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"930");
        await using var admin=await fixture.Connect(db);
        await using var worker=await fixture.Connect(db,"test_intelligence");
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(a,auth.Token,route:ChatRoute);
        Assert.Equal(job,await Scalar(worker,"SELECT task FROM research.claim('local')"));
        var ctx=JsonNode.Parse((string)(await Scalar(worker,$"SELECT research.context('{job}',1)::text"))!)!;
        Assert.Equal(true,await Scalar(worker,$"""
            SELECT research.dispatch('{job}',1,{ctx["rights"]},{ctx["version"]},'{ctx["proof"]}')
            """));
        await Execute(admin,"""
            UPDATE research.job SET temporary_until=clock_timestamp()-interval '2 seconds',
                lease_end=clock_timestamp()-interval '1 second'
            """);
        Task<object?> Finish(int generation,int amount) =>
            Scalar(worker,$"SELECT research.finish('{job}',{generation},'Failed',{amount},NULL)");
        Assert.Equal(false,await Finish(2,8));
        Assert.Equal(false,await Finish(1,-1));
        Assert.Equal(DBNull.Value,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        Assert.Equal(false,await Finish(1,7));
        Assert.Equal(0L,await Scalar(worker,"SELECT count(*) FROM research.claim('local')"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal(7L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        Assert.Equal(false,await Finish(1,9));
        Assert.Equal(true,await Scalar(admin,"""
            SELECT status='ReconciliationRequired' AND observed=7 AND spent IS NULL FROM billing.reservation
            """));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM research.removed"));
    }

    [Fact]
    public async Task ChatCleanupSkipsLockedJobsBeforeApplyingTheLimit()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var auth=await SignIn(host,a,"931");
        var other=await SignIn(host,b,"932");
        await using var admin=await fixture.Connect(db);
        await using var worker=await fixture.Connect(db,"test_intelligence");
        await using var hold=await fixture.Connect(db);
        await using var observer=await fixture.Connect(db,"test_observer");
        async Task CheckBacklog(int count) =>
            Assert.Equal(count, (int?)(await Summary(observer))["research"]!["expiredChats"]);
        await Execute(admin,ActivateResearch);
        var first=await CreatedJob(a,auth.Token,route:ChatRoute);
        var last=await CreatedJob(b,other.Token,route:ChatRoute);
        await CheckBacklog(0);
        Assert.Single((await ExportPage(a,auth.Token,"requests",200))!["items"]!.AsArray());
        await Execute(admin,$"""
            UPDATE research.job SET temporary_until=clock_timestamp()-interval '2 hours';
            UPDATE research.job SET temporary_until=clock_timestamp()-interval '1 hour' WHERE id='{last}';
            WITH pending AS (
                INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,temporary_until)
                SELECT member_id,operation,sha256(uuid_send(gen_random_uuid())),fingerprint,intent,provider,temporary_until
                    FROM research.job CROSS JOIN generate_series(1,31) WHERE id='{first}'
                RETURNING id
            )
            INSERT INTO billing.reservation(job_id,ceiling) SELECT id,20 FROM pending
            """);
        await CheckBacklog(33);
        await using var tx=await hold.BeginTransactionAsync(Cancel);
        await Execute(hold,$"SELECT id FROM research.job WHERE id<>'{last}' FOR UPDATE");
        Assert.Equal(0L,await Scalar(worker,"SELECT count(*) FROM research.claim('local')"));
        Assert.Equal(32L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal("Released",await Scalar(admin,$"SELECT status FROM billing.reservation WHERE job_id='{last}'"));
        await CheckBacklog(32);
        Assert.Empty((await ExportPage(a,auth.Token,"requests",200))!["items"]!.AsArray());
        await tx.CommitAsync(Cancel);
        Assert.Equal(0L,await Scalar(worker,"SELECT count(*) FROM research.claim('local')"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal(33L,await Scalar(admin,"SELECT count(*) FROM research.removed"));
        await CheckBacklog(0);
    }
}
