using System.Text.Json.Nodes;
using Catalog.Intelligence;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    [Theory]
    [InlineData("guest",401)]
    [InlineData("csrf",403)]
    [InlineData("foreign",404)]
    [InlineData("invalid",422)]
    [InlineData("zero",422)]
    [InlineData("query",422)]
    [InlineData("old",403)]
    [InlineData("future",403)]
    [InlineData("missing",403)]
    [InlineData("recent",204)]
    [InlineData("free",204)]
    [InlineData("disabled",204)]
    public async Task HistoryRemovalRequiresFreshSignInButNoSubscription(string mode,int expected)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var auth=await SignIn(host,a,"901");
        var other=mode=="foreign" ? (await SignIn(host,b,"902")).Token : null;
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(a,auth.Token);
        var sql=mode switch
        {
            "old"=>"UPDATE accounts.session SET issued_at=clock_timestamp()-interval '5 minutes'",
            "future"=>"UPDATE accounts.session SET issued_at=clock_timestamp()+interval '1 minute'",
            "missing"=>"UPDATE accounts.session SET issued_at=NULL",
            "recent"=>"UPDATE accounts.session SET issued_at=clock_timestamp()-interval '4 minutes'",
            "free"=>"UPDATE accounts.member SET premium_until=NULL",
            "disabled"=>"DELETE FROM billing.policy",
            _=>null
        };
        if (sql!=null) await Execute(admin,sql);
        var target=mode switch
        {
            "invalid"=>job.ToString("N"),
            "zero"=>Guid.Empty.ToString(),
            "query"=>job+"?all=true",
            _=>job.ToString()
        };
        await Request(mode is "guest" or "foreign" ? b : a,HttpMethod.Delete,"history/"+target,expected,
            mode is "guest" or "csrf" ? null : other??auth.Token);
        Assert.Equal(expected==204 ? 0L : 1L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        if (expected==204)
        {
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.event"));
            Assert.Equal(true,await Scalar(admin,"SELECT status='Released' AND spent=0 FROM billing.reservation"));
            await Request(a,HttpMethod.Delete,"history/"+job,404,auth.Token);
        }
    }

    [Theory]
    [InlineData("research")]
    [InlineData("assistant/messages")]
    public async Task RemovedRequestsCannotReturnOrChargeAgain(string route)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var auth=await SignIn(host,a,"903");
        var other=await SignIn(host,b,"904");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(a,auth.Token,route:route);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var provider=new SimulatedResearch("valid");
        var worker=new ResearchWorker(data,provider);
        Assert.Equal("processed",await worker.RunOnce(Cancel));
        Assert.NotNull((await State(a,job,"Completed","Settled"))["report"]);
        await Request(a,HttpMethod.Delete,"research/"+job,204,auth.Token);
        Assert.NotNull((await State(a,job,"Completed","Settled"))["report"]);
        await Request(a,HttpMethod.Delete,"history/"+job,204,auth.Token);
        await Request(a,HttpMethod.Get,"research/"+job,404);
        using var stream=new HttpRequestMessage(HttpMethod.Get,$"research/{job}/events");
        stream.Headers.Add("Last-Event-ID",$"{job}:1");
        using var response=await a.SendAsync(stream,Cancel);
        Assert.Equal(404,(int)response.StatusCode);
        Assert.Equal("application/problem+json",response.Content.Headers.ContentType?.MediaType);
        Assert.Empty((await ExportPage(a,auth.Token,"requests",200))!["items"]!.AsArray());
        await ExportPage(a,auth.Token,"requests",409,job.ToString());
        var library=await Request(a,HttpMethod.Get,"research",200);
        Assert.Empty(library!["items"]!.AsArray());
        await Request(a,HttpMethod.Get,"research?before="+job,404);
        Assert.Equal(404,(await RefreshReport(a,auth.Token,job,JobKey+"-new")).Status);
        foreach (var question in new[]{JobQuestion,"Compare treble"})
        {
            using var replay=await SubmitJob(a,auth.Token,question:question,route:route);
            Assert.Equal(409,(int)replay.StatusCode);
        }
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(1,provider.Calls);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.event"));
        var independent=await CreatedJob(b,other.Token,route:route);
        await CreatedJob(a,auth.Token,route:route=="research" ? "assistant/messages" : "research");
        await Request(a,HttpMethod.Delete,"history/"+independent,404,auth.Token);
        await State(b,independent,"Queued","Reserved");
    }

    [Theory]
    [InlineData("valid",12)]
    [InlineData("partial",7)]
    [InlineData("unknown",100)]
    [InlineData("over",101)]
    [InlineData("during",100)]
    [InlineData("queued",0)]
    public async Task RemovingHistoryPreservesDebitsAndReconciliation(string scenario,int amount)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"905");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(client,auth.Token);
        var created=(DateTime)(await Scalar(admin,"SELECT created_at FROM research.job"))!;
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        async Task Remove() => await Request(client,HttpMethod.Delete,"history/"+job,204,auth.Token);
        var provider=new SimulatedResearch(scenario,scenario=="during" ? Remove : null);
        var worker=new ResearchWorker(data,provider);
        if (scenario!="queued")
            Assert.Equal(scenario=="during" ? "stale" : "processed",await worker.RunOnce(Cancel));
        if (scenario!="during") await Remove();
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(scenario=="queued" ? 0 : 1,provider.Calls);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));

        async Task Check(int debit)
        {
            var page=await Request(client,HttpMethod.Get,"research",200);
            var quota=page!["allowance"]!;
            var utc=((DateTimeOffset)quota["asOf"]!).UtcDateTime;
            Assert.Equal(200L-(created.Date==utc.Date ? debit : 0),(long)quota["dailyRemainingMicros"]!);
            Assert.Equal(500L-((created.Year,created.Month)==(utc.Year,utc.Month) ? debit : 0),
                (long)quota["monthlyRemainingMicros"]!);
            Assert.Equal(2,(int)quota["openSlots"]!);
        }
        await Check(amount);
        if (scenario is "during" or "unknown" or "over")
        {
            await using var ledger=await fixture.Connect(db,"test_billing");
            Assert.Equal(job,await Scalar(ledger,"SELECT job_id FROM billing.unresolved"));
            Assert.Equal(true,await Scalar(ledger,$"SELECT billing.reconcile('{job}',8)"));
            Assert.Equal(false,await Scalar(ledger,$"SELECT billing.reconcile('{job}',9)"));
            await Check(8);
        }
    }

    [Theory]
    [InlineData("daily",false)]
    [InlineData("monthly",false)]
    [InlineData("daily",true)]
    [InlineData("monthly",true)]
    public async Task RemovedChargesStillLimitNewReservations(string period,bool earlier)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"906");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,period=="daily" ? "UPDATE billing.policy SET daily=100" :
            "UPDATE billing.policy SET monthly=100");
        var job=await CreatedJob(a,auth.Token);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        Assert.Equal("processed",await new ResearchWorker(data,new SimulatedResearch("valid")).RunOnce(Cancel));
        if (earlier)
        {
            var unit=period=="daily" ? "day" : "month";
            await Execute(admin,$"UPDATE research.job SET created_at=date_trunc('{unit}',clock_timestamp(),'UTC')-interval '1 second'");
        }
        await Request(a,HttpMethod.Delete,"history/"+job,204,auth.Token);
        using var next=await SubmitJob(a,auth.Token,JobKey+"-other");
        Assert.Equal(earlier ? 202 : 429,(int)next.StatusCode);
        Assert.Equal(earlier ? 2L : 1L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
    }

    [Fact]
    public async Task RemovingOneReportDoesNotRemoveAnIndependentRefresh()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"907");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var original=await CreatedJob(a,auth.Token);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        Assert.Equal("processed",await new ResearchWorker(data,new SimulatedResearch("valid")).RunOnce(Cancel));
        var refresh=await RefreshReport(a,auth.Token,original,JobKey+"-copy");
        Assert.Equal(202,refresh.Status);
        Assert.Equal(original,await Scalar(admin,"SELECT refresh_of FROM research.job WHERE refresh_of IS NOT NULL"));
        await Request(a,HttpMethod.Delete,"history/"+original,204,auth.Token);
        Assert.Equal(true,await Scalar(admin,"SELECT refresh_of IS NULL FROM research.job"));
        Assert.Equal(404,(await RefreshReport(a,auth.Token,original,JobKey+"-copy")).Status);
        await State(a,refresh.Id!.Value,"Queued","Reserved");
        var page=await ExportPage(a,auth.Token,"requests",200);
        Assert.Equal(refresh.Id,(Guid)Assert.Single(page!["items"]!.AsArray())!["id"]!);
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveryAndHistoryRemovalRespectTheMemberLock(bool removeFirst)
    {
        var db=await SearchCatalog("valid");
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"908");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        await Advice(client,auth.Token,new(LookupTopic,[FeedFixture.Id]));
        await using var worker=await fixture.Connect(db,"test_intelligence");
        await using var member=await fixture.Connect(db,"test_account");
        var id=(Guid)(await Scalar(worker,"SELECT task FROM research.claim('openrouter')"))!;
        var scope=JsonNode.Parse((string)(await Scalar(worker,$"SELECT research.context('{id}',1)::text"))!)!;
        Assert.Equal(true,await Scalar(worker,$"""
            SELECT research.dispatch_lookup('{id}',1,{scope["rights"]},{scope["version"]},'{scope["proof"]}',
                research.lookup('{id}',1)->>'key')
            """));
        var token=(byte[])(await Scalar(admin,"SELECT digest FROM accounts.session"))!;
        await using var tx=await member.BeginTransactionAsync(Cancel);
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1)",member);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(true,await enter.ExecuteScalarAsync(Cancel));
        await using var removal=new NpgsqlCommand("SELECT accounts.remove_request($1,$2)",member);
        removal.Parameters.AddWithValue(token);
        removal.Parameters.AddWithValue(id);
        Task<object?> Finish(int attempt,int cost) => Scalar(worker,$$"""
            SELECT research.finish_lookup('{{id}}',{{attempt}},'{{(removeFirst ? "Completed" : "Failed")}}',{{cost}},
                '{"lang":"en","choices":[],"gaps":["evidence"]}',ARRAY['{{LookupStub.First}}','{{LookupStub.Second}}'])
            """);
        if (removeFirst)
        {
            Assert.Equal(204,await removal.ExecuteScalarAsync(Cancel));
            var delayed=Finish(2,11);
            await WaitForBlock(admin,member,worker);
            await tx.CommitAsync(Cancel);
            Assert.Equal(false,await delayed);
            Assert.Equal(DBNull.Value,await Scalar(admin,"SELECT observed FROM billing.reservation"));
            Assert.Equal(false,await Finish(1,7500));
            Assert.Equal(false,await Finish(1,8000));
            Assert.Equal("ReconciliationRequired",await Scalar(admin,"SELECT status FROM billing.reservation"));
        }
        else
        {
            await using var held=await worker.BeginTransactionAsync(Cancel);
            Assert.Equal(true,await Finish(1,7500));
            var delayed=removal.ExecuteScalarAsync(Cancel);
            await WaitForBlock(admin,worker,member);
            await held.CommitAsync(Cancel);
            Assert.Equal(204,await delayed);
            await tx.CommitAsync(Cancel);
            Assert.Equal("PartiallySettled",await Scalar(admin,"SELECT status FROM billing.reservation"));
            Assert.Equal(7500L,await Scalar(admin,"SELECT spent FROM billing.reservation"));
        }
        Assert.Equal(7500L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.event"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM projection.search_lead"));
    }

    [Theory]
    [InlineData("job")]
    [InlineData("receipt")]
    public async Task HistoryRemovalRollsBackWhenFreshnessEndsWhileWaiting(string wait)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"909");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(a,auth.Token);
        var token=(byte[])(await Scalar(admin,"SELECT digest FROM accounts.session"))!;
        await using var account=await fixture.Connect(db,"test_account");
        await using var monitor=await fixture.Connect(db);
        await using var hold=await admin.BeginTransactionAsync(Cancel);
        await Scalar(admin,wait=="job" ? "SELECT id FROM research.job FOR UPDATE" :
            "SELECT job_id FROM billing.reservation FOR UPDATE");
        await using var tx=await account.BeginTransactionAsync(Cancel);
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1)",account);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(true,await enter.ExecuteScalarAsync(Cancel));
        await Execute(monitor,"UPDATE accounts.session SET issued_at=clock_timestamp()-interval '295 seconds'");
        await using var remove=new NpgsqlCommand("SELECT accounts.remove_request($1,$2)",account);
        remove.Parameters.AddWithValue(token);
        remove.Parameters.AddWithValue(id);
        var pending=remove.ExecuteScalarAsync(Cancel);
        await WaitForBlock(monitor,admin,account);
        Assert.Equal(true,await Scalar(monitor,$"""
            SELECT s.issued_at+interval '5 minutes'>a.query_start
            FROM accounts.session s CROSS JOIN pg_stat_activity a WHERE a.pid={account.ProcessID}
            """));
        await Execute(monitor,"SELECT pg_sleep(greatest(0,extract(epoch FROM issued_at+interval '5 minutes'-clock_timestamp()))+0.1) FROM accounts.session");
        await hold.CommitAsync(Cancel);
        Assert.Equal(403,await pending);
        await tx.CommitAsync(Cancel);
        await State(a,id,"Queued","Reserved");
        Assert.Equal(3L,await Scalar(monitor,"SELECT count(*) FROM research.event"));
        Assert.Equal(0L,await Scalar(monitor,"SELECT count(*) FROM research.removed"));
    }

    [Fact]
    public async Task ConcurrentRemovalsLeaveOnePrivateReplayMarkerUntilAccountErasure()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"),4);
        using var a=await host.Client();
        var auth=await SignIn(host,a,"910");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(a,auth.Token);
        async Task<int> Remove()
        {
            using var request=new HttpRequestMessage(HttpMethod.Delete,"history/"+id);
            request.Headers.Add("X-CSRF-Token",auth.Token);
            using var response=await a.SendAsync(request,Cancel);
            return (int)response.StatusCode;
        }
        var codes=await Task.WhenAll(Remove(),Remove());
        Assert.Equal(new[]{204,404},codes.Order());
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM research.removed"));
        Assert.Equal(true,await Scalar(admin,"SELECT charge_id IS NULL AND charged_at IS NULL FROM research.removed"));
        using var replay=await SubmitJob(a,auth.Token);
        Assert.Equal(409,(int)replay.StatusCode);
        await Request(a,HttpMethod.Delete,"me",204,auth.Token);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.removed"));
        Assert.Equal("Released",await Scalar(admin,"SELECT status FROM billing.reservation"));
    }

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_intelligence")]
    [InlineData("test_billing")]
    [InlineData("test_account")]
    public async Task HistoryMarkersAreNeverReadableByRuntimeRoles(string role)
    {
        var db=await Published();
        await using var connection=await fixture.Connect(db,role);
        await Denied("42501",()=>Execute(connection,"SELECT * FROM research.removed"));
        await Denied("42501",()=>Execute(connection,"SELECT research.discard(gen_random_uuid(),gen_random_uuid())"));
        if (role!="test_account")
            await Denied("42501",()=>Execute(connection,"SELECT accounts.remove_request(sha256('wrong'),gen_random_uuid())"));
        else Assert.Equal(403,await Scalar(connection,"SELECT accounts.remove_request(sha256('wrong'),gen_random_uuid())"));
    }

    [Theory]
    [InlineData("valid",12)]
    [InlineData("over",101)]
    public async Task RemovedJobKeepsOnlyTheFirstMatchingReceipt(string result,int charge)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"911");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(a,auth.Token);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        await using var worker=await data.OpenConnectionAsync(Cancel);
        Task<object?> Finish(int generation,string status,int actual) =>
            Scalar(worker,$"SELECT research.finish('{id}',{generation},'{status}',{actual},NULL)");
        var provider=new SimulatedResearch(result,async () =>
        {
            await Request(a,HttpMethod.Delete,"history/"+id,204,auth.Token);
            Assert.Equal(false,await Finish(2,"Failed",25));
            Assert.Equal(false,await Finish(1,"unknown",30));
            Assert.Equal(false,await Finish(1,"Failed",-1));
            Assert.Equal(DBNull.Value,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        });
        Assert.Equal("stale",await new ResearchWorker(data,provider).RunOnce(Cancel));
        Assert.Equal((long)charge,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        Assert.Equal(false,await Finish(1,"Failed",31));
        Assert.Equal((long)charge,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        Assert.Equal("ReconciliationRequired",await Scalar(admin,"SELECT status FROM billing.reservation"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM research.job"));
        var page=await Request(a,HttpMethod.Get,"research",200);
        Assert.Equal(200L-Math.Max(charge,100),(long)page!["allowance"]!["dailyRemainingMicros"]!);
    }

    [Fact]
    public async Task WorkerDetachesOldChargesWithoutEnablingReplay()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"912");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id=await CreatedJob(a,auth.Token);
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var worker=new ResearchWorker(data,new SimulatedResearch("valid"));
        Assert.Equal("processed",await worker.RunOnce(Cancel));
        await Request(a,HttpMethod.Delete,"history/"+id,204,auth.Token);
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(id,await Scalar(admin,"SELECT charge_id FROM research.removed"));
        await Execute(admin,"UPDATE research.removed SET charged_at=date_trunc('month',now(),'UTC')-interval '1 second'");
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(true,await Scalar(admin,"SELECT charge_id IS NULL AND charged_at IS NULL FROM research.removed"));
        using var replay=await SubmitJob(a,auth.Token);
        Assert.Equal(409,(int)replay.StatusCode);
        Assert.Equal(12L,await Scalar(admin,"SELECT spent FROM billing.reservation"));
    }

    [Theory]
    [InlineData("day",-1)]
    [InlineData("day",1)]
    [InlineData("month",-1)]
    [InlineData("month",1)]
    public async Task LateReceiptKeepsTheOriginalUtcPeriod(string unit,int offset)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        var auth=await SignIn(host,a,"913");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Execute(admin,unit=="day" ? "UPDATE billing.policy SET daily=100" : "UPDATE billing.policy SET monthly=100");
        var id=await CreatedJob(a,auth.Token);
        DateTime created=default;
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var provider=new SimulatedResearch("over",async () =>
        {
            // Move the original charge across the cutoff only after the work has been dispatched.
            created=(DateTime)(await Scalar(admin,$"""
                UPDATE research.job SET created_at=date_trunc('{unit}',clock_timestamp(),'UTC')+make_interval(secs=>{offset})
                    WHERE id='{id}' RETURNING created_at
                """))!;
            await Request(a,HttpMethod.Delete,"history/"+id,204,auth.Token);
        });
        Assert.Equal("stale",await new ResearchWorker(data,provider).RunOnce(Cancel));
        Assert.Equal(101L,await Scalar(admin,"SELECT observed FROM billing.reservation"));
        await using var ledger=await fixture.Connect(db,"test_billing");
        Assert.Equal(true,await Scalar(ledger,$"SELECT billing.reconcile('{id}',11)"));
        Assert.Equal(11L,await Scalar(admin,"SELECT spent FROM billing.reservation"));
        var page=await Request(a,HttpMethod.Get,"research",200);
        var quota=page!["allowance"]!;
        var utc=((DateTimeOffset)quota["asOf"]!).UtcDateTime;
        var currentDay=created.Date==utc.Date;
        var currentMonth=(created.Year,created.Month)==(utc.Year,utc.Month);
        Assert.Equal((unit=="day" ? 100L : 200L)-(currentDay ? 11 : 0),(long)quota["dailyRemainingMicros"]!);
        Assert.Equal((unit=="month" ? 100L : 500L)-(currentMonth ? 11 : 0),(long)quota["monthlyRemainingMicros"]!);
        using var same=await SubmitJob(a,auth.Token);
        Assert.Equal(409,(int)same.StatusCode);
        using var other=await SubmitJob(a,auth.Token,JobKey+"-after");
        var counted=unit=="day" ? currentDay : currentMonth;
        Assert.Equal(counted ? 429 : 202,(int)other.StatusCode);
        Assert.Equal(counted ? 1L : 2L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        Assert.Equal(1,provider.Calls);
    }

    [Fact]
    public async Task ChargeCleanupIsBoundedAndSkipsLockedRows()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        await SignIn(host,a,"914");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,"""
            WITH batch AS (
                INSERT INTO billing.reservation(job_id,ceiling,status,spent)
                SELECT gen_random_uuid(),100,'Settled',12 FROM generate_series(1,102)
                RETURNING job_id
            )
            INSERT INTO research.removed(member_id,key_hash,charge_id,charged_at)
            SELECT m.id,sha256(uuid_send(b.job_id)),b.job_id,date_trunc('month',now(),'UTC')-interval '1 day'
                FROM batch b CROSS JOIN accounts.member m
            """);
        await using var blocker=await fixture.Connect(db);
        await using var tx=await blocker.BeginTransactionAsync(Cancel);
        var locked=(Guid)(await Scalar(blocker,"SELECT charge_id FROM research.removed LIMIT 1 FOR UPDATE"))!;
        await using var data=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var worker=new ResearchWorker(data,new SimulatedResearch("valid"));
        async Task Tick(long remaining)
        {
            Assert.Equal("idle",await worker.RunOnce(Cancel));
            Assert.Equal(remaining,await Scalar(admin,"SELECT count(charge_id) FROM research.removed"));
        }
        await Tick(2);
        await Tick(1);
        Assert.Equal(locked,await Scalar(admin,"SELECT charge_id FROM research.removed WHERE charge_id IS NOT NULL"));
        await tx.CommitAsync(Cancel);
        await Tick(0);
        Assert.Equal(102L,await Scalar(admin,"SELECT count(*) FROM research.removed"));
        Assert.Equal(102L,await Scalar(admin,"SELECT count(*) FROM billing.reservation WHERE spent=12"));
    }

    [Theory]
    [InlineData("standard", 204)]
    [InlineData("uppercase", 204)]
    [InlineData("leading", 422)]
    [InlineData("trailing", 422)]
    [InlineData("padded", 422)]
    [InlineData("braces", 422)]
    [InlineData("plus", 422)]
    [InlineData("prefix", 422)]
    public async Task HistoryPathAcceptsOnlyAnExactUuid(string shape, int expected)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "915");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        // Use the same nonzero UUID with letters in every isolated database.
        await Execute(admin, "ALTER TABLE research.job ALTER COLUMN id SET DEFAULT '00123456-abcd-4567-89ab-cdef12345678'::uuid");
        var job = await CreatedJob(client, auth.Token);
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        var worker = new ResearchWorker(data, new SimulatedResearch("valid"));
        Assert.Equal("processed", await worker.RunOnce(Cancel));
        var id = job.ToString("D");
        Assert.NotEqual(id, id.ToUpperInvariant());
        var path = shape switch
        {
            "uppercase" => id.ToUpperInvariant(),
            "leading" => " " + id,
            "trailing" => id + " ",
            "padded" => " " + id + " ",
            "braces" => job.ToString("B"),
            "plus" => "+0123456" + id[8..],
            "prefix" => "0x123456" + id[8..],
            _ => id
        };
        async Task<string> SnapshotHash() => (string)(await Scalar(admin, """
            SELECT encode(sha256(convert_to(jsonb_build_array(
                (SELECT to_jsonb(j) FROM research.job j),
                (SELECT jsonb_agg(e ORDER BY e.sequence) FROM research.event e),
                (SELECT to_jsonb(r) FROM billing.reservation r),
                (SELECT count(*) FROM research.removed)
            )::text,'UTF8')),'hex')
            """))!;
        Assert.Equal(true, await Scalar(admin, """
            SELECT j.state='Completed' AND j.report IS NOT NULL AND r.status='Settled' AND r.spent=12 AND EXISTS
                (SELECT FROM research.event e WHERE e.job_id=j.id)
            FROM research.job j JOIN billing.reservation r ON r.job_id=j.id
            """));
        var before = await SnapshotHash();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "history/" + Uri.EscapeDataString(path));
        request.Headers.Add("X-CSRF-Token", auth.Token);
        using var response = await client.SendAsync(request, Cancel);
        var after = await SnapshotHash();
        var body = await response.Content.ReadAsByteArrayAsync(Cancel);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"shape={shape} status={(int)response.StatusCode} unchanged={before == after} " +
            $"no-store={response.Headers.CacheControl?.NoStore} type={mediaType ?? "none"} bytes={body.Length}");
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (expected == 422)
        {
            Assert.Equal("application/problem+json", mediaType);
            var problem = JsonNode.Parse(body)!;
            Assert.Equal(422, (int)problem["status"]!);
            Assert.Equal(before, after);
            Assert.NotNull((await State(client, job, "Completed", "Settled"))["report"]);
        }
        else
        {
            Assert.Empty(body);
            Assert.NotEqual(before, after);
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM research.job"));
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM research.event"));
            Assert.Equal(true, await Scalar(admin, "SELECT status='Settled' AND spent=12 FROM billing.reservation"));
        }
    }
}
