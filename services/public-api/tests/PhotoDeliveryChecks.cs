using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Microsoft.AspNetCore.Builder;
using static Check;

public static class PhotoDeliveryChecks
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(4);

    public static async Task Run()
    {
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        foreach (var route in new[] { "detail", "jpeg" })
            await Case("photo_snapshot_" + route, () => SwitchIndex(photo, route));
        foreach (var change in new[] { "withdrawn", "version", "expired" })
            await Case("photo_read_" + change, () => ChangeDuringRead(photo, change));
        foreach (var stage in new[] { "read", "write", "unknown" })
            await Case("photo_busy_" + stage, () => Busy(photo, stage));
    }

    private static async Task SwitchIndex(ProductPhoto photo, string route)
    {
        var id = photo.Variant.Id;
        var start = new Dictionary<string, ProductPhoto> { [id] = photo };
        var latest = start;
        var publisher = DemoServer.Seed(DateTimeOffset.UtcNow, start);
        int snapshots = 0, reads = 0;
        await using var app = DemoServer.Build(0);
        app.MapCatalog((request, _) =>
        {
            if (ReferenceEquals(request.Photos, start)) reads++;
            latest = new();
            return Task.FromResult(publisher.Read(DateTimeOffset.UtcNow));
        }, TimeProvider.System, () => { snapshots++; return latest; });
        await app.StartAsync();
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        if (route == "jpeg")
        {
            using var response = await client.GetAsync(photo.Info.Url);
            That((int)response.StatusCode == 200 && response.Headers.CacheControl?.NoStore == true);
            That(response.Content.Headers.ContentType?.MediaType == "image/jpeg");
            var links = string.Join(", ", response.Headers.GetValues("Link"));
            That(links == $"<{photo.Info.License}>; rel=\"license\", <{photo.Info.Source}>; rel=\"describedby\"");
            var data = await response.Content.ReadAsByteArrayAsync();
            That(Convert.ToHexStringLower(SHA256.HashData(data)) == photo.Sha256);
            That(snapshots == 1 && reads == 2);
            await Denied(client, photo.Info.Url, 404);
        }
        else
        {
            var address = $"products/{id}?lang=en&market=DE&shipTo=FR&currency=EUR";
            async Task<JsonNode?> Detail() => JsonNode.Parse(await client.GetStringAsync(address))!["data"]!["photo"];
            That((string?)(await Detail())?["url"] == photo.Info.Url);
            That(snapshots == 1 && reads == 1);
            That(await Detail() == null);
        }
        That(snapshots == 2);
        await app.StopAsync();
    }

    private static async Task Denied(HttpClient client, string path, int status)
    {
        using var response = await client.GetAsync(path);
        That((int)response.StatusCode == status && response.Headers.CacheControl?.NoStore == true);
        That(!response.Headers.Contains("Link") && response.Content.Headers.ContentType?.MediaType == "application/problem+json");
        var body = JsonNode.Parse(await response.Content.ReadAsByteArrayAsync())!;
        That((int)body["status"]! == status);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task ChangeDuringRead(ProductPhoto photo, string change)
    {
        var clock = new Clock();
        var id = photo.Variant.Id;
        var index = new Dictionary<string, ProductPhoto> { [id] = photo };
        var publisher = DemoServer.Seed(clock.Now, index);
        var grant = publisher.Read(clock.Now).Grants[photo.GrantKey];
        int reads = 0;
        index[id] = photo with
        {
            ReadAsync = async token =>
            {
                reads++;
                var original = await photo.ReadAsync(token);
                That(original.Length > 0);
                if (reads > 1) return original;
                if (change == "expired") clock.Now = grant.ExpiresAt;
                else That(publisher.SetGrant(photo.GrantKey, grant with
                {
                    Version = grant.Version + 1,
                    Allowed = change == "withdrawn" ? Usage.None : grant.Allowed
                }));
                return original;
            }
        };
        await using var app = DemoServer.Create(0, clock, publisher, photos: index);
        await app.StartAsync();
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        await Denied(client, photo.Info.Url, 404);
        That(reads == 1);
        await Denied(client, photo.Info.Url, 404);
        That(reads == 1);
        await app.StopAsync();
    }

    private static async Task Busy(ProductPhoto photo, string stage)
    {
        var original = await photo.ReadAsync(default);
        That(original.Length > 0);
        using var arrivals = new SemaphoreSlim(0);
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, requests = 0;
        async Task Hold(CancellationToken token)
        {
            arrivals.Release();
            await release.Task.WaitAsync(Deadline, token);
        }
        async Task Arrived(Task request)
        {
            var signal = arrivals.WaitAsync();
            var completed = await Task.WhenAny(signal, request).WaitAsync(Deadline);
            if (completed == request)
            {
                if (request.Exception?.GetBaseException() is not HttpRequestException
                    { StatusCode: System.Net.HttpStatusCode.ServiceUnavailable })
                    throw new InvalidOperationException("The pending transfer ended without a busy response.", request.Exception);
                Console.WriteLine("Pending transfer rejected with HTTP 503.");
            }
            That(completed == signal);
        }
        var slow = photo with
        {
            ReadAsync = async token =>
            {
                if (Interlocked.Increment(ref reads) == 1 && stage == "read") await Hold(token);
                return original;
            }
        };
        var photos = new Dictionary<string, ProductPhoto> { [photo.Variant.Id] = slow };
        await using var app = DemoServer.Create(0, TimeProvider.System, photos: photos);
        app.Use(async (http, next) =>
        {
            bool first = Interlocked.Increment(ref requests) == 1;
            // Keep the response open on the server regardless of client buffering.
            http.Response.OnStarting(() => http.Request.Headers.ContainsKey("X-Test-Hold") &&
                http.Response.ContentType == "image/jpeg"
                ? Hold(http.RequestAborted) : Task.CompletedTask);
            try { await next(); }
            finally { if (first) firstDone.TrySetResult(); }
        });
        await app.StartAsync();
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        using var waiting = LoopbackClient.Create(new Uri(app.Urls.Single()));
        waiting.DefaultRequestHeaders.Add("X-Test-Hold", "1");
        using var cancel = new CancellationTokenSource();
        var path = photo.Info.Url;
        var firstRequest = waiting.GetByteArrayAsync(path, cancel.Token);
        var held = new List<Task<byte[]>>();
        try
        {
            await Arrived(firstRequest);
            for (int i = 0; i < 3; i++)
            {
                held.Add(waiting.GetByteArrayAsync(path));
                await Arrived(held[^1]);
            }
            await Denied(client, path, 503);
            That(reads == 4);
            if (stage == "unknown")
                await Denied(client, path.Replace(photo.Sha256, "other"), 503);
            cancel.Cancel();
            try { await firstRequest; That(false); }
            catch (OperationCanceledException) { }
            await firstDone.Task.WaitAsync(Deadline);
            held.Add(waiting.GetByteArrayAsync(path));
            await Arrived(held[^1]);
            await Denied(client, path, 503);
            That(reads == 5);
        }
        finally { release.TrySetResult(); }
        foreach (var body in await Task.WhenAll(held))
            That(Convert.ToHexStringLower(SHA256.HashData(body)) == photo.Sha256);
        await app.StopAsync();
    }
}
