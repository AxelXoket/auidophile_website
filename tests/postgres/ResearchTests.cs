using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Intelligence;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const string JobKey = "synthetic-request-1";
    private const string JobQuestion = "Compare bass and comfort. private@example.invalid";
    private const string ActivateResearch = """
        INSERT INTO billing.policy(provider,assistant,research,daily,monthly,concurrency)
            VALUES('local',20,100,200,500,2);
        UPDATE accounts.member SET premium_until=clock_timestamp()+interval '1 hour';
        """;

    private static async Task<HttpResponseMessage> SubmitJob(HttpClient client, string csrf, string key = JobKey,
        string question = JobQuestion, string route = "research", string[]? ids = null, decimal? maximum = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = JsonContent.Create(new ResearchRequest(question, ids ?? ["s12-pro"],
                Destination: maximum == null ? null : new("DE", "TR", "EUR"), Maximum: maximum))
        };
        message.Headers.Add("X-CSRF-Token", csrf);
        message.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(message, Cancel);
    }

    private static async Task<Guid> CreatedJob(HttpClient client, string csrf, string key = JobKey,
        string route = "research", int expected = 202)
    {
        using var response = await SubmitJob(client, csrf, key, route: route);
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonNode>(Cancel);
        var id = (Guid)body!["id"]!;
        Assert.Equal($"/api/v1/research/{id}", response.Headers.Location?.OriginalString);
        return id;
    }

    private static async Task<JsonNode> State(HttpClient client, Guid id, string state, string cost)
    {
        var doc = (await Request(client, HttpMethod.Get, $"research/{id}", 200))!;
        Assert.Equal(state, (string)doc["state"]!);
        Assert.Equal(cost, (string)doc["cost"]!["state"]!);
        return doc;
    }

    [Fact]
    public async Task ConcurrentResearchHasOneReservationAndAnIsolatedKey()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 6);
        using var a = await host.Client();
        using var b = await host.Client();
        var first = await SignIn(host, a, "101");
        var second = await SignIn(host, b, "102");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        using var bad = await SubmitJob(a, first.Token, "short");
        Assert.Equal(422, (int)bad.StatusCode);
        using var hidden = await SubmitJob(a, first.Token, ids: ["s12-pro", "unlisted"]);
        Assert.Equal(422, (int)hidden.StatusCode);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM research.job"));
        var calls = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SubmitJob(a, first.Token)));
        Assert.Equal(1, calls.Count(r => (int)r.StatusCode == 202));
        Assert.Equal(5, calls.Count(r => (int)r.StatusCode == 200));
        Assert.Single(calls.Select(r => r.Headers.Location).Distinct());
        foreach (var call in calls) call.Dispose();
        var task = await CreatedJob(a, first.Token, expected: 200);
        using var conflict = await SubmitJob(a, first.Token, question: "Different question");
        Assert.Equal(409, (int)conflict.StatusCode);
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM billing.reservation"));
        Assert.Equal(3L, await Scalar(admin, "SELECT count(*) FROM research.event"));
        Assert.DoesNotContain("private", (string)(await Scalar(admin, "SELECT intent::text FROM research.job"))!);
        await Request(b, HttpMethod.Get, $"research/{task}", 404);
        await Request(b, HttpMethod.Delete, $"research/{task}", 404, second.Token);
        await Request(b, HttpMethod.Get, $"research/{task}/events", 404);
        Assert.NotEqual(task, await CreatedJob(b, second.Token));
        Assert.NotEqual(task, await CreatedJob(a, first.Token, route: "assistant/messages"));
        await State(a, task, "Queued", "Reserved");
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("monthly")]
    [InlineData("concurrency")]
    public async Task OnlyOneJobFitsTheRemainingQuota(string rule)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 2);
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        await Execute(admin, rule switch
        {
            "daily" => "UPDATE billing.policy SET daily=100",
            "monthly" => "UPDATE billing.policy SET monthly=100",
            _ => "UPDATE billing.policy SET concurrency=1"
        });
        var results = await Task.WhenAll(SubmitJob(client, auth.Token), SubmitJob(client, auth.Token, JobKey+"b"));
        Assert.Equal(new[] { 202, 429 }, results.Select(r => (int)r.StatusCode).Order());
        var limited = results.Single(r => (int)r.StatusCode == 429);
        ResponseTests.Headers(limited);
        Assert.Equal(TimeSpan.FromSeconds(60),limited.Headers.RetryAfter?.Delta);
        Assert.Equal("application/problem+json",limited.Content.Headers.ContentType?.MediaType);
        foreach (var r in results) r.Dispose();
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM billing.reservation"));
    }

    private sealed class SimulatedResearch(string result, Func<Task>? pause = null) : IResearchProvider
    {
        public string Route => "local";
        public int Calls { get; private set; }
        public async Task<ProviderReply> Run(ResearchTask task, Variant[] variants, CancellationToken ct)
        {
            Calls++;
            if (result=="ignored-limit") Assert.Empty(variants);
            else Assert.Equal("s12-pro", Assert.Single(variants).Id);
            Assert.Equal(new[] { "bass", "comfort", "compare" }, task.Intent.Topics);
            if (pause != null) await pause();
            var choice = new CatalogChoice(result == "invented" ? "ghost" : "s12-pro",
                result switch
                {
                    "unsupported" => "made-up",
                    "wireless" or "within-budget" => result,
                    _ => "reference"
                });
            return result switch
            {
                "lost" => throw new IOException(),
                "partial" => new("Interrupted", 7, null),
                "rejected" => new("Failed", 0, null),
                "unknown" => new("Failed", null, null),
                _ => new("Completed", result == "over" ? task.CeilingMicros + 1 : 12, new ResearchReport("en", [choice], []))
            };
        }
    }

    [Theory]
    [InlineData("lost", "Interrupted", "ReconciliationRequired", null)]
    [InlineData("partial", "Interrupted", "PartiallySettled", 7L)]
    [InlineData("unknown", "Failed", "ReconciliationRequired", null)]
    [InlineData("rejected", "Failed", "Released", 0L)]
    [InlineData("invented", "Failed", "PartiallySettled", 12L)]
    [InlineData("unsupported", "Failed", "PartiallySettled", 12L)]
    [InlineData("within-budget", "Failed", "PartiallySettled", 12L)]
    [InlineData("wireless", "Failed", "PartiallySettled", 12L)]
    [InlineData("ignored-limit", "Failed", "PartiallySettled", 12L)]
    [InlineData("over", "Failed", "ReconciliationRequired", null)]
    [InlineData("valid", "Completed", "Settled", 12L)]
    public async Task ProviderDeliveryAndCostAreIndependent(string scenario, string state, string money, long? amount)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        var limit = scenario == "ignored-limit" ? 200m : (decimal?)null;
        using var submission = await SubmitJob(client, auth.Token, maximum: limit);
        Assert.Equal(202, (int)submission.StatusCode);
        var id = (Guid)(await submission.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        var provider = new SimulatedResearch(scenario);
        var worker = new ResearchWorker(data, provider);
        Assert.Equal("processed", await worker.RunOnce(Cancel));
        var body = await State(client, id, state, money);
        Assert.Equal(amount, (long?)body["cost"]!["spentMicros"]);
        Assert.Equal(state == "Completed", body["report"] != null);
        using var replay = await SubmitJob(client, auth.Token, maximum: limit);
        Assert.Equal(200, (int)replay.StatusCode);
        Assert.Equal(id, (Guid)(await replay.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!);
        Assert.Equal("idle", await worker.RunOnce(Cancel));
        Assert.Equal(1, provider.Calls);
        if (amount == null)
        {
            await using var billing = await fixture.Connect(db, "test_billing");
            if (scenario == "over")
                Assert.Equal(101L, await Scalar(billing, "SELECT observed FROM billing.unresolved"));
            Assert.Equal(true, await Scalar(billing, $"SELECT billing.reconcile('{id}',8)"));
            Assert.Equal(false, await Scalar(billing, $"SELECT billing.reconcile('{id}',9)"));
            var settled = await State(client, id, state, "PartiallySettled");
            Assert.Equal(8, (int)settled["cost"]!["spentMicros"]!);
        }
    }

    [Fact]
    public async Task CancelBeforeDispatchReleasesAndOldWorkerCannotPublish()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        var id = await CreatedJob(client, auth.Token);
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        var provider = new SimulatedResearch("valid");
        var worker = new ResearchWorker(data, provider);
        var first = (await worker.Claim(Cancel))!;
        await Execute(admin, "UPDATE research.job SET lease_end=now()");
        var next = (await worker.Claim(Cancel))!;
        Assert.True(next.Generation > first.Generation);
        Assert.Equal("stale", await worker.Execute(first, Cancel));
        await Request(client, HttpMethod.Delete, $"research/{id}", 204, auth.Token);
        await State(client, id, "Cancelled", "Released");
        Assert.Equal("stale", await worker.Execute(next, Cancel));
        Assert.Equal(0, provider.Calls);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("membership")]
    [InlineData("policy")]
    [InlineData("lease")]
    [InlineData("erase")]
    public async Task DispatchCannotBeReplayedAfterInterruption(string cause)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        var id = await CreatedJob(client, auth.Token);
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        var provider = new SimulatedResearch("valid", async () =>
        {
            Assert.Equal(true, await Scalar(admin, "SELECT dispatched_at IS NOT NULL FROM billing.reservation"));
            switch (cause)
            {
                case "cancel": await Request(client, HttpMethod.Delete, $"research/{id}", 204, auth.Token); break;
                case "erase": await Request(client, HttpMethod.Delete, "me", 204, auth.Token); break;
                case "membership":
                    await Execute(admin, "UPDATE accounts.member SET premium_until=now()");
                    await Request(client, HttpMethod.Get, $"research/{id}", 403);
                    await Execute(admin, "UPDATE accounts.member SET premium_until=now()+interval '1 hour'");
                    break;
                case "policy": await Execute(admin, "DELETE FROM billing.policy"); break;
                case "lease": await Execute(admin, "UPDATE research.job SET lease_end=now()"); break;
            }
        });
        var worker = new ResearchWorker(source, provider);
        Assert.Equal("stale", await worker.RunOnce(Cancel));
        Assert.Equal("idle", await worker.RunOnce(Cancel));
        Assert.Equal(1, provider.Calls);
        Assert.Equal(1L, await Scalar(admin, "SELECT count(*) FROM billing.unresolved"));
        if (cause == "erase")
        {
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM research.job"));
            Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM research.event"));
            return;
        }
        var doc = await State(client, id, cause == "lease" ? "Interrupted" : "Cancelled", "ReconciliationRequired");
        Assert.Null(doc["report"]);
        Assert.Equal(id, await CreatedJob(client, auth.Token, expected: 200));
        await Request(client, HttpMethod.Delete, $"research/{id}", 204, auth.Token);
        await using var ledger = await fixture.Connect(db, "test_billing");
        Assert.Equal(true, await Scalar(ledger, $"SELECT billing.reconcile('{id}',12)"));
        Assert.Equal(12L, await Scalar(admin, "SELECT spent FROM billing.reservation"));
    }

    [Fact]
    public async Task ResearchStreamResumesWithoutRepayingAndStopsAtTerminalState()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1);
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        var id = await CreatedJob(client, auth.Token);
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        var provider = new SimulatedResearch("valid");
        Assert.Equal("processed", await new ResearchWorker(source, provider).RunOnce(Cancel));
        var doc = await State(client, id, "Completed", "Settled");
        Assert.Equal("s12-pro", (string)doc["report"]!["choices"]![0]!["variantId"]!);
        async Task<string[]> Events(string? last, int expected, long first = 1)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"research/{id}/events");
            if (last != null) request.Headers.Add("Last-Event-ID", last);
            using var response = await client.SendAsync(request, Cancel);
            Assert.Equal(expected, (int)response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            if (expected != 200) return [];
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            ResponseTests.Headers(response);
            Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
            var frames = (await response.Content.ReadAsStringAsync(Cancel)).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
            return frames.Select((frame, index) =>
            {
                var lines = frame.Split('\n');
                Assert.Equal("event: status", lines[1]);
                var item = JsonNode.Parse(lines[2]["data: ".Length..])!;
                Assert.Equal(id, (Guid)item["id"]!);
                Assert.Equal(first + index, (long)item["sequence"]!);
                Assert.Equal($"id: {id}:{first + index}", lines[0]);
                Assert.Equal(lines[0][4..], (string)item["eventId"]!);
                if (last != null) TestContext.Current.TestOutputHelper!.WriteLine(
                    $"resumed sequence={item["sequence"]} state={item["data"]!["state"]}");
                Assert.Null(item["report"]);
                return (string)item["data"]!["state"]!;
            }).ToArray();
        }
        Assert.Equal(new[] { "Created", "Authorized", "Queued", "Running", "Completed" }, await Events(null, 200));
        Assert.Equal(new[] { "Running", "Completed" }, await Events($"{id}:3", 200, first: 4));
        await Events($"{id}:5", 204);
        await Events($"{id}:6", 410);
        await Events($"{Guid.NewGuid()}:1", 410);
        await Execute(admin, "DELETE FROM research.event WHERE sequence=1");
        await Events($"{id}:1", 410);
        var current = await State(client, id, "Completed", "Settled");
        Assert.Equal(id, (Guid)current["id"]!);
        Assert.Equal(5L, (long)current["sequence"]!);
        Assert.True(JsonNode.DeepEquals(doc["report"], current["report"]));
        Assert.True(JsonNode.DeepEquals(doc["cost"], current["cost"]));
        await Events($"{id}:{current["sequence"]}", 204);
        Assert.Equal(1, provider.Calls);
        var jobs = await Scalar(admin, "SELECT count(*) FROM research.job");
        Assert.Equal(1L, jobs);
        Assert.Equal(id, await Scalar(admin, "SELECT id FROM research.job"));
        var reservations = await Scalar(admin, "SELECT count(*) FROM billing.reservation");
        Assert.Equal(1L, reservations);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"resume jobs={jobs} reservations={reservations} calls={provider.Calls} sequence={current["sequence"]}");
        await Execute(admin, "SELECT rights.change_grant('demo',2,0,now())");
        Assert.Null((await State(client, id, "Completed", "Settled"))["report"]);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("membership")]
    [InlineData("erase")]
    [InlineData("sessions")]
    public async Task OpenResearchStreamRechecksAccessWithoutBlockingThePool(string change)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"), 1);
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        using var remote = await host.Client();
        var proof = change == "sessions" ? (await SignIn(host, remote, "101")).Token : null;
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        var id = await CreatedJob(client, auth.Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await client.GetAsync($"research/{id}/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var lines = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        for (int n = 1; n <= 3; n++)
        {
            Assert.Equal($"id: {id}:{n}", await lines.ReadLineAsync(timeout.Token));
            Assert.Equal("event: status", await lines.ReadLineAsync(timeout.Token));
            Assert.StartsWith("data: ", await lines.ReadLineAsync(timeout.Token));
            Assert.Equal("", await lines.ReadLineAsync(timeout.Token));
        }
        if (change == "membership") await Execute(admin, "UPDATE accounts.member SET premium_until=now()");
        else if (change == "logout") await Request(client, HttpMethod.Post, "logout", 204, auth.Token);
        else if (change == "sessions")
        {
            await Request(remote, HttpMethod.Delete, "sessions", 204, proof);
            await Execute(admin, "UPDATE research.job SET state='Cancelled',sequence=sequence+1");
            Assert.Equal(4L, await Scalar(admin, "SELECT count(*) FROM research.event"));
        }
        else await Request(client, HttpMethod.Delete, "me", 204, auth.Token);
        Assert.Equal("", await lines.ReadToEndAsync(timeout.Token));
        if (change == "sessions")
        {
            using var resume = new HttpRequestMessage(HttpMethod.Get, $"research/{id}/events");
            resume.Headers.Add("Last-Event-ID", $"{id}:3");
            using var rejected = await client.SendAsync(resume, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.Equal(401, (int)rejected.StatusCode);
            Assert.True(rejected.Headers.CacheControl?.NoStore);
            Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task BillingAndResearchRolesHaveSeparatePrivileges()
    {
        var db = await Published();
        foreach (var role in new[] { "test_reader", "test_intelligence", "test_account", "test_billing" })
        {
            await using var session = await fixture.Connect(db, role);
            foreach (var target in new[] { "research.job", "research.event", "billing.reservation", "accounts.member" })
                await Denied("42501", () => Execute(session, $"SELECT * FROM {target}"));
            if (role != "test_billing")
                await Denied("42501", () => Execute(session, "SELECT billing.reconcile(gen_random_uuid(),0)"));
            if (role != "test_intelligence")
                await Denied("42501", () => Execute(session, "SELECT * FROM research.claim('local')"));
        }
    }

    [Fact]
    public async Task ResearchProcessReadsVerifiedVariantsAndFailsClosedAfterWithdrawal()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        using var accepted = await SubmitJob(client, auth.Token, question: "Wireless", route: "assistant/messages", ids: []);
        Assert.Equal(202, (int)accepted.StatusCode);
        var id = (Guid)(await accepted.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
        using (var process = new WorkerProcess("local", fixture.Connection(db, "test_intelligence"), true))
        {
            Assert.Equal("processed", await process.Output());
            await process.Completed();
        }
        var answer = await State(client, id, "Completed", "Settled");
        var picked = Assert.Single(answer["report"]!["choices"]!.AsArray());
        Assert.Equal("airpods-pro-3", (string)picked!["variantId"]!);
        Assert.Equal("wireless", (string)picked["reason"]!);
        using var limited = await SubmitJob(client, auth.Token, JobKey+"limit", maximum: 200m);
        Assert.Equal(202, (int)limited.StatusCode);
        var budgetId = (Guid)(await limited.Content.ReadFromJsonAsync<JsonNode>(Cancel))!["id"]!;
        await using var data = NpgsqlDataSource.Create(fixture.Connection(db, "test_intelligence"));
        Assert.Equal("processed", await new ResearchWorker(data, new LocalResearch()).RunOnce(Cancel));
        var budget = (await State(client, budgetId, "Completed", "Settled"))["report"]!;
        Assert.Empty(budget["choices"]!.AsArray());
        Assert.Equal("price", (string)Assert.Single(budget["gaps"]!.AsArray())!);
        var second = await CreatedJob(client, auth.Token);
        await using var writer = await fixture.Connect(db, "test_projection");
        Assert.True(await Catalog.Publication.PostgresPublisher.PublishAsync(writer, Seed with
        {
            PublicationVersion = Seed.PublicationVersion + 1,
            Variants = [.. Seed.Variants.Where(v => v.Id != "s12-pro")], Listings = [], History = []
        }, Cancel));
        var provider = new SimulatedResearch("valid");
        Assert.Equal("processed", await new ResearchWorker(data, provider).RunOnce(Cancel));
        Assert.Equal(0, provider.Calls);
        await State(client, second, "Failed", "Released");
    }

    [Theory]
    [InlineData("day")]
    [InlineData("month")]
    public async Task QuotaStartsANewUtcPeriod(string period)
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        await Execute(admin, period == "month" ? "UPDATE billing.policy SET monthly=100" :
            "UPDATE billing.policy SET daily=100");
        var original = await CreatedJob(client, auth.Token);
        using var blocked = await SubmitJob(client, auth.Token, JobKey+"b");
        Assert.Equal(429, (int)blocked.StatusCode);
        await Execute(admin, $"UPDATE research.job SET created_at=date_trunc('{period}',now(),'UTC')-interval '1 second'");
        Assert.NotEqual(original, await CreatedJob(client, auth.Token, JobKey+"b"));
    }

    [Fact]
    public async Task ConcurrentRevocationsCloseReservationsOnce()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await using var policy = await fixture.Connect(db);
        await using var other = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        await CreatedJob(client, auth.Token);
        await CreatedJob(client, auth.Token, JobKey+"b");
        await using var block = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin, "SELECT * FROM research.job ORDER BY id FOR UPDATE");
        var one = Execute(policy, "DELETE FROM billing.policy");
        await WaitForBlock(other, admin, policy);
        var two = Execute(other, "UPDATE accounts.member SET premium_until=now()");
        await block.CommitAsync(Cancel);
        await Task.WhenAll(one, two);
        Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM research.event WHERE state='Cancelled'"));
        Assert.Equal(2L, await Scalar(admin, "SELECT count(*) FROM billing.reservation WHERE status='Released'"));
    }

    [Fact]
    public async Task ExpiryWhileWaitingForPolicyDoesNotReserveFunds()
    {
        var db = await Published();
        await using var host = new AccountHost(fixture.Connection(db, "test_account"));
        using var client = await host.Client();
        var auth = await SignIn(host, client, "101");
        await using var admin = await fixture.Connect(db);
        await using var monitor = await fixture.Connect(db);
        await Execute(admin, ActivateResearch);
        await Execute(admin, "UPDATE accounts.member SET premium_until=clock_timestamp()+interval '2 seconds'");
        await using var block = await admin.BeginTransactionAsync(Cancel);
        await Execute(admin, "SELECT * FROM billing.policy FOR UPDATE");
        var submission = SubmitJob(client, auth.Token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        while (await Scalar(monitor, $"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE {admin.ProcessID}=ANY(pg_blocking_pids(pid)))") is not true)
            await Task.Delay(10, limit.Token);
        await Execute(monitor, "SELECT pg_sleep(greatest(0,extract(epoch from premium_until-clock_timestamp()))) FROM accounts.member");
        await block.CommitAsync(Cancel);
        using var result = await submission;
        Assert.Equal(403, (int)result.StatusCode);
        Assert.Equal(0L, await Scalar(admin, "SELECT count(*) FROM billing.reservation"));
    }
}
