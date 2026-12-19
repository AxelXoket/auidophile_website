using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Ingestion;
using Npgsql;
using Xunit;
using static Catalog.Tests.DatabaseFixture;
using static Catalog.Publication.PostgresPublisher;

namespace Catalog.Tests;

public sealed partial class CatalogTests
{
    private const string ContactSite = "https://catalog.example";

    [Theory]
    [InlineData("missing")]
    [InlineData("future_version")]
    [InlineData("expired")]
    [InlineData("infinite")]
    [InlineData("read")]
    [InlineData("store")]
    [InlineData("media")]
    [InlineData("display")]
    [InlineData("commercial")]
    [InlineData("unrelated")]
    [InlineData("valid")]
    public async Task OriginalDownloadRequiresAnExactMediaGrant(string state)
    {
        var db = await fixture.CreateDatabase();
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        var permission = Enum.TryParse<Usage>(state, true, out var bit) ? ProductPhoto.Required & ~bit : ProductPhoto.Required;
        await using var rights = await fixture.Connect(db, "test_rights");
        if (state != "missing")
            await ChangeGrantAsync(rights, state == "unrelated" ? ProductPhoto.Key("other", photo.Sha256) : photo.GrantKey,
                new(photo.GrantVersion + (state == "future_version" ? 1 : 0), permission,
                    state == "expired" ? Now.AddDays(-1) : Now.AddHours(1)), Cancel);
        if (state == "infinite")
        {
            await using var setup = await fixture.Connect(db);
            await Execute(setup, $"UPDATE rights.source SET expires_at='infinity' WHERE source='{photo.GrantKey}'");
        }
        await using var source = NpgsqlDataSource.Create(fixture.Connection(db, "test_ingestion"));
        var calls = 0;
        using var http = new HttpClient(new FeedFixture.Transport(_ =>
        {
            calls++;
            return new(HttpStatusCode.ServiceUnavailable);
        }));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var result = await new PhotoImport(http, source).Fetch(photo.Variant.Id, folder.FullName, ContactSite, Cancel);
            Assert.Equal(state == "valid" ? "unavailable" : "denied", result);
            Assert.Equal(state == "valid" ? 1 : 0, calls);
            Assert.Empty(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("test_reader")]
    [InlineData("test_account")]
    [InlineData("test_projection")]
    [InlineData("test_rights")]
    public async Task OriginalDownloadExcludesUnrelatedRoles(string role)
    {
        var db = await fixture.CreateDatabase();
        await using var other = await fixture.Connect(db, role);
        await Denied("42501", () => Execute(other, "SELECT ingestion.hold_photo('photo:'||repeat('a',64),1)"));
    }

    private sealed class PausedOriginal(ReadOnlyMemory<byte> bytes) : HttpMessageHandler
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.True(Ready.TrySetResult());
            await Release.Task.WaitAsync(token);
            return new(HttpStatusCode.OK)
            {
                Content = new ReadOnlyMemoryContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("image/jpeg") } }
            };
        }
    }

    [Theory]
    [InlineData("preserve")]
    [InlineData("withdraw")]
    [InlineData("expire")]
    [InlineData("natural")]
    [InlineData("cancel")]
    public async Task OriginalDownloadRechecksPermissionAfterNetworkAndRowWaits(string change)
    {
        var db = await fixture.CreateDatabase();
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        var grant = new Grant(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1));
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, photo.GrantKey, grant, Cancel);
        var config = new NpgsqlConnectionStringBuilder(fixture.Connection(db, "test_ingestion"))
            { Pooling = true, MaxPoolSize = 1 };
        await using var data = NpgsqlDataSource.Create(config.ConnectionString);
        var paused = new PausedOriginal(await photo.ReadAsync(Cancel));
        using var client = new HttpClient(paused);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var fetch = new PhotoImport(client, data).Fetch(photo.Variant.Id, folder.FullName, ContactSite, stop.Token);
            try
            {
                await paused.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
                await using (var probe = await data.OpenConnectionAsync(Cancel))
                    Assert.Equal(1, await Scalar(probe, "SELECT 1"));
                await using var locker = await fixture.Connect(db);
                await using var monitor = await fixture.Connect(db);
                var lifetime = $"SELECT expires_at-clock_timestamp() FROM rights.source WHERE source='{photo.GrantKey}'";
                if (change == "natural")
                    await Execute(locker, $"UPDATE rights.source SET expires_at=clock_timestamp()+interval '3 seconds' WHERE source='{photo.GrantKey}'");
                await using var tx = await locker.BeginTransactionAsync(Cancel);
                await Execute(locker, $"SELECT source FROM rights.source WHERE source='{photo.GrantKey}' FOR UPDATE NOWAIT");
                Assert.Empty(folder.GetFiles());
                paused.Release.SetResult();
                await AwaitSessionWaiters(monitor, locker, 1);
                Assert.Empty(folder.GetFiles());
                if (change == "cancel")
                {
                    stop.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
                    await tx.RollbackAsync(Cancel);
                }
                else
                {
                    if (change == "natural")
                    {
                        var remaining = (TimeSpan)(await Scalar(monitor, lifetime))!;
                        Assert.True(remaining > TimeSpan.Zero);
                        await Task.Delay(remaining + TimeSpan.FromMilliseconds(50), Cancel);
                        Assert.True((TimeSpan)(await Scalar(monitor, lifetime))! < TimeSpan.Zero);
                    }
                    if (change == "expire")
                        await Execute(locker, $"UPDATE rights.source SET expires_at=clock_timestamp()-interval '1 second' WHERE source='{photo.GrantKey}'");
                    if (change == "withdraw")
                        await ChangeGrantAsync(locker, photo.GrantKey, grant with { Version = 2, Allowed = Usage.None }, Cancel);
                    await tx.CommitAsync(Cancel);
                    Assert.Equal(change == "preserve" ? "stored" : "denied", await fetch);
                }
                if (change == "preserve")
                {
                    Assert.Single(folder.GetFiles());
                    Assert.Equal(photo.Sha256, PhotoLibrary.Load(folder.FullName)[photo.Variant.Id].Sha256);
                }
                else Assert.Empty(folder.GetFiles());
            }
            finally
            {
                stop.Cancel();
                paused.Release.TrySetResult();
                try { await fetch; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task OriginalGrantUsesTheTimeAfterItsRowLock()
    {
        var db = await fixture.CreateDatabase();
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        var first = photo.GrantKey;
        var second = ProductPhoto.Key("other", photo.Sha256);
        var grant = new Grant(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1));
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, first, grant, Cancel);
        await ChangeGrantAsync(rights, second, grant, Cancel);
        await using var locker = await fixture.Connect(db);
        await using var monitor = await fixture.Connect(db);
        await using var early = await fixture.Connect(db, "test_ingestion");
        await using var late = await fixture.Connect(db, "test_ingestion");
        await Execute(locker, $"UPDATE rights.source SET expires_at=clock_timestamp()+interval '3 seconds' WHERE source='{first}'");
        await using var tx = await locker.BeginTransactionAsync(Cancel);
        await Execute(locker, $"SELECT source FROM rights.source WHERE source IN ('{first}','{second}') FOR UPDATE");
        var expiring = Scalar(early, $"SELECT ingestion.hold_photo('{first}',{grant.Version})");
        var active = Scalar(late, $"SELECT ingestion.hold_photo('{second}',{grant.Version})");
        try
        {
            await WaitForBlock(monitor, locker, early);
            await WaitForBlock(monitor, locker, late);
            var remaining = (TimeSpan)(await Scalar(monitor, $"SELECT expires_at-clock_timestamp() FROM rights.source WHERE source='{first}'"))!;
            Assert.True(remaining > TimeSpan.Zero);
            await Task.Delay(remaining + TimeSpan.FromMilliseconds(50), Cancel);
            Assert.Equal(true, await Scalar(monitor, $"""
                SELECT count(*)=2 AND bool_and((expires_at>clock_timestamp())=(source='{second}'))
                  FROM rights.source WHERE source IN ('{first}','{second}')
                """));
        }
        finally
        {
            await tx.RollbackAsync(CancellationToken.None);
            await Task.WhenAll(expiring, active);
        }
        Assert.Equal(false, await expiring);
        Assert.Equal(true, await active);
    }

    [Fact]
    public async Task RunningReaderFindsAnInstalledOriginalAndHonorsRevocation()
    {
        var db = await Published();
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        var grant = new Grant(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1));
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, photo.GrantKey, grant, Cancel);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var server = new WorkerProcess("serve", fixture.Connection(db, "test_reader"), directory: folder.FullName);
            using var client = LoopbackClient.Create(new Uri(await server.Output()));
            async Task<string?> Listed()
            {
                var address = $"products/{photo.Variant.Id}?lang=en&market=DE&shipTo=FR&currency=EUR";
                var data = JsonNode.Parse(await client.GetStringAsync(address, Cancel))!["data"]!;
                Assert.Equal(photo.Variant.Id, (string?)data["variant"]!["id"]);
                return (string?)data["photo"]?["url"];
            }
            async Task Hidden()
            {
                Assert.Null(await Listed());
                using var denied = await client.GetAsync(photo.Info.Url, Cancel);
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
                Assert.True(denied.Headers.CacheControl?.NoStore);
                Assert.False(denied.Headers.Contains("Link"));
            }
            await Hidden();
            var pending = Path.Combine(folder.FullName, "staged");
            await File.WriteAllBytesAsync(pending, await photo.ReadAsync(Cancel), Cancel);
            File.Move(pending, Path.Combine(folder.FullName, photo.Sha256 + ".jpg"));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var limit = TimeSpan.FromSeconds(30);
            while (await Listed() is null && timer.Elapsed < limit) await Task.Delay(250, Cancel);
            Assert.Equal(photo.Info.Url, await Listed());
            Assert.True(timer.Elapsed < limit);
            var jpeg = await client.GetByteArrayAsync(photo.Info.Url, Cancel);
            Assert.Equal(photo.Sha256, Convert.ToHexStringLower(SHA256.HashData(jpeg)));
            await ChangeGrantAsync(rights, photo.GrantKey, grant with { Version = grant.Version + 1, Allowed = Usage.None }, Cancel);
            await Hidden();
            await ChangeGrantAsync(rights, photo.GrantKey, grant with { Version = grant.Version + 2 }, Cancel);
            await Hidden();
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task OriginalInstallationLocksOnlyTheApprovedGrant()
    {
        var db = await fixture.CreateDatabase();
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        var grant = new Grant(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1));
        await using var rights = await fixture.Connect(db, "test_rights");
        await ChangeGrantAsync(rights, photo.GrantKey, grant, Cancel);
        await ChangeGrantAsync(rights, "other", grant, Cancel);
        await using var reader = await fixture.Connect(db, "test_ingestion");
        await using var monitor = await fixture.Connect(db);
        await Denied("42501", () => Execute(reader, "SELECT source FROM rights.source"));
        await using var tx = await reader.BeginTransactionAsync(Cancel);
        var hold = $"SELECT ingestion.hold_photo('{photo.GrantKey}',{photo.GrantVersion})";
        Assert.Equal(false, await Scalar(reader, "SELECT ingestion.hold_photo('other',1)"));
        Assert.Equal(false, await Scalar(reader, $"SELECT ingestion.hold_photo('{photo.GrantKey}',{photo.GrantVersion + 1})"));
        Assert.Equal(true, await Scalar(reader, hold));
        await using (var probe = await fixture.Connect(db))
        {
            await Execute(probe, $"SELECT source FROM rights.source WHERE source='{photo.GrantKey}' FOR SHARE NOWAIT");
            await Denied("55P03", () => Execute(probe, $"SELECT source FROM rights.source WHERE source='{photo.GrantKey}' FOR NO KEY UPDATE NOWAIT"));
        }
        var remove = grant with { Version = 2, Allowed = Usage.None };
        await ChangeGrantAsync(rights, "other", remove, Cancel);
        var waiting = ChangeGrantAsync(rights, photo.GrantKey, remove, Cancel);
        await WaitForBlock(monitor, reader, rights);
        await tx.RollbackAsync(Cancel);
        await waiting;
        Assert.Equal(false, await Scalar(reader, hold));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PhotoCommandPreservesExistingOriginals(bool approved)
    {
        var db = await fixture.CreateDatabase();
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        if (approved)
        {
            await using var rights = await fixture.Connect(db, "test_rights");
            await ChangeGrantAsync(rights, photo.GrantKey, new(photo.GrantVersion, ProductPhoto.Required, Now.AddHours(1)), Cancel);
        }
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, photo.Sha256 + ".jpg");
            await File.WriteAllBytesAsync(path, await photo.ReadAsync(Cancel), Cancel);
            using var worker = new WorkerProcess("photos", fixture.Connection(db, "test_ingestion"),
                photo: photo.Variant.Id, directory: folder.FullName);
            Assert.Equal(approved ? "unchanged" : "denied", await worker.Output());
            await worker.Completed(approved ? 0 : 1);
            Assert.Single(folder.GetFiles());
            Assert.Equal(photo.Sha256, PhotoLibrary.Load(folder.FullName)[photo.Variant.Id].Sha256);
        }
        finally { folder.Delete(true); }
    }
}
