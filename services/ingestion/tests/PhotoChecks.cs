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
                new("/example", 1920, 1080, "source", "credit", "license"), ReadOnlyMemory<byte>.Empty);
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
        await Case("approved_original", () =>
        {
            var photos = DemoServer.LoadPhotos();
            var approved = photos["airpods-pro-3"];
            That(approved.Info.Credit.Length > 0 && approved.Info.License.StartsWith("https://"));
            That(approved.Jpeg.Length > 0 && approved.Variant.Model == "AirPods Pro 3");
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
                var path = Path.Combine(folder.FullName, approved.Sha256 + ".jpg");
                File.WriteAllBytes(path, approved.Jpeg.Span[..^1]);
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
                File.WriteAllText(path, "<svg/>");
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
                var altered = approved.Jpeg.ToArray();
                altered[altered.Length / 2] ^= 1;
                File.WriteAllBytes(path, altered);
                That(PhotoLibrary.Load(folder.FullName).Count == 0);
            }
            finally { folder.Delete(recursive: true); }
            return Task.CompletedTask;
        });
    }
}
