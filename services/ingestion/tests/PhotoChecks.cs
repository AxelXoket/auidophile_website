using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Ingestion;
using static Check;

public static class PhotoChecks
{
    public static async Task Run(bool checkFiles)
    {
        await Case("photo_dimensions", () =>
        {
            foreach (var (width, height, valid) in new[] {
                (1920,1080,true), (1080,1920,true), (1919,1080,false), (1920,1079,false),
                (1079,1920,false), (1800,1800,false), (2048,2048,true), (0,0,false)
            })
                That(PhotoLibrary.FullHd(width, height) == valid);
            return Task.CompletedTask;
        });

        await Case("photo_grants", () =>
        {
            var now = DateTimeOffset.UnixEpoch;
            var publisher = DemoServer.Seed(now);
            var snapshot = publisher.Read(now);
            var variant = snapshot.Variants.First();
            var item = new ProductPhoto(variant, "test", 1,
                new("/example", 1920, 1080, "source", "credit", "license"), () => true,
                _ => ValueTask.FromResult(ReadOnlyMemory<byte>.Empty));
            var grant = new Grant(1, ProductPhoto.Required, now.AddHours(1));
            Snapshot With(Grant value) => snapshot with { Grants = snapshot.Grants.SetItem(item.GrantKey, value) };

            That(!item.Visible(snapshot, variant, now, false));
            That(item.Visible(With(grant), variant, now, false));
            That(!item.Visible(With(grant), variant, now, true));
            That(!item.Visible(With(grant), variant with { Model = "Different" }, now, false));
            That(!item.Visible(With(grant), variant, grant.ExpiresAt, false));
            That(!item.Visible(With(grant with { Version = 2 }), variant, now, false));
            foreach (var permission in new[] { Usage.Media, Usage.Display, Usage.Commercial, Usage.Read, Usage.Store })
                That(!item.Visible(With(grant with { Allowed = grant.Allowed & ~permission }), variant, now, false));
            return Task.CompletedTask;
        });

        if (!checkFiles) return;
        foreach (var test in new[] { "stable", "staged", "cancel", "repair", "remove" })
            await Case("photo_index_" + test, () => CheckRefresh(test));
        foreach (var change in new[] { "missing", "shorter", "longer", "modified", "retimed" })
            await Case("original_" + change, () => CheckOriginalAfterStartup(change));
        await Case("approved_original", async () =>
        {
            var photos = DemoServer.LoadPhotos();
            var approved = photos["airpods-pro-3"];
            That(approved.Info.Credit.Length > 0 && approved.Info.License.StartsWith("https://"));
            var jpeg = await approved.ReadAsync(default);
            That(jpeg.Length > 0 && approved.Variant.Model == "AirPods Pro 3");
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
                var path = Path.Combine(folder.FullName, approved.Sha256 + ".jpg");
                File.WriteAllBytes(path, jpeg.Span[..^1]);
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
                File.WriteAllText(path, "<svg/>");
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
                var altered = jpeg.ToArray();
                altered[altered.Length / 2] ^= 1;
                File.WriteAllBytes(path, altered);
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
            }
            finally { folder.Delete(recursive: true); }
        });
    }

    private static async Task CheckRefresh(string test)
    {
        var photo = DemoServer.LoadPhotos()["airpods-pro-3"];
        var data = (await photo.ReadAsync(default)).ToArray();
        var id = photo.Variant.Id;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, photo.Sha256 + ".jpg");
            var library = new PhotoLibrary(directory.FullName);
            var empty = library.Current;
            That(empty.Count == 0);
            int scans = 0;
            using var cancel = new CancellationTokenSource();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, receiver) =>
            {
                if (instrument.Meter.Name == "Catalog.Ingestion.Photos" && instrument.Name == "catalog.photo.verifications")
                    receiver.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
            {
                scans += (int)value;
                if (test == "cancel") cancel.Cancel();
            });
            listener.Start();
            if (test == "staged")
            {
                await File.WriteAllBytesAsync(file + ".staged", data);
                await File.WriteAllBytesAsync(file, data[..^1]);
                library.Refresh(default);
                That(scans == 1 && library.Current.Count == 0);
                File.Move(file + ".staged", file, true);
            }
            else await File.WriteAllBytesAsync(file, data);
            if (test == "cancel")
            {
                try { library.Refresh(cancel.Token); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    That(scans == 1 && library.Current.Count == 0);
                    return;
                }
                throw new InvalidOperationException("Cancelled refresh completed.");
            }
            library.Refresh(default);
            var installed = library.Current;
            That(empty.Count == 0 && installed.ContainsKey(id) && installed[id].Available());
            That(scans == (test == "staged" ? 2 : 1));
            if (test == "stable")
            {
                for (int i = 0; i < 30; i++) library.Refresh(default);
                That(scans == 1 && ReferenceEquals(installed, library.Current));
            }
            if (test == "remove")
            {
                File.Move(file, file + ".removed");
                That(!installed[id].Available());
                library.Refresh(default);
                That(library.Current.Count == 0 && installed.Count == 1);
            }
            if (test == "repair")
            {
                var stamp = File.GetLastWriteTimeUtc(file);
                data[1] ^= 1;
                await File.WriteAllBytesAsync(file, data);
                File.SetLastWriteTimeUtc(file, stamp);
                That(installed[id].Available() && (await installed[id].ReadAsync(default)).IsEmpty);
                That(!installed[id].Available());
                library.Refresh(default);
                That(library.Current.Count == 0);
                data[1] ^= 1;
                await File.WriteAllBytesAsync(file, data);
                File.SetLastWriteTimeUtc(file, stamp);
                library.Refresh(default);
                That(scans == 3 && library.Current.ContainsKey(id) && !installed[id].Available());
                That((await library.Current[id].ReadAsync(default)).Span.SequenceEqual(data));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckOriginalAfterStartup(string change)
    {
        var source = DemoServer.LoadPhotos();
        var photo = source["airpods-pro-3"];
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, photo.Sha256 + ".jpg");
            var original = (await photo.ReadAsync(default)).ToArray();
            await File.WriteAllBytesAsync(path, original);
            var stamp = File.GetLastWriteTimeUtc(path);
            var loaded = PhotoLibrary.Load(folder.FullName);
            That(loaded.ContainsKey(photo.Variant.Id));
            await using var app = DemoServer.Create(0, TimeProvider.System, photos: loaded);
            await app.StartAsync();
            using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));
            const string address = "products/airpods-pro-3?lang=en&market=DE&shipTo=FR&currency=EUR";
            async Task<bool> Listed()
            {
                var detail = JsonNode.Parse(await client.GetStringAsync(address))!["data"]!;
                That((string)detail["variant"]!["id"]! == photo.Variant.Id);
                return detail["photo"] != null;
            }
            That(await Listed());
            var received = await client.GetByteArrayAsync(photo.Info.Url);
            That(Convert.ToHexStringLower(SHA256.HashData(received)) == photo.Sha256);
            switch (change)
            {
                case "missing": File.Move(path, path + ".removed"); break;
                case "shorter": await File.WriteAllBytesAsync(path, original[..^1]); break;
                case "longer": await File.AppendAllTextAsync(path, "x"); break;
                case "retimed": File.SetLastWriteTimeUtc(path, stamp.AddHours(-1)); break;
                case "modified":
                    original[original.Length / 2] ^= 1;
                    await File.WriteAllBytesAsync(path, original);
                    break;
            }
            if (change is "shorter" or "longer" or "modified")
            {
                File.SetLastWriteTimeUtc(path, stamp);
                That(File.GetLastWriteTimeUtc(path) == stamp);
            }
            if (change != "modified") That(!await Listed());
            using var response = await client.GetAsync(photo.Info.Url);
            That((int)response.StatusCode == 404);
            That(response.Content.Headers.ContentType?.MediaType == "application/problem+json");
            That(!response.Headers.Contains("Link") && response.Headers.CacheControl?.NoStore == true);
            That(!await Listed());
            await app.StopAsync();
        }
        finally { folder.Delete(recursive: true); }
    }
}
