using System.Net;
using Catalog.Contracts;
using Catalog.Ingestion;
using Catalog.PublicApi;
using Catalog.Publication;
using Npgsql;

if (args is not (["--demo"] or ["--postgres"]))
{
    Console.Error.WriteLine("Select --demo or --postgres for synthetic data.");
    return 2;
}

var photos = DemoServer.LoadPhotos();
await using var postgres = args[0] == "--postgres" ? new LocalPostgres() : null;
await using var database = postgres is null ? null : await postgres.StartDemoAsync(photos);
await using var app = DemoServer.Create(5080, TimeProvider.System, database: database, photos: photos);
Console.WriteLine($"Synthetic catalog ({args[0]}) at http://127.0.0.1:5080/api/v1/");
await app.RunAsync();
return 0;

public static class DemoServer
{
    public static IReadOnlyDictionary<string, ProductPhoto> LoadPhotos()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "demo", "Demo.csproj")))
                return PhotoLibrary.Load(Path.Combine(dir.FullName, "demo", "originals"));
        }
        return PhotoLibrary.Load(Path.Combine(AppContext.BaseDirectory, "originals"));
    }

    public static CatalogPublisher Seed(DateTimeOffset now, IReadOnlyDictionary<string, ProductPhoto>? photos = null)
    {
        var publisher = new CatalogPublisher([
            new("ananda-stealth", "HIFIMAN", "Ananda Stealth", "over-ear"),
            new("he1000-stealth", "HIFIMAN", "HE1000 Stealth", "over-ear"),
            new("he1000se", "HIFIMAN", "HE1000se", "over-ear"),
            new("s12-pro", "LETSHUOER", "S12 Pro", "in-ear"),
            new("airpods-pro-3", "Apple", "AirPods Pro 3", "wireless-in-ear")
        ]);
        publisher.SetGrant("demo", new(1, Usage.Display | Usage.History, now.AddDays(1)));
        if (photos is not null)
            foreach (var photo in photos.Values)
                publisher.SetGrant(photo.GrantKey, new(photo.GrantVersion,
                    ProductPhoto.Required | Usage.Search, now.AddDays(1)));
        foreach (var row in SampleFeed.Read(now))
            publisher.Apply(row, now);
        return publisher;
    }

    public static WebApplication Build(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 4096;
            server.Listen(IPAddress.Loopback, port);
        });
        return builder.Build();
    }

    public static WebApplication Create(int port, TimeProvider clock, CatalogPublisher? source = null,
        NpgsqlDataSource? database = null, IReadOnlyDictionary<string, ProductPhoto>? photos = null)
    {
        var app = Build(port);
        if (database is not null)
            app.MapCatalog(new PostgresCatalog(database).ReadAsync, clock, () => photos);
        else
        {
            source ??= Seed(clock.GetUtcNow(), photos);
            app.MapCatalog((_, _) => Task.FromResult(source.Read(clock.GetUtcNow())), clock, () => photos);
        }
        return app;
    }
}
