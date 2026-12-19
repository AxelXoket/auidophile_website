using Catalog.Accounts;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    [Theory]
    [InlineData("missing",401)]
    [InlineData("edited",401)]
    [InlineData("swapped",401)]
    [InlineData("expired",401)]
    [InlineData("provider",404)]
    [InlineData("operation",404)]
    [InlineData("customer",404)]
    [InlineData("subscription",404)]
    [InlineData("transaction",409)]
    [InlineData("case",422)]
    [InlineData("revision",422)]
    [InlineData("negative",422)]
    [InlineData("amount",422)]
    [InlineData("currency",422)]
    [InlineData("stage",422)]
    [InlineData("zeroByte",422)]
    public async Task DisputesRequireASignedCapturedReference(string fault,int expected)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var id=Guid.NewGuid();
        var p=sale.Payment;
        var valid=new DisputeNotice(p,Guid.NewGuid(),1,"open");
        Assert.Equal(409,await sale.Send(ledger,valid,id));
        Assert.Equal(204,await sale.Event(ledger,"failed"));
        Assert.Equal(409,await sale.Send(ledger,valid,id));
        Assert.Equal(204,await sale.Event(ledger));
        var candidate=fault switch
        {
            "provider" => valid with { Payment=p with { Provider=Guid.NewGuid() } },
            "operation" => valid with { Payment=p with { Operation=Guid.NewGuid() } },
            "customer" => valid with { Payment=p with { Customer=Guid.NewGuid() } },
            "subscription" => valid with { Payment=p with { Subscription=Guid.NewGuid() } },
            "transaction" => valid with { Payment=p with { Transaction=Guid.NewGuid() } },
            "case" => valid with { CaseId=Guid.Empty },
            "revision" => valid with { Revision=0 },
            "negative" => valid with { Revision=-1 },
            "amount" => valid with { Payment=p with { Minor=0 } },
            "currency" => valid with { Payment=p with { Currency="xts" } },
            "stage" => valid with { Stage="closed" },
            "zeroByte" => valid with { Stage="open\0lost" },
            _ => valid
        };
        Assert.Equal(expected,await sale.Send(ledger,candidate,id,fault));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.dispute"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.delivery WHERE kind='dispute'"));
        Assert.Equal(204,await sale.Send(ledger,valid,id));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.current_dispute"));
    }

    [Theory]
    [InlineData("won",true)]
    [InlineData("lost",false)]
    [InlineData("withdrawn",true)]
    [InlineData("reversed",false)]
    public async Task DisputeResolutionDoesNotDuplicateRefundsOrChangeAccess(string outcome,bool refundFirst)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        var capture=Guid.NewGuid();
        Assert.Equal(204,await sale.Event(ledger,id:capture));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
        var id=Guid.NewGuid();
        var disputed=sale.Payment with { Minor=130, Currency="XXX" };
        var open=new DisputeNotice(disputed,id,2,"open");
        var key=Guid.NewGuid();
        var part=sale.Payment with { Minor=35 };
        Task<int> Refund() => sale.Event(ledger,"refund",value:part,refund:id);
        if (refundFirst) Assert.Equal(204,await Refund());
        Assert.Equal(409,await sale.Send(ledger,open,capture));
        Assert.Equal(204,await sale.Send(ledger,open with { Revision=1,Stage="warning" }));
        Assert.Equal(204,await sale.Send(ledger,open,key));
        Assert.Equal(204,await sale.Send(ledger,open,key));
        Assert.Equal(204,await sale.Send(ledger,open));
        Assert.Equal(409,await sale.Event(ledger,"refund",key,part,id));
        Assert.Equal(409,await sale.Send(ledger,open with { Revision=3 },key));
        Assert.Equal("open",await Scalar(admin,"SELECT stage FROM payments.current_dispute"));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM payments.dispute_revision"));
        Assert.Equal(refundFirst?35L:0L,await Scalar(admin,"SELECT refunded FROM payments.purchase"));
        Assert.Equal(204,await Refund());
        if (outcome=="reversed")
            Assert.Equal(204,await sale.Send(ledger,open with { Revision=3,Stage="lost" }));
        Assert.Equal(204,await sale.Send(ledger,open with { Revision=4,Stage=outcome }));
        Assert.Equal(outcome,await Scalar(admin,"SELECT stage FROM payments.current_dispute"));
        Assert.Equal(35L,await Scalar(admin,"SELECT refunded FROM payments.purchase"));
        Assert.Equal(204,await sale.Event(ledger,"refund",value:part with { Minor=65 },refund:Guid.NewGuid()));
        Assert.Equal(204,await sale.Send(ledger,open with { CaseId=Guid.NewGuid() }));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM payments.current_dispute"));
        Assert.Equal(100L,await Scalar(admin,"SELECT refunded FROM payments.purchase"));
        Assert.Equal(2L,await Scalar(admin,"SELECT count(*) FROM payments.refund"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM membership.receipt"));
        Assert.Equal(sale.End.UtcDateTime,await Scalar(admin,"SELECT premium_until FROM accounts.member"));
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("amount")]
    [InlineData("currency")]
    public async Task OlderDecisionsCannotReplaceAReversal(string change)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        var p=sale.Payment;
        var open=new DisputeNotice(p,Guid.NewGuid(),1,"open");
        var reversed=open with { Revision=3,Stage="reversed",Payment=p with { Minor=120,Currency="XXX" } };
        Assert.Equal(204,await sale.Send(ledger,reversed));
        Assert.Equal(204,await sale.Send(ledger,open));
        var id=Guid.NewGuid();
        var conflict=change switch
        {
            "amount" => open with { Payment=p with { Minor=p.Minor-1 } },
            "currency" => open with { Payment=p with { Currency="XXX" } },
            _ => open with { Stage="won" }
        };
        Assert.Equal(409,await sale.Send(ledger,conflict,id));
        Assert.Equal(204,await sale.Send(ledger,open with { Revision=2,Stage="lost" },id));
        Assert.Equal(3L,await Scalar(admin,"SELECT count(*) FROM payments.dispute_revision"));
        Assert.Equal("reversed",await Scalar(admin,"SELECT stage FROM payments.current_dispute"));
        Assert.Equal(120L,await Scalar(admin,"SELECT minor FROM payments.current_dispute"));
        Assert.Equal("XXX",await Scalar(admin,"SELECT currency FROM payments.current_dispute"));
        Assert.Equal(p.Operation,await Scalar(admin,"SELECT purchase_id FROM payments.current_dispute"));
        Assert.Equal(0L,await Scalar(admin,"SELECT refunded FROM payments.purchase"));
        Assert.Equal(true,await Scalar(admin,"SELECT premium_until IS NULL FROM accounts.member"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstCommittedDisputeBindsThePurchase(bool commit)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var first=await MoneyConnection(db);
        await using var second=await MoneyConnection(db);
        var p=sale.Payment with { Operation=Guid.NewGuid(),Transaction=Guid.NewGuid() };
        Assert.Equal(201,await Scalar(first,sale.Reserve()));
        Assert.Equal(201,await Scalar(second,sale.Reserve(p.Operation)));
        Assert.Equal(204,await sale.Event(first));
        Assert.Equal(204,await sale.Event(second,value:p));
        var open=new DisputeNotice(sale.Payment,Guid.NewGuid(),1,"open");
        var other=open with { Payment=p,Revision=2,Stage="won" };
        await using var tx=await first.BeginTransactionAsync(Cancel);
        Assert.Equal(204,await sale.Send(first,open));
        var wait=sale.Send(second,other);
        await WaitForBlock(admin,first,second);
        Assert.False(wait.IsCompleted);
        if (commit) await tx.CommitAsync(Cancel);
        else await tx.RollbackAsync(Cancel);
        Assert.Equal(commit?409:204,await wait);
        Assert.Equal(commit?sale.Payment.Operation:p.Operation,await Scalar(admin,"SELECT purchase_id FROM payments.current_dispute"));
        Assert.Equal(commit?"open":"won",await Scalar(admin,"SELECT stage FROM payments.current_dispute"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.dispute_revision"));
        Assert.Equal(1L,await Scalar(admin,"SELECT count(*) FROM payments.delivery WHERE kind='dispute'"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetachedDisputesCannotRestoreAnAccount(bool openedBefore)
    {
        var db=await fixture.CreateDatabase();
        await using var admin=await fixture.Connect(db);
        using var sale=await Sale.Create(admin);
        await using var ledger=await MoneyConnection(db);
        await using var periods=await MoneyConnection(db,true);
        Assert.Equal(201,await Scalar(ledger,sale.Reserve()));
        Assert.Equal(204,await sale.Event(ledger));
        Assert.Equal(204,await sale.Send(periods,sale.Snapshot()));
        var open=new DisputeNotice(sale.Payment,Guid.NewGuid(),1,"open");
        if (openedBefore) Assert.Equal(204,await sale.Send(ledger,open));
        await Execute(admin,$"DELETE FROM accounts.member WHERE id='{sale.Member}'");
        var other=(Guid)(await Scalar(admin,"INSERT INTO accounts.member(google_key) VALUES(sha256('fixture')) RETURNING id"))!;
        Assert.NotEqual(sale.Member,other);
        Assert.Equal(204,await sale.Send(ledger,open));
        Assert.Equal(204,await sale.Send(ledger,open with { Revision=2,Stage="lost" }));
        Assert.Equal("lost",await Scalar(admin,"SELECT stage FROM payments.current_dispute"));
        Assert.Equal(true,await Scalar(admin,"SELECT reference IS NULL FROM payments.binding"));
        Assert.Equal(404,await sale.Send(periods,sale.Snapshot(2)));
        Assert.Equal(other,await Scalar(admin,"SELECT id FROM accounts.member WHERE premium_until IS NULL"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM membership.subscription"));
        Assert.Equal(0L,await Scalar(admin,"SELECT count(*) FROM payments.refund"));
    }
}
