using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Ingestion;
using Catalog.PublicApi;
using static Check;
using static Catalog.Ingestion.PhotoLibrary;

public static class PhotoChoiceChecks
{
    private static readonly Variant Device = new("s12-pro", "LETSHUOER", "S12 Pro", "in-ear");
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    // A gray, one-component baseline JPEG. Each block codes DC zero and end-of-block.
    private static byte[] Gray(int width, int height, byte quality = 1)
    {
        using var file = new MemoryStream();
        file.Write([255, 216, 255, 219, 0, 67, 0]);
        file.Write(Enumerable.Repeat(quality, 64).ToArray());
        file.Write([255, 192, 0, 11, 8, (byte)(height >> 8), (byte)height,
            (byte)(width >> 8), (byte)width, 1, 1, 17, 0]);
        foreach (byte table in new byte[] { 0, 16 })
        {
            file.Write([255, 196, 0, 20, table, 1]);
            file.Write(new byte[16]);
        }
        file.Write([255, 218, 0, 8, 1, 1, 0, 0, 63, 0]);
        var blocks = ((width + 7) / 8) * ((height + 7) / 8);
        file.Write(new byte[blocks / 4]);
        if (blocks % 4 != 0) file.WriteByte((byte)(255 >> (2 * (blocks % 4))));
        file.Write([255, 217]);
        return file.ToArray();
    }

    private static readonly byte[] Small = Gray(1280, 960);
    private static readonly byte[] Large = Gray(1080, 1920);
    private static readonly byte[] Preview = Gray(1920, 1440);
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static readonly Approval Low = new(Device, "https://example.test/low", "https://example.test/low.jpg",
        "Fixture", "https://example.test/terms", Digest(Small), 1280, 960, 1, Quality: 5, EditAllowed: true);
    private static readonly Approval High = Low with
    {
        Width = 1080, Height = 1920, Quality = 1, Original = "https://example.test/high.jpg", Sha256 = Digest(Large)
    };
    private static readonly Approval Edited = Low with
    {
        Presentation = new(Low.Sha256, Digest(Preview), PhotoPreview.Recipe)
    };

    private static async Task WithFiles(Func<string, Task> run)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var bytes in new[] { Small, Large, Preview })
                await File.WriteAllBytesAsync(Path.Combine(folder.FullName, Digest(bytes) + ".jpg"), bytes);
            await run(folder.FullName);
        }
        finally { folder.Delete(true); }
    }

    private static Snapshot Allow(params (Approval Photo, Usage Mask)[] grants)
    {
        var snapshot = DemoServer.Seed(Now).Read(Now);
        foreach (var (photo, mask) in grants)
            snapshot = snapshot with { Grants = snapshot.Grants.SetItem(ProductPhoto.Key(Device.Id, photo.Sha256),
                new Grant(photo.GrantVersion, mask, Now.AddHours(1))) };
        return snapshot;
    }

    public static async Task Run()
    {
        var use = ProductPhoto.Required;
        var edit = use | Usage.EditMedia;
        foreach (var test in new[] { "unlicensed_hd", "hd_first", "search", "edit", "display_only", "expiry",
            "other_model", "stale", "deleted_original", "new_hd", "withdrawn_edit", "quality", "area", "tie" })
            await Case("photo_choice_" + test, () => WithFiles(root =>
            {
                var high = High;
                if (test is "area" or "quality" or "tie")
                {
                    var width = test == "tie" ? 1280 : 1600;
                    var bytes = Gray(width, 960, 2);
                    high = high with { Width = width, Height = 960, Sha256 = Digest(bytes),
                        Quality = test == "quality" ? 0 : Low.Quality };
                    File.WriteAllBytes(Path.Combine(root, high.Sha256 + ".jpg"), bytes);
                }
                var path = Path.Combine(root, High.Sha256 + ".jpg");
                if (test == "new_hd") File.Move(path, path + ".staged");
                var library = new PhotoLibrary(root, Reviewed(Edited, high));
                var page = Allow((high, use), (Low, edit | Usage.Search));
                ProductPhoto? Select() => library.Current[Device.Id].Select(page,
                    test == "other_model" ? Device with { Brand = "Other" } : Device,
                    test == "expiry" ? Now.AddHours(1) : Now, test == "search");
                switch (test)
                {
                    case "unlicensed_hd": page = Allow((Low, use)); break;
                    case "display_only": page = Allow((Low, use & ~Usage.Commercial)); break;
                    case "edit": page = Allow((Low, edit)); break;
                    case "stale": page = Allow((Low with { GrantVersion = 2 }, edit)); break;
                    case "deleted_original":
                        page = Allow((Low, edit));
                        File.Delete(Path.Combine(root, Low.Sha256 + ".jpg"));
                        break;
                    case "withdrawn_edit":
                        page = Allow((Low, edit));
                        That(Select()?.Sha256 == Digest(Preview));
                        page = Allow((Low, use));
                        break;
                    case "new_hd":
                        That(Select()?.Sha256 == Digest(Preview));
                        File.Move(path + ".staged", path);
                        library.Refresh(default);
                        break;
                }
                var expected = test switch
                {
                    "display_only" or "expiry" or "other_model" or "deleted_original" or "stale" => null,
                    "unlicensed_hd" or "withdrawn_edit" => Low.Sha256,
                    "search" or "edit" or "quality" => Digest(Preview),
                    "tie" when string.CompareOrdinal(Low.Sha256, high.Sha256) < 0 => Digest(Preview),
                    _ => high.Sha256
                };
                That(Select()?.Sha256 == expected);
                if (test == "tie") That(Reviewed(high, Edited).First() == Reviewed(Edited, high).First());
                return Task.CompletedTask;
            }));
        foreach (var input in new[] { "duplicate", "model", "size", "origin", "permission", "recipe", "upscaled_hd" })
            await Case("photo_approval_" + input, () =>
            {
                var bad = input switch
                {
                    "duplicate" => High,
                    "model" => Low with { Variant = Device with { Model = "Other" } },
                    "size" => Low with { Height = 0 },
                    "origin" => Edited with { Presentation = Edited.Presentation! with { OriginalSha256 = High.Sha256 } },
                    "permission" => Edited with { EditAllowed = false },
                    "recipe" => Edited with { Presentation = Edited.Presentation! with { Recipe = "unreviewed" } },
                    _ => Edited with { Width = 1920, Height = 1080 }
                };
                try { Reviewed(High, bad); }
                catch (InvalidDataException) { return Task.CompletedTask; }
                throw new InvalidOperationException("Unexpected approval.");
            });
        foreach (var test in new[] { "eligible", "revoked", "revoked_after", "revoked_staged", "no_edit", "hd",
            "hd_missing", "wrong_size", "unlocked", "short_scan" })
            await Case("photo_prepare_" + test, () => WithFiles(root => Prepare(root, test)));
        foreach (var test in new[] { "false_hd", "wrong_preview", "truncated", "broken", "rotated", "short_scan" })
            await Case("photo_bytes_" + test, () => WithFiles(root =>
            {
                byte[] bytes = test switch
                {
                    "broken" => [255, 216, 255, 192, 0, 0, 255, 217],
                    "truncated" => Small[..^1],
                    "short_scan" => ShortScan(Small),
                    "rotated" => [255, 216, 255, 225, 0, 34, .. "Exif\0\0II"u8.ToArray(), 42, 0, 8, 0, 0, 0,
                        1, 0, 18, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0, .. Small[2..]],
                    _ => Small
                };
                if (bytes != Small) File.WriteAllBytes(Path.Combine(root, Digest(bytes) + ".jpg"), bytes);
                var record = test switch
                {
                    "false_hd" => Low with { Width = 1920, Height = 1080 },
                    "wrong_preview" => Edited with { Presentation = new(Low.Sha256, High.Sha256, PhotoPreview.Recipe) },
                    _ => Low with { Sha256 = Digest(bytes) }
                };
                var images = new PhotoLibrary(root, Reviewed(record)).Current;
                if (test == "wrong_preview") That(images[Device.Id].Presentation == null);
                else That(images.Count == 0);
                return Task.CompletedTask;
            }));
        await Case("photo_choice_foreign_grant", () => WithFiles(root =>
        {
            var source = new PhotoLibrary(root, Reviewed(Low)).Current[Device.Id];
            var altered = source with { Info = source.Info with { Original = source.Info.Original! with { Sha256 = High.Sha256 } } };
            That(altered.Select(Allow((High, use)), Device, Now, false) == null);
            return Task.CompletedTask;
        }));
        foreach (var test in new[] { "first", "missing", "denied", "wrong_size" })
            await Case("photo_fetch_" + test, () => WithFiles(async root =>
            {
                File.Delete(Path.Combine(root, Low.Sha256 + ".jpg"));
                File.Delete(Path.Combine(root, High.Sha256 + ".jpg"));
                var received = new List<string>();
                using var client = new HttpClient(new FeedFixture.Transport(request =>
                {
                    var url = request.RequestUri!.AbsoluteUri;
                    received.Add(url);
                    if (test == "missing" && url == High.Original) return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
                    var body = new ByteArrayContent(url == High.Original ? Large : Small);
                    body.Headers.ContentType = new("image/jpeg");
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = body };
                }));
                var highKey = ProductPhoto.Key(Device.Id, High.Sha256);
                var fetch = new PhotoImport(client, () => new SourceGrant(key => test != "denied" || key != highKey));
                var choices = Reviewed(Low, test == "wrong_size" ? High with { Width = 1920 } : High);
                var result = await fetch.Fetch(Device.Id, root, "https://catalog.example", default, choices);
                That(result == (test == "wrong_size" ? "invalid" : "stored"));
                That(received.SequenceEqual(test switch
                {
                    "missing" => new[] { High.Original, Low.Original },
                    "denied" => [Low.Original],
                    _ => [High.Original]
                }));
                var found = new PhotoLibrary(root, choices).Current.GetValueOrDefault(Device.Id);
                That(found?.Sha256 == (test switch { "first" => High.Sha256, "wrong_size" => null, _ => Low.Sha256 }));
            }));
        await Case("photo_collect_independent_search", () => WithFiles(CollectForSearch));
        await Case("photo_presentation_http", () => WithFiles(root => Delivery(root, false)));
        await Case("photo_presentation_removed", () => WithFiles(root => Delivery(root, true)));
        await Case("photo_proportions", () =>
        {
            That(PhotoPreview.Size(1280, 960) == (1920, 1440));
            That(PhotoPreview.Size(960, 1280) == (1440, 1920));
            That(PhotoPreview.Size(400, 200) == (800, 400));
            That(PhotoPreview.Size(1800, 1800) == (1920, 1920));
            return Task.CompletedTask;
        });
    }

    private sealed class SourceGrant(Func<string, bool> check, Action? close = null) : IPhotoGrant
    {
        public Task<bool> Hold(string source, long version, CancellationToken cancel) => Task.FromResult(check(source));
        public ValueTask DisposeAsync() { close?.Invoke(); return ValueTask.CompletedTask; }
    }

    private static byte[] ShortScan(byte[] image)
    {
        int start = image.AsSpan().IndexOf(new byte[] { 255, 218 });
        That(start > 0);
        return [.. image[..(start + 11)], 255, 217];
    }

    private static async Task Prepare(string root, string test)
    {
        var path = Path.Combine(root, Digest(Preview) + ".jpg");
        File.Delete(path);
        int holds = 0, renders = 0, locks = 0;
        if (test == "hd_missing") File.Delete(Path.Combine(root, High.Sha256 + ".jpg"));
        var stop = test switch { "revoked" => 1, "revoked_after" => 3, "revoked_staged" => 5, _ => 0 };
        var result = await PhotoPreview.Prepare(Device.Id, root,
            test == "hd_missing" ? Reviewed(Low, High) :
                Reviewed(test == "hd" ? High : Low with { EditAllowed = test != "no_edit" }),
            editing =>
            {
                locks++;
                return new SourceGrant(_ => !editing || ++holds != stop, () => locks--);
            },
            (input, width, height, _) =>
            {
                renders++;
                That(input.Span.SequenceEqual(Small) && (width, height) == (1920, 1440));
                if (test == "unlocked") That(locks == 0);
                return Task.FromResult(test switch { "wrong_size" => Large, "short_scan" => ShortScan(Preview), _ => Preview });
            }, default);
        var success = test is "eligible" or "hd_missing" or "unlocked";
        That(locks == 0 && renders == (success || test is "revoked_after" or "revoked_staged" or "wrong_size" or "short_scan" ? 1 : 0));
        That(Directory.GetFiles(root).Length == (success && test != "hd_missing" ? 3 : 2));
        if (!success) That(result == (test switch { "hd" => "original", "wrong_size" or "short_scan" => "invalid", _ => "denied" }));
        else
        {
            That(result.StartsWith("review ") && result.Contains(Digest(Preview)));
            That(new PhotoLibrary(root, Reviewed(Low)).Current[Device.Id].Presentation == null);
        }
    }

    private static async Task CollectForSearch(string root)
    {
        foreach (var file in Directory.GetFiles(root)) File.Delete(file);
        var lowKey = ProductPhoto.Key(Device.Id, Low.Sha256);
        var requests = new List<string>();
        using var sources = new HttpClient(new FeedFixture.Transport(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            var body = new ByteArrayContent(url == High.Original ? Large : Small);
            body.Headers.ContentType = new("image/jpeg");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = body };
        }));
        var approvals = Reviewed(Edited, High);
        var importer = new PhotoImport(sources, () => new SourceGrant(_ => true),
            () => new SourceGrant(key => key == lowKey));
        That(await importer.Fetch(Device.Id, root, "https://catalog.example", default, approvals) == "stored");
        That(requests.SequenceEqual(new[] { High.Original, Low.Original }));
        var mask = ProductPhoto.Required | Usage.Search | Usage.EditMedia;
        var snapshot = Allow((High, ProductPhoto.Required), (Low, mask));
        var library = new PhotoLibrary(root, approvals);
        await using var app = DemoServer.Build(0);
        app.MapCatalog((_, _) => Task.FromResult(snapshot), new Clock(), () => library.Current);
        await app.StartAsync();
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        const string context = "?lang=en&market=DE&shipTo=FR&currency=EUR";
        async Task<string> Photo(bool search)
        {
            var page = JsonNode.Parse(await client.GetStringAsync(search ? "search" + context + "&q=S12" :
                "products/s12-pro" + context))!["data"]!;
            var product = search ? page.AsArray().Single(v => (string?)v!["variant"]!["id"] == Device.Id)! : page;
            return (string)product["photo"]!["url"]!;
        }
        That((await client.GetByteArrayAsync(await Photo(false))).SequenceEqual(Large));
        That((await client.GetByteArrayAsync(await Photo(true))).SequenceEqual(Small));
        var review = await PhotoPreview.Prepare(Device.Id, root, approvals,
            _ => new SourceGrant(key => key == lowKey), (_, _, _, _) => Task.FromResult(Preview), default);
        That(review.StartsWith("review ", StringComparison.Ordinal));
        library.Refresh(default);
        That((await client.GetByteArrayAsync(await Photo(true))).SequenceEqual(Preview));
        That((await client.GetByteArrayAsync(await Photo(false))).SequenceEqual(Large));
        await app.StopAsync();
    }

    private static async Task Delivery(string root, bool remove)
    {
        var library = new PhotoLibrary(root, Reviewed(Edited));
        var photo = library.Current[Device.Id];
        var edit = photo.Presentation!;
        bool withdraw = false;
        var mask = ProductPhoto.Required | Usage.EditMedia;
        var map = new Dictionary<string, ProductPhoto>();
        map[Device.Id] = photo with
        {
            Presentation = edit with { ReadAsync = async ct =>
            {
                var result = await edit.ReadAsync(ct);
                if (withdraw && remove) map[Device.Id] = photo with { Presentation = null };
                else if (withdraw) mask = ProductPhoto.Required;
                return result;
            }}
        };
        await using var app = DemoServer.Build(0);
        app.MapCatalog((_, _) => Task.FromResult(Allow((Low, mask))), new Clock(), () => map);
        await app.StartAsync();
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
        const string detail = "products/s12-pro?lang=en&market=DE&shipTo=FR&currency=EUR";
        async Task<JsonNode> Info() => JsonNode.Parse(await client.GetStringAsync(detail))!["data"]!["photo"]!;
        var meta = await Info();
        That((string?)meta["kind"] == "enhanced" && (string?)meta["processing"] == PhotoPreview.Recipe);
        That((int)meta["original"]!["width"]! == Low.Width && (int)meta["width"]! == 1920);
        That((string?)meta["original"]!["sha256"] == Low.Sha256 && (string?)meta["url"] == edit.Info.Url);
        That((await client.GetByteArrayAsync(edit.Info.Url)).SequenceEqual(Preview));
        withdraw = true;
        for (int i = 0; i < 2; i++)
        {
            using var gone = await client.GetAsync(edit.Info.Url);
            That((int)gone.StatusCode == 404 && !gone.Headers.Contains("Link") && gone.Headers.CacheControl!.NoStore);
            That(gone.Content.Headers.ContentType?.MediaType == "application/problem+json");
        }
        That((string?)(await Info())["kind"] == "original");
        That((await client.GetByteArrayAsync(photo.Info.Url)).SequenceEqual(Small));
        await app.StopAsync();
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public static Task Render(string encoder, string pattern, string result) => Case("photo_render_jpeg", async () =>
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var input = await File.ReadAllBytesAsync(pattern, limit.Token);
        var (w, h) = PhotoPreview.Size(640, 400);
        var bytes = await PhotoPreview.Render(encoder, input, w, h, limit.Token);
        That(JpegFrame.Matches(input, 640, 400) && JpegFrame.Matches(bytes, w, h));
        await WithFiles(async root =>
        {
            var source = Low with { Width = 640, Height = 400, Sha256 = Digest(input) };
            await File.WriteAllBytesAsync(Path.Combine(root, source.Sha256 + ".jpg"), input, limit.Token);
            var outcome = await PhotoPreview.Prepare(Device.Id, root, Reviewed(source), _ => new SourceGrant(_ => true),
                (_, _, _, _) => Task.FromResult(bytes), limit.Token);
            That(outcome.StartsWith("review ", StringComparison.Ordinal) && outcome.Contains(Digest(bytes)));
            var reviewed = source with { Presentation = new(source.Sha256, Digest(bytes), PhotoPreview.Recipe) };
            var library = new PhotoLibrary(root, Reviewed(reviewed));
            var selected = library.Current[Device.Id].Select(Allow((source, ProductPhoto.Required | Usage.EditMedia)),
                Device, Now, false);
            That(selected?.Info.Kind == "enhanced" && selected.Info.Original?.Width == 640);
            That((await selected!.ReadAsync(limit.Token)).Span.SequenceEqual(bytes));
        });
        await using var file = new FileStream(result, FileMode.CreateNew);
        await file.WriteAsync(bytes, limit.Token);
    });
}
