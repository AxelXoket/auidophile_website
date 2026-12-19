using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static FeedFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private static async Task CheckQueue(NpgsqlConnection monitor, string conditions) =>
        Assert.True((bool)(await Scalar(monitor, $"SELECT ({conditions}) FROM projection.feed_health"))!, conditions);

    [Fact]
    public async Task FeedTimingTracksOnlyCommittedOutcomes()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        const string empty = "published=0 AND rejected=0 AND samples=0 AND queue_p95 IS NULL AND receipt_p95 IS NULL";
        await CheckQueue(writer, empty + " AND pending=0 AND oldest IS NULL");
        var time = FeedTime;
        await feeds.Register("maker", true);
        Assert.Equal("queued", await feeds.Receive("maker", List(time, null)));
        await Execute(admin, "UPDATE ingestion.outbox SET occurred_at=clock_timestamp()-interval '31 seconds'");
        await CheckQueue(writer, empty + " AND pending=1 AND blocked=0 AND overdue=1 AND oldest>=interval '30 seconds'");
        await using (var tx = await writer.BeginTransactionAsync(Cancel))
        {
            Assert.Equal("published", await Scalar(writer, "SELECT projection.apply_next()"));
            await CheckQueue(writer, "published=1 AND pending=0");
            await CheckQueue(admin, empty + " AND pending=1");
            await tx.RollbackAsync(Cancel);
        }
        await CheckQueue(writer, empty + " AND pending=1");
        var attempts = await Task.WhenAll(feeds.Publish(), feeds.Publish());
        Assert.Single(attempts, value => value == "published");
        const string once = "pending=0 AND published=1 AND rejected=0 AND samples=1 AND queue_p95>=interval '30 seconds' AND receipt_p95>=queue_p95";
        await CheckQueue(writer, once);
        await Due(admin, "maker");
        Assert.Equal("unchanged", await feeds.Receive("maker", List(time, null), "\"new-tag\""));
        Assert.Equal("idle", await feeds.Publish());
        await CheckQueue(writer, once);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("grant")]
    [InlineData("schema")]
    [InlineData("expiry")]
    public async Task IneligibleFeedEventsStayInTheBacklog(string fault)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await feeds.Register("maker", true);
        Assert.Equal("queued", await feeds.Receive("maker", List(FeedTime, null)));
        await Execute(admin, "UPDATE ingestion.outbox SET occurred_at=clock_timestamp()-interval '21 seconds'");
        await Execute(admin, fault switch
        {
            "revision" => "UPDATE ingestion.outbox SET revision=2",
            "grant" => "UPDATE ingestion.outbox SET grant_version=2",
            "schema" => "UPDATE ingestion.outbox SET schema_version=2",
            _ => "UPDATE rights.source SET expires_at=clock_timestamp()-interval '1 minute'"
        });
        Assert.Equal("idle", await feeds.Publish());
        await CheckQueue(writer, "pending=1 AND blocked=1 AND overdue=1 AND oldest>=interval '20 seconds' AND samples=0");
        await feeds.Grant("maker", 2, Catalog.Contracts.Usage.None);
        await CheckQueue(writer, "pending=0 AND blocked=0 AND overdue=0 AND published=0 AND rejected=0 AND oldest IS NULL");
    }

    [Fact]
    public async Task RejectedFeedAndItsReplacementHaveSeparateReceipts()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await feeds.Register("shop", false);
        var document = List(FeedTime);
        Assert.Equal("queued", await feeds.Receive("shop", document));
        const string envelope = """
            SELECT event_id,correlation_id,revision FROM ingestion.outbox
            WHERE event_type='feed.snapshot' AND source='shop' AND grant_version=1 AND schema_version=1
            """;
        async Task<(Guid Event, Guid Correlation)> Identifiers()
        {
            await using var cmd = new NpgsqlCommand(envelope, admin);
            await using var row = await cmd.ExecuteReaderAsync(Cancel);
            Assert.True(await row.ReadAsync(Cancel));
            Assert.Equal(1L, row.GetInt64(2));
            return (row.GetGuid(0), row.GetGuid(1));
        }
        var original = await Identifiers();
        await Execute(admin, """
            UPDATE ingestion.outbox SET document=jsonb_set(document,'{Items,0,Quote,Price}','0'),
                occurred_at=clock_timestamp()-interval '31 seconds'
            """);
        Assert.Equal("rejected", await feeds.Publish());
        await CheckQueue(writer, "published=0 AND rejected=1 AND samples=1 AND pending=0 AND queue_p95>=interval '30 seconds'");
        await Due(admin, "shop");
        Assert.Equal("queued", await feeds.Receive("shop", document));
        var retry = await Identifiers();
        Assert.NotEqual(original.Event, retry.Event);
        Assert.NotEqual(original.Correlation, retry.Correlation);
        await Execute(admin, "UPDATE ingestion.outbox SET occurred_at=clock_timestamp()-interval '2 seconds'");
        Assert.Equal("published", await feeds.Publish());
        await CheckQueue(writer, "published=1 AND rejected=1 AND samples=2 AND pending=0 AND queue_p95>interval '28 seconds'");
    }

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_ingestion")]
    [InlineData("test_projection")]
    public async Task FeedTimingLimitsReadAndWriteAccess(string role)
    {
        var db = await fixture.CreateDatabase();
        await using var connection = await fixture.Connect(db, role);
        if (role == "test_projection") await CheckQueue(connection, "samples=0");
        else await Denied("42501", () => Scalar(connection, "SELECT * FROM projection.feed_health"));
        await Denied("42501", () => Scalar(connection, "SELECT * FROM projection.feed_sample"));
        await Denied("42501", () => Execute(connection, "DELETE FROM projection.feed_sample"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidFeedClocksCannotCreateFastSamples(bool finite)
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await feeds.Register("shop", false);
        Assert.Equal("queued", await feeds.Receive("shop", List(FeedTime)));
        var stamp = finite ? "clock_timestamp()+interval '1 hour'" : "'infinity'::timestamptz";
        await Execute(admin, $"UPDATE ingestion.outbox SET occurred_at={stamp}");
        await CheckQueue(writer, "pending=1 AND invalid_pending=1 AND oldest IS NULL");
        Assert.Equal(finite ? "published" : "rejected", await feeds.Publish());
        await CheckQueue(writer, "pending=0 AND invalid_samples=1 AND samples=0 AND queue_p95 IS NULL AND receipt_p95 IS NULL");
        Assert.Equal(finite ? 1L : 0L, await Scalar(admin, "SELECT count(*) FROM projection.claim"));
        if (finite)
            Assert.Equal(true, await Scalar(admin, "SELECT checked_at<=clock_timestamp() FROM ingestion.feed"));
    }

    [Fact]
    public async Task FeedPercentilesInterpolateAndExcludeInvalidTimes()
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await Execute(admin, """
            INSERT INTO projection.feed_sample(accepted,queue_time,receipt_time)
            VALUES (true,interval '1 second',interval '2 seconds'), (false,interval '21 seconds',interval '42 seconds'),
                   (true,NULL,NULL)
            """);
        await CheckQueue(admin, "samples=2 AND invalid_samples=1 AND queue_p95=interval '20 seconds' AND receipt_p95=interval '40 seconds'");
    }

    [Fact]
    public async Task PublicationWaitsCountBeforeValidationAndDuringWrites()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var blocker = await fixture.Connect(db);
        await feeds.Register("shop", false);
        Assert.Equal("queued", await feeds.Receive("shop", List(FeedTime)));
        await using var before = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin, "SELECT 1 FROM projection.checkpoint FOR UPDATE");
        await using var during = await blocker.BeginTransactionAsync(Cancel);
        await Execute(blocker, "LOCK TABLE projection.claim IN SHARE MODE");
        await using var monitor = await fixture.Connect(db);
        async Task<TimeSpan> AfterClockTick()
        {
            const string time = "SELECT clock_timestamp()-occurred_at FROM ingestion.outbox";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var start = (TimeSpan)(await Scalar(monitor, time))!;
            TimeSpan sample;
            do
            {
                await Task.Delay(1, timeout.Token);
                sample = (TimeSpan)(await Scalar(monitor, time))!;
            }
            while (sample <= start);
            return sample;
        }
        var apply = Scalar(writer, "SELECT projection.apply_next()");
        await WaitForBlock(monitor, admin, writer);
        await CheckQueue(monitor, "pending=1 AND samples=0");
        var first = await AfterClockTick();
        Assert.True(await AfterClockTick() > first);
        await before.CommitAsync(Cancel);
        await WaitForBlock(monitor, blocker, writer);
        var second = await AfterClockTick();
        Assert.True(await AfterClockTick() > second);
        await during.CommitAsync(Cancel);
        Assert.Equal("published", await apply);
        await using var timing = new NpgsqlCommand("SELECT queue_p95,receipt_p95 FROM projection.feed_health", writer);
        await using var row = await timing.ExecuteReaderAsync(Cancel);
        Assert.True(await row.ReadAsync(Cancel));
        Assert.InRange(row.GetFieldValue<TimeSpan>(0), first, second);
        Assert.True(row.GetFieldValue<TimeSpan>(1) >= second);
    }

    [Fact]
    public async Task AnonymousFeedTimingsHaveBoundedStorage()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        await using var admin = await fixture.Connect(db);
        await feeds.Register("shop", false);
        await Execute(admin, """
            INSERT INTO projection.feed_sample(accepted,queue_time,receipt_time)
            SELECT false, interval '1 second', interval '2 seconds' FROM generate_series(1,1024)
            """);
        Assert.Equal("queued", await feeds.Receive("shop", List(FeedTime)));
        await Execute(admin, "UPDATE ingestion.outbox SET occurred_at=clock_timestamp()-interval '31 seconds'");
        Assert.Equal("published", await feeds.Publish());
        await CheckQueue(admin, "published=1 AND rejected=1023 AND samples=1024");
        Assert.Equal(true, await Scalar(admin, """
            SELECT queue_time>=interval '30 seconds' AND receipt_time>=queue_time
            FROM projection.feed_sample WHERE accepted
            """));
    }
}
