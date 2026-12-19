using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Catalog.Accounts;
using Microsoft.AspNetCore.Http;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private sealed class Sale : IDisposable
    {
        internal readonly Guid Reference;
        internal readonly Guid Member;
        internal readonly Guid Price = Guid.NewGuid();
        internal readonly Guid Next = Guid.NewGuid();
        internal readonly Guid Plan = Guid.NewGuid();
        internal readonly PaymentReference Payment = new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            Guid.NewGuid(),Guid.NewGuid(),100,"XTS");
        internal readonly byte[] LedgerKey = RandomNumberGenerator.GetBytes(32);
        internal readonly byte[] PeriodKey = RandomNumberGenerator.GetBytes(32);
        internal readonly PaymentInbox Inbox;
        internal readonly DateTimeOffset End = PeriodEnd(28);

        private Sale(Guid member, Guid reference)
        {
            Member=member;
            Reference=reference;
            Inbox=new PaymentInbox(LedgerKey,PeriodKey);
        }

        internal static async Task<Sale> Create(NpgsqlConnection admin,bool open=true,string cadence="monthly")
        {
            await Execute(admin,"INSERT INTO accounts.member(google_key) SELECT sha256('fixture') WHERE NOT EXISTS (SELECT FROM accounts.member)");
            var sale=new Sale((Guid)(await Scalar(admin,"SELECT id FROM accounts.member"))!,await Enroll(admin));
            var p=sale.Payment;
            await Execute(admin,$"""
                INSERT INTO payments.plan VALUES ('{sale.Plan}','{cadence}');
                INSERT INTO payments.price VALUES
                    ('{sale.Price}','{sale.Plan}','{p.Provider}','XX','{p.Currency}',{p.Minor},1),
                    ('{sale.Next}','{sale.Plan}','{p.Provider}','XX','{p.Currency}',{p.Minor+1},2);
                INSERT INTO payments.binding(reference,provider,customer,subscription)
                    VALUES ('{sale.Reference}','{p.Provider}','{p.Customer}','{p.Subscription}');
                """);
            if (open) await Execute(admin,$"INSERT INTO payments.sale VALUES ('{sale.Price}')");
            return sale;
        }

        internal string Reserve(Guid? operation=null,Guid? member=null,Guid? price=null,string market="XX") =>
            $"SELECT payments.reserve('{member??Member}','{Reference}','{Payment.Provider}','{Payment.Customer}'," +
            $"'{Payment.Subscription}','{operation??Payment.Operation}','{price??Price}','{market}')";

        internal SubscriptionSnapshot Snapshot(long revision=1,string state="paid") =>
            new(Payment,new MembershipEvent(Reference,revision,state,state=="revoked"?null:"monthly",
                state=="revoked"?null:End.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture)));

        internal Task<int> Event(NpgsqlConnection connection, string action="captured", Guid? id=null,
            PaymentReference? value=null, Guid? refund=null) =>
            Send(connection,new PaymentChange(value??Payment,action,refund),id);

        internal Task<int> Send(NpgsqlConnection connection, object data, Guid? id=null, string fault="",long? signedAt=null)
        {
            bool snapshot=data is SubscriptionSnapshot;
            var token=(id??Guid.NewGuid()).ToString();
            var time=(signedAt??DateTimeOffset.UtcNow.AddMinutes(fault=="expired"?-10:0)
                .ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture);
            var body=JsonSerializer.Serialize(data,MembershipInbox.Protocol);
            var key=snapshot ^ (fault=="swapped") ? PeriodKey : LedgerKey;
            var headers=new HeaderDictionary {
                ["webhook-id"]=token, ["webhook-timestamp"]=time,
                ["webhook-signature"]=SubscriptionFixture.Sign(token,time,body,key)
            };
            if (fault=="missing") headers.Remove("webhook-signature");
            if (fault=="edited") body+=" ";
            var bytes=Encoding.UTF8.GetBytes(body);
            if (data is DisputeNotice) return Inbox.Dispute(connection,headers,bytes,Cancel);
            return snapshot ? Inbox.Reconcile(connection,headers,bytes,Cancel)
                : Inbox.Record(connection,headers,bytes,Cancel);
        }

        public void Dispose() => Inbox.Dispose();
    }

    private async Task<NpgsqlConnection> MoneyConnection(string db,bool settlement=false)
    {
        var connection=await fixture.Connect(db);
        await Execute(connection,settlement ? "SET ROLE catalog_settlement" : "SET ROLE catalog_payments");
        return connection;
    }

    [Theory]
    [InlineData("monthly","yearly")]
    [InlineData("yearly","monthly")]
    [InlineData("monthly",null)]
    public async Task SignedPeriodMustMatchTheReservedPrice(string actual,string? received)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin,cadence:actual);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        var snapshot=sale.Snapshot();
        Assert.Equal(409,await sale.Send(periods,snapshot with { Period=snapshot.Period with { Cadence=received } }));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal(204,await sale.Send(periods,snapshot with { Period=snapshot.Period with { Cadence=actual } }));
        Assert.Equal(actual,await Scalar(admin,"SELECT cadence FROM membership.subscription"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyANewPurchaseCanRestoreRevokedAccess(bool fromInbox)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        if (fromInbox)
        {
            await using var host=SubscriptionServer(db);
            using var client=await host.Client();
            Assert.Equal(204,await SubscriptionFixture.Deliver(client,Guid.NewGuid(),
                SubscriptionFixture.MembershipBody(sale.Reference,2,"revoked",null,null)));
        }
        else Assert.Equal(204,await sale.Send(periods,sale.Snapshot(2,"revoked")));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot(3)));
        Assert.Equal(2L,await Scalar(admin,"SELECT revision FROM membership.subscription"));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        var next=sale.Payment with { Operation=Guid.NewGuid(), Transaction=Guid.NewGuid() };
        Assert.Equal(201,await Scalar(ledger,sale.Reserve(next.Operation)));
        Assert.Equal(204,await sale.Event(ledger,value:next));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(4) with { Payment=next }));
        Assert.Equal(sale.End.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstCaptureSurvivesConcurrentErasure(bool eraseFirst)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        await using var monitor=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var second=(Guid)(await Scalar(admin,"INSERT INTO accounts.member(google_key) VALUES(sha256('control')) RETURNING id"))!;
        var key=Guid.NewGuid();
        var sql=$"DELETE FROM accounts.member WHERE id='{sale.Member}'";
        var first=eraseFirst ? admin : ledger;
        await using (var tx=await first.BeginTransactionAsync(Cancel))
        {
            if (eraseFirst) await Execute(admin,sql);
            else Assert.Equal(204,await sale.Event(ledger,id:key));
            if (eraseFirst) Assert.Equal(204,await sale.Event(ledger,id:key));
            else await Execute(admin,sql);
            Assert.Equal(eraseFirst ? 1L : 0L,await Scalar(monitor,"SELECT count(*) FROM payments.delivery"));
            Assert.Equal(!eraseFirst,await Scalar(monitor,"SELECT reference IS NULL FROM payments.binding"));
            await tx.CommitAsync(Cancel);
        }
        Assert.Equal(204,await sale.Event(ledger,id:key));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal("captured",await Scalar(admin,"SELECT state FROM payments.purchase"));
        Assert.Equal(true,await Scalar(admin,"SELECT reference IS NULL FROM payments.binding"));
        Assert.Equal(second,await Scalar(admin,"SELECT id FROM accounts.member WHERE premium_until IS NULL"));
    }

    [Fact]
    public async Task DisabledSalesCannotCreateOrdersOrChangePrivateAccess()
    {
        var db=await Published();
        await using var host=SubscriptionServer(db);
        Assert.True(await host.TryStart());
        using var client=await host.Client();
        await Request(client,HttpMethod.Get,"membership/sales",401);
        var signIn=await SignIn(host,client,"852");
        var sales=await Request(client,HttpMethod.Get,"membership/sales",200);
        Assert.False((bool)sales!["available"]!);
        Assert.Empty(sales["prices"]!.AsArray());
        Assert.Equal(2,sales.AsObject().Count);
        await using var admin=await fixture.Connect(db);
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.price"));
        using var sale=await Sale.Create(admin,false);
        await using var ledger=await MoneyConnection(db);
        Assert.Equal(403,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.purchase"));
        await Request(client,HttpMethod.Put,"collection/he1000se",204,signIn.Token);
        Assert.Equal(204,await SubscriptionFixture.Deliver(client,Guid.NewGuid(),
            SubscriptionFixture.MembershipBody(sale.Reference,1,"paid",sale.End,"monthly")));
        Assert.Equal("premium",(string)(await Request(client,HttpMethod.Get,"membership",200))!["plan"]!);
        Assert.Equal(204,await SubscriptionFixture.Deliver(client,Guid.NewGuid(),
            SubscriptionFixture.MembershipBody(sale.Reference,2,"revoked",null,null)));
        Assert.Equal("free",(string)(await Request(client,HttpMethod.Get,"membership",200))!["plan"]!);
        Assert.Single((await Request(client,HttpMethod.Get,"collection",200))!.AsArray());
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("swapped")]
    [InlineData("expired")]
    [InlineData("missing")]
    public async Task OnlySignedDeliveriesCanChangeMoneyOrAccess(string fault)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(401,await sale.Send(ledger,new PaymentChange(sale.Payment,"captured",null),fault:fault));
        Assert.Equal("pending",await Scalar(admin,"SELECT state FROM payments.purchase"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(401,await sale.Send(periods,sale.Snapshot(),fault:fault));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal("pending",await Scalar(admin,"SELECT state FROM membership.subscription"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
        Assert.Equal("paid",await Scalar(admin,"SELECT state FROM membership.subscription"));
    }

    [Fact]
    public async Task PricesAndOperationsStayBoundToOneAccountAndMarket()
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var other=await MoneyConnection(db);
        var member=(Guid)(await Scalar(admin,"INSERT INTO accounts.member(google_key) VALUES(sha256('other')) RETURNING id"))!;
        Assert.Equal(404,await Scalar(ledger,sale.Reserve(member:member)));
        Assert.Equal(422,await Scalar(ledger,sale.Reserve(market:"XY")));
        var pair=await Task.WhenAll(Scalar(ledger,sale.Reserve()),Scalar(other,sale.Reserve()));
        Assert.Equal(new[] {200,201},pair.Cast<int>().Order());
        Assert.Equal(409,await Scalar(ledger,sale.Reserve(price:sale.Next)));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.purchase"));
        foreach (var statement in new[] { "UPDATE payments.price SET minor=minor+1", "UPDATE payments.plan SET cadence='yearly'" })
        {
            var ex=await Assert.ThrowsAsync<PostgresException>(()=>Execute(admin,statement));
            Assert.Equal("23514",ex.SqlState);
        }
        await Execute(admin,$"DELETE FROM payments.sale; INSERT INTO payments.sale VALUES ('{sale.Next}')");
        Assert.Equal(200,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(403,await Scalar(ledger,sale.Reserve(Guid.NewGuid())));
        Assert.Equal(201,await Scalar(ledger,sale.Reserve(Guid.NewGuid(),price:sale.Next)));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
    }

    [Theory]
    [InlineData("customer",404)]
    [InlineData("subscription",404)]
    [InlineData("provider",404)]
    [InlineData("operation",404)]
    [InlineData("currency",422)]
    [InlineData("amount",422)]
    public async Task PaymentMismatchCannotAlterTheOrder(string field,int expected)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var p=sale.Payment;
        var other=field switch
        {
            "customer" => p with { Customer=Guid.NewGuid() },
            "subscription" => p with { Subscription=Guid.NewGuid() },
            "provider" => p with { Provider=Guid.NewGuid() },
            "operation" => p with { Operation=Guid.NewGuid() },
            "currency" => p with { Currency="XXX" },
            "amount" => p with { Minor=p.Minor+1 },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        Assert.Equal(expected,await sale.Event(ledger,value:other));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal("pending",await Scalar(admin,"SELECT state FROM payments.purchase"));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(409,await sale.Event(ledger,value:p with { Transaction=Guid.NewGuid() }));
        Assert.Equal("captured",await Scalar(admin,"SELECT state FROM payments.purchase"));
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    public async Task AuthoritativeDifferencesAreRecordedWithoutAccessOrRefund(string reason)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        var id=Guid.NewGuid();
        var different=reason=="currency" ? sale.Payment with { Currency="XXX" } : sale.Payment with { Minor=1 };
        var snapshot=sale.Snapshot() with { Payment=different };
        Assert.Equal(409,await sale.Send(periods,snapshot,id));
        Assert.Equal(409,await sale.Send(periods,snapshot,id));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot(),id));
        Assert.Equal(reason,await Scalar(admin,"SELECT reason FROM payments.discrepancy"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.discrepancy"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.refund"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
    }

    [Fact]
    public async Task CancellationAndStaleReceiptsCannotGrantAnotherPeriod()
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot()));
        Assert.Equal(204,await sale.Event(ledger,"failed"));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot()));
        var capture=Guid.NewGuid();
        Assert.Equal(204,await sale.Event(ledger,id:capture));
        Assert.Equal(204,await sale.Event(ledger,id:capture));
        Assert.Equal(409,await sale.Event(ledger,"failed",capture));
        Assert.Equal(204,await sale.Event(ledger,"failed"));
        Assert.Equal("captured",await Scalar(admin,"SELECT state FROM payments.purchase"));
        Assert.Equal(3L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        var grant=Guid.NewGuid();
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(),grant));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(),grant));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot(2)));
        await Execute(admin,"DELETE FROM payments.sale");
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(3,"ending")));
        Assert.Equal(sale.End.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
        Assert.Equal("ending",await Scalar(admin,"SELECT state FROM membership.subscription"));
        var cancellation=Guid.NewGuid();
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(5,"revoked"),cancellation));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(5,"revoked"),cancellation));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(4)));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot(6)));
        Assert.Equal(4L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(5L,await Scalar(admin,"SELECT revision FROM membership.subscription"));
        Assert.Equal(1L,await Scalar(admin,"SELECT granted_revision FROM payments.purchase"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefundsUseSeparateKeysAndNeverExceedTheCapture(bool granted)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var other=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var id=Guid.NewGuid();
        var part=sale.Payment with { Minor=60 };
        Assert.Equal(409,await sale.Event(ledger,"refund",value:part,refund:id));
        Assert.Equal(204,await sale.Event(ledger));
        if (granted) Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
        var payment=sale.Payment;
        var pair=await Task.WhenAll(sale.Event(ledger,"refund",value:part,refund:id),
            sale.Event(other,"refund",value:part,refund:Guid.NewGuid()));
        Assert.Equal(new[] {204,422},pair.Order());
        var used=(Guid)(await Scalar(admin,"SELECT refund_id FROM payments.refund"))!;
        Assert.Equal(204,await sale.Event(ledger,"refund",value:part,refund:used));
        Assert.Equal(409,await sale.Event(ledger,"refund",value:payment with {Minor=1},refund:used));
        Assert.Equal(60L,await Scalar(admin,"SELECT refunded FROM payments.purchase"));
        Assert.Equal(204,await sale.Event(ledger,"refund",value:payment with {Minor=40},refund:Guid.NewGuid()));
        Assert.Equal(422,await sale.Event(ledger,"refund",value:payment with {Minor=1},refund:Guid.NewGuid()));
        Assert.Equal(100L,await Scalar(admin,"SELECT refunded FROM payments.purchase"));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM payments.refund"));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot(2)));
        Assert.Equal(granted,await Scalar(admin,"SELECT premium_until IS NOT NULL FROM accounts.member"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UncommittedPaymentWorkCanBeReplayed(bool rights)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        if (rights) Assert.Equal(204,await sale.Event(ledger));
        var id=Guid.NewGuid();
        Task<int> Send() => rights ? sale.Send(periods,sale.Snapshot(),id) : sale.Event(ledger,id:id);
        await using (var transaction=await (rights?periods:ledger).BeginTransactionAsync(Cancel))
        {
            Assert.Equal(204,await Send());
            await transaction.RollbackAsync(Cancel);
        }
        Assert.Equal(rights ? 1L : 0L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal(true,await Scalar(admin,"SELECT granted_revision IS NULL FROM payments.purchase"));
        Assert.Equal(204,await Send());
        Assert.Equal(204,await Send());
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal(rights ? 1L : 0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(rights,await Scalar(admin,"SELECT granted_revision IS NOT NULL FROM payments.purchase"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ErasureDetachesMoneyAndSerializesWithReconciliation(bool eraseFirst)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var monitor=await fixture.Connect(db);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var key=Guid.NewGuid();
        Assert.Equal(204,await sale.Event(ledger,id:key));
        var second=(Guid)(await Scalar(admin,"INSERT INTO accounts.member(google_key) VALUES(sha256('second')) RETURNING id"))!;
        var other=(Guid)(await Scalar(admin,$"SELECT membership.enroll('{second}')"))!;
        var original=sale.Snapshot();
        Assert.Equal(404,await sale.Send(periods,original with { Period=original.Period with {Reference=other} }));
        var sql=$"DELETE FROM accounts.member WHERE id='{sale.Member}'";
        if (eraseFirst)
        {
            await using var tx=await admin.BeginTransactionAsync(Cancel);
            await Execute(admin,sql);
            var grant=sale.Send(periods,original);
            await WaitForBlock(monitor,admin,periods);
            await tx.CommitAsync(Cancel);
            Assert.Equal(404,await grant);
        }
        else
        {
            await using var tx=await periods.BeginTransactionAsync(Cancel);
            Assert.Equal(204,await sale.Send(periods,original));
            var erase=Execute(admin,sql);
            await WaitForBlock(monitor,periods,admin);
            await tx.CommitAsync(Cancel);
            await erase;
        }
        Assert.Equal(404,await sale.Send(periods,sale.Snapshot(2)));
        Assert.Equal(204,await sale.Event(ledger,id:key));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(true,await Scalar(admin,"SELECT reference IS NULL FROM payments.binding"));
        Assert.Equal(second,await Scalar(admin,"SELECT id FROM accounts.member WHERE premium_until IS NULL"));
        Assert.Equal(404,await Scalar(ledger,sale.Reserve(member:second)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictingSnapshotsShareOneDecisionAcrossAccounts(bool mismatchFirst)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var first=await MoneyConnection(db,true);
        await using var second=await MoneyConnection(db,true);
        var p=sale.Payment with { Customer=Guid.NewGuid(), Subscription=Guid.NewGuid(),
            Operation=Guid.NewGuid(), Transaction=Guid.NewGuid() };
        var member=(Guid)(await Scalar(admin,"INSERT INTO accounts.member(google_key) VALUES(sha256('second')) RETURNING id"))!;
        var reference=(Guid)(await Scalar(admin,$"SELECT membership.enroll('{member}')"))!;
        await Execute(admin,$"""
            INSERT INTO payments.binding(reference,provider,customer,subscription)
                VALUES ('{reference}','{p.Provider}','{p.Customer}','{p.Subscription}');
            """);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(201,await Scalar(ledger,$"""
            SELECT payments.reserve('{member}','{reference}','{p.Provider}','{p.Customer}',
                '{p.Subscription}','{p.Operation}','{sale.Price}','XX')
            """));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(204,await sale.Event(ledger,value:p));
        var id=Guid.NewGuid();
        var correct=sale.Snapshot();
        var mismatch=new SubscriptionSnapshot(p with { Minor=p.Minor+1 },correct.Period with { Reference=reference });
        await using var tx=await first.BeginTransactionAsync(Cancel);
        var winner=mismatchFirst ? mismatch : correct;
        var expected=mismatchFirst ? 409 : 204;
        Assert.Equal(expected,await sale.Send(first,winner,id));
        var competing=sale.Send(second,mismatchFirst ? correct : mismatch,id);
        await WaitForBlock(admin,first,second);
        Assert.False(competing.IsCompleted);
        await tx.CommitAsync(Cancel);
        var result=await competing;
        Assert.Equal(1L,await Scalar(admin,"SELECT (SELECT count(*) FROM payments.discrepancy)+(SELECT count(*) FROM membership.receipt)"));
        Assert.Equal(409,result);
        Assert.Equal(expected,await sale.Send(first,winner,id));
        Assert.Equal(mismatchFirst ? 0L : 1L,await Scalar(admin,"SELECT count(*) FROM accounts.member WHERE premium_until IS NOT NULL"));
        Assert.Equal(true,await Scalar(admin,$"SELECT premium_until IS NULL FROM accounts.member WHERE id='{member}'"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscrepancyShowsBothNormalizedValues(bool currency)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        var observed=currency ? sale.Payment with { Currency="XXX" } : sale.Payment with { Minor=99 };
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot() with { Payment=observed }));
        var raw=(string)(await Scalar(admin,"SELECT to_jsonb(d)::text FROM payments.discrepancy d"))!;
        var fields=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(raw)!;
        Assert.True(fields.ContainsKey("expected_minor"));
        Assert.Equal(sale.Payment.Minor,fields["expected_minor"].GetInt64());
        Assert.Equal(sale.Payment.Currency,fields["expected_currency"].GetString());
        Assert.Equal(observed.Minor,fields["observed_minor"].GetInt64());
        Assert.Equal(observed.Currency,fields["observed_currency"].GetString());
    }

    [Fact]
    public async Task ANewTransactionAfterFailureRequiresANewOperation()
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger,"failed"));
        var retry=sale.Payment with { Transaction=Guid.NewGuid() };
        Assert.Equal(409,await sale.Event(ledger,value:retry));
        retry=retry with { Operation=Guid.NewGuid() };
        Assert.Equal(201,await Scalar(ledger,sale.Reserve(retry.Operation)));
        Assert.Equal(204,await sale.Event(ledger,value:retry));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.purchase WHERE state='failed'"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.purchase WHERE state='captured'"));
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    public async Task FirstMismatchIsRecordedWithoutApprovingAPayment(string reason)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var p=sale.Payment;
        var wrong=reason=="amount" ? p with { Minor=p.Minor+1 } : p with { Currency="XXX" };
        var snapshot=sale.Snapshot() with { Payment=wrong };
        var key=Guid.NewGuid();
        Assert.Equal(422,await sale.Event(ledger,value:wrong));
        Assert.Equal(401,await sale.Send(periods,snapshot,key,"edited"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.reconciliation"));
        Assert.Equal(true,await Scalar(admin,"SELECT transaction_id IS NULL FROM payments.purchase"));
        Assert.Equal(409,await sale.Send(periods,snapshot,key));
        Assert.Equal(409,await sale.Send(periods,snapshot,key));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.discrepancy"));
        Assert.Equal(reason,await Scalar(admin,"SELECT reason FROM payments.discrepancy"));
        Assert.Equal(p.Transaction,await Scalar(admin,"SELECT transaction_id FROM payments.purchase"));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot(2,"revoked")));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal("pending",await Scalar(admin,"SELECT state FROM payments.purchase"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.refund"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal(409,await sale.Event(ledger,value:p with { Transaction=Guid.NewGuid() }));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(409,await sale.Send(periods,sale.Snapshot(),key));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransactionClaimsCannotCrossOrders(bool claimedBySnapshot)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        var other=sale.Payment with { Operation=Guid.NewGuid() };
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(201,await Scalar(ledger,sale.Reserve(other.Operation)));
        var disputed=sale.Snapshot() with { Payment=sale.Payment with { Minor=1 } };
        var second=disputed with { Payment=disputed.Payment with { Operation=other.Operation } };
        var key=Guid.NewGuid();
        var writer=claimedBySnapshot ? periods : ledger;
        var waiter=claimedBySnapshot ? ledger : periods;
        await using var tx=await writer.BeginTransactionAsync(Cancel);
        if (claimedBySnapshot) Assert.Equal(409,await sale.Send(periods,disputed));
        else Assert.Equal(204,await sale.Event(ledger));
        var competing=claimedBySnapshot ? sale.Event(ledger,value:other) : sale.Send(periods,second,key);
        await WaitForBlock(admin,writer,waiter);
        Assert.False(competing.IsCompleted);
        await tx.CommitAsync(Cancel);
        Assert.Equal(409,await competing);
        Assert.Equal(409,await sale.Send(periods,second,key));
        Assert.Equal(0L,await Scalar(admin,$"SELECT count(*) FROM payments.reconciliation WHERE snapshot_id='{key}'"));
        Assert.Equal(409,await sale.Event(ledger,value:other));
        Assert.Equal(true,await Scalar(admin,$"SELECT transaction_id IS NULL FROM payments.purchase WHERE id='{other.Operation}'"));
        Assert.Equal(204,await sale.Event(ledger,value:other with { Transaction=Guid.NewGuid() }));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
    }

    [Fact]
    public async Task RollingBackTheInitialDifferenceLeavesNoTransactionClaim()
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var key=Guid.NewGuid();
        var mismatch=sale.Snapshot() with { Payment=sale.Payment with { Currency="XXX" } };
        await using (var tx=await periods.BeginTransactionAsync(Cancel))
        {
            Assert.Equal(409,await sale.Send(periods,mismatch,key));
            Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.reconciliation"));
            await tx.RollbackAsync(Cancel);
        }
        Assert.Equal(true,await Scalar(admin,"SELECT transaction_id IS NULL FROM payments.purchase"));
        var corrected=sale.Payment with { Transaction=Guid.NewGuid() };
        Assert.Equal(204,await sale.Event(ledger,value:corrected));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot() with { Payment=corrected },key));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.discrepancy"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ErasureSeparatesFirstDifferencesFromLateCaptures(bool eraseFirst)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        var other=(Guid)(await Scalar(admin,"INSERT INTO accounts.member(google_key) VALUES(sha256('control')) RETURNING id"))!;
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var wrong=sale.Payment with { Minor=1 };
        Assert.Equal(422,await sale.Event(ledger,value:wrong));
        var snapshot=sale.Snapshot() with { Payment=wrong };
        if (!eraseFirst) Assert.Equal(409,await sale.Send(periods,snapshot));
        await Execute(admin,$"DELETE FROM accounts.member WHERE id='{sale.Member}'");
        Assert.Equal(404,await sale.Send(periods,snapshot));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(404,await sale.Send(periods,sale.Snapshot()));
        Assert.Equal(eraseFirst ? 0L : 1L,await Scalar(admin,"SELECT count(*) FROM payments.discrepancy"));
        Assert.Equal(true,await Scalar(admin,"SELECT reference IS NULL FROM payments.binding"));
        Assert.Equal("captured",await Scalar(admin,"SELECT state FROM payments.purchase"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.delivery"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(other,await Scalar(admin,"SELECT id FROM accounts.member WHERE premium_until IS NULL"));
    }

    [Fact]
    public async Task SettlementMustUseTheClaimedTransaction()
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        var other=sale.Payment with { Transaction=Guid.NewGuid() };
        var snapshot=sale.Snapshot() with { Payment=other };
        var id=Guid.NewGuid();
        Assert.Equal(409,await sale.Send(periods,snapshot,id));
        Assert.Equal(409,await sale.Send(periods,snapshot with { Payment=other with { Minor=1 } },id));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.reconciliation"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot(),id));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RenewalConsumesACaptureOnlyForMoreTime(int change)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
        Assert.Equal(sale.End.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));

        await Execute(admin,$"INSERT INTO payments.sale VALUES ('{sale.Next}')");
        var next=sale.Payment with { Operation=Guid.NewGuid(), Transaction=Guid.NewGuid(), Minor=sale.Payment.Minor+1 };
        Assert.Equal(201,await Scalar(ledger,sale.Reserve(next.Operation,price:sale.Next)));
        Assert.Equal(204,await sale.Event(ledger,"failed",value:next));
        var period=sale.Snapshot(2);
        SubscriptionSnapshot Renewal(int days) => new(next,period.Period with {
            PaidUntil=sale.End.AddDays(days).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture) });
        var key=Guid.NewGuid();
        Assert.Equal(409,await sale.Send(periods,Renewal(1),key));
        Assert.Equal(sale.End.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
        Assert.Equal(204,await sale.Event(ledger,value:next));
        if (change<=0)
        {
            Assert.Equal(409,await sale.Send(periods,Renewal(change),key));
            Assert.Equal(true,await Scalar(admin,$"SELECT granted_revision IS NULL FROM payments.purchase WHERE id='{next.Operation}'"));
            Assert.Equal(1L,await Scalar(admin,"SELECT revision FROM membership.subscription"));
            Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.reconciliation"));
            Assert.Equal(sale.End.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
        }
        Assert.Equal(204,await sale.Send(periods,Renewal(1),key));
        Assert.Equal(204,await sale.Send(periods,Renewal(1),key));
        Assert.Equal(sale.End.AddDays(1).UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
        Assert.Equal(2L,await Scalar(admin,$"SELECT granted_revision FROM payments.purchase WHERE id='{next.Operation}'"));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM payments.reconciliation"));
    }

    [Fact]
    public async Task LegacyPeriodMayRepeatAnUnchangedEnd()
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        foreach (var revision in new[] { 1,2 })
        {
            Assert.Equal(204,await Scalar(admin,$"""
                SELECT membership.apply_event(gen_random_uuid(),sha256(uuid_send(gen_random_uuid())),
                    '{sale.Reference}',{revision},'paid','monthly','{sale.End:O}'::timestamptz,
                    date_trunc('second',clock_timestamp()))
                """));
            Assert.Equal(sale.End.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
        }
        Assert.Equal(2L,await Scalar(admin,"SELECT revision FROM membership.subscription"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.purchase"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CaptureMustExtendEachExistingEnd(bool onlyAccount)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        var state=onlyAccount
            ? $"UPDATE accounts.member SET premium_until='{sale.End:O}'"
            : $"UPDATE membership.subscription SET revision=1,state='paid',cadence='monthly',paid_until='{sale.End:O}'";
        await Execute(admin,state);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        var key=Guid.NewGuid();
        var unchanged=sale.Snapshot(2);
        Assert.Equal(409,await sale.Send(periods,unchanged,key));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.reconciliation"));
        Assert.Equal(true,await Scalar(admin,"SELECT granted_revision IS NULL FROM payments.purchase"));
        Assert.Equal(onlyAccount,await Scalar(admin,"SELECT premium_until IS NOT NULL FROM accounts.member"));
        var later=sale.End.AddDays(1);
        var extension=unchanged with { Period=unchanged.Period with {
            PaidUntil=later.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture) } };
        Assert.Equal(204,await sale.Send(periods,extension,key));
        Assert.Equal(later.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
    }

    [Theory]
    [InlineData("capture",false)]
    [InlineData("capture",true)]
    [InlineData("difference",false)]
    [InlineData("difference",true)]
    [InlineData("dispute",false)]
    [InlineData("dispute",true)]
    public async Task SignedChangesRecheckTimeAfterACompetingClaim(string kind,bool expire)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var first=await MoneyConnection(db);
        await using var second=await MoneyConnection(db,kind=="difference");
        var next=sale.Payment with { Operation=Guid.NewGuid() };
        var key=Guid.NewGuid();
        var open=new DisputeNotice(sale.Payment,Guid.NewGuid(),1,"open");
        Assert.Equal(201,await Scalar(first,sale.Reserve()));
        Assert.Equal(201,await Scalar(first,sale.Reserve(next.Operation)));
        if (kind=="dispute")
        {
            next=next with { Transaction=Guid.NewGuid() };
            Assert.Equal(204,await sale.Event(first));
            Assert.Equal(204,await sale.Event(first,value:next));
        }
        object notice=kind switch
        {
            "difference" => sale.Snapshot() with { Payment=next with { Minor=1 } },
            "dispute" => open with { Payment=next },
            _ => new PaymentChange(next,"captured",null)
        };
        var accepted=kind=="difference" ? 409 : 204;
        await using var tx=await first.BeginTransactionAsync(Cancel);
        if (kind=="dispute") Assert.Equal(204,await sale.Send(first,open));
        else Assert.Equal(204,await sale.Event(first));
        const string now="floor(extract(epoch FROM clock_timestamp()))::bigint";
        var signed=(long)(await Scalar(admin,$"SELECT {now}"))!-(expire ? 297 : 0);
        var pending=sale.Send(second,notice,key,signedAt:signed);
        await WaitForBlock(admin,first,second);
        Assert.False(pending.IsCompleted);
        Assert.Equal(true,await Scalar(admin,$"SELECT {now} <= {signed+300}"));
        if (expire)
            await Execute(admin,$"SELECT pg_sleep(greatest(0,{signed+301}-extract(epoch FROM clock_timestamp())))");
        Assert.Equal(expire,await Scalar(admin,$"SELECT {now} > {signed+300}"));
        await tx.RollbackAsync(Cancel);
        Assert.Equal(expire ? 401 : accepted,await pending);
        var count=expire ? 0L : 1L;
        Assert.Equal(kind=="difference" ? count : 0L,await Scalar(admin,"SELECT count(*) FROM payments.discrepancy"));
        Assert.Equal(kind=="dispute" ? count : 0L,await Scalar(admin,"SELECT count(*) FROM payments.current_dispute"));
        Assert.Equal(kind=="dispute" ? 2L : count,await Scalar(admin,"SELECT count(*) FROM payments.purchase WHERE transaction_id IS NOT NULL"));
        Assert.Equal(kind=="difference" ? 0L : count,await Scalar(admin,$"SELECT count(*) FROM payments.delivery WHERE event_id='{key}'"));
        Assert.Equal(accepted,await sale.Send(second,notice,key));
        Assert.Equal(next.Operation,await Scalar(admin,$"SELECT id FROM payments.purchase WHERE transaction_id='{next.Transaction}'"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
    }
}
