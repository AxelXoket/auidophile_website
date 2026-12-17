using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Catalog.Accounts;
using Catalog.Intelligence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Tests.SubscriptionFixture;

namespace Catalog.Tests;

internal static class SubscriptionFixture
{
    internal static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    internal static string Sign(string id, string time, string json, byte[] key) =>
        "v1,"+Convert.ToBase64String(HMACSHA256.HashData(key,Encoding.UTF8.GetBytes($"{id}.{time}.{json}")));

    internal static string MembershipBody(Guid reference, long revision, string state, DateTimeOffset? end, string? cadence) =>
        JsonSerializer.Serialize(new { reference, revision, state, cadence, paidUntil=end });

    internal static async Task<int> Deliver(HttpClient client, Guid id, string body, string fault="")
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"/internal/v1/membership/events");
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature=Sign(id.ToString(),now,body,Key);
        request.Headers.Add("webhook-id",id.ToString());
        request.Headers.Add("webhook-timestamp",now);
        request.Headers.Add("webhook-signature",fault=="bad" ? Sign(id.ToString(),now,body,new byte[32]) : signature);
        request.Content=new ByteArrayContent(Encoding.UTF8.GetBytes(fault=="edited" ? body+" " : body));
        if (fault=="chunked") request.Headers.TransferEncodingChunked=true;
        if (fault=="encoded") request.Content.Headers.ContentEncoding.Add("gzip");
        request.Content.Headers.ContentType=new MediaTypeHeaderValue(fault=="type" ? "text/plain" : "application/json");
        using var response=await client.SendAsync(request,TestContext.Current.CancellationToken);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (int)response.StatusCode;
    }
}

public sealed class MembershipSignatureTests
{
    [Theory]
    [InlineData("fresh",0,true)]
    [InlineData("old",-300,true)]
    [InlineData("expired",-301,false)]
    [InlineData("early",300,true)]
    [InlineData("future",301,false)]
    [InlineData("edited",0,false)]
    [InlineData("different-id",0,false)]
    [InlineData("different-time",0,false)]
    [InlineData("rotation",0,true)]
    [InlineData("unknown",0,false)]
    [InlineData("duplicate",0,false)]
    [InlineData("no-id",0,false)]
    [InlineData("no-time",0,false)]
    [InlineData("no-signature",0,false)]
    [InlineData("wrong-key",0,false)]
    [InlineData("empty-id",0,false)]
    [InlineData("first-key",0,true)]
    [InlineData("extra-key",0,false)]
    [InlineData("malformed",0,false)]
    [InlineData("short",0,false)]
    [InlineData("case",0,false)]
    [InlineData("time-twice",0,false)]
    [InlineData("sig-twice",0,false)]
    public async Task SignatureBindsDeliveryIdentityTimestampAndBytes(string mode,int offset,bool valid)
    {
        const string body="{\"revision\":1}";
        var id=mode=="empty-id" ? Guid.Empty : Guid.Parse("ae834530-334b-4508-845f-02fdf311131a");
        var now=DateTimeOffset.FromUnixTimeSeconds(1800000000);
        string time=now.AddSeconds(offset).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var token=mode=="case" ? id.ToString().ToUpperInvariant() : id.ToString();
        var sig=SubscriptionFixture.Sign(token,time,body,SubscriptionFixture.Key);
        var other=SubscriptionFixture.Sign(id.ToString(),time,body,new byte[32]);
        var headers=new Microsoft.AspNetCore.Http.HeaderDictionary
        {
            ["webhook-id"]=mode=="different-id" ? Guid.NewGuid().ToString() : token,
            ["webhook-timestamp"]=mode=="different-time" ? "1800000001" : time,
            ["webhook-signature"]=mode switch
            {
                "rotation"=>other+" "+sig,
                "first-key"=>sig+" "+other,
                "extra-key"=>sig+" "+other+" "+other,
                "malformed"=>sig+" v1,"+new string('@',44),
                "short"=>sig+" v1,AQ==",
                "unknown"=>"v2"+sig[2..],
                "wrong-key"=>other,
                _=>sig
            }
        };
        if (mode=="duplicate") headers["webhook-id"]=new[]{id.ToString(),id.ToString()};
        if (mode=="time-twice") headers["webhook-timestamp"]=new[]{time,time};
        if (mode=="sig-twice") headers["webhook-signature"]=new[]{sig,sig};
        if (mode=="no-id") headers.Remove("webhook-id");
        if (mode=="no-time") headers.Remove("webhook-timestamp");
        if (mode=="no-signature") headers.Remove("webhook-signature");
        await using var inbox=new MembershipInbox("Host=127.0.0.1;Port=1;Pooling=false",SubscriptionFixture.Key);
        var raw=Encoding.UTF8.GetBytes(mode=="edited" ? body+" " : body);
        Assert.Equal(valid,inbox.Verify(headers,raw,now,out var actual,out var sent));
        if (!valid) return;
        Assert.Equal(id,actual);
        Assert.Equal(now.AddSeconds(offset),sent);
    }

    [Theory]
    [InlineData("utc",204)]
    [InlineData("offset",204)]
    [InlineData("revoke",204)]
    [InlineData("no-zone",422)]
    [InlineData("wrong-zone",422)]
    [InlineData("precision",422)]
    [InlineData("reference",422)]
    [InlineData("nul-state",422)]
    [InlineData("nul-period",422)]
    [InlineData("empty",422)]
    [InlineData("missing",400)]
    [InlineData("duplicate",400)]
    [InlineData("extra",400)]
    [InlineData("wrong-case",400)]
    [InlineData("null-state",400)]
    [InlineData("overflow",400)]
    public void MembershipPayloadHasOneExplicitUtcPeriod(string mode,int expected)
    {
        var reference=mode=="reference" ? Guid.Empty : Guid.NewGuid();
        var state=mode switch { "revoke"=>"revoked", "nul-state"=>"paid\0", _=>"paid" };
        var cadence=mode switch { "revoke"=>null, "nul-period"=>"monthly\0", _=>"monthly" };
        var end=DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var json=MembershipBody(reference,1,state,mode=="revoke" ? null : end,cadence);
        json=mode switch
        {
            "utc"=>json.Replace("+00:00","Z"),
            "no-zone"=>json.Replace("+00:00",""),
            "wrong-zone"=>json.Replace("+00:00","+03:00"),
            "precision"=>json.Replace("+00:00",".000000001Z"),
            "empty"=>"null",
            "missing"=>json.Replace("\"cadence\":\"monthly\",",""),
            "duplicate"=>json.Insert(1,"\"revision\":1,"),
            "extra"=>json.Insert(1,"\"token\":null,"),
            "wrong-case"=>json.Replace("reference","Reference"),
            "null-state"=>json.Replace("\"paid\"","null"),
            "overflow"=>json.Replace("\"revision\":1","\"revision\":9223372036854775808"),
            _=>json
        };
        var bytes=Encoding.UTF8.GetBytes(json);
        if (expected==400)
        {
            Assert.Throws<JsonException>(()=>MembershipInbox.Parse(bytes,out _));
            return;
        }
        var change=MembershipInbox.Parse(bytes,out var expiry);
        Assert.Equal(expected==204,change!=null);
        if (change==null) return;
        Assert.Equal(reference,change.Reference);
        Assert.Equal(1,change.Revision);
        Assert.Equal(state,change.State);
        Assert.Equal(cadence,change.Cadence);
        Assert.Equal(mode=="revoke" ? null : end,expiry);
    }
}

public sealed partial class CatalogTests
{
    private AccountHost SubscriptionServer(string db) =>
        new(fixture.Connection(db,"test_account"),4,services =>
            services.AddSingleton(_=>new MembershipInbox(fixture.Connection(db,"test_membership"),SubscriptionFixture.Key)));

    private static async Task<Guid> Enroll(NpgsqlConnection admin) =>
        (Guid)(await Scalar(admin,"SELECT membership.enroll(id) FROM accounts.member"))!;

    private static DateTimeOffset PeriodEnd(int days) =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(days).ToUnixTimeSeconds());

    [Theory]
    [InlineData("bad",401)]
    [InlineData("missing-zone",422)]
    [InlineData("precision",422)]
    [InlineData("local",422)]
    [InlineData("encoded",415)]
    [InlineData("chunked",413)]
    [InlineData("edited",401)]
    [InlineData("type",415)]
    [InlineData("large",413)]
    [InlineData("malformed",400)]
    [InlineData("extra",400)]
    [InlineData("repeated",400)]
    [InlineData("unknown",404)]
    [InlineData("past",422)]
    [InlineData("far-month",422)]
    [InlineData("far-year",422)]
    [InlineData("cadence",422)]
    [InlineData("no-date",422)]
    [InlineData("revision",422)]
    [InlineData("state",422)]
    [InlineData("unpaid",409)]
    [InlineData("inconsistent",422)]
    public async Task InvalidMembershipEventsCannotGrantAccess(string fault,int status)
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        using var sender=await host.Client();
        await SignIn(host,member,"851");
        await using var admin=await fixture.Connect(db);
        var reference=await Enroll(admin);
        var days=fault switch { "past"=>-1, "far-month"=>32, "far-year"=>367, _=>28 };
        var now=(DateTime)(await Scalar(admin,"SELECT date_trunc('second',clock_timestamp())"))!;
        var through=new DateTimeOffset(now).AddDays(days).AddHours(12);
        var body=MembershipBody(fault=="unknown" ? Guid.NewGuid() : reference,fault=="revision" ? 0 : 1,
            fault switch { "state"=>"other", "unpaid"=>"past_due", "inconsistent"=>"revoked", _=>"paid" },
            fault=="no-date" ? null : through,fault switch { "far-year"=>"yearly", "cadence"=>"once", _=>"monthly" });
        body=fault switch
        {
            "large" or "chunked"=>new string(' ',2049),
            "missing-zone"=>body.Replace("+00:00",""),
            "precision"=>body.Replace("+00:00",".000000001Z"),
            "local"=>body.Replace("+00:00","+03:00"),
            "malformed"=>"{",
            "extra"=>body.Insert(1,"\"plan\":\"free\","),
            "repeated"=>body.Insert(1,"\"revision\":1,"),
            _=>body
        };
        Assert.Equal(status,await Deliver(sender,Guid.NewGuid(),body,fault));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal("free",(string)(await Request(member,HttpMethod.Get,"membership",200))!["plan"]!);
    }

    [Theory]
    [InlineData("monthly",30)]
    [InlineData("yearly",365)]
    public async Task MembershipUsesOneReceiptAndTheLatestPaidPeriod(string plan,int days)
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var client=await host.Client();
        using var sender=await host.Client();
        await Request(sender,HttpMethod.Get,"membership",401);
        await SignIn(host,client,"852");
        await using var admin=await fixture.Connect(db);
        var reference=await Enroll(admin);
        Assert.Equal(reference,await Enroll(admin));
        var end=PeriodEnd(days);
        var paid=MembershipBody(reference,2,"paid",end,plan);
        var id=Guid.NewGuid();
        var result=await Task.WhenAll(Deliver(sender,id,paid),Deliver(sender,id,paid));
        Assert.All(result,status=>Assert.Equal(204,status));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(409,await Deliver(sender,id,paid+" "));
        Assert.Equal(409,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,2,"revoked",null,null)));
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,1,"revoked",null,null)));
        var status=await Request(client,HttpMethod.Get,"membership",200);
        Assert.Equal("premium",(string)status!["plan"]!);
        Assert.Equal(plan,(string)status["cadence"]!);
        Assert.Equal(end,(DateTimeOffset)status["paidUntil"]!);
        Assert.DoesNotContain(reference.ToString(),status.ToJsonString());
        Assert.DoesNotContain(id.ToString(),status.ToJsonString());
        Assert.Equal(409,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,3,"paid",end.AddDays(-1),plan)));
        foreach (var (version,state) in new[]{ (3,"past_due"), (4,"ending") })
        {
            Assert.Equal(409,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,version,state,end.AddDays(1),plan)));
            Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,version,state,end,plan)));
            var snapshot=await Request(client,HttpMethod.Get,"membership",200);
            Assert.Equal("premium",(string)snapshot!["plan"]!);
            Assert.Equal(state,(string)snapshot["state"]!);
            Assert.Equal(end,(DateTimeOffset)snapshot["paidUntil"]!);
        }
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,5,"revoked",null,null)));
        Assert.Equal(204,await Deliver(sender,id,paid));
        var ended=await Request(client,HttpMethod.Get,"membership",200);
        Assert.Equal("free",(string)ended!["plan"]!);
        Assert.Equal("revoked",(string)ended["state"]!);
        Assert.Null(ended["paidUntil"]);
        Assert.Equal(5L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,6,"paid",end,plan)));
        Assert.Equal("premium",(string)(await Request(client,HttpMethod.Get,"me",200))!["plan"]!);
    }

    [Theory]
    [InlineData("prior-period")]
    [InlineData("stale-reuse")]
    [InlineData("payment-issue")]
    [InlineData("already-ended")]
    public async Task EarlierEventsCannotShortenAnExistingMembership(string scenario)
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var client=await host.Client();
        using var sender=await host.Client();
        await SignIn(host,client,"853");
        await using var admin=await fixture.Connect(db);
        var end=PeriodEnd(28);
        var previous=end;
        if (scenario=="prior-period")
        {
            previous=PeriodEnd(90);
            await Execute(admin,$"UPDATE accounts.member SET premium_until='{previous:O}'");
        }
        var reference=await Enroll(admin);
        var paid=MembershipBody(reference,2,"paid",end,"monthly");
        if (scenario=="prior-period")
        {
            Assert.Equal(409,await Deliver(sender,Guid.NewGuid(),paid));
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        }
        else
        {
            Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),paid));
            if (scenario=="stale-reuse")
            {
                var old=MembershipBody(reference,1,"revoked",null,null);
                var id=Guid.NewGuid();
                Assert.Equal(204,await Deliver(sender,id,old));
                Assert.Equal(204,await Deliver(sender,id,old));
                Assert.Equal(409,await Deliver(sender,id,MembershipBody(reference,3,"revoked",null,null)));
                Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
            }
            else
            {
                previous=PeriodEnd(90);
                await Execute(admin,scenario=="already-ended" ? "UPDATE accounts.member SET premium_until=NULL" :
                    $"UPDATE accounts.member SET premium_until='{previous:O}'");
                Assert.Equal(409,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,3,"past_due",end,"monthly")));
                if (scenario=="already-ended")
                {
                    Assert.Equal("free",(string)(await Request(client,HttpMethod.Get,"membership",200))!["plan"]!);
                    return;
                }
            }
        }
        var snapshot=await Request(client,HttpMethod.Get,"membership",200);
        Assert.Equal(previous,(DateTimeOffset)snapshot!["paidUntil"]!);
        Assert.Equal("premium",(string)snapshot["plan"]!);
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,4,"revoked",null,null)));
        Assert.Equal("free",(string)(await Request(client,HttpMethod.Get,"membership",200))!["plan"]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationStopsPremiumWorkButKeepsTheCollection(bool dispatched)
    {
        var db=await Priced();
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        using var sender=await host.Client();
        var auth=await SignIn(host,member,"854");
        await Request(member,HttpMethod.Put,"collection/s12-pro",204,auth.Token);
        var reference=await Enroll(admin);
        var end=PeriodEnd(28);
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,1,"paid",end,"monthly")));
        await using var alerts=await fixture.Connect(db,"test_alerts");
        await Watch(member,auth.Token,"alternative",null,alternative:"s12-pro");
        Assert.Equal("notified",await Evaluate(alerts));
        Assert.Single(await Inbox(member));
        var job=await CreatedJob(member,auth.Token);
        async Task Revoke()
        {
            Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,2,"revoked",null,null)));
            await Request(member,HttpMethod.Get,$"research/{job}",403);
            await Request(member,HttpMethod.Get,"notifications",403);
            await Request(member,HttpMethod.Get,"watchlist",403);
            Assert.Single((await Request(member,HttpMethod.Get,"collection",200))!.AsArray());
        }
        await using var source=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var model=new SimulatedResearch("valid",Revoke);
        var worker=new ResearchWorker(source,model);
        if (!dispatched) await Revoke();
        Assert.Equal(dispatched ? "stale" : "idle",await worker.RunOnce(Cancel));
        Assert.Equal("idle",await worker.RunOnce(Cancel));
        Assert.Equal(dispatched ? 1 : 0,model.Calls);
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),MembershipBody(reference,3,"paid",end,"monthly")));
        var record=await State(member,job,"Cancelled",dispatched ? "ReconciliationRequired" : "Released");
        Assert.Null(record["report"]);
        Assert.Empty(await Inbox(member));
        Assert.True((bool)Assert.Single((await Request(member,HttpMethod.Get,"watchlist",200))!.AsArray())!["paused"]!);
    }

    [Fact]
    public async Task MembershipDeletionStopsDelayedDeliveriesAndRemovesReceipts()
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        using var sender=await host.Client();
        var auth=await SignIn(host,member,"855");
        await using var admin=await fixture.Connect(db);
        var reference=await Enroll(admin);
        var id=Guid.NewGuid();
        var paid=MembershipBody(reference,1,"paid",PeriodEnd(28),"monthly");
        Assert.Equal(204,await Deliver(sender,id,paid));
        using var second=await host.Client();
        await SignIn(host,second,"856");
        Assert.Equal("none",(string)(await Request(second,HttpMethod.Get,"membership",200))!["state"]!);
        await Request(member,HttpMethod.Delete,"me",204,auth.Token);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.subscription"));
        await Request(member,HttpMethod.Get,"membership",401);
        Assert.Equal(404,await Deliver(sender,id,paid));
        using var again=await host.Client();
        await SignIn(host,again,"855");
        Assert.Equal(404,await Deliver(sender,Guid.NewGuid(),paid));
        Assert.Equal("free",(string)(await Request(again,HttpMethod.Get,"membership",200))!["plan"]!);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.subscription"));
    }

    [Theory]
    [InlineData("test_account")]
    [InlineData("test_membership")]
    [InlineData("test_billing")]
    [InlineData("test_intelligence")]
    [InlineData("test_reader")]
    public async Task OnlyTheDeliveryRoleCanAcceptMembershipChanges(string role)
    {
        var db=await Published();
        await using var login=await fixture.Connect(db,role);
        await Denied("42501",()=>Scalar(login,"SELECT * FROM membership.subscription"));
        await Denied("42501",()=>Scalar(login,"SELECT * FROM membership.receipt"));
        await Denied("42501",()=>Scalar(login,"SELECT membership.enroll(gen_random_uuid())"));
        await Denied("42501",()=>Scalar(login,"UPDATE accounts.member SET premium_until=now()"));
        const string delivery="SELECT membership.apply_event(NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)";
        const string read="SELECT membership.status_for(NULL) IS NULL";
        if (role=="test_membership") Assert.Equal(422,await Scalar(login,delivery));
        else await Denied("42501",()=>Scalar(login,delivery));
        if (role=="test_account") Assert.Equal(true,await Scalar(login,read));
        else await Denied("42501",()=>Scalar(login,read));
        if (role is "test_account" or "test_membership")
            Assert.Equal(false,await Scalar(login,"SELECT has_function_privilege(current_user,'membership.enroll(uuid)','EXECUTE')"));
    }

    [Fact]
    public async Task UnconfiguredMembershipDeliveryHasNoPublicRoute()
    {
        var db=await Published();
        await using var host=new AccountHost(fixture.Connection(db,"test_account"));
        using var client=await host.Client();
        Assert.Equal(404,await Deliver(client,Guid.NewGuid(),"{}"));
        await SignIn(host,client,"857");
        var snapshot=await Request(client,HttpMethod.Get,"membership",200);
        Assert.Equal("none",(string)snapshot!["state"]!);
        Assert.Equal("free",(string)snapshot["plan"]!);
        Assert.Null(snapshot["paidUntil"]);
        Assert.Null(snapshot["cadence"]);
    }

    [Theory]
    [InlineData("signature",401)]
    [InlineData("period",422)]
    [InlineData("erasure",404)]
    public async Task MembershipRechecksTheAccountAndTimeAfterWaiting(string reason,int status)
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        await SignIn(host,member,"858");
        await using var monitor=await fixture.Connect(db);
        var reference=await Enroll(monitor);
        await using var blocker=await fixture.Connect(db);
        await using var writer=await fixture.Connect(db,"test_membership");
        await using var tx=await blocker.BeginTransactionAsync(Cancel);
        await Scalar(blocker,"SELECT id FROM accounts.member FOR UPDATE");
        if (reason=="erasure") await Execute(blocker,"DELETE FROM accounts.member");
        var crossing=(DateTime)(await Scalar(monitor,"SELECT date_trunc('second',clock_timestamp())+interval '2 seconds'"))!;
        var signed=reason=="signature" ? crossing.AddSeconds(-300) : crossing;
        var end=reason=="period" ? crossing : crossing.AddDays(28);
        await using var command=new NpgsqlCommand("""
            SELECT membership.apply_event(gen_random_uuid(),sha256('fixture'::bytea),$1,1,'paid','monthly',$2,$3)
            """,writer);
        command.Parameters.AddWithValue(reference);
        command.Parameters.AddWithValue(end);
        command.Parameters.AddWithValue(signed);
        var result=command.ExecuteScalarAsync(Cancel);
        await WaitForBlock(monitor,blocker,writer);
        if (reason!="erasure")
        {
            await using var timing=new NpgsqlCommand("SELECT query_start<$1 FROM pg_stat_activity WHERE pid=$2",monitor);
            timing.Parameters.AddWithValue(crossing);
            timing.Parameters.AddWithValue(writer.ProcessID);
            Assert.Equal(true,await timing.ExecuteScalarAsync(Cancel));
            await using var delay=new NpgsqlCommand("SELECT pg_sleep(greatest(0,extract(epoch FROM $1::timestamptz-clock_timestamp())+1.1))",monitor);
            delay.Parameters.AddWithValue(crossing);
            await delay.ExecuteNonQueryAsync(Cancel);
        }
        await tx.CommitAsync(Cancel);
        Assert.Equal(status,await result);
        Assert.Equal(0L,await Scalar(monitor,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(0L,await Scalar(monitor,"SELECT count(*) FROM accounts.member WHERE premium_until IS NOT NULL"));
    }

    [Fact]
    public async Task OutOfOrderDeliveryCannotUndoTheLatestRevocation()
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        using var sender=await host.Client();
        await SignIn(host,member,"859");
        await using var admin=await fixture.Connect(db);
        var reference=await Enroll(admin);
        var updates=await Task.WhenAll(
            Deliver(sender,Guid.NewGuid(),MembershipBody(reference,1,"paid",PeriodEnd(28),"monthly")),
            Deliver(sender,Guid.NewGuid(),MembershipBody(reference,2,"revoked",null,null)));
        Assert.All(updates,status=>Assert.Equal(204,status));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(2L,await Scalar(admin,"SELECT revision FROM membership.subscription"));
        var result=await Request(member,HttpMethod.Get,"membership",200);
        Assert.Equal("free",(string)result!["plan"]!);
        Assert.Equal("revoked",(string)result["state"]!);
    }

    [Theory]
    [InlineData("-infinity",503)]
    [InlineData("infinity",503)]
    [InlineData("0001-01-01 00:00:00+00 BC",503)]
    [InlineData("0001-01-01 00:00:00+00",200)]
    [InlineData("9999-12-31 23:59:59.999999+00",200)]
    [InlineData("10000-01-01 00:00:00+00",503)]
    public async Task EarlierMembershipPeriodsUseApiDates(string stamp,int expected)
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        await SignIn(host,member,"869");
        await using var admin=await fixture.Connect(db);
        await using var update=new NpgsqlCommand("UPDATE accounts.member SET premium_until=$1::timestamptz",admin);
        update.Parameters.AddWithValue(stamp);
        Assert.Equal(1,await update.ExecuteNonQueryAsync(Cancel));
        using var response=await member.GetAsync("membership",Cancel);
        Assert.Equal(expected,(int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body=JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        if (expected==200)
            Assert.Equal(0,body.RootElement.GetProperty("paidUntil").GetDateTimeOffset().Offset.Ticks);
        else
            Assert.False(body.RootElement.TryGetProperty("paidUntil",out _));
    }

    [Theory]
    [InlineData("infinity",false)]
    [InlineData("10000-01-01 00:00:00+00",false)]
    [InlineData("9999-12-31 23:59:59.999999+00",true)]
    public async Task EarlierGrantControlsAccessAndUnsentWork(string stamp,bool valid)
    {
        var db=await Priced();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        var auth=await SignIn(host,member,"872");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateResearch);
        await Request(member,HttpMethod.Put,"collection/s12-pro",204,auth.Token);
        var job=await CreatedJob(member,auth.Token);
        await Watch(member,auth.Token,"alternative",null,alternative:"s12-pro");
        await SetEarlierGrant(admin,stamp);
        using var fresh=await host.Client();
        using var login=await host.Login(fresh,"872");
        Assert.Equal(302,(int)login.StatusCode);
        Assert.Single((await Request(fresh,HttpMethod.Get,"collection",200))!.AsArray());
        var me=await Request(fresh,HttpMethod.Get,"me",200);
        var plan=(string)me!["plan"]!;
        await using var workerData=NpgsqlDataSource.Create(fixture.Connection(db,"test_intelligence"));
        var model=new SimulatedResearch("valid");
        var result=await new ResearchWorker(workerData,model).RunOnce(Cancel);
        await using var alerts=await fixture.Connect(db,"test_alerts");
        var watch=await Evaluate(alerts);
        using var next=await SubmitJob(fresh,(string)me["csrfToken"]!,"synthetic-next-job");
        var cost=(string)(await Scalar(admin,$"SELECT status FROM billing.reservation WHERE job_id='{job}'"))!;
        var sent=(long)(await Scalar(admin,"SELECT count(*) FROM billing.reservation WHERE dispatched_at IS NOT NULL"))!;
        var reservations=(long)(await Scalar(admin,"SELECT count(*) FROM billing.reservation"))!;
        var actual=(plan,(int)next.StatusCode,result,model.Calls,cost,sent,reservations,watch);
        Assert.Equal(valid ? ("premium",202,"processed",1,"Settled",1L,2L,"notified")
            : ("free",403,"idle",0,"Released",0L,1L,"idle"),actual);
        if (!valid)
        {
            await Request(fresh,HttpMethod.Get,"notifications",403);
            Assert.Equal(true,await Scalar(admin,"SELECT spent=0 AND observed IS NULL FROM billing.reservation"));
            Assert.Equal(true,await Scalar(admin,"SELECT state='Cancelled' AND report IS NULL FROM research.job"));
            Assert.Equal(true,await Scalar(admin,"SELECT next_at='infinity' AND event_id IS NULL FROM alerts.watch"));
        }
    }

    private static async Task SetEarlierGrant(NpgsqlConnection admin,string stamp)
    {
        await using var change=new NpgsqlCommand("UPDATE accounts.member SET premium_until=$1::timestamptz",admin);
        change.Parameters.AddWithValue(stamp);
        Assert.Equal(1,await change.ExecuteNonQueryAsync(Cancel));
    }

    [Theory]
    [InlineData("infinity")]
    [InlineData("10000-01-01 00:00:00+00")]
    public async Task InvalidEarlierGrantCannotBlockAConfirmedPayment(string stamp)
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        using var sender=await host.Client();
        await SignIn(host,member,"873");
        await using var admin=await fixture.Connect(db);
        var reference=await Enroll(admin);
        await SetEarlierGrant(admin,stamp);
        var end=PeriodEnd(25);
        var change=MembershipBody(reference,1,"paid",end,"monthly");
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),change));
        var current=await Request(member,HttpMethod.Get,"membership",200);
        Assert.Equal(end,(DateTimeOffset)current!["paidUntil"]!);
        Assert.Equal("premium",(string)current["plan"]!);
    }

    [Theory]
    [InlineData("queued",false)]
    [InlineData("queued",true)]
    [InlineData("running",false)]
    [InlineData("running",true)]
    [InlineData("sent",false)]
    [InlineData("sent",true)]
    [InlineData("renewed",false)]
    [InlineData("watch",false)]
    [InlineData("watch",true)]
    public async Task EarlierGrantsAlsoCoverWorkAlreadyOnDisk(string phase,bool valid)
    {
        var db=await SearchCatalog("valid");
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        await SignIn(host,member,"874");
        await using var admin=await fixture.Connect(db);
        await Execute(admin,ActivateLookup);
        if (!valid) await SetEarlierGrant(admin,"infinity");
        // Model rows already present during an upgrade, without relying on a change to the grant.
        if (phase=="watch")
        {
            await Execute(admin,$$"""
                INSERT INTO alerts.watch(member_id,variant_id,identity_key,destination,topic)
                SELECT id,'{{FeedFixture.Id}}',sha256('old'),'{"Market":"DE","ShipTo":"FR","Currency":"EUR"}','restock'
                FROM accounts.member
                """);
            await using var alerts=await fixture.Connect(db,"test_alerts");
            Assert.Equal(valid ? "evaluated" : "idle",await Evaluate(alerts));
            if (!valid)
            {
                Assert.Equal(true,await Scalar(admin,"SELECT next_at<clock_timestamp() FROM alerts.watch"));
                await Execute(admin,"UPDATE accounts.member SET premium_until=clock_timestamp()+interval '1 hour'");
                Assert.Equal(true,await Scalar(admin,"SELECT next_at='infinity' FROM alerts.watch"));
            }
            return;
        }
        bool running=phase is "running" or "sent";
        var id=Guid.NewGuid();
        await Execute(admin,$$"""
            INSERT INTO research.job(id,member_id,operation,request_key,fingerprint,intent,provider,
                state,generation,lease_end)
            SELECT '{{id}}',id,'research',sha256('key'),sha256('body'),
                '{"variantIds":["{{FeedFixture.Id}}"],"lang":"en","topics":["weight"],"deep":true,"identityProof":1}',
                'openrouter','{{(running ? "Running" : "Queued")}}',{{(running ? 1 : 0)}},
                {{(running ? "clock_timestamp()+interval '90 seconds'" : "NULL")}} FROM accounts.member;
            INSERT INTO billing.reservation(job_id,ceiling,dispatched_at)
            VALUES('{{id}}',8000,{{(phase=="sent" ? "clock_timestamp()" : "NULL")}});
            """);
        await using var worker=await fixture.Connect(db,"test_intelligence");
        if (phase=="sent")
        {
            Assert.Equal(true,await Scalar(worker,$"SELECT research.finish('{id}',1,'Failed',7500,NULL)"));
            Assert.Equal(valid ? "Failed" : "Cancelled",await Scalar(admin,"SELECT state FROM research.job"));
            Assert.Equal(true,await Scalar(admin,"SELECT report IS NULL FROM research.job"));
            Assert.Equal(true,await Scalar(admin,"SELECT status='PartiallySettled' AND observed=7500 AND spent=7500 FROM billing.reservation"));
            return;
        }
        if (phase=="renewed")
            await Execute(admin,"UPDATE accounts.member SET premium_until=clock_timestamp()+interval '1 hour'");
        if (running)
        {
            Assert.Equal(valid,await Scalar(worker,$"SELECT research.context('{id}',1) IS NOT NULL"));
            Assert.Equal(valid,await Scalar(worker,$"SELECT research.lookup('{id}',1) IS NOT NULL"));
        }
        else
        {
            Assert.Equal(valid,await Scalar(worker,"SELECT EXISTS(SELECT FROM research.claim('openrouter'))"));
            if (!valid)
            {
                Assert.Equal("Cancelled",await Scalar(admin,"SELECT state FROM research.job"));
                Assert.Equal("Released",await Scalar(admin,"SELECT status FROM billing.reservation"));
            }
        }
        Assert.Equal(true,await Scalar(admin,"SELECT dispatched_at IS NULL FROM billing.reservation"));
    }

    [Fact]
    public async Task DispatchWaitCannotExtendThePaidPeriod()
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        var auth=await SignIn(host,member,"875");
        await using var admin=await fixture.Connect(db);
        await using var monitor=await fixture.Connect(db);
        await using var worker=await fixture.Connect(db,"test_intelligence");
        await Execute(admin,ActivateResearch);
        var job=await CreatedJob(member,auth.Token);
        Assert.Equal(job,await Scalar(worker,"SELECT task FROM research.claim('local')"));
        using var snapshot=JsonDocument.Parse((string)(await Scalar(worker,$"SELECT research.context('{job}',1)::text"))!);
        var evidence=snapshot.RootElement;
        await Execute(admin,"UPDATE accounts.member SET premium_until=clock_timestamp()+interval '2 seconds'");
        await using var tx=await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,"SELECT 1 FROM projection.checkpoint FOR UPDATE");
        var dispatch=Scalar(worker,$"""
            SELECT research.dispatch('{job}',1,{evidence.GetProperty("rights")},{evidence.GetProperty("version")},
                '{evidence.GetProperty("proof")}')
            """);
        await WaitForBlock(monitor,admin,worker);
        Assert.Equal(true,await Scalar(monitor,"SELECT premium_until>clock_timestamp() FROM accounts.member"));
        await Execute(monitor,"SELECT pg_sleep(greatest(0,extract(epoch from premium_until-clock_timestamp()))+0.1) FROM accounts.member");
        await tx.CommitAsync(Cancel);
        Assert.Equal(false,await dispatch);
        Assert.Equal("Cancelled",await Scalar(admin,"SELECT state FROM research.job"));
        Assert.Equal(true,await Scalar(admin,"SELECT status='Released' AND spent=0 AND dispatched_at IS NULL FROM billing.reservation"));
    }

    [Theory]
    [InlineData("monthly",32,-1)]
    [InlineData("monthly",32,1)]
    [InlineData("yearly",367,-1)]
    [InlineData("yearly",367,1)]
    public async Task PaidPeriodUsesElapsedTimeAcrossClockChanges(string cadence,int days,int drift)
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        using var member=await host.Client();
        await SignIn(host,member,"876");
        await using var admin=await fixture.Connect(db);
        var reference=await Enroll(admin);
        var signed=(DateTime)(await Scalar(admin,"SELECT date_trunc('second',clock_timestamp())"))!;
        var through=signed.AddDays(days).AddMinutes(drift*30);
        var id=Guid.NewGuid();

        // Place the next seasonal change about twelve hours ahead, regardless of the run date.
        var change=signed.AddHours(12);
        var day=change.DayOfYear-1;
        var edge=$"{day}/{change.Hour}";
        var other=(day+180)%365;
        var zone=drift<0 ? $"STD0DST,{edge},{other}" : $"STD0DST,{other},{edge}";
        await using var writer=await fixture.Connect(db,"test_membership");
        foreach (var region in new[] { "UTC",zone })
        {
            await using var tx=await writer.BeginTransactionAsync(Cancel);
            await Execute(writer,$"SET LOCAL TIME ZONE '{region}'");
            await using var bound=new NpgsqlCommand("SELECT $1::timestamptz+make_interval(days=>$2)",writer);
            bound.Parameters.AddWithValue(signed);
            bound.Parameters.AddWithValue(days);
            Assert.Equal(signed.AddDays(days).AddHours(region=="UTC" ? 0 : drift),await bound.ExecuteScalarAsync(Cancel));

            await using var delivery=new NpgsqlCommand("""
                SELECT membership.apply_event($1,sha256('fixture'::bytea),$2,1,'paid',$3,$4,$5)
                """,writer);
            delivery.Parameters.AddWithValue(id);
            delivery.Parameters.AddWithValue(reference);
            delivery.Parameters.AddWithValue(cadence);
            delivery.Parameters.AddWithValue(through);
            delivery.Parameters.AddWithValue(signed);
            Assert.Equal(drift<0 ? 204 : 422,await delivery.ExecuteScalarAsync(Cancel));
            if (region=="UTC") await tx.RollbackAsync(Cancel);
            else await tx.CommitAsync(Cancel);
        }
        Assert.Equal(drift<0 ? 1L : 0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(drift<0 ? through : (object)DBNull.Value,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
    }
}
