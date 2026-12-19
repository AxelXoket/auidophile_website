using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static async Task<JsonNode> SessionsPage(HttpClient client,string path="sessions")
    {
        using var response=await client.GetAsync(path,Cancel);
        Assert.Equal(200,(int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var page=await response.Content.ReadFromJsonAsync<JsonNode>(Cancel);
        Assert.Equal(2,page!.AsObject().Count);
        Assert.InRange(page["items"]!.AsArray().Count,0,25);
        foreach (var item in page["items"]!.AsArray())
        {
            Assert.Equal(new[]{"current","expiresAt","issuedAt","mobile"},item!.AsObject().Select(x=>x.Key).Order());
            Assert.NotNull(item["current"]);
            Assert.NotNull(item["expiresAt"]);
        }
        return page;
    }

    [Theory]
    [InlineData("?1",true)]
    [InlineData("?0",false)]
    [InlineData(null,null)]
    [InlineData("unknown",null)]
    [InlineData("?1, ?0",null)]
    public async Task PrivateSessionsShowOnlyTheBrowserPreference(string? hint,bool? expected)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        using var other=await host.Client();
        if (hint!=null) a.DefaultRequestHeaders.Add("Sec-CH-UA-Mobile",hint);
        await SignIn(host,a,"941");
        var auth=await SignIn(host,b,"941");
        await SignIn(host,other,"942");
        await using var admin=await fixture.Connect(db);
        foreach (var premium in new[]{false,true})
        {
            if (premium) await Execute(admin,"UPDATE accounts.member SET premium_until=now()+interval '1 hour'");
            var page=await SessionsPage(a);
            var active=page["items"]!.AsArray();
            Assert.Equal(2,active.Count);
            var current=Assert.Single(active,x=>(bool)x!["current"]!)!;
            Assert.Equal(expected,(bool?)current["mobile"]);
            Assert.Null(Assert.Single(active,x=>!(bool)x!["current"]!)!["mobile"]);
            Assert.False((bool)page["hasMore"]!);
            Assert.Single((await SessionsPage(other))["items"]!.AsArray());
        }
        await Request(b,HttpMethod.Post,"logout",204,auth.Token);
        Assert.Single((await SessionsPage(a))["items"]!.AsArray());
    }

    [Theory]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(51)]
    public async Task SessionPagesUseAStableOrderAndExcludeExpiredRows(int count)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        await SignIn(host,client,"943");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,$"""
            INSERT INTO accounts.session(digest,account_id,issued_at,expires_at)
            SELECT sha256(n::text::bytea),id,CASE WHEN n<>{count}-1 THEN now()-interval '1 hour' END,
                CASE WHEN n=0 THEN now()-interval '1 hour' ELSE now()+n*interval '1 minute' END
            FROM accounts.member CROSS JOIN generate_series(0,{count}-1) n
            """);
        var active=new List<JsonNode>();
        for (var n=1;n<=3;n++)
        {
            var page=await SessionsPage(client,"sessions?page="+n);
            Assert.Equal(n*25<count,(bool)page["hasMore"]!);
            Assert.Equal(Math.Clamp(count-(n-1)*25,0,25),page["items"]!.AsArray().Count);
            active.AddRange(page["items"]!.AsArray().Select(v=>v!));
        }
        Assert.Equal(count,active.Select(x=>x["expiresAt"]!.ToString()).Distinct().Count());
        Assert.True((bool)active.First()["current"]!);
        Assert.Single(active,x=>(bool)x["current"]!);
        Assert.Null(active.Last()["issuedAt"]);
        Assert.Single(active,x=>x["issuedAt"]==null);
    }

    [Theory]
    [InlineData("guest",401)]
    [InlineData("expired",401)]
    [InlineData("zero",422)]
    [InlineData("negative",422)]
    [InlineData("overflow",422)]
    [InlineData("nul",422)]
    [InlineData("invalid-later",503)]
    [InlineData("duplicate",422)]
    [InlineData("unknown",422)]
    [InlineData("invalid-time",503)]
    public async Task SessionPagesRejectInvalidRequests(string scenario,int expected)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        if (scenario!="guest") await SignIn(host,client,"944");
        await using var admin=await fixture.Connect(db);
        if (scenario=="expired") await Execute(admin,"UPDATE accounts.session SET expires_at=now()-interval '1 second'");
        if (scenario=="invalid-time") await Execute(admin,"UPDATE accounts.session SET expires_at='infinity'");
        if (scenario=="invalid-later") await Execute(admin,"UPDATE accounts.session SET expires_at='10000-01-01 00:00:00+00'");
        var query=scenario switch
        {
            "nul"=>"?page=1%00", "invalid-later"=>"?page=2",
            "zero"=>"?page=0", "negative"=>"?page=-1", "overflow"=>"?page=2147483648",
            "duplicate"=>"?page=1&page=2", "unknown"=>"?account=other", _=>""
        };
        await Request(client,HttpMethod.Get,"sessions"+query,expected);
    }

    [Theory]
    [InlineData("0001-01-01 00:00:00+00","9999-12-31 23:59:59+00",200)]
    [InlineData(null,"9999-12-31 23:59:59.999999+00",200)]
    [InlineData(null,"10000-01-01 00:00:00+00",503)]
    [InlineData("0001-12-31 BC","9999-12-31 23:59:59+00",503)]
    [InlineData("-infinity","9999-12-31 23:59:59+00",503)]
    [InlineData("9999-01-01 00:00:00+00","9999-12-31 23:59:59+00",503)]
    public async Task EarlierSessionsStayWithinUtcApiDates(string? issued,string expires,int expected)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        await SignIn(host,a,"945");
        await using var admin=await fixture.Connect(db);
        await using var write=new NpgsqlCommand("UPDATE accounts.session SET issued_at=$1::timestamptz,expires_at=$2::timestamptz",admin);
        write.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)issued ?? DBNull.Value);
        write.Parameters.AddWithValue(expires);
        await write.ExecuteNonQueryAsync(Cancel);
        var page=await Request(a,HttpMethod.Get,"sessions",expected);
        if (expected==503) return;
        var item=Assert.Single(page!["items"]!.AsArray());
        Assert.Equal(9999,((DateTimeOffset)item!["expiresAt"]!).UtcDateTime.Year);
        if (issued==null) Assert.Null(item["issuedAt"]);
        else Assert.Equal(1,((DateTimeOffset)item["issuedAt"]!).UtcDateTime.Year);
    }

    [Theory]
    [InlineData("guest",401)]
    [InlineData("expired",401)]
    [InlineData("missing",403)]
    [InlineData("cross",403)]
    [InlineData("stale",403)]
    [InlineData("future",403)]
    [InlineData("legacy",403)]
    [InlineData("query",422)]
    [InlineData("recent",204)]
    public async Task AllSessionsRequireFreshProofFromThisBrowser(string scenario,int expected)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        var peer=await SignIn(host,b,"946");
        var token=scenario=="guest" ? null : (await SignIn(host,a,"946")).Token;
        await using var admin=await fixture.Connect(db);
        var update=scenario switch
        {
            "expired"=>"expires_at=now()-interval '1 second'",
            "stale"=>"issued_at=now()-interval '5 minutes'",
            "future"=>"issued_at=now()+interval '1 minute'",
            "legacy"=>"issued_at=NULL",
            "recent"=>"issued_at=now()-interval '4 minutes 30 seconds'",
            _=>null
        };
        if (update!=null) await Execute(admin,"UPDATE accounts.session SET "+update);
        var proof=scenario switch { "cross"=>peer.Token,"missing"=>null,_=>token };
        await Request(a,HttpMethod.Delete,scenario=="query" ? "sessions?page=1" : "sessions",expected,proof);
        var left=scenario switch {"guest"=>1L,"recent"=>0L,_=>2L};
        Assert.Equal(left,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
    }

    [Fact]
    public async Task SigningOutEverywherePreservesOtherAccountsAndAllowsNewLogins()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        using var b=await host.Client();
        using var other=await host.Client();
        var auth=await SignIn(host,a,"947");
        var second=await SignIn(host,b,"947");
        await Request(b,HttpMethod.Put,"collection/he1000se",204,second.Token);
        var peer=await SignIn(host,other,"948");
        await Request(other,HttpMethod.Put,"collection/he1000se",204,peer.Token);
        await using var admin=await fixture.Connect(db);
        await Execute(admin,"""
            INSERT INTO accounts.challenge(ticket,member_id,remember,expires_at)
            SELECT sha256(uuid_send(id)),id,true,now()+interval '5 minutes' FROM accounts.member
            """);
        using var logout=new HttpRequestMessage(HttpMethod.Delete,"sessions");
        logout.Headers.Add("X-CSRF-Token",auth.Token);
        using var result=await a.SendAsync(logout,Cancel);
        Assert.Equal(204,(int)result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore);
        Assert.Contains(result.Headers.GetValues("Set-Cookie"),h=>h.StartsWith("__Host-session=;",StringComparison.Ordinal));
        await Request(a,HttpMethod.Get,"me",401);
        await Request(b,HttpMethod.Get,"sessions",401);
        using var replay=await host.Client();
        replay.DefaultRequestHeaders.Add("Cookie",auth.Cookie);
        await Request(replay,HttpMethod.Get,"me",401);
        await Request(replay,HttpMethod.Post,$"research/{Guid.NewGuid()}/refresh",401,auth.Token);
        await Request(other,HttpMethod.Get,"me",200);
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM accounts.challenge"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM accounts.challenge c JOIN accounts.session s ON s.account_id=c.member_id"));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM accounts.collection"));
        using var fresh=await host.Client();
        await SignIn(host,fresh,"947");
        Assert.Single((await SessionsPage(fresh))["items"]!.AsArray());
    }

    [Fact]
    public async Task AllSessionsIncludeRememberedLoginsAndPendingFactors()
    {
        var db=await Published();
        using var provider=new LocalAccess();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"),3,provider.Configure);
        using var a=await host.Client();
        using var b=await host.Client();
        using var pending=await host.Client();
        var credentials=new { identifier="listener",password=Pass,remember=true };
        await Signup(a,provider);
        await Post(a,"/auth/login",credentials,204);
        await RefreshToken(a);
        var setup=await (await Post(a,"authenticator/setup",new {},200)).Content.ReadFromJsonAsync<JsonNode>(Cancel);
        var code=Code((string)setup!["uri"]!,provider.Clock.Now);
        var enroll=new { code, enrollment=(string)setup["enrollment"]! };
        using var confirm=await Post(a,"authenticator/confirm",enroll,200);
        var recovery=(await confirm.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["recoveryCodes"]!.AsArray();
        foreach (var client in new[]{b,pending})
        {
            await RefreshToken(client);
            await Post(client,"/auth/login",credentials,202);
        }
        b.DefaultRequestHeaders.Add("Sec-CH-UA-Mobile","?1");
        await Post(b,"/auth/factor",new { code=(string)recovery[0]! },204);
        var current=Assert.Single((await SessionsPage(b))["items"]!.AsArray(),x=>(bool)x!["current"]!)!;
        Assert.True((bool?)current["mobile"]);
        var duration=(DateTimeOffset)current["expiresAt"]!-(DateTimeOffset)current["issuedAt"]!;
        Assert.InRange(duration,TimeSpan.FromHours(719),TimeSpan.FromHours(720));
        await Request(a,HttpMethod.Delete,"sessions",204);
        await Request(b,HttpMethod.Get,"me",401);
        foreach (var client in new[]{b,pending})
            await Request(client,HttpMethod.Post,$"research/{Guid.NewGuid()}/refresh",401);
        await Post(pending,"/auth/factor",new { code=(string)recovery[1]! },401);
        await using var admin=await fixture.Connect(db);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.challenge"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
        Assert.Equal(7,await Scalar(admin,"SELECT cardinality(recovery) FROM accounts.member"));
        using var fresh=await host.Client();
        await Execute(admin,"UPDATE accounts.throttle SET expires_at=now()");
        await RefreshToken(fresh);
        await Post(fresh,"/auth/login",credentials,202);
        await Post(fresh,"/auth/factor",new { code=(string)recovery[1]! },204);
        await Request(fresh,HttpMethod.Get,"me",200);
    }

    [Fact]
    public async Task SimultaneousSignOutRequestsCloseTheAccountSessionsOnce()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"),2);
        using var a=await host.Client();
        using var b=await host.Client();
        var auth=await SignIn(host,a,"949");
        var peer=await SignIn(host,b,"949");
        a.DefaultRequestHeaders.Add("X-CSRF-Token",auth.Token);
        b.DefaultRequestHeaders.Add("X-CSRF-Token",peer.Token);
        await using var monitor=await fixture.Connect(db);
        await using var block=await fixture.Connect(db);
        await using var hold=await block.BeginTransactionAsync(Cancel);
        await Execute(block,"SELECT id FROM accounts.member FOR UPDATE");
        var requests=Task.WhenAll(a.DeleteAsync("sessions",Cancel),b.DeleteAsync("sessions",Cancel));
        await AwaitSessionWaiters(monitor,block,2);
        await hold.CommitAsync(Cancel);
        var replies=await requests;
        Assert.Equal(new[]{204,401},replies.Select(x=>(int)x.StatusCode).Order());
        foreach (var reply in replies) reply.Dispose();
        await using var admin=await fixture.Connect(db);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingFactorCannotSurviveSigningOutEverywhere(bool logoutFirst)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        await SignIn(host,a,"950");
        await using var admin=await fixture.Connect(db);
        await using var account=await fixture.Connect(db,"test_account");
        await using var second=await fixture.Connect(db,"test_account");
        await Execute(admin,"""
            UPDATE accounts.member SET factor=sha256('proof'),last_step=1;
            INSERT INTO accounts.challenge(ticket,member_id,remember,expires_at)
                SELECT sha256('ticket'),id,false,now()+interval '5 minutes' FROM accounts.member
            """);
        var digest=(byte[])(await Scalar(admin,"SELECT digest FROM accounts.session"))!;
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1,true)",account);
        enter.Parameters.AddWithValue(digest);
        await using var end=new NpgsqlCommand("SELECT accounts.end_sessions($1)",account);
        end.Parameters.AddWithValue(digest);
        Task<object?> Factor() => Scalar(second,"SELECT accounts.finish_session(sha256('ticket'),2,NULL,sha256('new'),true)");
        await using var tx=await account.BeginTransactionAsync(Cancel);
        if (logoutFirst)
        {
            Assert.Equal(false,await enter.ExecuteScalarAsync(Cancel));
            Assert.Equal(204,await end.ExecuteScalarAsync(Cancel));
            var delayed=Factor();
            await WaitForBlock(admin,account,second);
            await tx.CommitAsync(Cancel);
            Assert.Equal(DBNull.Value,await delayed);
        }
        else
        {
            await using var proof=await second.BeginTransactionAsync(Cancel);
            Assert.Equal(false,await Factor());
            var delayed=enter.ExecuteScalarAsync(Cancel);
            await WaitForBlock(admin,second,account);
            await proof.CommitAsync(Cancel);
            Assert.Equal(false,await delayed);
            Assert.Equal(204,await end.ExecuteScalarAsync(Cancel));
            await tx.CommitAsync(Cancel);
        }
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.challenge"));
        Assert.Equal(DBNull.Value,await Factor());
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
    }

    [Fact]
    public async Task SessionCleanupRollsBackIfProofExpiresDuringTheDelete()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var a=await host.Client();
        await SignIn(host,a,"951");
        await using var monitor=await fixture.Connect(db);
        await using var locker=await fixture.Connect(db);
        await using var account=await fixture.Connect(db,"test_account");
        await Execute(monitor,"""
            INSERT INTO accounts.challenge(ticket,member_id,remember,expires_at)
                SELECT sha256('hold'),id,true,now()+interval '5 minutes' FROM accounts.member
            """);
        var token=(byte[])(await Scalar(monitor,"SELECT digest FROM accounts.session"))!;
        await using var hold=await locker.BeginTransactionAsync(Cancel);
        await Execute(locker,"SELECT ticket FROM accounts.challenge FOR UPDATE");
        await using var tx=await account.BeginTransactionAsync(Cancel);
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1,true)",account);
        enter.Parameters.AddWithValue(token);
        await using var end=new NpgsqlCommand("SELECT accounts.end_sessions($1)",account);
        end.Parameters.AddWithValue(token);
        await Execute(monitor,"UPDATE accounts.session SET issued_at=clock_timestamp()-interval '4 minutes 57 seconds'");
        Assert.Equal(false,await enter.ExecuteScalarAsync(Cancel));
        var pending=end.ExecuteScalarAsync(Cancel);
        await WaitForBlock(monitor,locker,account);
        await Execute(monitor,"SELECT pg_sleep(greatest(0,extract(epoch FROM issued_at+interval '5 minutes'-clock_timestamp()))+0.1) FROM accounts.session");
        await hold.CommitAsync(Cancel);
        Assert.Equal(403,await pending);
        await tx.CommitAsync(Cancel);
        Assert.Equal(1L,await Scalar(monitor,"SELECT count(*) FROM accounts.challenge"));
        Assert.Equal(1L,await Scalar(monitor,"SELECT count(*) FROM accounts.session"));
        await Request(a,HttpMethod.Get,"me",200);
    }

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,false)]
    [InlineData(true,true)]
    [InlineData(false,true)]
    public async Task EarlierSignInCannotReopenClosedSessions(bool google,bool factor)
    {
        var db=await Published();
        using var provider=new LocalAccess();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"),3,provider.Configure);
        using var a=await host.Client();
        using var waiting=await host.Client();
        var credentials=new { identifier="listener",password=Pass,remember=true };
        if (google) await SignIn(host,a,"953");
        else
        {
            await Signup(a,provider);
            await Post(a,"/auth/login",credentials,204);
        }
        await RefreshToken(waiting);
        await using var monitor=await fixture.Connect(db);
        if (factor) await Execute(monitor,"UPDATE accounts.member SET factor=sha256('local'),last_step=1");
        await using var closing=await fixture.Connect(db,"test_account");
        var token=(byte[])(await Scalar(monitor,"SELECT digest FROM accounts.session"))!;
        await using var tx=await closing.BeginTransactionAsync(Cancel);
        await using var enter=new NpgsqlCommand("SELECT accounts.enter_session($1,true)",closing);
        enter.Parameters.AddWithValue(token);
        Assert.Equal(false,await enter.ExecuteScalarAsync(Cancel));
        var delayed=google ? host.Login(waiting,"953") : waiting.PostAsJsonAsync("/auth/login",credentials,Cancel);
        await AwaitSessionWaiters(monitor,closing,1);
        await using var end=new NpgsqlCommand("SELECT accounts.end_sessions($1)",closing);
        end.Parameters.AddWithValue(token);
        Assert.Equal(204,await end.ExecuteScalarAsync(Cancel));
        await tx.CommitAsync(Cancel);
        using var answer=await delayed;
        Assert.Equal(401,(int)answer.StatusCode);
        Assert.Equal(0L,await Scalar(monitor,"SELECT count(*) FROM accounts.session"));
        Assert.Equal(0L,await Scalar(monitor,"SELECT count(*) FROM accounts.challenge"));
        await Request(waiting,HttpMethod.Get,"me",401);
        using var fresh=await host.Client();
        await RefreshToken(fresh);
        using var retry=google ? await host.Login(fresh,"953") : await fresh.PostAsJsonAsync("/auth/login",credentials,Cancel);
        Assert.Equal(factor ? 202 : google ? 302 : 204,(int)retry.StatusCode);
        Assert.Equal(factor ? 0L : 1L,await Scalar(monitor,"SELECT count(*) FROM accounts.session"));
        Assert.Equal(factor ? 1L : 0L,await Scalar(monitor,"SELECT count(*) FROM accounts.challenge"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignOutBetweenGoogleRedirectAndReturnClosesEarlierAttempts(bool factor)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var signedIn=await host.Client();
        using var other=await host.Client();
        var auth=await SignIn(host,signedIn,"954");
        await using var admin=await fixture.Connect(db);
        if (factor) await Execute(admin,"UPDATE accounts.member SET factor=sha256('local'),last_step=1");
        var callback=await host.GoogleRedirect(other,"954");
        await Request(signedIn,HttpMethod.Delete,"sessions",204,auth.Token);
        using var stale=await other.GetAsync(callback,Cancel);
        Assert.Equal(401,(int)stale.StatusCode);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.challenge"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
        using var fresh=await host.Login(other,"954");
        Assert.Equal(factor ? 202 : 302,(int)fresh.StatusCode);
        Assert.Equal(factor ? 1L : 0L,await Scalar(admin,"SELECT count(*) FROM accounts.challenge"));
        Assert.Equal(factor ? 0L : 1L,await Scalar(admin,"SELECT count(*) FROM accounts.session"));
    }

    [Theory]
    [InlineData(2,false)]
    [InlineData(2,true)]
    [InlineData(26,false)]
    [InlineData(26,true)]
    public async Task SessionPagesRejectInvalidNeighborDates(int position,bool invalidStart)
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        await SignIn(host,client,"955");
        await using var admin=await fixture.Connect(db);
        var start=invalidStart ? "timestamptz '-infinity'" : "NULL";
        var end=invalidStart ? "now()+interval '1 hour'" : "timestamptz '10000-01-01 00:00:00+00'";
        await Execute(admin,$"""
            INSERT INTO accounts.session(digest,account_id,issued_at,expires_at)
                SELECT sha256(n::text::bytea),id,now()-n*interval '1 minute',now()+interval '1 hour'
                FROM accounts.member CROSS JOIN generate_series(1,{position}-2) n;
            INSERT INTO accounts.session(digest,account_id,issued_at,expires_at)
                SELECT sha256('edge'),id,{start},{end} FROM accounts.member
            """);
        await Request(client,HttpMethod.Get,"sessions",503);
        await using var remove=new NpgsqlCommand("DELETE FROM accounts.session WHERE digest=sha256('edge')",admin);
        Assert.Equal(1,await remove.ExecuteNonQueryAsync(Cancel));
        var clean=await SessionsPage(client);
        Assert.Equal(position-1,clean["items"]!.AsArray().Count);
        Assert.False((bool)clean["hasMore"]!);
    }

    [Fact]
    public async Task SessionEntryPointsRequireTheAccountRole()
    {
        var db=await Published();
        await using var account=await fixture.Connect(db,"test_account");
        await using var reader=await fixture.Connect(db,"test_reader");
        await Denied("42501",()=>Execute(account,"SELECT accounts.begin_login(NULL,NULL,NULL,false)"));
        await Denied("42501",()=>Execute(account,"SELECT accounts.complete_factor(NULL,NULL,NULL,NULL)"));
        foreach (var call in new[]{ "login_position()", "start_session(NULL,NULL,NULL,false,NULL,1)",
            "finish_session(NULL,NULL,NULL,NULL,NULL)", "active_sessions(NULL,1)", "end_sessions(NULL)" })
            await Denied("42501",()=>Execute(reader,"SELECT accounts."+call));
        Assert.Equal("signed",await Scalar(account,"""
            SELECT accounts.start_session(sha256('subject'),NULL,sha256('token'),false,NULL,accounts.login_position())
            """));
        Assert.Equal(DBNull.Value,await Scalar(account,"SELECT accounts.finish_session(NULL,NULL,NULL,NULL,NULL)"));
    }

    private static async Task AwaitSessionWaiters(NpgsqlConnection monitor,NpgsqlConnection locker,int count)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        while (await Scalar(monitor,$"""
            WITH RECURSIVE blocked(pid) AS (
                SELECT {locker.ProcessID}
                UNION
                SELECT a.pid FROM pg_stat_activity a JOIN blocked b ON b.pid=ANY(pg_blocking_pids(a.pid))
                WHERE a.datname=current_database()
            )
            SELECT count(*)>{count} FROM blocked
            """) is not true)
            await Task.Delay(10,limit.Token);
    }
}
