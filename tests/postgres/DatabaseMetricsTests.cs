using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Catalog.Contracts;
using Catalog.Intelligence;
using Catalog.PublicApi;
using Npgsql;
using Xunit;
using static Catalog.Publication.PostgresPublisher;
using static Catalog.Tests.SubscriptionFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private DatabaseTimings MeasureCommands(string pool, string db)
    {
        var endpoint = new NpgsqlConnectionStringBuilder(fixture.Connection(db, "test_reader"));
        return new DatabaseTimings(pool, endpoint.Host!, endpoint.Port);
    }

    private sealed class DatabaseTimings : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly ConcurrentQueue<(bool Named, bool Schema, bool Valid)> samples = new();

        internal DatabaseTimings(string expected, string host, int port)
        {
            listener.InstrumentPublished = (instrument, receiver) =>
            {
                if (instrument.Meter.Name == "Npgsql" && instrument.Name == "db.client.operation.duration")
                    receiver.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                // Report only checks. Raw driver labels include the database endpoint.
                var values = tags.ToArray().ToDictionary();
                var named = Equals(values.GetValueOrDefault("db.client.connection.pool.name"), expected);
                var schema = values.Count == 4 && Equals(values.GetValueOrDefault("db.system.name"), "postgresql") &&
                    values.ContainsKey("db.client.connection.pool.name") &&
                    Equals(values.GetValueOrDefault("server.address"), host) &&
                    Equals(values.GetValueOrDefault("server.port"), port);
                samples.Enqueue((named, schema, instrument.Unit == "s" && double.IsFinite(value) && value >= 0));
            });
            listener.Start();
        }

        internal void Check(int commands)
        {
            Assert.Equal(commands, samples.Count);
            Assert.All(samples, row => Assert.True(row.Valid));
            Assert.All(samples, row => Assert.True(row.Schema));
            Assert.All(samples, row => Assert.True(row.Named));
        }

        public void Dispose() => listener.Dispose();
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task ReaderTimingCountsOnlyCommandsInTheRequestedSlice(bool photos, bool pool)
    {
        var db = await Published();
        var settings = new NpgsqlConnectionStringBuilder(fixture.Connection(db,"test_reader"))
        {
            Pooling = pool, ApplicationName = pool ? "example-a" : "example-b"
        };
        await using var reader = ReaderDatabase.Configure(settings.ConnectionString);
        Assert.NotNull(reader);
        Assert.True(await ReaderDatabase.CanServe(reader));
        var product = Seed.Variants.Single(v => v.Id == "ananda-stealth");
        var photo = FixturePhoto(product);
        await using var rights = await fixture.Connect(db,"test_rights");
        await ChangeGrantAsync(rights,photo.GrantKey,
            new(photo.GrantVersion,ProductPhoto.Required,Now.AddHours(1)),Cancel);
        var request = new CatalogRead([product.Id],null,
            Photos: photos ? new Dictionary<string,ProductPhoto> { [product.Id] = photo } : null);
        using var timing = MeasureCommands("catalog.read", db);
        var result = await new PostgresCatalog(reader).ReadAsync(request,Cancel);
        Assert.Equal(product,Assert.Single(result.Variants));
        Assert.Equal(photos,result.Grants.ContainsKey(photo.GrantKey));
        timing.Check(photos ? 2 : 1);
    }

    [Theory]
    [InlineData("accounts")]
    [InlineData("catalog.worker")]
    [InlineData("research")]
    public async Task ServiceTimingUsesTheExpectedPoolName(string role)
    {
        var db = await Published();
        using var timing = MeasureCommands(role, db);
        if (role == "accounts")
        {
            await using var host = new AccountHost(fixture.Connection(db,"test_account"));
            await CheckCommand(host.Database);
        }
        else
        {
            await using var data = role == "research"
                ? ResearchWorker.CreateSource(new(fixture.Connection(db,"test_intelligence")))
                : Operations.WorkerSource(new(fixture.Connection(db,"test_ingestion")));
            await CheckCommand(data);
        }
        timing.Check(1);

        static async Task CheckCommand(NpgsqlDataSource data)
        {
            await using var cmd = data.CreateCommand("SELECT 1");
            Assert.Equal(1,await cmd.ExecuteScalarAsync(Cancel));
        }
    }

    [Theory]
    [InlineData("stats")]
    [InlineData("costs")]
    [InlineData("payments")]
    public async Task ObserverTimingIncludesAuthorizationAndSummary(string mode)
    {
        var db = await Published();
        using var timing = MeasureCommands("catalog.observer", db);
        Assert.Equal(0,await Operations.Print(mode,fixture.Connection(db,"test_observer")));
        timing.Check(2);
    }

    [Fact]
    public async Task MembershipTimingUsesADistinctPoolLabel()
    {
        var db = await Published();
        await using var host = SubscriptionServer(db);
        using var client = await host.Client();
        using var sender = await host.Client();
        await SignIn(host,client,"852");
        await using var admin = await fixture.Connect(db);
        var paid = MembershipBody(await Enroll(admin),2,"paid",PeriodEnd(30),"monthly");
        using var timing = MeasureCommands("membership", db);
        Assert.Equal(204,await Deliver(sender,Guid.NewGuid(),paid));
        timing.Check(1);
    }
}
