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
    private static readonly Variant Earbuds = Seed.Variants.Single(v => v.Id == "airpods-pro-3");
    private static readonly DeviceSetup Lab = new("android", "14.1", "test-phone", "A12", "DE",
        "test-app", "3.1", "le-audio", "anc-enabled");
    private const string DeviceFeature = "anc";
    private const string DeviceField = "compat-" + DeviceFeature;

    private async Task<string> WithDevices()
    {
        var db = await WithEvidence();
        await using var rights = await fixture.Connect(db, "test_rights");
        await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Earbuds)}',1,'r1')");
        foreach (var source in new[] { "a", "b", "c" })
            await Permit(rights, source, DeviceField);
        return db;
    }

    private static CompatibilityEvent CheckDevice(string name, DeviceSetup? setup = null, bool supported = true) =>
        new(Earbuds, 1, name, 1, 1, 1, Document(name[0]), $"https://{name}.invalid/support/1",
            FeedTime, DeviceFeature, setup ?? Lab, supported);

    private static async Task<bool> DecideDevice(NpgsqlConnection rights, Guid key, string digest, bool publish) =>
        (bool)(await Scalar(rights, $"SELECT rights.decide_compatibility('{key}','{digest}',{publish})"))!;

    private static async Task<Guid> ConfirmDevice(NpgsqlConnection writer, NpgsqlConnection rights, CompatibilityEvent doc)
    {
        var key = await RecordCompatibilityAsync(writer, doc, Cancel);
        Assert.NotNull(key);
        Assert.True(await DecideDevice(rights, key.Value, doc.Digest, true));
        return key.Value;
    }

    private static async Task<DeviceFinding[]> Findings(NpgsqlDataSource reader)
    {
        var snapshot = await new PostgresCatalog(reader).ReadAsync(new([Earbuds.Id], null, Fields: true), Cancel);
        return snapshot.Compatibility.SingleOrDefault()?.Results ?? [];
    }

    [Theory]
    [InlineData("platform")]
    [InlineData("os")]
    [InlineData("firmware")]
    [InlineData("device")]
    [InlineData("app")]
    [InlineData("app-version")]
    [InlineData("region")]
    [InlineData("transport")]
    [InlineData("setting")]
    public async Task AgreementIsLocalToOneDeviceSetup(string change)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var other = change switch
        {
            "platform" => Lab with { Platform = "ios" },
            "os" => Lab with { OsVersion = "14.10" },
            "firmware" => Lab with { Firmware = "A13" },
            "device" => Lab with { Device = "test-tablet" },
            "app" => Lab with { App = "test-player" },
            "app-version" => Lab with { AppVersion = "3.2" },
            "region" => Lab with { Region = "FR" },
            "transport" => Lab with { Transport = "bluetooth-classic" },
            _ => Lab with { Setting = "anc-disabled" }
        };
        bool supported = change != "setting";
        await ConfirmDevice(writer, rights, CheckDevice("a", Lab, supported));
        await ConfirmDevice(writer, rights, CheckDevice("b", other, supported));
        Assert.Empty(await Findings(reader));
        await ConfirmDevice(writer, rights, CheckDevice("a", other, supported));
        var match = Assert.Single(await Findings(reader));
        Assert.Equal(other, match.Setup);
        Assert.Equal(supported, match.Supported);
        Assert.Equal(DeviceFeature, match.Feature);
        Assert.Equal(new[] { "a", "b" }, match.Proofs.Select(p => p.Source));
        await ConfirmDevice(writer, rights, CheckDevice("b", Lab, supported));
        Assert.Equal(2, (await Findings(reader)).Length);
        await ConfirmDevice(writer, rights, CheckDevice("c", Lab, !supported));
        Assert.Equal(other, Assert.Single(await Findings(reader)).Setup);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("digest")]
    [InlineData("host")]
    [InlineData("feature")]
    [InlineData("display")]
    [InlineData("pending")]
    public async Task DeviceSupportRequiresTwoApprovedIndependentDocuments(string reason)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var first = CheckDevice("a");
        await ConfirmDevice(writer, rights, first);
        var second = CheckDevice("b");
        switch (reason)
        {
            case "root":
                await Permit(rights, "b", DeviceField, 2, root: "a");
                second = second with { FieldVersion = 2 };
                break;
            case "host":
                await Execute(rights, $"SELECT rights.set_field('b','{DeviceField}',1,2,{(int)FieldAccess},'b','a.invalid','test',now()+interval '1 day')");
                second = second with { FieldVersion = 2, Url = "https://a.invalid/support/2" };
                break;
            case "feature":
                await Permit(rights, "b", "compat-multipoint");
                second = second with { Feature = "multipoint", Setup = Lab with { Setting = "multipoint-enabled" } };
                break;
            case "display":
                await Permit(rights, "b", DeviceField, 2, FieldAccess & ~Usage.Display);
                second = second with { FieldVersion = 2 };
                break;
            case "digest": second = second with { Digest = first.Digest }; break;
        }
        if (reason == "pending") Assert.NotNull(await RecordCompatibilityAsync(writer, second, Cancel));
        else await ConfirmDevice(writer, rights, second);
        Assert.Empty(await Findings(reader));
        await ConfirmDevice(writer, rights, CheckDevice("c"));
        var match = Assert.Single(await Findings(reader));
        Assert.Equal(2, match.Proofs.Length);
        Assert.Contains(match.Proofs, p => p.Source == "c");
    }

    [Theory]
    [InlineData("earlier")]
    [InlineData("same-time")]
    [InlineData("same-number")]
    [InlineData("replay")]
    public async Task WithdrawnSetupKeepsBothReplayBarriers(string reason)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        var first = CheckDevice("a") with { Sequence = 10 };
        var key = await ConfirmDevice(writer, rights, first);
        Assert.True(await DecideDevice(rights, key, first.Digest, false));
        var fresh = first with { Sequence = 11, ObservedAt = first.ObservedAt.AddSeconds(1) };
        var stale = reason switch
        {
            "earlier" => fresh with { ObservedAt = first.ObservedAt.AddDays(-1) },
            "same-time" => fresh with { ObservedAt = first.ObservedAt },
            "same-number" => fresh with { Sequence = 10 },
            _ => first
        };
        Assert.Null(await RecordCompatibilityAsync(writer, stale, Cancel));
        await ConfirmDevice(writer, rights, fresh);
    }

    [Theory]
    [InlineData("feature")]
    [InlineData("setting")]
    [InlineData("context")]
    [InlineData("firmware")]
    [InlineData("model")]
    [InlineData("os")]
    [InlineData("region")]
    [InlineData("app")]
    [InlineData("url")]
    [InlineData("source-version")]
    [InlineData("field-version")]
    [InlineData("revision")]
    [InlineData("variant")]
    [InlineData("future")]
    [InlineData("expired")]
    [InlineData("transport")]
    [InlineData("implicit")]
    public async Task DeviceDocumentsCannotAssumeMissingConditions(string gap)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        var doc = CheckDevice("a");
        var invalid = gap switch
        {
            "feature" => doc with { Feature = "weight" },
            "setting" => doc with { Setup = Lab with { Setting = "unknown" } },
            "context" => doc with { Setup = Lab with { Setting = "not-applicable" } },
            "firmware" => doc with { Setup = Lab with { Firmware = "*" } },
            "model" => doc with { Setup = Lab with { Device = "unknown" } },
            "os" => doc with { Setup = Lab with { OsVersion = "latest" } },
            "region" => doc with { Setup = Lab with { Region = "all" } },
            "app" => doc with { Setup = Lab with { App = "none" } },
            "url" => doc with { Url = "https://other.invalid/info" },
            "source-version" => doc with { SourceVersion = 2 },
            "field-version" => doc with { FieldVersion = 2 },
            "revision" => doc with { HardwareVersion = 2 },
            "variant" => doc with { Variant = Earbuds with { Model = "Other" } },
            "future" => doc with { ObservedAt = DateTimeOffset.UtcNow.AddDays(1) },
            "expired" => doc with { ObservedAt = DateTimeOffset.UtcNow.AddDays(-366) },
            "transport" => doc with { Setup = Lab with { Transport = "unknown" } },
            _ => doc with { Setup = Lab with { Setting = "enabled" } }
        };
        Assert.Null(await RecordCompatibilityAsync(writer, invalid, Cancel));
        await ConfirmDevice(writer, rights, doc);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("unspecified")]
    [InlineData("setting")]
    [InlineData("disabled")]
    public async Task AudioSharingNeedsAnExplicitConnectionAndSetting(string reason)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var setup = Lab with { Setting = "audio-sharing-enabled", App = "none", AppVersion = "none" };
        var incomplete = reason switch
        {
            "transport" => setup with { Transport = "bluetooth-classic" },
            "unspecified" => setup with { Setting = "unknown" },
            "setting" => setup with { Setting = "anc-enabled" },
            _ => setup with { Setting = "audio-sharing-disabled" }
        };
        foreach (var source in new[] { "a", "b" })
        {
            await Permit(rights, source, "compat-audio-sharing");
            var item = CheckDevice(source, setup) with { Feature = "audio-sharing" };
            Assert.Null(await RecordCompatibilityAsync(writer, item with { Setup = incomplete }, Cancel));
            Assert.Empty(await Findings(reader));
            await ConfirmDevice(writer, rights, item);
        }
        var result = Assert.Single(await Findings(reader));
        Assert.Equal(setup, result.Setup);
        Assert.True(result.Supported);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong-digest")]
    [InlineData("wrong-source")]
    [InlineData("newer-proposal")]
    [InlineData("older-document")]
    [InlineData("destination-used")]
    public async Task CorrectedDeviceRecordMovesOnlyTheReviewedObservation(string mode)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var original = CheckDevice("a");
        var key = await ConfirmDevice(writer, rights, original);
        var other = await ConfirmDevice(writer, rights, CheckDevice("b"));
        var newer = Lab with { OsVersion = "14.10" };
        await ConfirmDevice(writer, rights, CheckDevice("b", newer));
        if (mode == "destination-used") await ConfirmDevice(writer, rights, CheckDevice("a", newer));
        if (mode == "newer-proposal")
            Assert.NotNull(await RecordCompatibilityAsync(writer, original with
                { Sequence = 2, ObservedAt = original.ObservedAt.AddSeconds(1) }, Cancel));
        var replacement = original with { Setup = newer, Digest = Document('c'), Sequence = 2,
            ObservedAt = original.ObservedAt.AddMinutes(mode == "older-document" ? -1 : 1) };
        var next = await RecordCompatibilityAsync(writer, replacement, Cancel);
        Assert.NotNull(next);
        var target = mode == "wrong-source" ? other : key;
        var digest = mode == "wrong-source" ? Document('b') : mode == "wrong-digest" ? Document('f') : original.Digest;
        string command = $"SELECT rights.decide_compatibility('{next}','{replacement.Digest}',true,'{target}','{digest}')";
        Assert.Equal(mode == "valid", await Scalar(rights, command));
        Assert.Equal(false, await Scalar(rights, command));
        var visible = await Findings(reader);
        Assert.Equal(mode == "destination-used" ? 2 : 1, visible.Length);
        if (mode == "valid")
        {
            Assert.Equal(newer, Assert.Single(visible).Setup);
            Assert.Null(await RecordCompatibilityAsync(writer, original, Cancel));
        }
        else Assert.Contains(visible, x => x.Setup == Lab);
    }

    [Fact]
    public async Task LatestReviewedSetupSurvivesOnlyUntilReplacementOrRemoval()
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var rival = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var first = CheckDevice("a");
        var key = await ConfirmDevice(writer, rights, first);
        await ConfirmDevice(writer, rights, CheckDevice("b"));
        var correction = first with { Sequence = 2, Supported = false, ObservedAt = first.ObservedAt.AddSeconds(1) };
        var pending = await RecordCompatibilityAsync(writer, correction, Cancel);
        Assert.NotNull(pending);
        correction = correction with { Sequence = 3, ObservedAt = first.ObservedAt.AddSeconds(2) };
        var current = await RecordCompatibilityAsync(writer, correction, Cancel);
        Assert.NotNull(current);
        Assert.False(await DecideDevice(rights, pending.Value, correction.Digest, true));
        Assert.False(await DecideDevice(rights, current.Value, Document('c'), true));
        Assert.True(Assert.Single(await Findings(reader)).Supported);
        var decisions = await Task.WhenAll(DecideDevice(rights, current.Value, correction.Digest, true),
            DecideDevice(rival, current.Value, correction.Digest, true));
        Assert.Single(decisions, value => value);
        Assert.False(await DecideDevice(rights, key, first.Digest, false));
        Assert.Empty(await Findings(reader));
        await ConfirmDevice(writer, rights, CheckDevice("c", supported: false));
        Assert.Empty(await Findings(reader));
        Assert.True(await DecideDevice(rights, current.Value, correction.Digest, false));
        Assert.Empty(await Findings(reader));
        Assert.False(await DecideDevice(rights, current.Value, correction.Digest, false));
    }

    [Theory]
    [InlineData("field")]
    [InlineData("source")]
    [InlineData("hardware")]
    [InlineData("field-expiry")]
    [InlineData("source-expiry")]
    [InlineData("retention")]
    public async Task ObsoleteDeviceProofIsHiddenBeforeCleanup(string reason)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var doc = CheckDevice("a");
        await ConfirmDevice(writer, rights, doc);
        await ConfirmDevice(writer, rights, CheckDevice("b"));
        Assert.Single(await Findings(reader));
        switch (reason)
        {
            case "field":
                await Permit(rights, "a", DeviceField, 2, Usage.None);
                await Permit(rights, "a", DeviceField, 3);
                doc = doc with { FieldVersion = 3 };
                break;
            case "source":
                await ChangeGrantAsync(rights, "a", new(2, Usage.None, Now.AddDays(1)), Cancel);
                break;
            case "hardware":
                await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Earbuds)}',2,'r2')");
                break;
            case "field-expiry":
                await Execute(admin, $"UPDATE rights.field_grant SET expires_at=now()-interval '1 day' WHERE field='{DeviceField}' AND source='a'");
                break;
            case "source-expiry":
                await Execute(admin, "UPDATE rights.source SET expires_at=now()-interval '1 day' WHERE source='a'");
                break;
            default:
                await Execute(admin, "UPDATE projection.compatibility SET observed_at=now()-interval '366 days' WHERE source='a'");
                break;
        }
        Assert.Empty(await Findings(reader));
        const string count = "SELECT count(*) FROM projection.compatibility WHERE source='a'";
        bool delayed = reason is "field-expiry" or "source-expiry" or "retention";
        Assert.Equal(delayed || reason == "hardware" ? 1L : 0L, await Scalar(admin, count));
        Assert.Equal(delayed ? 1L : 0L, await Scalar(writer, "SELECT projection.expire_fields()"));
        Assert.Equal(0L, await Scalar(writer, "SELECT projection.expire_fields()"));
        if (reason != "hardware") Assert.Equal(0L, await Scalar(admin, count));
        Assert.Null(await RecordCompatibilityAsync(writer, doc, Cancel));
        Assert.Empty(await Findings(reader));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("field")]
    [InlineData("hardware")]
    public async Task DeviceApprovalRechecksRightsAfterWaiting(string reason)
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reviewer = await fixture.Connect(db, "test_rights");
        await using var monitor = await fixture.Connect(db);
        var doc = CheckDevice("a");
        var key = await RecordCompatibilityAsync(writer, doc, Cancel);
        Assert.NotNull(key);
        await using var transaction = await rights.BeginTransactionAsync(Cancel);
        if (reason == "source") await ChangeGrantAsync(rights, "a", new(2, Usage.None, Now.AddDays(1)), Cancel);
        else if (reason == "field") await Permit(rights, "a", DeviceField, 2, Usage.None);
        else await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(Earbuds)}',2,'r2')");
        var decision = DecideDevice(reviewer, key.Value, doc.Digest, true);
        await WaitForBlock(monitor, rights, reviewer);
        await transaction.CommitAsync(Cancel);
        Assert.False(await decision);
        Assert.Equal(0L, await Scalar(reviewer, "SELECT count(*) FROM rights.compatibility_checks"));
    }

    [Fact]
    public async Task OnlyTheRightsRoleCanReviewDeviceEvidence()
    {
        var db = await WithDevices();
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = await fixture.Connect(db, "test_reader");
        await using var rights = await fixture.Connect(db, "test_rights");
        var item = CheckDevice("a");
        var key = await RecordCompatibilityAsync(writer, item, Cancel);
        Assert.NotNull(key);
        foreach (var role in new[] { writer, reader })
        {
            await Denied("42501", () => Scalar(role, "SELECT * FROM rights.compatibility_checks"));
            await Denied("42501", () => DecideDevice(role, key.Value, item.Digest, true));
        }
        await Denied("42501", () => Scalar(reader, "SELECT * FROM projection.compatibility"));
        await Denied("42501", () => RecordCompatibilityAsync(rights, CheckDevice("b"), Cancel));
        await Denied("42501", () => RecordCompatibilityAsync(reader, CheckDevice("b"), Cancel));
        Assert.True(await DecideDevice(rights, key.Value, item.Digest, true));
    }

    private const string DeviceMarket = "?lang=en&market=DE&shipTo=FR&currency=EUR";

    [Fact]
    public async Task ComparisonKeepsEachDeviceLimitWithItsProduct()
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        var products = Seed.Variants.OrderByDescending(x => x == Earbuds).ToArray();
        var last = products[^1];
        if (last != Unit) await Execute(rights, $"SELECT rights.bind_hardware('{JsonSerializer.Serialize(last)}',1,'v1')");
        var time = FeedTime;
        foreach (var product in new[] { Earbuds, last })
        {
            for (var n = 1; n <= (product == Earbuds ? 25 : 24); n++)
            {
                var setup = Lab with { Firmware = $"F{n}" };
                foreach (var source in new[] { "a", "b" })
                    await ConfirmDevice(writer, rights, CheckDevice(source, setup) with
                        { Variant = product, ObservedAt = time.AddSeconds(n) });
            }
        }
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        foreach (var ids in new[] { products.Select(v => v.Id).ToArray(), products.Reverse().Select(v => v.Id).ToArray() })
        {
            using var response = await client.PostAsJsonAsync("comparisons" + DeviceMarket, new { ids }, Cancel);
            response.EnsureSuccessStatusCode();
            var data = (await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["data"]!.AsArray();
            Assert.Equal(5, data.Count);
            Assert.Equal(ids, data.Select(row => (string)row!["variant"]!["id"]!));
            foreach (var row in data)
            {
                var code = (string)row!["variant"]!["id"]!;
                var info = row["compatibility"];
                if (code != Earbuds.Id && code != last.Id)
                {
                    Assert.Null(info);
                    continue;
                }
                Assert.Equal(code, (string)info!["variantId"]!);
                Assert.Equal(code == Earbuds.Id, (bool)info["truncated"]!);
                var items = info["results"]!.AsArray();
                Assert.Equal(24, items.Count);
                Assert.Equal(Enumerable.Range(code == Earbuds.Id ? 2 : 1, 24).Reverse().Select(n => $"F{n}"),
                    items.Select(item => (string)item!["setup"]!["firmware"]!));
            }
        }
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task DeviceWorkerRequiresApprovalBeforePublicDetail()
    {
        var db = await WithDevices();
        var input = CheckDevice("a");
        string body = JsonSerializer.Serialize(input);
        async Task Submit(string json, int exit, string? output = null)
        {
            using var process = new WorkerProcess("compatibility", fixture.Connection(db, "test_projection"), input: json);
            if (output != null) Assert.Equal(output, await process.Output());
            await process.Completed(exit);
        }
        await Submit(body.Insert(1, "\"Supported\":false,"), 1);
        await Submit(body.Insert(1, "\"Comment\":\"irrelevant\","), 1);
        await Submit(JsonSerializer.Serialize(input with { Setup = Lab with { Setting = "unknown" } }), 1, "rejected");
        await Submit(body, 0, "pending");
        await Submit(body, 1, "rejected");
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var reader = NpgsqlDataSource.Create(fixture.Connection(db, "test_reader"));
        await ConfirmDevice(writer, rights, CheckDevice("b"));
        await using var app = DemoServer.Create(0, TimeProvider.System, database: reader);
        await app.StartAsync(Cancel);
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        async Task<JsonNode> Get(string path)
        {
            using var response = await client.GetAsync(path, Cancel);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore);
            return (await response.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["data"]!;
        }
        string detail = "products/" + Earbuds.Id + DeviceMarket;
        Assert.Null((await Get(detail))["compatibility"]);
        var key = (Guid)(await Scalar(rights, "SELECT key FROM rights.compatibility_checks WHERE NOT approved"))!;
        Assert.True(await DecideDevice(rights, key, input.Digest, true));
        var info = (await Get(detail))["compatibility"]!;
        Assert.Equal("r1", (string)info["revision"]!);
        Assert.False((bool)info["truncated"]!);
        var item = Assert.Single(info["results"]!.AsArray())!;
        Assert.Equal(DeviceFeature, (string)item["feature"]!);
        Assert.Equal(input.Setup, item["setup"]!.Deserialize<DeviceSetup>(JsonSerializerOptions.Web));
        Assert.Equal(new[] { "feature", "proofs", "setup", "supported" }, item.AsObject().Select(x => x.Key).Order(StringComparer.Ordinal));
        var documents = item["proofs"]!.AsArray();
        Assert.Equal(2, documents.Count);
        Assert.Equal(input.Url, (string)documents[0]!["url"]!);
        Assert.Equal(input.Digest, (string)documents[0]!["digest"]!);
        foreach (var path in new[] { "products" + DeviceMarket, "search" + DeviceMarket + "&q=AirPods" })
        {
            var known = Assert.Single((await Get(path)).AsArray(), row => (string)row!["variant"]!["id"]! == Earbuds.Id);
            Assert.Null(known!["compatibility"]);
        }
        await Permit(rights, "a", DeviceField, 2, Usage.None);
        Assert.Null((await Get(detail))["compatibility"]);
        await app.StopAsync(Cancel);
    }

    [Fact]
    public async Task CompatibilityExpirySharesTheCleanupBudget()
    {
        var db = await WithDevices();
        await using var rights = await fixture.Connect(db, "test_rights");
        await using var writer = await fixture.Connect(db, "test_projection");
        await using var admin = await fixture.Connect(db);
        var input = CheckDevice("a");
        await using var load = new NpgsqlCommand("""
            SELECT count(projection.submit_compatibility(jsonb_set($1,'{Setup,Firmware}',to_jsonb('R'||n))))
            FROM generate_series(1,257) AS n
            """, writer);
        load.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb, JsonSerializer.Serialize(input));
        Assert.Equal(257L, await load.ExecuteScalarAsync(Cancel));
        Assert.Equal("recorded", await RecordFieldAsync(writer, Claim("a", Weight), Cancel));
        Assert.Equal(0L, await Scalar(writer, "SELECT projection.expire_fields()"));
        await Execute(admin, "UPDATE rights.source SET expires_at=now()-interval '1 day' WHERE source='a'");
        Assert.Equal(0L, await Scalar(rights, "SELECT count(*) FROM rights.compatibility_checks"));
        Assert.Equal(256L, await Scalar(writer, "SELECT projection.expire_fields()"));
        Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM projection.compatibility"));
        using var worker = new WorkerProcess("expire", fixture.Connection(db, "test_projection"), true);
        Assert.Equal("expired", await worker.Output());
        await worker.Completed();
        Assert.Equal(0L, await Scalar(writer, "SELECT projection.expire_fields()"));
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM projection.compatibility"));
        Assert.Equal(257L, await Scalar(admin, "SELECT count(*) FROM projection.compatibility_cursor"));
    }

}

public sealed class DeviceBoundaryTests
{
    [Theory]
    [InlineData("expiry")]
    [InlineData("future")]
    [InlineData("one")]
    [InlineData("search")]
    [InlineData("browse")]
    [InlineData("variant")]
    public void DeviceProofMustStillApplyWhenTheResponseIsBuilt(string reason)
    {
        var at = DateTimeOffset.UnixEpoch;
        var seed = DemoServer.Seed(at).Read(at);
        var target = seed.Variants[0];
        var setup = new DeviceSetup("ios", "26", "phone", "A1", "DE", "none", "none", "usb", "not-applicable");
        var a = new SourceProof("a", "https://a.invalid/doc", 1, 1, "test", new string('a',64), at, at.AddMinutes(2));
        var b = a with { Source = "b", Url = "https://b.invalid/doc", Digest = new string('b',64) };
        DeviceSupport Result(SourceProof[] proofs) =>
            new(target.Id, "r1", false, [new("microphone", setup, true, proofs)]);
        var snapshot = seed with { Compatibility = [Result([a, b])] };
        var context = new CatalogQuery("en", "DE", "FR", "EUR");
        var visible = new CatalogView(snapshot, context, at).Product(target).Compatibility;
        Assert.NotNull(visible);
        Assert.True(Assert.Single(visible.Results).Supported);
        var invalid = reason switch
        {
            "expiry" => snapshot with { Compatibility = [Result([a, b with { ExpiresAt = at }])] },
            "future" => snapshot with { Compatibility = [Result([a with { ObservedAt = at.AddTicks(1) }, b])] },
            "one" => snapshot with { Compatibility = [Result([a])] },
            "browse" => snapshot with { Window = new([target.Id], false, at.AddDays(1), [], []) },
            _ => snapshot
        };
        var view = new CatalogView(invalid, context, at, reason == "search");
        Assert.Null(view.Product(reason == "variant" ? seed.Variants[1] : target).Compatibility);
        if (reason == "expiry")
        {
            var stale = invalid.Compatibility.Single().Results.Single() with { Supported = false };
            var pair = visible with { Results = [stale, visible.Results.Single()] };
            var mixed = new CatalogView(snapshot with { Compatibility = [pair] }, context, at);
            Assert.True(Assert.Single(mixed.Product(target).Compatibility!.Results).Supported);
        }
    }
}
