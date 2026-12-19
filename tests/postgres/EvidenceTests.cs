using System.Net.Http.Json;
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
    private static readonly Variant Unit = SampleModel("s12-pro");
    private const Usage FieldAccess = Usage.Read | Usage.Store | Usage.Display | Usage.Commercial;
    private static readonly FieldValue Weight = new("v1", "weight", "g", 25);
    private static readonly FieldValue Response = new("v1", "frequency-response", "dB", Curve:
        new("sweep", "3", "coupler", "cal-1", "1", "sealed", "mean", "raw", null,
            [new(20, 0), new(100, -1.3m)]));

    private FieldEvent Claim(string name, FieldValue value, long sequence = 1) =>
        new(Unit, 1, value, name, 1, 1, sequence, $"https://{name}.invalid/product", new(name[0], 64), Now.AddMinutes(-1));

    private static async Task Permit(NpgsqlConnection rights, string name, string kind,
        long version = 1, Usage flags = FieldAccess, string? root = null, string expiry = "1 day")
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT rights.set_field($1,$2,1,$3,$4,$5,$6,'license-v1',clock_timestamp()+$7::interval)
            """, rights);
        foreach (var value in new object[] { name, kind, version, (int)flags, root ?? name, name + ".invalid", expiry })
            cmd.Parameters.AddWithValue(value);
        await cmd.ExecuteNonQueryAsync(Cancel);
    }

    private async Task<string> WithEvidence()
    {
        var db = await Published();
        await using var rights = await fixture.Connect(db, "test_rights");
        await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Unit)}',1,'v1')");
        foreach (string name in new[] { "a", "b", "c" })
        {
            await ChangeGrantAsync(rights, name, new(1, FieldAccess, Now.AddDays(1)), Cancel);
            await Permit(rights, name, Weight.Kind);
            await Permit(rights, name, Response.Kind);
        }
        return db;
    }

    private static async Task<VerifiedField[]> Fields(NpgsqlDataSource reader) =>
        [.. (await new PostgresCatalog(reader).ReadAsync(new([Unit.Id], null, Fields: true), Cancel)).Fields];

    [Theory]
    [InlineData("same-root")]
    [InlineData("same-document")]
    [InlineData("disagreement")]
    [InlineData("different-field")]
    public async Task EvidenceNeedsIndependentAgreement(string problem)
    {
        var db = await WithEvidence();
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var first = Claim("a", Weight);
        Assert.Equal("recorded", await RecordFieldAsync(writer, first, Cancel));
        Assert.Empty(await Fields(reader));
        var other = Claim("b", Weight);
        switch (problem)
        {
            case "same-root":
                await Permit(rights, "b", Weight.Kind, 2, root: "a");
                other = other with { FieldVersion = 2 };
                break;
            case "same-document": other = other with { Digest = first.Digest }; break;
            case "disagreement": other = other with { Value = Weight with { Number = 30 } }; break;
            case "different-field": other = other with { Value = Response }; break;
        }
        Assert.Equal("recorded", await RecordFieldAsync(writer, other, Cancel));
        Assert.Empty(await Fields(reader));
        Assert.Equal("recorded", await RecordFieldAsync(writer, Claim("c", Weight), Cancel));
        if (problem == "disagreement")
        {
            Assert.Empty(await Fields(reader));
            Assert.Equal(true, await Scalar(rights, $"SELECT rights.decide_field('s12-pro','weight','b',1,'{other.Digest}',false)"));
        }
        var current = Assert.Single(await Fields(reader));
        Assert.Equal(Weight, current.Value);
        Assert.Contains(current.Proofs, p => p.Source == "c");
    }

    [Fact]
    public async Task FieldWithdrawalCannotBeReplayedOrRebuilt()
    {
        var db = await WithEvidence();
        await using var admin = await fixture.Connect(db);
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await using var restricted = await reader.OpenConnectionAsync(Cancel);
        foreach (string sql in new[] { "SELECT body FROM projection.evidence", "SELECT * FROM rights.pending_field",
            "SELECT * FROM projection.verified_fields(ARRAY['s12-pro'],0)", "SELECT projection.record_field('{}')" })
            await Denied("42501", () => Execute(restricted, sql));
        var entry = Claim("a", Response);
        Assert.Equal("recorded", await RecordFieldAsync(writer, entry, Cancel));
        Assert.Equal("duplicate", await RecordFieldAsync(writer, entry, Cancel));
        Assert.Equal("gap", await RecordFieldAsync(writer, entry with { Sequence = 3 }, Cancel));
        Assert.Equal("conflict", await RecordFieldAsync(writer, entry with { Digest = new string('f',64) }, Cancel));
        Assert.Empty(await Fields(reader));
        Assert.Equal(false, await Scalar(rights, $"SELECT rights.decide_field('s12-pro','frequency-response','a',1,'bad',true)"));
        Assert.Equal(true, await Scalar(rights, $"SELECT rights.decide_field('s12-pro','frequency-response','a',1,'{entry.Digest}',true)"));
        Assert.Equal(0m, Assert.Single(await Fields(reader)).Value.Curve!.Points[0].Value);
        foreach (string name in new[] { "a", "b" })
            Assert.Equal("recorded", await RecordFieldAsync(writer, Claim(name, Weight), Cancel));

        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        const string path = "products/s12-pro";
        const string query = "?lang=en&market=DE&shipTo=TR&currency=EUR";
        async Task<JsonArray> Curves() =>
            (await client.GetFromJsonAsync<JsonNode>(path+"/measurements"+query, Cancel))!["data"]!.AsArray();
        Assert.Single(await Curves());
        var snapshot = await new PostgresCatalog(reader).ReadAsync(Cancel);
        await Permit(rights, "a", Response.Kind, 2, Usage.None);
        Assert.Empty(await Curves());
        Assert.Equal(Weight, Assert.Single(await Fields(reader)).Value);
        var item = (await client.GetFromJsonAsync<JsonNode>(path+query, Cancel))!["data"]!;
        Assert.Equal("weight", (string)Assert.Single(item["fields"]!.AsArray())!["value"]!["kind"]!);
        Assert.Equal("forbidden", await RecordFieldAsync(writer, entry, Cancel));
        await Denied("P1002", () => Execute(writer,
            $"SELECT projection.rebuild_fields({snapshot.RightsVersion},{snapshot.PublicationVersion})"));
        await Permit(rights, "a", Response.Kind, 3);
        Assert.Equal("forbidden", await RecordFieldAsync(writer, entry with { Sequence = 2 }, Cancel));
        var fresh = await new PostgresCatalog(reader).ReadAsync(Cancel);
        await Execute(admin,"DELETE FROM projection.evidence_head WHERE field='weight'");
        Assert.Empty(await Fields(reader));
        Assert.Equal(2L, await Scalar(writer,
            $"SELECT projection.rebuild_fields({fresh.RightsVersion},{fresh.PublicationVersion})"));
        Assert.Equal(Weight, Assert.Single(await Fields(reader)).Value);
        Assert.Empty(await Curves());
        await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Unit)}',2,'v2')");
        Assert.Empty(await Fields(reader));
        Assert.Equal("invalid", await RecordFieldAsync(writer, Claim("a", Weight, 2), Cancel));
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task WithdrawnEvidenceLeavesOnlyItsSequence()
    {
        var db = await WithEvidence();
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        var entry = Claim("a", Response);
        foreach (var e in new[] { entry, Claim("a", Weight), Claim("b", Weight), Claim("c", Weight) })
            Assert.Equal("recorded", await RecordFieldAsync(writer, e, Cancel));
        Assert.Equal(true, await Scalar(rights, $"SELECT rights.decide_field('s12-pro','frequency-response','a',1,'{entry.Digest}',true)"));
        await Permit(rights, "a", Response.Kind, 2, FieldAccess & ~Usage.Store);
        Assert.Equal(0L, await Scalar(admin,"SELECT count(*) FROM projection.evidence WHERE field='frequency-response'"));
        Assert.Equal(0L, await Scalar(admin,"SELECT count(*) FROM projection.review"));
        Assert.Equal(3L, await Scalar(admin,"SELECT count(*) FROM projection.evidence"));
        await Permit(rights, "a", Response.Kind, 3);
        Assert.Equal("older", await RecordFieldAsync(writer, entry with { FieldVersion = 3 }, Cancel));
        Assert.Equal("recorded", await RecordFieldAsync(writer, entry with { FieldVersion = 3, Sequence = 2 }, Cancel));
        await ChangeGrantAsync(rights, "a", new(2, FieldAccess & ~Usage.Store, Now.AddDays(1)), Cancel);
        Assert.Equal(0L, await Scalar(admin,"SELECT count(*) FROM projection.evidence WHERE source='a'"));
        await Execute(admin, "UPDATE rights.field_grant SET expires_at=clock_timestamp()-interval '1 minute' WHERE source='c'");
        using var expiry = new WorkerProcess("expire", fixture.Connection(db, "test_projection"), true);
        Assert.Equal("expired", await expiry.Output());
        await expiry.Completed();
        Assert.Equal(0L, await Scalar(writer,"SELECT projection.expire_fields()"));
        Assert.Equal("b", await Scalar(admin,"SELECT string_agg(source,',') FROM projection.evidence"));
        await Permit(rights, "c", Weight.Kind, 2);
        Assert.Equal("older", await RecordFieldAsync(writer, Claim("c", Weight) with { FieldVersion = 2 }, Cancel));
    }

    [Fact]
    public async Task EachFieldUseRequiresTwoExplicitGrants()
    {
        var db = await WithEvidence();
        await using var admin = await fixture.Connect(db);
        await using var rights = await fixture.Connect(db, "test_rights");
        var checkpoint = await Scalar(admin, "SELECT rights FROM projection.checkpoint");
        async Task Unchanged()
        {
            Assert.Equal(checkpoint, await Scalar(admin, "SELECT rights FROM projection.checkpoint"));
            Assert.Equal(true, await Scalar(admin, $"""
                SELECT source_version=1 AND version=1 AND allowed={(int)FieldAccess}
                FROM rights.active_field WHERE source='a' AND field='weight'
                """));
        }

        // Only photo originals can grant editing. A field cannot inherit or request it.
        await Denied("23514", () => ChangeGrantAsync(rights, "a",
            new(2, FieldAccess | Usage.EditMedia, Now.AddDays(1)), Cancel));
        await Unchanged();
        await Denied("23514", () => Permit(rights, "a", Weight.Kind, 2, FieldAccess | Usage.EditMedia));
        await Unchanged();

        var uses = Enum.GetValues<Usage>().Where(v => v is not (Usage.None or Usage.EditMedia)).ToArray();
        var all = uses.Aggregate(Usage.None, (mask, use) => mask | use);
        long rev = 1;
        foreach (var denied in uses)
        {
            foreach (var level in new[] { "source", "field", "neither" })
            {
                var sourceFlags = level == "source" ? all & ~denied : all;
                var fieldFlags = level == "field" ? all & ~denied : all;
                await ChangeGrantAsync(rights, "a", new(++rev, sourceFlags, Now.AddDays(1)), Cancel);
                await Execute(rights, $"""
                    SELECT rights.set_field('a','weight',{rev},{rev},{(int)fieldFlags},'a','a.invalid','test',now()+interval '1 hour')
                    """);
                var granted = await Scalar(admin, "SELECT allowed FROM rights.active_field WHERE source='a' AND field='weight'");
                Assert.Equal((int)(level == "neither" ? all : all & ~denied), granted);
            }
        }
    }

    [Fact]
    public async Task FiveProductsCompareOnlyMatchingMeasurementSetups()
    {
        var db = await WithEvidence();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var products = Seed.Variants.OrderByDescending(v => v == Unit).ToArray();
        async Task Curve(int index, string source, string rig)
        {
            var v = products[index];
            var item = Claim(source, Response with { Curve = Response.Curve! with { Rig = rig } }) with { Variant = v };
            Assert.Equal("recorded", await RecordFieldAsync(writer, item, Cancel));
            Assert.Equal(true, await Scalar(rights, $"SELECT rights.decide_field('{v.Id}','frequency-response','{source}',1,'{item.Digest}',true)"));
        }
        foreach (var v in products.Skip(1).Take(2))
            await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(v)}',1,'v1')");
        await Curve(0, "a", "first");
        await Curve(0, "b", "second");
        await Curve(1, "a", "second");
        await Curve(2, "c", "third");
        Assert.Equal(2, (await Fields(reader)).Length);
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        var ids = products.Select(v => v.Id).ToArray();
        using var response = await client.PostAsJsonAsync("comparisons?lang=en&market=DE&shipTo=TR&currency=EUR", new { ids }, Cancel);
        response.EnsureSuccessStatusCode();
        var data = (await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["data"]!.AsArray();
        Assert.Equal(ids, data.Select(row => (string)row!["variant"]!["id"]!));
        var limits = data[1]!["fields"]![0]!["incompatibleWith"]!.AsArray();
        Assert.DoesNotContain(limits, x => (string)x!["variantId"]! == ids[0]);
        Assert.Contains(limits, x => (string)x!["variantId"]! == ids[2] && (string)x!["reason"]! == "rig");
        Assert.Equal(2, limits.Count(x => (string)x!["reason"]! == "missing"));
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task InvalidEvidenceDoesNotAdvanceTheFieldSequence()
    {
        var db = await WithEvidence();
        await using var writer = await fixture.Connect(db, "test_projection");
        var entry = Claim("a", Weight);
        var timestamp = new DateTimeOffset((DateTime)(await Scalar(writer, "SELECT clock_timestamp()"))!);
        Assert.Equal("invalid", await RecordFieldAsync(writer, entry with { ObservedAt = timestamp.AddHours(1) }, Cancel));
        Assert.Equal("invalid", await RecordFieldAsync(writer, entry with { HardwareVersion = 2 }, Cancel));
        Assert.Equal("invalid", await RecordFieldAsync(writer, entry with { Digest = "bad" }, Cancel));
        Assert.Equal("invalid", await RecordFieldAsync(writer, entry with { Variant = Unit with { Model = "Other" } }, Cancel));
        foreach (var malformed in new[] {
            entry with { Value = Weight with { Number = -1 } },
            Claim("a", Response with { Curve = Response.Curve! with { Calibration = "" } }),
            Claim("a", Response with { Curve = Response.Curve! with { Points = [new(200, 1), new(20, 0)] } }) })
        {
            await using var cmd = new NpgsqlCommand("SELECT projection.record_field($1)",writer);
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(malformed));
            Assert.Equal("invalid", await cmd.ExecuteScalarAsync(Cancel));
        }
        Assert.Equal("recorded", await RecordFieldAsync(writer, entry with { ObservedAt = timestamp }, Cancel));
        Assert.Equal("older", await RecordFieldAsync(writer, entry with { Sequence = 2, ObservedAt = timestamp.AddSeconds(-1) }, Cancel));
    }

    [Fact]
    public async Task ExpiredOrUnlicensedEvidenceIsExcluded()
    {
        var db = await WithEvidence();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await Permit(rights, "a", Weight.Kind, 2, Usage.Display);
        var entry = Claim("a", Weight) with { FieldVersion = 2 };
        Assert.Equal("forbidden", await RecordFieldAsync(writer, entry, Cancel));
        await Permit(rights, "a", Weight.Kind, 3, expiry: "-1 minute");
        Assert.Equal("forbidden", await RecordFieldAsync(writer, entry with { FieldVersion = 3 }, Cancel));
        await Permit(rights, "a", Weight.Kind, 4, Usage.Store | Usage.Read);
        Assert.Equal("recorded", await RecordFieldAsync(writer, entry with { FieldVersion = 4 }, Cancel));
        Assert.Equal("recorded", await RecordFieldAsync(writer, Claim("b", Weight), Cancel));
        Assert.Empty(await Fields(reader));
        Assert.Equal("forbidden", await RecordFieldAsync(writer,
            Claim("c", Weight) with { Url = "https://other.invalid/product" }, Cancel));
        Assert.Equal("recorded", await RecordFieldAsync(writer, Claim("c", Weight), Cancel));
        Assert.Equal(Weight, Assert.Single(await Fields(reader)).Value);
        await ChangeGrantAsync(rights, "b", new(2, FieldAccess, Now.AddDays(1)), Cancel);
        Assert.Empty(await Fields(reader));
    }
}
