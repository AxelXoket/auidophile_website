using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

[CollectionDefinition("Worker metrics", DisableParallelization = true)]
public sealed class WorkerMetricCollection { }

[Collection("Worker metrics")]
public sealed class WorkerMetricTests
{
    [Theory]
    [InlineData("notify", "notified", "notified")]
    [InlineData("notify", "evaluated", "evaluated")]
    [InlineData("collect", "unavailable", "unavailable")]
    [InlineData("publish", "rejected", "rejected")]
    [InlineData("discover", "imported", "imported")]
    [InlineData("expire", "expired", "expired")]
    [InlineData("collect", "idle", "idle")]
    [InlineData("collect", "busy", "busy")]
    [InlineData("notify", "internal.invalid/report/123", "other")]
    [InlineData("publish", "throw", "error")]
    [InlineData("collect", "cancel", "cancelled")]
    public async Task WorkerMeasurementsKeepOnlyBoundedLabels(string operation, string value, string expected)
    {
        var measurements = new List<(string Name, double Number, string[] Labels)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, receiver) =>
        {
            if (instrument.Meter.Name == "Catalog.Worker") receiver.EnableMeasurementEvents(instrument);
        };
        void Add(Instrument instrument, double number, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            measurements.Add((instrument.Name, number, tags.ToArray().Select(p => $"{p.Key}={p.Value}").ToArray()));
        listener.SetMeasurementEventCallback<long>((i, n, tags, _) => Add(i, n, tags));
        listener.SetMeasurementEventCallback<double>((i, n, tags, _) => Add(i, n, tags));
        listener.Start();
        var token = new CancellationToken(value == "cancel");
        Task<string> Work(CancellationToken ct) => value switch
        {
            "cancel" => Task.FromCanceled<string>(ct),
            "throw" => throw new TimeoutException("private"),
            _ => Task.FromResult(value)
        };
        Task<string> Run() => Operations.Measure(operation, Work, token);
        if (value == "throw") await Assert.ThrowsAsync<TimeoutException>(Run);
        else if (value == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else Assert.Equal(value, await Run());
        Assert.Equal(2, measurements.Count);
        Assert.Equal(1d, Assert.Single(measurements, m => m.Name == "catalog.worker.runs").Number);
        Assert.True(Assert.Single(measurements, m => m.Name == "catalog.worker.duration").Number >= 0);
        Assert.All(measurements, m =>
            Assert.Equal(new[] { $"operation={operation}", $"outcome={expected}" }, m.Labels));
    }

    [Fact]
    public async Task DurationSeparatesTheSubsecondThreshold()
    {
        Histogram<double>? duration = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, receiver) =>
        {
            if (instrument.Meter.Name=="Catalog.Worker" && instrument.Name=="catalog.worker.duration")
            {
                duration = (Histogram<double>)instrument;
                receiver.EnableMeasurementEvents(instrument);
            }
        };
        listener.Start();
        await Operations.Measure("notify",_ => Task.FromResult("idle"),TestContext.Current.CancellationToken);
        Assert.NotNull(duration);
        Assert.Equal("s",duration.Unit);
        var bounds = duration.Advice?.HistogramBucketBoundaries;
        Assert.NotNull(bounds);
        Assert.True(bounds.SequenceEqual(bounds.Distinct().Order()));
        double Band(double seconds) => bounds.First(b => seconds<=b);
        Assert.True(Band(0.1)<Band(0.299));
        Assert.Equal(0.3,Band(0.299));
        Assert.Equal(Band(0.299),Band(0.3));
        Assert.True(Band(0.301)>Band(0.3));
        Assert.True(Band(0.301)<1);
    }
}

public sealed partial class CatalogTests
{
    private static async Task<JsonObject> Summary(NpgsqlConnection observer, string mode = "stats") =>
        JsonNode.Parse((string)(await Scalar(observer, mode == "stats"
            ? "SELECT operations.stats()::text" : "SELECT operations.costs()::text"))!)!.AsObject();

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_projection")]
    [InlineData("test_rights")]
    [InlineData("test_account")]
    [InlineData("test_ingestion")]
    [InlineData("test_intelligence")]
    [InlineData("test_billing")]
    [InlineData("test_alerts")]
    [InlineData("test_checks")]
    [InlineData("test_membership")]
    public async Task ApplicationRolesCannotInspectOperations(string role)
    {
        var db = await fixture.CreateDatabase();
        await using var other = await fixture.Connect(db, role);
        Assert.Equal(false, await Scalar(other, "SELECT has_schema_privilege('operations','USAGE')"));
        Assert.True(await ReadDenied(other, "operations.stats()"));
        Assert.True(await ReadDenied(other, "operations.costs()"));
    }

    [Fact]
    public async Task ObserverHasNoDirectTableAccess()
    {
        var db = await fixture.CreateDatabase();
        await using var observer = await fixture.Connect(db, "test_observer");
        Assert.Equal(true, await Scalar(observer, """
            SELECT NOT (rolcanlogin OR rolbypassrls OR rolsuper OR rolcreaterole OR rolcreatedb)
            FROM pg_roles WHERE rolname='catalog_observer'
            """));
        Assert.Equal(0L, await Scalar(observer, """
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname !~ '^pg_' AND n.nspname<>'information_schema' AND c.relkind IN ('r','p','v','m')
                AND has_table_privilege(c.oid,'SELECT,INSERT,UPDATE,DELETE')
            """));
        Assert.Equal(2L, await Scalar(observer, """
            SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname='operations' AND p.pronargs=0 AND p.prosecdef AND p.provolatile='s'
                AND has_function_privilege(p.oid,'EXECUTE')
                AND NOT EXISTS (SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) acl
                    WHERE acl.grantee=0 AND acl.privilege_type='EXECUTE')
            """));
        foreach (var table in new[] { "billing.reservation","research.job","alerts.watch","accounts.member",
            "ingestion.feed","projection.feed_health" })
        {
            Assert.True(await ReadDenied(observer,table));
            await Denied("42501", () => Execute(observer, "DELETE FROM " + table + " WHERE false"));
        }
    }

    private const string TwoAccounts = """
        INSERT INTO accounts.member(google_key,premium_until) VALUES
            (sha256('current'),statement_timestamp()+interval '1 hour'),
            (sha256('expired'),statement_timestamp()-interval '1 hour');
        """;

    [Fact]
    public async Task OperationalQueueSeparatesUnknownTimesAndInactiveWatches()
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await using var observer = await fixture.Connect(db, "test_observer");
        var empty = await Summary(observer);
        Assert.True(JsonNode.DeepEquals(empty, JsonNode.Parse("""
            {"research":{"queued":0,"oldestSeconds":null,"invalidTimes":0,"running":0,
                "expiredLeases":0,"expiredChats":0},"watchesDue":0,
             "feeds":{"authorized":0,"pending":0,"failing":0,"unchecked":0,"invalidTimes":0,"stale":0},
             "publication":{"pending":0,"blocked":0,"overdue":0,"invalidTimes":0,"oldestSeconds":null,
                "published":0,"rejected":0,"samples":0,"invalidSamples":0,"queueP95Ms":null,"receiptP95Ms":null}}
            """)));
        await Execute(admin, TwoAccounts);
        await Execute(admin, """
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,
                state,created_at,lease_end,temporary_until)
            SELECT id,'assistant',sha256(n::text::bytea),sha256('sensitive'), '{"note":"private"}','local',
                CASE WHEN n<=4 THEN 'Queued' WHEN n<=6 THEN 'Running' ELSE 'Failed' END,
                CASE n WHEN 1 THEN now()-interval '10 minutes' WHEN 2 THEN now()-interval '30 seconds'
                  WHEN 3 THEN now()+interval '1 hour' WHEN 4 THEN 'infinity'::timestamptz ELSE now()-interval '1 day' END,
                CASE n WHEN 5 THEN now()+interval '1 minute' WHEN 6 THEN now()-interval '1 minute' END,
                CASE n WHEN 7 THEN now()-interval '1 minute' END
            FROM accounts.member CROSS JOIN generate_series(1,7) n WHERE google_key=sha256('current');
            INSERT INTO alerts.watch(member_id,variant_id,identity_key,destination,topic,next_at)
            SELECT id,'private-'||n,sha256('identity'),'{}','restock',
                CASE n WHEN 1 THEN now()-interval '1 day' WHEN 2 THEN 'infinity'::timestamptz ELSE now()+interval '1 day' END
            FROM accounts.member CROSS JOIN generate_series(1,3) n;
            """);
        var result = await Summary(observer);
        var age = (long)result["research"]!["oldestSeconds"]!;
        Assert.InRange(age, 600, 630);
        var expected = empty.DeepClone();
        expected["research"] = JsonNode.Parse("""
            {"queued":4,"oldestSeconds":null,"invalidTimes":2,"running":2,"expiredLeases":1,"expiredChats":1}
            """);
        expected["research"]!["oldestSeconds"] = age;
        expected["watchesDue"] = 1;
        Assert.True(JsonNode.DeepEquals(expected,result));
        await Execute(admin, "UPDATE accounts.member SET premium_until=NULL");
        Assert.Equal(0, (int?)(await Summary(observer))["watchesDue"]);
        // A legacy schedule can still be due even when its account has no subscription.
        Assert.Equal(1L, await Scalar(admin, """
            WITH due AS (
                UPDATE alerts.watch SET next_at=now()-interval '1 day'
                WHERE variant_id='private-1' AND member_id=(SELECT id FROM accounts.member WHERE google_key=sha256('current'))
                RETURNING next_at
            ) SELECT count(*) FROM due WHERE next_at<statement_timestamp()
            """));
        Assert.Equal(0, (int?)(await Summary(observer))["watchesDue"]);
    }

    [Fact]
    public async Task PublicationAndCurrentSourceHealthAreSeparate()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture,db);
        await feeds.Register("maker",true);
        await feeds.Register("shop",false);
        await using var admin = await fixture.Connect(db);
        await using var observer = await fixture.Connect(db,"test_observer");
        Assert.Equal(0, (int?)(await Summary(observer))["feeds"]!["pending"]);
        await Execute(admin, """
            UPDATE ingestion.feed SET checked_at=now()-interval '3 days', failures=7 WHERE source='maker';
            INSERT INTO projection.feed_sample(accepted,queue_time,receipt_time) VALUES
                (true,interval '1 second',interval '2 seconds'),(false,NULL,NULL);
            INSERT INTO ingestion.outbox(source,revision,grant_version,document,occurred_at) VALUES
                ('maker',1,1,'{}',now()-interval '1 minute'),('shop',3,1,'{}',now()+interval '1 day');
            """);
        var result = await Summary(observer);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"authorized":2,"pending":2,"failing":1,"unchecked":1,"invalidTimes":0,"stale":1}
            """),result["feeds"]));
        var age = (long)result["publication"]!["oldestSeconds"]!;
        Assert.InRange(age,60,90);
        var expected = JsonNode.Parse("""
            {"pending":2,"blocked":1,"overdue":1,"invalidTimes":1,"oldestSeconds":null,
             "published":1,"rejected":1,"samples":1,"invalidSamples":1,"queueP95Ms":1000,"receiptP95Ms":2000}
            """)!;
        expected["oldestSeconds"]=age;
        Assert.True(JsonNode.DeepEquals(expected,result["publication"]));
        await Execute(admin, """
            UPDATE rights.source SET expires_at=now()-interval '1 day' WHERE source='maker';
            UPDATE ingestion.feed SET checked_at=now()+interval '1 hour' WHERE source='shop'
            """);
        result = await Summary(observer);
        Assert.Equal(2, (int?)result["publication"]!["blocked"]);
        Assert.Equal(2, (int?)result["publication"]!["pending"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"authorized":1,"pending":1,"failing":0,"unchecked":0,"invalidTimes":1,"stale":0}
            """),result["feeds"]));
        await Execute(admin,"UPDATE ingestion.outbox SET grant_version=2 WHERE source='shop'");
        Assert.Equal(0, (int?)(await Summary(observer))["feeds"]!["pending"]);
    }

    [Fact]
    public async Task OperationalCostsSurviveErasureAndReconcileOnce()
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await using var observer = await fixture.Connect(db, "test_observer");
        var empty = await Summary(observer,"costs");
        Assert.True(JsonNode.DeepEquals(empty, JsonNode.Parse("""
            {"reserved":0,"reservedMicros":0,"released":0,"settled":0,"partial":0,
             "spentMicros":0,"unresolved":0,"unknownAmounts":0,"observedMicros":null}
            """)));
        await Execute(admin, TwoAccounts);
        await Execute(admin, """
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider)
                SELECT id,'research',sha256('request'),sha256('evidence'),'{}','local' FROM accounts.member;
            INSERT INTO billing.reservation(job_id,ceiling,dispatched_at)
                SELECT j.id,100,CASE WHEN m.google_key=sha256('expired') THEN now() END
                FROM research.job j JOIN accounts.member m ON j.member_id=m.id;
            DELETE FROM accounts.member WHERE google_key=sha256('expired');
            INSERT INTO billing.reservation(job_id,ceiling,status,spent,observed) VALUES
                (gen_random_uuid(),20,'Released',0,NULL),
                (gen_random_uuid(),30,'PartiallySettled',9,9),
                (gen_random_uuid(),10,'ReconciliationRequired',NULL,12),
                (gen_random_uuid(),100,'Settled',37,37);
            """);
        var before = await Summary(observer,"costs");
        Assert.True(JsonNode.DeepEquals(before,JsonNode.Parse("""
            {"reserved":1,"reservedMicros":100,"released":1,"settled":1,"partial":1,
             "spentMicros":46,"unresolved":2,"unknownAmounts":1,"observedMicros":12}
            """)));
        var charge = (Guid)(await Scalar(admin, """
            SELECT job_id FROM billing.reservation WHERE status='ReconciliationRequired' AND observed IS NULL
            """))!;
        await using var billing = await fixture.Connect(db, "test_billing");
        var reconcile = $"SELECT billing.reconcile('{charge}',15)";
        await using (var transaction = await billing.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal(true, await Scalar(billing,reconcile));
            Assert.True(JsonNode.DeepEquals(before,await Summary(observer,"costs")));
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }
        Assert.True(JsonNode.DeepEquals(before,await Summary(observer,"costs")));
        Assert.Equal(true, await Scalar(billing,reconcile));
        Assert.Equal(false, await Scalar(billing,reconcile));
        Assert.True(JsonNode.DeepEquals(await Summary(observer,"costs"),JsonNode.Parse("""
            {"reserved":1,"reservedMicros":100,"released":1,"settled":1,"partial":2,
             "spentMicros":61,"unresolved":1,"unknownAmounts":0,"observedMicros":12}
            """)));
    }

    [Fact]
    public async Task OperationalTotalsDoNotOverflowBigint()
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await using var observer = await fixture.Connect(db,"test_observer");
        await Execute(admin, """
            INSERT INTO billing.reservation(job_id,ceiling,status,spent)
                SELECT gen_random_uuid(),9223372036854775807,'Settled',9223372036854775807 FROM generate_series(1,2)
            """);
        Assert.Equal(2m * long.MaxValue, (decimal)(await Summary(observer,"costs"))["spentMicros"]!);
    }

    [Theory]
    [InlineData("stats")]
    [InlineData("costs")]
    public async Task WorkerSummariesUseAnExplicitConnection(string mode)
    {
        var db = await fixture.CreateDatabase();
        var login = fixture.Connection(db,"test_observer");
        await using var observer = await fixture.Connect(db, "test_observer");
        var expected = await Summary(observer,mode);
        for (var i=0; i<2; i++)
        {
            using var worker = new WorkerProcess(mode, "", observer:login);
            var output = await worker.Summary(0);
            Assert.True(JsonNode.DeepEquals(expected,JsonNode.Parse(output)));
        }
        using var fallback = new WorkerProcess(mode,login);
        Assert.Empty(await fallback.Summary(2));
        using var invalid = new WorkerProcess(mode,login,observer:"private.invalid=sample");
        Assert.Empty(await invalid.Summary(2,"Invalid observer configuration."));
        using var reader = new WorkerProcess(mode,login,observer:fixture.Connection(db,"test_reader"));
        Assert.Empty(await reader.Summary(1,"Operation summary unavailable."));
    }

    [Fact]
    public async Task BlockedSummaryEmitsNoPartialResults()
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await using var hold = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin,"LOCK TABLE billing.reservation IN ACCESS EXCLUSIVE MODE");
        using var worker = new WorkerProcess("costs","",observer:fixture.Connection(db,"test_observer"));
        Assert.Empty(await worker.Summary(1,"Operation summary unavailable."));
        await hold.RollbackAsync(Cancel);
        using var available = new WorkerProcess("costs","",observer:fixture.Connection(db,"test_observer"));
        Assert.Equal(0, (int?)JsonNode.Parse(await available.Summary(0))!["settled"]);
    }

    [Theory]
    [InlineData("stats")]
    [InlineData("costs")]
    public async Task SummariesRejectAdministrativeConnections(string mode)
    {
        var db = await fixture.CreateDatabase();
        using var worker = new WorkerProcess(mode,"",observer:fixture.Connection(db));
        Assert.Empty(await worker.Summary(1,"Operation summary unavailable."));
    }

    [Theory]
    [InlineData("stats","nested")]
    [InlineData("stats","text")]
    [InlineData("stats","null")]
    [InlineData("stats","bool")]
    [InlineData("stats","missing")]
    [InlineData("costs","negative")]
    [InlineData("costs","extra")]
    [InlineData("costs","fraction")]
    [InlineData("costs","wrong-null")]
    public async Task UnexpectedSummaryFieldsNeverReachOutput(string mode,string error)
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        var body = await Summary(admin,mode);
        switch (error)
        {
            case "nested": body["feeds"]!["sample"]="private"; break;
            case "text": body["publication"]!["oldestSeconds"]="private"; break;
            case "null": body["feeds"]=null; break;
            case "bool": body["watchesDue"]=true; break;
            case "missing": body["research"]!.AsObject().Remove("queued"); break;
            case "negative": body["spentMicros"]=-1; break;
            case "extra": body["sample"]="private"; break;
            case "fraction": body["settled"]=1.5; break;
            case "wrong-null": body["partial"]=null; break;
            default: throw new ArgumentOutOfRangeException(nameof(error));
        }
        await Execute(admin,$"""
            CREATE OR REPLACE FUNCTION operations.{mode}() RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
                SELECT '{body.ToJsonString()}'::jsonb
            $$;
            """);
        using var worker = new WorkerProcess(mode,"",observer:fixture.Connection(db,"test_observer"));
        Assert.Empty(await worker.Summary(1,"Operation summary unavailable."));
    }

    [Fact]
    public async Task ExpiredChatsCannotAgeTheLiveQueue()
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await using var observer = await fixture.Connect(db,"test_observer");
        await Execute(admin, TwoAccounts);
        await Execute(admin, """
            INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,
                state,created_at,lease_end,temporary_until)
            SELECT id,'assistant',sha256(n::text::bytea),sha256('note'),'{}','local',
                CASE WHEN n=3 THEN 'Running' ELSE 'Queued' END,
                CASE n WHEN 1 THEN now()-interval '30 seconds' ELSE now()-interval '2 days' END,
                CASE WHEN n=3 THEN now()-interval '1 minute' END,
                CASE WHEN n=1 THEN now()+interval '1 hour' ELSE now()-interval '1 hour' END
            FROM accounts.member CROSS JOIN generate_series(1,3) n WHERE google_key=sha256('current')
            """);
        var value = (await Summary(observer))["research"]!;
        Assert.Equal(1, (int?)value["queued"]);
        Assert.InRange((long)value["oldestSeconds"]!,30,60);
        Assert.Equal(0, (int?)value["running"]);
        Assert.Equal(0, (int?)value["expiredLeases"]);
        Assert.Equal(2, (int?)value["expiredChats"]);
    }

    [Fact]
    public async Task NotificationCommandRecordsTheActualWorkerResult()
    {
        var db = await fixture.CreateDatabase();
        var path = WorkerProcess.Executable("notify");
        var executable = System.Reflection.Assembly.LoadFrom(path);
        var signals = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, receiver) =>
        {
            if (instrument.Meter.Name=="Catalog.Worker" && instrument.Name=="catalog.worker.runs")
                receiver.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_,n,tags,_) =>
            signals.Add(n + ":" + string.Join(",",tags.ToArray().Select(p => p.Key+"="+p.Value))));
        listener.Start();
        var previous = Environment.GetEnvironmentVariable("CATALOG_DATABASE");
        try
        {
            Environment.SetEnvironmentVariable("CATALOG_DATABASE",fixture.Connection(db,"test_alerts"));
            var result = executable.EntryPoint!.Invoke(null,[new[] { "notify","--once" }]);
            Assert.Equal(0,result is Task<int> pending ? await pending : (int)result!);
        }
        finally { Environment.SetEnvironmentVariable("CATALOG_DATABASE",previous); }
        Assert.Equal("1:operation=notify,outcome=idle",Assert.Single(signals));
    }
}
