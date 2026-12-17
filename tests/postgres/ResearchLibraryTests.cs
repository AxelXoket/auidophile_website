using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static async Task<(int Status, Guid? Id)> RefreshReport(HttpClient client, string? token,
        Guid id, string key, long ceiling = 100, string? body = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"research/{id}/refresh")
        {
            Content = body == null ? JsonContent.Create(new { ceilingMicros = ceiling }) :
                new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        message.Headers.Add("Idempotency-Key", key);
        if (token != null) message.Headers.Add("X-CSRF-Token", token);
        using var response = await client.SendAsync(message, Cancel);
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (!response.IsSuccessStatusCode)
        {
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            return ((int)response.StatusCode, null);
        }
        var reply = (await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!;
        Assert.Equal("research", (string)reply["operation"]!);
        var receipt = (Guid)reply["id"]!;
        Assert.Equal($"/api/v1/research/{receipt}", response.Headers.Location?.OriginalString);
        return ((int)response.StatusCode, receipt);
    }

    [Fact]
    public async Task RefreshReservesOnceAndRequiresTheCurrentCeiling()
    {
        var db = await WithOpinions();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 6);
        using var a = await host.Client();
        using var b = await host.Client();
        var first = await SignIn(host, a, "951");
        var second = await SignIn(host, b, "952");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        var source = await CreatedJob(a, first.Token);
        var key = JobKey + "-refresh";
        Assert.Equal(409, (await RefreshReport(a, first.Token, source, key)).Status);
        Assert.Empty(Observations(await AdviceResult(db, a, source))["groups"]!.AsArray());
        Assert.Equal(404, (await RefreshReport(b, second.Token, source, key)).Status);
        Assert.Equal(403, (await RefreshReport(a, null, source, key)).Status);
        Assert.Equal(422, (await RefreshReport(a, first.Token, source, "short")).Status);
        Assert.Equal(422, (await RefreshReport(a, first.Token, source, key, 0)).Status);
        Assert.Equal(422, (await RefreshReport(a, first.Token, source, key, body:"""{"ceilingMicros":100,"intent":{}}""")).Status);
        Assert.Equal(409, (await RefreshReport(a, first.Token, source, JobKey)).Status);
        Assert.Equal(409, (await RefreshReport(a, first.Token, source, key, 99)).Status);
        Assert.Equal(409, (await RefreshReport(a, first.Token, source, key, 101)).Status);
        Assert.Equal(1L, await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        Assert.True(await Approve(rights, await Opinion(writer,"board",'b'), 'b'));
        Assert.Null((await State(a, source, "Completed", "Settled"))["report"]);
        var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_=>RefreshReport(a, first.Token, source, key)));
        Assert.Equal(1, replies.Count(x=>x.Status == 202));
        Assert.Equal(5, replies.Count(x=>x.Status == 200));
        var refresh = Assert.Single(replies.Select(x=>x.Id).Distinct())!.Value;
        Assert.NotEqual(source,refresh);
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        Assert.Single(Observations(await AdviceResult(db,a,refresh))["groups"]!.AsArray());
        Assert.Null((await State(a, source, "Completed", "Settled"))["report"]);
        await Execute(admin,"UPDATE billing.policy SET research=110");
        Assert.Equal((200,(Guid?)refresh),await RefreshReport(a,first.Token,source,key));
        Assert.Equal(409,(await RefreshReport(a,first.Token,source,key,110)).Status);
        Assert.Equal(409,(await RefreshReport(a,first.Token,refresh,key)).Status);
        Assert.Equal(409,(await RefreshReport(a,first.Token,source,key+"2")).Status);
        Assert.Equal(202,(await RefreshReport(a,first.Token,source,key+"2",110)).Status);
        Assert.Equal(429,(await RefreshReport(a,first.Token,source,key+"3",110)).Status);
        await Execute(admin,"DELETE FROM billing.policy");
        Assert.Equal((200,(Guid?)refresh),await RefreshReport(a,first.Token,source,key));
        Assert.Equal(503,(await RefreshReport(a,first.Token,source,key+"4",110)).Status);
        Assert.Equal(3L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
        await Execute(admin,"UPDATE accounts.member SET premium_until=now()");
        Assert.Equal(403,(await RefreshReport(a,first.Token,source,key)).Status);
    }

    [Fact]
    public async Task LibraryAllowanceCountsUnresolvedCostsAndExcludesPriorMonths()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var a = await host.Client();
        using var b = await host.Client();
        var first = await SignIn(host,a,"956");
        await SignIn(host,b,"957");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);

        async Task Check(HttpClient account, long cost, int slots)
        {
            var page = (await Request(account,HttpMethod.Get,"research",200))!;
            var quota = page["allowance"]!;
            var asOf = ((DateTimeOffset)quota["asOf"]!).UtcDateTime;
            var created = cost == 0 ? asOf : ((DateTimeOffset)page["items"]![0]!["createdAt"]!).UtcDateTime;
            var daily = created.Date == asOf.Date ? 200-cost : 200;
            var monthly = (created.Year,created.Month) == (asOf.Year,asOf.Month) ? 500-cost : 500;
            Assert.Equal(100,(long)quota["researchCeilingMicros"]!);
            Assert.Equal(daily,(long)quota["dailyRemainingMicros"]!);
            Assert.Equal(monthly,(long)quota["monthlyRemainingMicros"]!);
            Assert.Equal(slots,(int)quota["openSlots"]!);
        }
        await Check(a,0,2);
        var job=await CreatedJob(a,first.Token);
        await Check(a,100,1);
        await Check(b,0,2);
        await Execute(admin,$"""
            UPDATE research.job SET state='Failed',sequence=sequence+1 WHERE id='{job}';
            UPDATE billing.reservation SET status='ReconciliationRequired',observed=125,
                dispatched_at=clock_timestamp() WHERE job_id='{job}';
            """);
        await Check(a,125,2);
        await Execute(admin,"UPDATE billing.reservation SET observed=NULL");
        await Check(a,100,2);
        await Execute(admin,"UPDATE billing.reservation SET spent=80,status='PartiallySettled'");
        await Check(a,80,2);
        await Execute(admin,"UPDATE research.job SET created_at=date_trunc('day',now(),'UTC')-interval '1 second'");
        await Check(a,80,2);
        await Execute(admin,"UPDATE research.job SET created_at=date_trunc('month',now(),'UTC')-interval '1 second'");
        await Check(a,80,2);
        await Execute(admin,"DELETE FROM billing.policy");
        Assert.Null((await Request(a,HttpMethod.Get,"research",200))!["allowance"]);
    }

    [Fact]
    public async Task ResearchLibraryPaginatesWithinOneAccount()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var a = await host.Client();
        using var b = await host.Client();
        var first = await SignIn(host,a,"953");
        var second = await SignIn(host,b,"954");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id = await CreatedJob(a,first.Token);
        await Request(a,HttpMethod.Delete,$"research/{id}",204,first.Token);
        await Execute(admin,"""
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,created_at,state)
            SELECT member_id,operation,sha256(convert_to(i::text,'UTF8')),fingerprint,intent,provider,created_at,state
            FROM research.job CROSS JOIN generate_series(1,20) i
            """);
        var chat = await CreatedJob(a,first.Token,route:"assistant/messages");
        var other = await CreatedJob(b,second.Token);
        await Request(a,HttpMethod.Get,"research?before=bad",422);
        await Request(a,HttpMethod.Get,"research?before="+id+"&before="+id,422);
        await Request(a,HttpMethod.Get,"research?before="+chat,404);
        await Request(a,HttpMethod.Get,"research?before="+other,404);
        await Request(b,HttpMethod.Get,"research?before="+id,404);
        Assert.Equal(404,(await RefreshReport(a,first.Token,chat,JobKey+"2")).Status);
        Assert.Equal(409,(await RefreshReport(a,first.Token,id,JobKey+"2")).Status);
        var page = (await Request(a,HttpMethod.Get,"research",200))!;
        var items = page["items"]!.AsArray();
        Assert.Equal(20,items.Count);
        Assert.All(items,row=>Assert.Equal(new[]{"createdAt","id","state"},row!.AsObject().Select(x=>x.Key).Order(StringComparer.Ordinal)));
        Assert.Equal((Guid)items[19]!["id"]!,(Guid)page["next"]!);
        var last = (await Request(a,HttpMethod.Get,"research?before="+page["next"],200))!;
        Assert.Null(last["next"]);
        var tail = Assert.Single(last["items"]!.AsArray());
        var combined = items.Append(tail).Select(row=>(string)row!["id"]!).ToArray();
        Assert.Equal(21,combined.Distinct().Count());
        Assert.Equal(combined.OrderDescending(StringComparer.Ordinal),combined);
        Assert.DoesNotContain(other.ToString(),combined);
        Assert.DoesNotContain(chat.ToString(),combined);
        Assert.Equal(other,(Guid)(await Request(b,HttpMethod.Get,"research",200))!["items"]![0]!["id"]!);
        await Request(a,HttpMethod.Delete,"me",204,first.Token);
        await Request(a,HttpMethod.Get,"research",401);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM research.job"));
    }

    [Theory]
    [InlineData("price")]
    [InlineData("disabled")]
    [InlineData("finish")]
    [InlineData("source")]
    [InlineData("amount")]
    public async Task LibraryChecksTheSessionAndRefreshIdentityUnderLock(string scenario)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"955");
        await using var admin = await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        var id = await CreatedJob(client,auth.Token);
        await using var member = await fixture.Connect(db,"test_account");
        await using var monitor = await fixture.Connect(db);
        var token = (byte[])(await Scalar(admin,"SELECT digest FROM accounts.session"))!;
        await using var tx = await member.BeginTransactionAsync(Cancel);
        await using var enter = new NpgsqlCommand("SELECT accounts.enter_session($1)",member);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(true,await enter.ExecuteScalarAsync(Cancel));
        if (scenario=="finish")
        {
            await Execute(admin,"SELECT * FROM research.claim('local')");
            await using var hold = await admin.BeginTransactionAsync(Cancel);
            await Execute(admin,"LOCK TABLE billing.policy IN ACCESS EXCLUSIVE MODE");
            await using var read = new NpgsqlCommand("SELECT research.library($1,NULL)::text",member);
            read.Parameters.AddWithValue(token);
            var pending=read.ExecuteScalarAsync(Cancel);
            await WaitForBlock(monitor,admin,member);
            Assert.Equal(true,await Scalar(monitor,$"SELECT research.finish('{id}',1,'Failed',0,NULL)"));
            await hold.CommitAsync(Cancel);
            var page=JsonNode.Parse((string)(await pending)!)!;
            string state=(string)page["items"]![0]!["state"]!;
            Assert.Contains(state,new[]{"Running","Failed"});
            Assert.Equal(state=="Running" ? 1 : 2,(int)page["allowance"]!["openSlots"]!);
            var asOf=((DateTimeOffset)page["allowance"]!["asOf"]!).UtcDateTime;
            var created=((DateTimeOffset)page["items"]![0]!["createdAt"]!).UtcDateTime;
            Assert.Equal(state=="Running" && created.Date==asOf.Date ? 100 : 200,
                (int)page["allowance"]!["dailyRemainingMicros"]!);
            return;
        }
        await AdviceResult(db,client,id);
        var key = new byte[32];
        var fingerprint = Enumerable.Repeat((byte)1,32).ToArray();
        async Task<int> Direct(Guid source,long amount)
        {
            await using var cmd=new NpgsqlCommand("SELECT code FROM research.refresh($1,$2,$3,$4,$5)",member);
            foreach(var value in new object[]{token,source,key,fingerprint,amount}) cmd.Parameters.AddWithValue(value);
            return (int)(await cmd.ExecuteScalarAsync(Cancel))!;
        }
        if (scenario is "source" or "amount")
        {
            var other=await CreatedJob(client,auth.Token,JobKey+"2");
            await AdviceResult(db,client,other);
            Assert.Equal(202,await Direct(id,100));
            Assert.Equal(200,await Direct(id,100));
            Assert.Equal(409,await Direct(scenario=="source" ? other : id,scenario=="amount" ? 101 : 100));
            return;
        }
        await using var policy=await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,scenario=="price" ? "UPDATE billing.policy SET research=110" : "DELETE FROM billing.policy");
        var refresh=Direct(id,100);
        await WaitForBlock(monitor,admin,member);
        await Execute(monitor,"UPDATE accounts.session SET expires_at=now()");
        await policy.CommitAsync(Cancel);
        Assert.Equal(403,await refresh);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM billing.reservation"));
    }

    [Fact]
    public async Task DisabledLibraryNeverLeaksPastAnExpiredSession()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        var auth=await SignIn(host,client,"958");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await CreatedJob(client,auth.Token);
        await using var member=await fixture.Connect(db,"test_account");
        await using var monitor=await fixture.Connect(db);
        var token=(byte[])(await Scalar(admin,"SELECT digest FROM accounts.session"))!;
        await using var tx=await member.BeginTransactionAsync(Cancel);
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1)",member);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(true,await enter.ExecuteScalarAsync(Cancel));
        await using var block=await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,"LOCK TABLE billing.policy IN ACCESS EXCLUSIVE MODE");
        await using var read=new NpgsqlCommand("SELECT research.library($1,NULL)::text",member);
        read.Parameters.AddWithValue(token);
        var pending=read.ExecuteScalarAsync(Cancel);
        await WaitForBlock(monitor,admin,member);
        await Execute(monitor,"UPDATE accounts.session SET expires_at=now()");
        await Execute(admin,"DELETE FROM billing.policy");
        await block.CommitAsync(Cancel);
        var result=JsonNode.Parse((string)(await pending)!)!;
        Assert.Equal(403,(int?)result["code"]);
        Assert.Null(result["items"]);
        Assert.Null(result["allowance"]);
    }
}
