using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private async Task<string> UpgradeClaims(Func<string, Task>? inspectLegacy = null)
    {
        var db = "upgrade_" + Guid.NewGuid().ToString("N");
        await using var bootstrap = await fixture.Connect("postgres");
        await Execute(bootstrap, $"CREATE DATABASE {db} TEMPLATE template0");
        await using var admin = await fixture.Connect(db);
        var assembly = typeof(LocalPostgres).Assembly;
        var migrations = assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".sql")).Order(StringComparer.Ordinal).ToList();
        var before = migrations.FindIndex(name => name.EndsWith("032_claims.sql"));
        var after = migrations.FindIndex(name => name.EndsWith("033_hardware_identity.sql"));
        Assert.True(before > 0 && after == before + 1);
        const string policy = "SELECT rights FROM projection.checkpoint";
        long? beforeBinding = null;
        for (int i = 0; i < migrations.Count; i++)
        {
            if (i == before)
            {
                await PopulateLegacyData();
                if (inspectLegacy != null) await inspectLegacy(db);
            }
            if (i == after) beforeBinding = (long)(await Scalar(admin, policy))!;
            using var input = new StreamReader(assembly.GetManifestResourceStream(migrations[i])!);
            // Cluster roles are shared with the test template.
            var script = await input.ReadToEndAsync(Cancel);
            await Execute(admin, string.Join('\n', script.Split('\n')
                .Where(line => !line.StartsWith("CREATE ROLE ", StringComparison.Ordinal))));
            if (i == after) Assert.Equal(beforeBinding + 1, await Scalar(admin, policy));
        }
        Assert.NotNull(beforeBinding);
        return db;

        async Task PopulateLegacyData()
        {
            await using var grants = await fixture.Connect(db, "test_rights");
            await using var writer = await fixture.Connect(db, "test_projection");
            await ChangeGrantAsync(grants, "demo", Original, Cancel);
            Assert.True(await PublishAsync(writer, Seed, Cancel));
            await using var feeds = new RefreshDb(fixture, db);
            await StartFeeds(feeds, FeedTime);
            foreach (var item in new[] { Unit, LookupStub.Item })
                await Execute(grants, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(item)}',1,'v1')");
            await Execute(admin, $"""
                INSERT INTO projection.check_history VALUES
                    ('{FeedFixture.Id}',1,'weight','open','{FeedFixture.Now.AddMinutes(-1):O}'),
                    ('{FeedFixture.Id}',1,'weight','published','{FeedFixture.Now:O}')
                """);
        }
    }

    [Fact]
    public async Task UpgradeRetainsDecisionTimesWithoutInventingApprovalVersions()
    {
        var db = await UpgradeClaims();
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        var history = await Events(rights, FeedFixture.Id);
        Assert.Equal(new[] { "published", "open" }, history.Select(d => (string)d["state"]!));
        Assert.Equal(FeedFixture.Now, (DateTimeOffset)history[0]["decided_at"]!);
        Assert.All(history, entry =>
        {
            Assert.Null(entry["publication"]);
            Assert.Null(entry["policy"]);
        });
        var product = Assert.Single(await CurrentClaims(rights, FeedFixture.Id), c => (string)c["topic"]! == "identity");
        Assert.Equal(2, product["evidence"]!.AsArray().Count);
        Assert.All(product["evidence"]!.AsArray(), proof => Assert.Null(proof!["Event"]));
        var active = $"SELECT count(*) FROM projection.identity_record WHERE id='{FeedFixture.Id}'";
        Assert.Equal(0L, await Scalar(admin, active));
        Assert.Equal(1L, await Scalar(admin, $"SELECT count(*) FROM projection.identity_record WHERE id='{Unit.Id}'"));
        await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(LookupStub.Item)}',2,'v2')");
        Assert.Equal(1L, await Scalar(admin, active));
    }

    [Fact]
    public async Task PublicEvidenceFollowsHardwareAcrossAnUpgrade()
    {
        var live = LookupStub.Item;
        var db = await UpgradeClaims(async legacy =>
        {
            await using var grants = await fixture.Connect(legacy, "test_rights");
            await using var publisher = await fixture.Connect(legacy, "test_projection");
            foreach (var source in new[] { "a", "b" })
            {
                await ChangeGrantAsync(grants, source, new(1, FieldAccess, Now.AddDays(1)), Cancel);
                await Permit(grants, source, Weight.Kind);
                await Record(publisher, Unit, source, 1);
                await Record(publisher, live, source, 1);
            }
            await using var reader = new RefreshDb(fixture, legacy);
            await using var app = DemoServer.Create(0, TimeProvider.System, database: reader.Reader);
            await app.StartAsync(Cancel);
            using var old = LoopbackClient.Create(new Uri(app.Urls.Single()));
            await Check(old, Unit, 1);
            await Check(old, live, 1, 515);
        });

        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var feeds = new RefreshDb(fixture, db);
        await using var api = DemoServer.Create(0, TimeProvider.System, database: feeds.Reader);
        await api.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(api.Urls.Single()));
        await Check(client, Unit, 1);
        await Check(client, live, null, 515);
        await Denied("P1001", () => Bind(1));
        await Check(client, live, null, 515);
        await Rebind(2, 515);
        var time = FeedTime;
        await Due(admin, "shop");
        await feeds.Import("shop", FeedFixture.List(time.AddMinutes(1), 510));
        await Check(client, live, 2, 525);
        foreach (var source in new[] { "maker", "shop" })
        {
            var doc = FeedFixture.List(time.AddMinutes(2), source == "maker" ? null : 520);
            FeedFixture.Product(doc)["mpn"] = "A2";
            await Due(admin, source);
            await feeds.Import(source, doc);
            if (source == "maker") await Check(client, live, null, status: HttpStatusCode.NotFound);
        }
        await Check(client, live, null, 535);
        await Rebind(3, 535);
        await Check(client, Unit, 1);

        Task Bind(int version) => Execute(rights,
            $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(live)}',{version},'v{version}')");

        async Task Rebind(int version, decimal price)
        {
            await Bind(version);
            await Check(client, live, null, price);
            await Record(writer, live, "a", version);
            await Check(client, live, null, price);
            await Record(writer, live, "b", version);
            await Check(client, live, version, price);
        }

        static FieldEvent Evidence(Variant item, string source, int version) =>
            Claim(source, Weight with { Revision = $"v{version}", Number = item == Unit ? 25 : 300 + version }, version)
                with { Variant = item, HardwareVersion = version,
                    Digest = new string(source[0], 62) + (item == Unit ? "0" : "1") + version };

        static async Task Record(NpgsqlConnection connection, Variant item, string source, int version) =>
            Assert.Equal("recorded", await RecordFieldAsync(connection, Evidence(item, source, version), Cancel));

        static async Task Check(HttpClient http, Variant item, int? version, decimal? price = null,
            HttpStatusCode status = HttpStatusCode.OK)
        {
            using var response = await http.GetAsync($"products/{item.Id}?lang=en&market=DE&shipTo=FR&currency=EUR", Cancel);
            Assert.Equal(status, response.StatusCode);
            var bytes = await response.Content.ReadAsByteArrayAsync(Cancel);
            if (status == HttpStatusCode.NotFound)
            {
                Assert.DoesNotContain("fields", System.Text.Encoding.UTF8.GetString(bytes));
                return;
            }
            var data = JsonNode.Parse(bytes)!["data"]!;
            Assert.Equal(item.Id, (string?)data["variant"]!["id"]);
            if (price.HasValue) Assert.Equal(price, (decimal?)data["lowestTotal"]);
            var fields = data["fields"]!.AsArray();
            if (version is not int revision)
            {
                Assert.Empty(fields);
                return;
            }
            var field = Assert.Single(fields)!;
            var expected = new[] { Evidence(item, "a", revision), Evidence(item, "b", revision) };
            Assert.Equal(Weight.Kind, (string?)field["value"]!["kind"]);
            Assert.Equal(expected[0].Value.Revision, (string?)field["value"]!["revision"]);
            Assert.Equal(expected[0].Value.Number, (decimal?)field["value"]!["number"]);
            Assert.Equal(expected.Select(e => e.Digest),
                field["proofs"]!.AsArray().Select(p => (string)p!["digest"]!).Order(StringComparer.Ordinal));
        }
    }
}
