using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;
using static FeedFixture;
using static Catalog.Tests.DatabaseFixture;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private sealed class WorkerProcess : IDisposable
    {
        private readonly Process process;

        internal static ProcessStartInfo Command(bool input = false, bool errors = true)
        {
            var host = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            var info = new ProcessStartInfo
            {
                FileName = host == null ? "dotnet" : Path.Combine(host, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = input,
                RedirectStandardError = errors, CreateNoWindow = true
            };
            info.Environment.Clear();
            foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "DOTNET_ROOT", "DOTNET_CLI_HOME" })
                info.Environment[key] = Environment.GetEnvironmentVariable(key);
            info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "PIP_INDEX_URL", "npm_config_registry" })
                info.Environment[key] = "http://127.0.0.1:1";
            info.Environment["NO_PROXY"] = "";
            return info;
        }

        internal WorkerProcess(ProcessStartInfo command) => process = Process.Start(command)!;

        public WorkerProcess(string mode, string database, bool once = false, string? input = null,
            string? photo = null, string? directory = null, string? observer = null)
        {
            var info = Command(input != null, mode is "stats" or "costs" or "payments" or "serve");
            info.ArgumentList.Add(Executable(mode));
            info.ArgumentList.Add(mode);
            if (once) info.ArgumentList.Add("--once");
            if (photo != null)
            {
                info.ArgumentList.Add(photo);
                info.Environment["CATALOG_CONTACT_SITE"] = ContactSite;
            }
            if (directory != null) info.Environment["CATALOG_PHOTOS"] = directory;
            info.Environment[mode == "local" ? "RESEARCH_DATABASE" : "CATALOG_DATABASE"] = database;
            if (observer != null) info.Environment["CATALOG_OBSERVER_DATABASE"] = observer;
            info.Environment["CATALOG_PORT"] = "0";
            process = Process.Start(info)!;
            if (input != null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }
        }

        public static string Executable(string mode)
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            return mode == "local"
                ? Path.Combine(root.FullName, "services", "intelligence", "bin", output.Parent.Name, output.Name, "Intelligence.dll")
                : Path.Combine(root.FullName, "worker", "bin", output.Parent.Name, output.Name, "CatalogWorker.dll");
        }

        public async Task<string> Output()
        {
            var line = await process.StandardOutput.ReadLineAsync(Cancel).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Cancel);
            return line ?? throw new InvalidOperationException("Worker exited without a result.");
        }

        public async Task Completed(int expected = 0)
        {
            await process.WaitForExitAsync(Cancel).WaitAsync(TimeSpan.FromSeconds(10), Cancel);
            Assert.Equal(expected, process.ExitCode);
        }

        public async Task<string> Summary(int code, string error = "")
        {
            var output = process.StandardOutput.ReadToEndAsync(Cancel);
            var errors = process.StandardError.ReadToEndAsync(Cancel);
            await Completed(code);
            Assert.Equal(error, (await errors).Trim());
            return (await output).Trim();
        }

        public async Task Refused(int code, string message)
        {
            var errors = process.StandardError.ReadToEndAsync(Cancel);
            var address = await process.StandardOutput.ReadLineAsync(Cancel).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Cancel);
            Assert.Null(address);
            await Completed(code);
            Assert.Equal(message, (await errors).Trim());
        }

        public void Dispose()
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            process.Dispose();
        }
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("test_projection")]
    [InlineData("test_account")]
    [InlineData("test_billing")]
    [InlineData("test_rights")]
    [InlineData("test_membership")]
    [InlineData("test_observer")]
    [InlineData("test_ingestion")]
    [InlineData("test_intelligence")]
    [InlineData("test_alerts")]
    [InlineData("test_checks")]
    public async Task ReaderOnlyAcceptsItsDedicatedLogin(string login)
    {
        var db = await fixture.CreateDatabase();
        using var server = new WorkerProcess("serve", fixture.Connection(db, login));
        await server.Refused(1, "Catalog reader unavailable.");
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("delegation")]
    [InlineData("additional")]
    [InlineData("indirect")]
    public async Task ReaderNeedsEffectiveAccessWithoutOtherMemberships(string kind)
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        // Keep the shared test logins unchanged. These names exist only in the temporary cluster.
        var login = "login_" + db;
        var extra = "extra_" + db;
        var connection = fixture.Connection(db, login);
        var password = new Npgsql.NpgsqlConnectionStringBuilder(connection).Password;
        var membership = kind switch
        {
            "inactive" => $"GRANT catalog_reader TO {login} WITH INHERIT FALSE",
            "delegation" => $"GRANT catalog_reader TO {login} WITH ADMIN TRUE",
            "additional" => $"GRANT catalog_reader,{extra} TO {login}",
            "indirect" => $"GRANT catalog_reader TO {extra}; GRANT {extra} TO {login}",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        await Execute(admin, $"""
            CREATE ROLE {login} LOGIN PASSWORD '{password}';
            CREATE ROLE {extra} NOLOGIN;
            {membership}
            """);
        await using var check = await fixture.Connect(db, login);
        Assert.Equal(true, await Scalar(check, "SELECT pg_has_role('catalog_reader','MEMBER')"));
        Assert.Equal(kind != "inactive", await Scalar(check, "SELECT pg_has_role('catalog_reader','USAGE')"));
        using var server = new WorkerProcess("serve", connection);
        await server.Refused(1, "Catalog reader unavailable.");
    }

    [Theory]
    [InlineData("GRANT CREATE ON SCHEMA public TO test_reader")]
    [InlineData("GRANT CREATE ON SCHEMA read_model TO test_reader")]
    [InlineData("GRANT CREATE ON DATABASE {db} TO test_reader")]
    [InlineData("GRANT USAGE ON SCHEMA accounts TO test_reader")]
    [InlineData("GRANT UPDATE ON projection.variant TO test_reader")]
    [InlineData("GRANT UPDATE (body) ON projection.variant TO test_reader")]
    [InlineData("REVOKE USAGE ON SCHEMA read_model FROM catalog_reader")]
    [InlineData("REVOKE EXECUTE ON FUNCTION read_model.browse FROM catalog_reader")]
    [InlineData("REVOKE EXECUTE ON FUNCTION read_model.detail FROM catalog_reader")]
    [InlineData("REVOKE EXECUTE ON FUNCTION read_model.slice FROM catalog_reader")]
    [InlineData("REVOKE EXECUTE ON FUNCTION read_model.photo_grants FROM catalog_reader")]
    [InlineData("REVOKE EXECUTE ON FUNCTION read_model.priced_product FROM catalog_reader")]
    public async Task ReaderRejectsUnexpectedPrivilegesOrMissingReads(string change)
    {
        var db = await fixture.CreateDatabase();
        await using var admin = await fixture.Connect(db);
        await Execute(admin, change.Replace("{db}", db));
        using var server = new WorkerProcess("serve", fixture.Connection(db, "test_reader"));
        await server.Refused(1, "Catalog reader unavailable.");
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("database")]
    [InlineData("login")]
    [InlineData("multi")]
    public async Task ReaderDoesNotAnnounceInvalidConfiguration(string kind)
    {
        var db = await fixture.CreateDatabase();
        var login = new Npgsql.NpgsqlConnectionStringBuilder(fixture.Connection(db, "test_reader"));
        if (kind == "login") Assert.True(login.Remove("Username"));
        if (kind == "database") Assert.True(login.Remove("Database"));
        var connection = kind switch
        {
            "malformed" => "unknown.sample=private-example",
            "multi" => login.ConnectionString + ";Host=127.0.0.1,127.0.0.1;SSL Mode=VerifyFull",
            _ => login.ConnectionString
        };
        using var server = new WorkerProcess("serve", connection);
        await server.Refused(2, "Invalid catalog reader configuration.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaderStartsWithAWorkingReadOnlyCatalog(bool pool)
    {
        var db = await Published();
        await using var admin = await fixture.Connect(db);
        // Inspect the request connection itself, including when the startup connection was closed.
        await Execute(admin, """
            ALTER FUNCTION read_model.browse(jsonb,jsonb) RENAME TO fixture_browse;
            CREATE FUNCTION read_model.browse(req jsonb,target jsonb) RETURNS jsonb
              LANGUAGE sql STABLE SECURITY INVOKER AS $$
                SELECT read_model.fixture_browse(req,target)
                WHERE current_setting('transaction_read_only') = 'on' AND current_user='test_reader'
            $$;
            REVOKE ALL ON FUNCTION read_model.browse FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION read_model.browse TO catalog_reader;
            """);
        var login = new Npgsql.NpgsqlConnectionStringBuilder(fixture.Connection(db, "test_reader"))
        {
            Pooling = pool, Options = "-c statement_timeout=5000"
        };
        using var server = new WorkerProcess("serve", login.ConnectionString);
        using var client = LoopbackClient.Create(new Uri(await server.Output()));
        using var response = await client.GetAsync("products" + DestinationQuery, Cancel);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonNode>(Cancel);
        Assert.False((bool)page!["synthetic"]!);
        Assert.Equal(Seed.Variants.Select(v => v.Id).Order(), page["data"]!.AsArray()
            .Select(row => (string)row!["variant"]!["id"]!).Order());
    }

    [Fact]
    public async Task WorkerCommandsPublishSuccessiveUpdates()
    {
        var db = await fixture.CreateDatabase();
        await using var feeds = new RefreshDb(fixture, db);
        using (var collector = new WorkerProcess("collect", fixture.Connection(db, "test_ingestion"), true))
        {
            Assert.Equal("idle", await collector.Output());
            await collector.Completed();
        }
        var time = FeedTime;
        await feeds.Register("maker", true);
        Assert.Equal("queued", await feeds.Receive("maker", List(time, null)));
        using (var once = new WorkerProcess("publish", fixture.Connection(db, "test_projection"), true))
        {
            Assert.Equal("published", await once.Output());
            await once.Completed();
        }
        using var server = new WorkerProcess("serve", fixture.Connection(db, "test_reader"));
        using var client = LoopbackClient.Create(new Uri(await server.Output()));
        using var publisher = new WorkerProcess("publish", fixture.Connection(db, "test_projection"));
        await feeds.Register("shop", false);
        await using var admin = await fixture.Connect(db);
        for (int i = 0; i < 2; i++)
        {
            await Due(admin, "shop");
            Assert.Equal("queued", await feeds.Receive("shop", List(time.AddMinutes(i), 500 - 10 * i)));
            Assert.EndsWith(" published", await publisher.Output());
            var data = await client.GetFromJsonAsync<JsonNode>(
                $"products/{Id}?lang=tr&market=DE&shipTo=FR&currency=EUR", Cancel);
            Assert.False((bool)data!["synthetic"]!);
            Assert.Equal(515 - 10 * i, (decimal)data["data"]!["lowestTotal"]!);
        }
    }
}
