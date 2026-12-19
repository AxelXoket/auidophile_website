using System.Text.Json;
using Catalog.Contracts;
using Catalog.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Catalog.PublicApi;

public static class CatalogEndpoints
{
    public static void MapCatalog(this WebApplication app,
        Func<CatalogRead, CancellationToken, Task<Snapshot>> read, TimeProvider clock,
        Func<IReadOnlyDictionary<string, ProductPhoto>?> currentPhotos, bool synthetic = true)
    {
        app.MeasureRequests("catalog");
        app.UseApiResponses();
        app.Use(async (http, next) =>
        {
            try { await next(); }
            catch (BadHttpRequestException error) when (!http.Response.HasStarted)
            {
                await Results.Problem(statusCode: error.StatusCode).ExecuteAsync(http);
            }
            catch (Exception error) when (!http.Response.HasStarted &&
                error is Npgsql.NpgsqlException or CatalogUnavailableException or TimeoutException)
            {
                await Results.Problem(statusCode: 503).ExecuteAsync(http);
            }
        });
        app.UseStatusCodePages(async status =>
        {
            var http = status.HttpContext;
            await Results.Problem(statusCode: http.Response.StatusCode).ExecuteAsync(http);
        });

        // Hold one slot through the last response write, including slow downloads.
        var downloads = new SemaphoreSlim(4);
        app.Lifetime.ApplicationStopped.Register(downloads.Dispose);
        app.MapGet("/media/products/{id}/{hash}.jpg", ServePhoto);

        async Task ServePhoto(string id, string hash, HttpContext http)
        {
            // Return the same busy response for every key before looking up an original.
            if (!downloads.Wait(0))
            {
                http.Response.StatusCode = 503;
                return;
            }
            try
            {
                var photos = currentPhotos();
                var choices = photos?.GetValueOrDefault(id);
                var photo = choices?.Originals().Select(p => p.Sha256 == hash ? p : p.Presentation)
                    .FirstOrDefault(p => p?.Sha256 == hash);
                if (photo is null)
                {
                    http.Response.StatusCode = 404;
                    return;
                }
                var query = new CatalogRead([id], null, Photos: photos);
                async Task<bool> Allowed()
                {
                    var snapshot = await read(query, http.RequestAborted);
                    var now = clock.GetUtcNow();
                    return snapshot.Variants.Contains(photo.Variant) &&
                        (ReferenceEquals(photo, choices!.Select(snapshot, photo.Variant, now, false)) ||
                         ReferenceEquals(photo, choices.Select(snapshot, photo.Variant, now, true)));
                }

                if (!await Allowed())
                {
                    http.Response.StatusCode = 404;
                    return;
                }
                var bytes = await photo.ReadAsync(http.RequestAborted);
                if (bytes.IsEmpty || !await Allowed() ||
                    photo.Info.Processing != null && !ReferenceEquals(choices, currentPhotos()?.GetValueOrDefault(id)))
                {
                    http.Response.StatusCode = 404;
                    return;
                }
                http.Response.Headers.Link = $"<{photo.Info.License}>; rel=\"license\", <{photo.Info.Source}>; rel=\"describedby\"";
                await Results.Bytes(bytes, "image/jpeg").ExecuteAsync(http);
            }
            finally { downloads.Release(); }
        }

        var api = app.MapGroup("/api/v1");
        foreach (string route in new[] { "products", "search", "filters", "products/{id}",
            "products/{id}/offers", "products/{id}/price-history", "products/{id}/measurements" })
            api.MapGet("/" + route, (HttpRequest request) => Handle(request, route));
        api.MapPost("/comparisons", (HttpRequest request) => Handle(request, "comparisons"));

        async Task<IResult> Handle(HttpRequest request, string route)
        {
            bool browse = route is "products" or "search" or "filters";
            var context = CatalogQuery.Parse(request.Query, browse, route == "search",
                route is "products/{id}/offers" or "products/{id}/price-history");
            var page = browse ? BrowseRequest.Parse(context, request.Query, route == "filters") : null;
            string[]? ids = route == "comparisons" ? await ReadIds(request) : null;
            var selection = browse ? null : ids ?? [(string)request.RouteValues["id"]!];
            var photos = route is "products" or "search" or "products/{id}" or "comparisons" ? currentPhotos() : null;
            var query = new CatalogRead(selection,
                route is "products/{id}/measurements" ? null :
                    new Destination(context.Market, context.ShipTo, context.SourceCurrency ?? context.Currency),
                route == "products/{id}/price-history",
                route is "products/{id}" or "products/{id}/measurements" or "comparisons", page, photos,
                context.SourceCurrency == null ? null : context.Currency);
            var snapshot = await read(query, request.HttpContext.RequestAborted);
            var now = clock.GetUtcNow();
            var view = new CatalogView(snapshot, context, now, route == "search", photos);
            IResult Ok(object data, string? nextCursor = null) => Results.Ok(new
            {
                synthetic, context, snapshot.PublicationVersion, snapshot.RightsVersion, asOf = now, data, nextCursor
            });

            if (page != null)
            {
                if (page.After is { } anchor && (anchor.Publication != snapshot.PublicationVersion ||
                    anchor.Rights != snapshot.RightsVersion || anchor.Until <= now))
                    return Results.Problem(statusCode: 409);
                var window = snapshot.Window ?? page.Select(snapshot, view, now);
                if (window.Missing || window.Until <= now) return Results.Problem(statusCode: 409);
                if (page.Facets) return Ok(new { window.Brands, window.Forms });
                var index = snapshot.Variants.ToDictionary(v => v.Id);
                return Ok(window.Ids.Select(id => view.Product(index[id])), page.Next(context, snapshot, window));
            }

            var variants = snapshot.Variants.ToDictionary(v => v.Id);
            if (ids is not null)
            {
                if (!ids.All(variants.ContainsKey)) return Results.Problem(statusCode: 404);
                var selected = ids.Select(id => variants[id]).ToArray();
                return Ok(selected.Select(v => view.Product(v, selected)));
            }

            var id = (string)request.RouteValues["id"]!;
            if (!variants.TryGetValue(id, out var variant))
                return Results.Problem(statusCode: 404);
            return route switch
            {
                "products/{id}/offers" => Ok(view.Offers(id)),
                "products/{id}/price-history" => Ok(view.Offers(id, history: true).OrderBy(o => o.Quote.ObservedAt)),
                "products/{id}/measurements" => Ok(view.Fields(variant).Where(f => f.Value.Curve != null)),
                _ => Ok(view.Product(variant))
            };
        }
    }

    private static async Task<string[]> ReadIds(HttpRequest request)
    {
        if (!request.HasJsonContentType())
            throw new BadHttpRequestException("JSON required.", 415);
        try
        {
            using var body = await JsonDocument.ParseAsync(request.Body,
                new() { AllowDuplicateProperties = false, MaxDepth = 3 }, request.HttpContext.RequestAborted);
            var root = body.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                root.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array &&
                ids.GetArrayLength() is >= 2 and <= 5 &&
                ids.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String &&
                    v.GetString() is { Length: > 0 and <= 80 }))
            {
                var values = ids.EnumerateArray().Select(v => v.GetString()!).ToArray();
                if (values.Distinct().Count() == values.Length)
                    return values;
            }
            throw new BadHttpRequestException("Invalid selection.", 422);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new BadHttpRequestException("Malformed JSON.");
        }
    }
}
