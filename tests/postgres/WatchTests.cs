using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Npgsql;
using Xunit;
using static Catalog.Publication.PostgresPublisher;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static readonly Destination France = new("DE", "FR", "EUR");
    private const string Premium = "UPDATE accounts.member SET premium_until=now()+interval '1 hour'";
    private const string DueWatches = "UPDATE alerts.watch SET next_at=now() WHERE isfinite(next_at)";

    private async Task<string> Priced()
    {
        var db = await Published();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        var revision = await ChangeGrantAsync(rights, "demo", new(2, FeedRights | Usage.Notify, Now.AddDays(1)), Cancel);
        Assert.True(await PublishAsync(writer, Seed with
        {
            PublicationVersion = Seed.PublicationVersion+1, RightsVersion = revision, History = [],
            Listings = [.. Seed.Listings.Select(l => l with { GrantVersion = 2 })]
        }, Cancel));
        return db;
    }

    private static async Task<Guid> Watch(HttpClient client, string csrf, string topic = "price", decimal? maximum = 515,
        string? seller = null, string? alternative = null, Destination? destination = null,
        string variant = "ananda-stealth", int status = 201)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "watchlist") {
            Content = JsonContent.Create(new { variantId = variant, topic, maximum, seller, alternative,
                destination = destination ?? France }) };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return status >= 400 ? Guid.Empty : (Guid)(await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
    }

    private static async Task<JsonArray> Inbox(HttpClient client) =>
        (await Request(client, HttpMethod.Get, "notifications", 200))!.AsArray();

    private static async Task<string> Evaluate(NpgsqlConnection worker) =>
        (string)(await Scalar(worker, "SELECT alerts.process_next()"))!;

    [Theory]
    [InlineData("ananda-stealth")]
    [InlineData("s12-pro")]
    public async Task ChangedProductIdentityRequiresANewWatchConfirmation(string changed)
    {
        var db = await Priced();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"731");
        await using var admin = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await Execute(admin, Premium);
        var id = await Watch(client,auth.Token,"alternative",null,alternative:"s12-pro");
        Assert.Equal("notified",await Evaluate(worker));
        var original = (Guid)Assert.Single(await Inbox(client))!["id"]!;
        await Execute(admin,$$"""
            UPDATE projection.variant SET body=jsonb_set(body,'{Model}','"A different model"')
                WHERE id='{{changed}}';
            {{DueWatches}}
            """);
        Assert.Empty(await Inbox(client));
        Assert.Equal("evaluated",await Evaluate(worker));
        Assert.True((bool)Assert.Single((await Request(client,HttpMethod.Get,"watchlist",200))!.AsArray())!["paused"]!);
        Assert.Equal(id,await Watch(client,auth.Token,"alternative",null,alternative:"s12-pro",status:200));
        Assert.Equal("notified",await Evaluate(worker));
        Assert.NotEqual(original,(Guid)Assert.Single(await Inbox(client))!["id"]!);
    }

    [Fact]
    public async Task WatchLimitAllowsEditsButSerializesTheLastSlot()
    {
        var db = await Priced();
        await using var admin = await fixture.Connect(db);
        await using var first = await fixture.Connect(db,"test_account");
        await using var second = await fixture.Connect(db,"test_account");
        await Execute(admin,"SELECT accounts.sign_in(sha256('listener'),sha256('slot'))");
        await Execute(admin,Premium);
        const string enter = "SELECT accounts.enter_session(sha256('slot'))";
        const string save = """
            SELECT code FROM alerts.save(sha256('slot'),'s12-pro','price',
                '{"Market":"DE","ShipTo":"FR","Currency":"EUR"}','shop100',NULL,140)
            """;
        await using var a = await first.BeginTransactionAsync(Cancel);
        await using var b = await second.BeginTransactionAsync(Cancel);
        Assert.Equal(true,await Scalar(first,enter));
        Assert.Equal(true,await Scalar(second,enter));
        var bulk = save.Replace("'shop100'","'shop'||n").Replace("alerts.save", "generate_series(1,99) n, LATERAL alerts.save");
        Assert.Equal(99L,await Scalar(first,$"SELECT count(*) FROM ({bulk}) t WHERE code=201"));
        Assert.Equal(201,await Scalar(first,save));
        var pending = Scalar(second,save.Replace("shop100","other"));
        await WaitForBlock(admin,first,second);
        await a.CommitAsync(Cancel);
        Assert.Equal(429,await pending);
        Assert.Equal(200,await Scalar(second,save.Replace("140","130.0001")));
        await b.CommitAsync(Cancel);
        Assert.Equal(100L,await Scalar(admin,"SELECT count(*) FROM alerts.watch"));
        Assert.Equal(130.0001m,await Scalar(admin,"SELECT maximum FROM alerts.watch WHERE seller='shop100'"));
    }

    [Fact]
    public async Task PrivateWatchesRequirePremiumAndExplicitConsent()
    {
        var db = await Priced();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        using var other = await host.Client();
        await using var admin = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await using var account = await fixture.Connect(db,"test_account");
        foreach (var connection in new[] { worker, account })
            await Denied("42501", () => Execute(connection, "SELECT * FROM alerts.watch"));
        await Denied("42501", () => Execute(account, "SELECT alerts.process_next()"));
        await Denied("42501", () => Execute(worker, "SELECT alerts.list_items(sha256('other'),true)"));
        await Request(client, HttpMethod.Get, "notifications", 401);
        var (csrf, _) = await SignIn(host,client,"721");
        var peer = await SignIn(host,other,"722");
        await Request(client, HttpMethod.Get, "watchlist", 403);
        await Request(client, HttpMethod.Get, "notifications", 403);
        await Execute(admin, Premium);
        await Watch(client, peer.Token, status: 403);
        await Watch(client, csrf, maximum: null, status: 422);
        await Watch(client, csrf, maximum: -1, status: 422);
        await Watch(client, csrf, variant: "missing", status: 404);
        await Watch(client, csrf, alternative: "s12-pro", status: 422);
        await Watch(client, csrf, "other", null, status: 422);
        await Watch(client, csrf, destination: new("de", "FR", "EUR"), status: 422);
        var id = await Watch(client,csrf);
        Assert.Equal(id, await Watch(client,csrf,status: 200));
        Assert.Empty((await Request(other,HttpMethod.Get,"watchlist",200))!.AsArray());
        Assert.Single((await Request(client,HttpMethod.Get,"watchlist",200))!.AsArray());
        await Request(other,HttpMethod.Delete,"watchlist/"+id,404,peer.Token);
        var secondId = await Watch(other, peer.Token);
        Assert.NotEqual(id, secondId);
        await Request(other, HttpMethod.Delete, "watchlist/"+secondId, 204, peer.Token);
        using (var child = new WorkerProcess("notify", fixture.Connection(db,"test_alerts"),true))
        {
            Assert.Equal("notified",await child.Output());
            await child.Completed();
        }
        var alert = Assert.Single(await Inbox(client))!;
        Assert.Equal(515m, (decimal)alert["details"]!["total"]!);
        Assert.False((bool)alert["read"]!);
        Assert.Empty(await Inbox(other));
        string path = "notifications/"+(string)alert["id"]!+"/read";
        await Request(other,HttpMethod.Put,path,404,peer.Token);
        await Request(client,HttpMethod.Put,path,403);
        await Request(client,HttpMethod.Put,path,204,csrf);
        Assert.True((bool)Assert.Single(await Inbox(client))!["read"]!);
        await Request(client,HttpMethod.Delete,"watchlist/"+id,204,csrf);
        Assert.Empty(await Inbox(client));
        Assert.Equal("idle",await Evaluate(worker));
        await Watch(client,csrf);
        await Request(client,HttpMethod.Delete,"me",204,csrf);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM alerts.watch"));
    }

    [Fact]
    public async Task OneWatchTransitionSurvivesConcurrentWorkersAndStopsAtRevocation()
    {
        var db = await Priced();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"723");
        await using var admin = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await using var second = await fixture.Connect(db,"test_alerts");
        await using var rights = await fixture.Connect(db,"test_rights");
        await Execute(admin, Premium);
        var id = await Watch(client,auth.Token);
        var outcome = await Task.WhenAll(Evaluate(worker),Evaluate(second));
        Assert.Single(outcome, value => value == "notified");
        Assert.Single(outcome, value => value == "idle");
        var first = (Guid)Assert.Single(await Inbox(client))!["id"]!;
        await Execute(admin, DueWatches);
        Assert.Equal("evaluated",await Evaluate(worker));
        Assert.Equal(first,(Guid)Assert.Single(await Inbox(client))!["id"]!);
        Assert.Equal(id,await Watch(client,auth.Token,maximum:514.99m,status:200));
        Assert.Equal("evaluated", await Evaluate(worker));
        Assert.Empty(await Inbox(client));
        Assert.Equal(id,await Watch(client,auth.Token,status:200));
        Assert.Equal("notified",await Evaluate(worker));
        var current = (Guid)Assert.Single(await Inbox(client))!["id"]!;
        Assert.NotEqual(first,current);
        await ChangeGrantAsync(rights,"demo",new(3,FeedRights,Now.AddDays(1)),Cancel);
        Assert.Empty(await Inbox(client));
        await Request(client,HttpMethod.Put,$"notifications/{current}/read",404,auth.Token);
        await Execute(admin, DueWatches);
        Assert.Equal("evaluated",await Evaluate(worker));
        Assert.Empty(await Inbox(client));
    }

    [Fact]
    public async Task MissingStockAndIncompleteTotalsCannotTriggerAlerts()
    {
        var db = await Priced();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"724");
        await using var admin = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await Execute(admin, Premium);
        await Watch(client,auth.Token,"restock",null);
        Assert.Equal("evaluated",await Evaluate(worker));
        async Task UpdateStock(string stock)
        {
            await Execute(admin, $$"""
                UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Stock}','{{stock}}'::jsonb)
                    WHERE variant_id='ananda-stealth' AND destination->>'ShipTo'='FR' AND NOT history;
                {{DueWatches}}
                """);
        }
        await UpdateStock("0");
        Assert.Equal("evaluated",await Evaluate(worker));
        await UpdateStock("null");
        Assert.Equal("evaluated",await Evaluate(worker));
        await UpdateStock("1");
        Assert.Equal("evaluated",await Evaluate(worker));
        Assert.Empty(await Inbox(client));
        await UpdateStock("0");
        Assert.Equal("evaluated",await Evaluate(worker));
        await UpdateStock("1");
        Assert.Equal("notified",await Evaluate(worker));
        var first = (Guid)Assert.Single(await Inbox(client))!["id"]!;
        await UpdateStock("0");
        Assert.Equal("evaluated",await Evaluate(worker));
        await UpdateStock("2");
        Assert.Equal("notified",await Evaluate(worker));
        Assert.NotEqual(first,(Guid)Assert.Single(await Inbox(client))!["id"]!);
        await Watch(client,auth.Token,seller:"other");
        await Watch(client,auth.Token,destination:new("DE","TR","EUR"));
        await Watch(client,auth.Token,destination:new("DE","FR","USD"));
        await Watch(client,auth.Token,"alternative",null,alternative:"s12-pro");
        for (int i=0;i<4;i++) await Evaluate(worker);
        var all=await Inbox(client);
        Assert.Equal(2,all.Count);
        var cheaper=Assert.Single(all,x=>(string)x!["topic"]! == "alternative");
        Assert.Equal(135m,(decimal)cheaper!["details"]!["alternativeTotal"]!);
        await Execute(admin,"""
            UPDATE projection.listing SET body=jsonb_set(body,'{Quote,Tax}','null')
            WHERE variant_id='ananda-stealth' AND NOT history
            """);
        await Watch(client,auth.Token);
        Assert.Equal("evaluated",await Evaluate(worker));
        Assert.Empty(await Inbox(client));
    }

    [Fact]
    public async Task ChangedAlternativeSourceProducesOneFreshNotification()
    {
        var db = await Priced();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"727");
        await using var admin = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await using var rights = await fixture.Connect(db, "test_rights");
        await Execute(admin, Premium);
        await Watch(client,auth.Token,"alternative",null,alternative:"s12-pro");
        Assert.Equal("notified",await Evaluate(worker));
        var first = (Guid)Assert.Single(await Inbox(client))!["id"]!;
        await ChangeGrantAsync(rights,"second",new(2,FeedRights | Usage.Notify,Now.AddDays(1)),Cancel);
        await Execute(admin,"""
            INSERT INTO projection.listing
            SELECT 'second',2,variant_id,destination,observed_at,false,
                jsonb_set(jsonb_set(body,'{Source}','"second"'),'{Quote,Price}','50')
            FROM projection.listing WHERE variant_id='s12-pro' AND NOT history;
            """);
        Assert.Empty(await Inbox(client));
        await Execute(admin,DueWatches);
        Assert.Equal("notified",await Evaluate(worker));
        var fresh = Assert.Single(await Inbox(client))!;
        Assert.NotEqual(first,(Guid)fresh["id"]!);
        Assert.Equal("second",(string)fresh["details"]!["alternativeSource"]!);
        await Execute(admin,DueWatches);
        Assert.Equal("evaluated",await Evaluate(worker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedWatchRechecksSessionAfterWaiting(bool remove)
    {
        var db = await Priced();
        await using var admin = await fixture.Connect(db);
        await using var monitor = await fixture.Connect(db);
        await using var account = await fixture.Connect(db,"test_account");
        await Execute(admin,"SELECT accounts.sign_in(sha256('watcher'),sha256('watch-session'))");
        await Execute(admin,Premium);
        await using var tx = await account.BeginTransactionAsync(Cancel);
        Assert.Equal(true,await Scalar(account,"SELECT accounts.enter_session(sha256('watch-session'))"));
        const string save = """
            SELECT saved FROM alerts.save(sha256('watch-session'),'s12-pro','price',
                '{"Market":"DE","ShipTo":"FR","Currency":"EUR"}',NULL,NULL,140)
            """;
        var id = (Guid)(await Scalar(account, save))!;
        await tx.CommitAsync(Cancel);
        await using var second = await account.BeginTransactionAsync(Cancel);
        Assert.Equal(true,await Scalar(account,"SELECT accounts.enter_session(sha256('watch-session'))"));
        await using var blocked = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,"SELECT * FROM alerts.watch FOR UPDATE");
        var action = Scalar(account,remove
            ? $"SELECT alerts.modify(sha256('watch-session'),'{id}',false)"
            : save.Replace("SELECT saved","SELECT code").Replace("140","145"));
        await WaitForBlock(monitor,admin,account);
        await Execute(monitor,"UPDATE accounts.session SET expires_at=clock_timestamp()");
        await blocked.CommitAsync(Cancel);
        Assert.Equal(403,await action);
        await second.CommitAsync(Cancel);
        Assert.Equal(140m,await Scalar(admin,"SELECT maximum FROM alerts.watch"));
    }

    [Fact]
    public async Task CancellingAWatchRemovesTheResultOfAnInFlightWorker()
    {
        var db = await Priced();
        await using var admin = await fixture.Connect(db);
        await using var monitor = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await using var account = await fixture.Connect(db,"test_account");
        await Execute(admin,"SELECT accounts.sign_in(sha256('watcher'),sha256('watch-session'))");
        await Execute(admin,Premium);
        const string enter = "SELECT accounts.enter_session(sha256('watch-session'))";
        await using var tx = await account.BeginTransactionAsync(Cancel);
        Assert.Equal(true,await Scalar(account,enter));
        var id = (Guid)(await Scalar(account,"""
            SELECT saved FROM alerts.save(sha256('watch-session'),'s12-pro','price',
                '{"Market":"DE","ShipTo":"FR","Currency":"EUR"}',NULL,NULL,140)
            """))!;
        await tx.CommitAsync(Cancel);
        await using var block = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,"SELECT * FROM projection.checkpoint FOR UPDATE");
        var evaluate = Evaluate(worker);
        await WaitForBlock(monitor,admin,worker);
        await using var operation = await account.BeginTransactionAsync(Cancel);
        Assert.Equal(true,await Scalar(account,enter));
        var remove = Scalar(account,$"SELECT alerts.modify(sha256('watch-session'),'{id}',false)");
        await WaitForBlock(monitor,worker,account);
        await block.CommitAsync(Cancel);
        Assert.Equal("notified",await evaluate);
        Assert.Equal(204,await remove);
        await operation.CommitAsync(Cancel);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM alerts.watch"));
        Assert.Equal("idle",await Evaluate(worker));
    }

    [Fact]
    public async Task PremiumLossStopsPendingAndDeliveredNotices()
    {
        var db = await Priced();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"725");
        await using var admin = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await Execute(admin, Premium);
        await Watch(client,auth.Token);
        Assert.Equal("notified",await Evaluate(worker));
        Assert.Single(await Inbox(client));
        await Execute(admin, DueWatches);
        await using (var tx = await admin.BeginTransactionAsync(Cancel))
        {
            await Execute(admin,"UPDATE accounts.member SET premium_until=now()");
            Assert.Equal("idle",await Evaluate(worker));
            await tx.CommitAsync(Cancel);
        }
        await Request(client,HttpMethod.Get,"notifications",403);
        await Execute(admin, Premium);
        Assert.Empty(await Inbox(client));
        var paused = Assert.Single((await Request(client,HttpMethod.Get,"watchlist",200))!.AsArray());
        Assert.True((bool)paused!["paused"]!);
        Assert.Equal("idle",await Evaluate(worker));
        await Watch(client,auth.Token,status:200);
        Assert.False((bool)Assert.Single((await Request(client,HttpMethod.Get,"watchlist",200))!.AsArray())!["paused"]!);
        await using var monitor = await fixture.Connect(db);
        await using (var tx = await admin.BeginTransactionAsync(Cancel))
        {
            await Execute(admin,"SELECT * FROM projection.checkpoint FOR UPDATE");
            var pending = Evaluate(worker);
            await WaitForBlock(monitor,admin,worker);
            await Execute(admin,"UPDATE rights.source SET expires_at=now() WHERE source='demo'");
            await tx.CommitAsync(Cancel);
            Assert.Equal("evaluated",await pending);
        }
        Assert.Empty(await Inbox(client));
    }

    [Fact]
    public async Task ReviewedUpdatesUseTwoExactDocumentsAndTheDestination()
    {
        var db = await Published();
        await using var feeds = new RefreshDb(fixture,db);
        var mask = FeedRights | Usage.Notify;
        await feeds.Register("maker",true,rights:mask);
        await feeds.Register("shop",false,rights:mask);
        await feeds.Import("maker",FeedFixture.List(FeedTime,null));
        await feeds.Import("shop",FeedFixture.List(FeedTime));
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"726");
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db,"test_rights");
        await using var worker = await fixture.Connect(db,"test_alerts");
        await Execute(admin, Premium);
        var topics = new[] { "launch","update","issue","firmware","promotion-start","promotion-end" };
        foreach (var topic in topics)
        {
            await Watch(client,auth.Token,topic,null,variant: FeedFixture.Id);
            await Watch(client,auth.Token,topic,null,destination:new("DE","TR","EUR"),variant: FeedFixture.Id);
        }
        string Approval(string kind, bool correct) => $"""
            SELECT rights.approve_notice('{FeedFixture.Id}','{kind}','maker','shop',
                sha256('{(correct ? "maker" : "shop")}-{kind}'),sha256('shop-{kind}'),
                date_trunc('day',now())-interval '1 day',now()+interval '1 hour')
            """;
        await Denied("42501",()=>Execute(worker,Approval("update",true)));
        await using var publisher = await fixture.Connect(db,"test_projection");
        foreach (string topic in topics)
        {
            foreach (var source in new[] { "maker", "shop" })
            {
                Assert.Equal(false,await Scalar(rights,Approval(topic,true)));
                Assert.Equal(true,await Scalar(publisher,$"""
                    SELECT projection.record_receipt('{FeedFixture.Id}','{topic}','{source}',1,
                        sha256('{source}-{topic}'),now()+interval '2 hours')
                    """));
            }
            Assert.Equal(false,await Scalar(rights,Approval(topic,false)));
            Assert.Equal(true,await Scalar(rights,Approval(topic,true)));
            Assert.Equal(false,await Scalar(rights,Approval(topic,true)));
        }
        Assert.Equal(false,await Scalar(rights,Approval("firmware",true)
            .Replace("maker-firmware","maker-issue").Replace("shop-firmware","shop-issue")));
        for (int i=0;i<topics.Length*2;i++) await Evaluate(worker);
        var alerts = await Inbox(client);
        Assert.Equal(topics.Order(),alerts.Select(x=>(string)x!["topic"]!).Order());
        Assert.All(alerts, item=>Assert.Equal("FR",(string)item!["destination"]!["shipTo"]!));
        var ids = alerts.Select(x=>(Guid)x!["id"]!).Order().ToArray();
        await Execute(admin,DueWatches);
        for (int i=0;i<topics.Length*2;i++) Assert.Equal("evaluated",await Evaluate(worker));
        Assert.Equal(ids,(await Inbox(client)).Select(x=>(Guid)x!["id"]!).Order());
        await Execute(admin,"""
            INSERT INTO alerts.notice(variant_id,topic,maker,merchant,maker_version,merchant_version,
                maker_digest,merchant_digest,starts_at,ends_at)
            SELECT variant_id,topic,maker,merchant,maker_version,merchant_version,
                maker_digest,merchant_digest,now()-interval '2 minutes',now()+interval '1 hour'
            FROM alerts.notice WHERE topic='firmware';
            UPDATE alerts.watch SET next_at=now() WHERE topic='firmware' AND destination->>'ShipTo'='FR'
            """);
        Assert.Equal("notified",await Evaluate(worker));
        await Execute(admin,"""
            UPDATE alerts.notice SET ends_at=clock_timestamp()-interval '1 minute'
                WHERE topic='firmware' AND starts_at>now()-interval '5 minutes';
            UPDATE alerts.watch SET next_at=now() WHERE topic='firmware' AND destination->>'ShipTo'='FR'
            """);
        Assert.Equal("evaluated",await Evaluate(worker));
        await Execute(admin,"UPDATE accounts.member SET premium_until=NULL");
        await Execute(admin,Premium);
        await Watch(client,auth.Token,"issue",null,variant:FeedFixture.Id,status:200);
        Assert.Equal("evaluated",await Evaluate(worker));
        Assert.Empty(await Inbox(client));
        await Watch(client,auth.Token,"launch",null,variant:FeedFixture.Id,status:200);
        Assert.Equal("evaluated",await Evaluate(worker));
        await Execute(admin,"""
            INSERT INTO alerts.notice(variant_id,topic,maker,merchant,maker_version,merchant_version,
                maker_digest,merchant_digest,starts_at,ends_at)
            SELECT variant_id,topic,maker,merchant,maker_version,merchant_version,
                maker_digest,merchant_digest,now()-interval '2 minutes',now()+interval '1 hour'
            FROM alerts.notice WHERE topic='launch';
            UPDATE alerts.watch SET next_at=now() WHERE topic='launch' AND destination->>'ShipTo'='FR'
            """);
        Assert.Equal("notified",await Evaluate(worker));
        Assert.Single(await Inbox(client));
        await ChangeGrantAsync(rights,"shop",new(2,FeedRights,Now.AddDays(1)),Cancel);
        Assert.Empty(await Inbox(client));
    }

    [Theory]
    [InlineData(0,"notified")]
    [InlineData(31,"evaluated")]
    public async Task PriceAlertsUseTheObservationTimeOfEachSample(int minutes, string outcome)
    {
        var sample = new CatalogTests(fixture, Now.AddMinutes(-minutes));
        var db = await sample.Priced();
        await using var host = new AccountHost(fixture.Connection(db,"test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host,client,"731");
        await using var admin = await fixture.Connect(db);
        await using var worker = await fixture.Connect(db,"test_alerts");
        await Execute(admin, Premium);
        await Watch(client,auth.Token,"alternative",null,alternative:"s12-pro");
        Assert.Equal(outcome,await Evaluate(worker));
        if (outcome == "notified") Assert.Single(await Inbox(client));
        else Assert.Empty(await Inbox(client));
    }
}
