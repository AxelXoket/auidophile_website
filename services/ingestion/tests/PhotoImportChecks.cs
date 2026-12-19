using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Catalog.Ingestion;
using static Check;

public static class PhotoImportChecks
{
    private sealed class UnknownSize(CancellationTokenSource cancel, string test) : HttpContent
    {
        public int Writes { get; private set; }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, cancel.Token);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            var chunk = new byte[65536];
            for (int i = 0; i < 260; i++)
            {
                if (test != "chunked" && i == 1) cancel.Cancel();
                await stream.WriteAsync(chunk, test == "ignores_cancel" ? CancellationToken.None : token);
                Writes++;
            }
        }
    }

    private sealed class Permission(Func<string, long, bool> current, Action close) : IPhotoGrant
    {
        public Task<bool> Hold(string source, long version, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(current(source, version));
        }

        public ValueTask DisposeAsync()
        {
            close();
            return ValueTask.CompletedTask;
        }
    }

    public static async Task Run()
    {
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        var original = (await photo.ReadAsync(default)).ToArray();
        using var source = typeof(PhotoLibrary).Assembly.GetManifestResourceStream("Ingestion.approved-photos.json")!;
        using var entries = JsonDocument.Parse(source);
        var uri = entries.RootElement.EnumerateArray().Single(entry =>
            entry.GetProperty("Variant").GetProperty("Id").GetString() == photo.Variant.Id).GetProperty("Original").GetString();
        foreach (var (test, expected, requests, checks) in new (string, string, int, int)[] {
            ("store", "stored", 1, 4), ("unknown", "invalid", 0, 0), ("contact", "invalid", 0, 0),
            ("wrong_site", "invalid", 0, 0), ("prior", "unchanged", 0, 2), ("broken", "conflict", 0, 2),
            ("no_grant", "denied", 0, 1), ("withdrawn", "denied", 1, 2), ("expired", "denied", 1, 3),
            ("race", "conflict", 1, 4), ("cancel", "cancelled", 1, 3), ("busy", "unavailable", 1, 1),
            ("redirect", "unavailable", 1, 1), ("partial", "unavailable", 1, 1),
            ("no_store", "denied", 1, 1), ("private", "denied", 1, 1),
            ("encoding", "invalid", 1, 1), ("range", "invalid", 1, 1), ("type", "invalid", 1, 1),
            ("long", "invalid", 1, 1), ("length", "invalid", 1, 1), ("digest", "invalid", 1, 1),
            ("tampered", "invalid", 1, 3), ("prior_cancel", "cancelled", 0, 2),
            ("chunked", "unavailable", 1, 1), ("body_cancel", "cancelled", 1, 1),
            ("final_expiry", "denied", 1, 4), ("prior_expiry", "denied", 0, 2),
            ("ignores_cancel", "cancelled", 1, 1)
        })
        await Case("import_photo_" + test, async () =>
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                var file = Path.Combine(folder.FullName, photo.Sha256 + ".jpg");
                using var stop = new CancellationTokenSource();
                if (test is "prior" or "prior_cancel" or "prior_expiry") await File.WriteAllBytesAsync(file, original);
                if (test == "broken") await File.WriteAllTextAsync(file, "previous");
                int active = 0, calls = 0, held = 0;
                IPhotoGrant Open()
                {
                    That(++active == 1);
                    return new Permission((source, revision) =>
                    {
                        That(source == photo.GrantKey && revision == photo.GrantVersion);
                        held++;
                        if (held == 3)
                        {
                            That(!File.Exists(file) && Directory.GetFiles(folder.FullName).Length == 1);
                            if (test == "cancel") stop.Cancel();
                            if (test == "race") File.WriteAllText(file, "winner");
                            if (test == "tampered")
                            {
                                using var staged = File.OpenWrite(Directory.GetFiles(folder.FullName).Single());
                                staged.WriteByte((byte)(original[0] ^ 1));
                                That(staged.Length == original.Length);
                            }
                        }
                        return (test, held) is not (("no_grant", 1) or ("withdrawn" or "prior_expiry", 2) or
                            ("expired", 3) or ("final_expiry", 4));
                    }, () => { active--; if (test == "prior_cancel") stop.Cancel(); });
                }
                UnknownSize? stream = null;
                using var client = new HttpClient(new FeedFixture.Transport(request =>
                {
                    That(++calls == 1 && active == 0 && held == 1);
                    That(request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == uri);
                    That(request.Headers.UserAgent.ToString() == "CatalogPhotoReview/1.0 (https://catalog.example)");
                    That(request.Headers.Authorization == null && !request.Headers.Contains("Cookie"));
                    HttpContent body = test is "chunked" or "body_cancel" or "ignores_cancel"
                        ? stream = new UnknownSize(stop, test)
                        : new ByteArrayContent(test == "digest" ? original[..^1] : original);
                    body.Headers.ContentType = new MediaTypeHeaderValue(test == "type" ? "image/png" : "image/jpeg");
                    var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
                    switch (test)
                    {
                        case "busy": reply.StatusCode = HttpStatusCode.TooManyRequests; break;
                        case "redirect": reply.StatusCode = HttpStatusCode.Redirect; break;
                        case "partial": reply.StatusCode = HttpStatusCode.PartialContent; break;
                        case "no_store": reply.Headers.CacheControl = new() { NoStore = true }; break;
                        case "private": reply.Headers.CacheControl = new() { Private = true }; break;
                        case "encoding": body.Headers.ContentEncoding.Add("gzip"); break;
                        case "range": body.Headers.ContentRange = new(0, original.Length-1, original.Length); break;
                        case "long": body.Headers.ContentLength = 16 * 1024 * 1024 + 1; break;
                        case "length": body.Headers.ContentLength = original.Length - 1; break;
                    }
                    return reply;
                }));
                var site = test switch
                {
                    "contact" => "https://catalog.example/contact",
                    "wrong_site" => "http://catalog.example",
                    _ => "https://catalog.example"
                };
                var id = test == "unknown" ? "unknown" : photo.Variant.Id;
                string result;
                try { result = await new PhotoImport(client, Open).Fetch(id, folder.FullName, site, stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = "cancelled"; }
                if (result != expected) throw new InvalidOperationException($"Expected {expected}, received {result}.");
                if (test is "body_cancel" or "ignores_cancel") That(stream!.Writes == 1);
                if (test == "chunked") That(stream!.Writes == 256);
                That(calls == requests && held == checks && active == 0);
                var saved = Directory.GetFiles(folder.FullName);
                if (test is "store" or "prior" or "prior_cancel" or "prior_expiry" or "broken" or "race")
                {
                    That(saved.Length == 1 && saved[0] == file);
                    if (test is "store" or "prior" or "prior_cancel" or "prior_expiry")
                    {
                        using var savedFile = File.OpenRead(file);
                        That(Convert.ToHexStringLower(SHA256.HashData(savedFile)) == photo.Sha256);
                        That(PhotoLibrary.Load(folder.FullName).ContainsKey(id));
                    }
                    else That(File.ReadAllText(file) == (test == "race" ? "winner" : "previous"));
                }
                else That(saved.Length == 0);
            }
            finally { folder.Delete(recursive: true); }
        });
    }
}
