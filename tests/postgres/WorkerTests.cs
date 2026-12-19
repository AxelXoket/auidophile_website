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

        public WorkerProcess(string mode, string database, bool once = false, string? input = null,
            string? photo = null, string? directory = null)
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            var worker = mode == "local"
                ? Path.Combine(root.FullName, "services", "intelligence", "bin", output.Parent.Name, output.Name, "Intelligence.dll")
                : Path.Combine(root.FullName, "worker", "bin", output.Parent.Name, output.Name, "CatalogWorker.dll");
            var host = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            var info = new ProcessStartInfo
            {
                FileName = host == null ? "dotnet" : Path.Combine(host, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = input != null,
                CreateNoWindow = true
            };
            info.ArgumentList.Add(worker);
            info.ArgumentList.Add(mode);
            if (once) info.ArgumentList.Add("--once");
            info.Environment.Clear();
            if (photo != null)
            {
                info.ArgumentList.Add(photo);
                info.Environment["CATALOG_CONTACT_SITE"] = ContactSite;
            }
            if (directory != null) info.Environment["CATALOG_PHOTOS"] = directory;
            foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "DOTNET_ROOT", "DOTNET_CLI_HOME" })
                info.Environment[key] = Environment.GetEnvironmentVariable(key);
            info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            info.Environment[mode == "local" ? "RESEARCH_DATABASE" : "CATALOG_DATABASE"] = database;
            info.Environment["CATALOG_PORT"] = "0";
            foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "PIP_INDEX_URL", "npm_config_registry" })
                info.Environment[key] = "http://127.0.0.1:1";
            info.Environment["NO_PROXY"] = "";
            process = Process.Start(info)!;
            if (input != null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }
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
