using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Catalog.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Catalog.PublicApi;

public sealed record PageAnchor(string Query, long Publication, long Rights, string Id, DateTimeOffset Until);
public sealed record BrowseRequest(string Lang, string Text, string Term, string[] Brands, string[] Forms,
    string[] Drivers, string[] Enclosures, decimal? MaxWeight, decimal? MaxTotal, bool InStock, bool ByPrice,
    int Limit, bool Facets, PageAnchor? After)
{
    private static BadHttpRequestException Invalid() => new("Invalid catalog page.", 422);

    public static BrowseRequest Parse(CatalogQuery context, IQueryCollection query, bool facets)
    {
        string[] Choices(string key) => query[key].Select(v => v!.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        decimal? Amount(string key)
        {
            if (!query.ContainsKey(key)) return null;
            if (!decimal.TryParse(query[key], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out var value) || value is <= 0 or > 1000000000) throw Invalid();
            return value;
        }
        int limit = 24;
        if (query.ContainsKey("limit") && (!int.TryParse(query["limit"], NumberStyles.None,
            CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 50)) throw Invalid();
        if (facets && (query.ContainsKey("after") || query.ContainsKey("limit")) ||
            query["inStock"].ToString() is not ("" or "true" or "false")) throw Invalid();
        string text = query["q"].ToString().Normalize().Trim();
        var request = new BrowseRequest(context.Lang, text, CatalogQuery.SearchTerm(text), Choices("brand"),
            Choices("form"), Choices("driver"), Choices("enclosure"), Amount("maxWeight"), Amount("maxTotal"),
            query["inStock"] == "true", query["sort"] == "price-asc", limit, facets, null);
        if (!query.ContainsKey("after")) return request;
        try
        {
            var bytes = WebEncoders.Base64UrlDecode(query["after"].ToString());
            var anchor = JsonSerializer.Deserialize<PageAnchor>(bytes, new JsonSerializerOptions
                { AllowDuplicateProperties = false, MaxDepth = 2 });
            if (anchor?.Id is not { Length: > 0 and <= 128 } || anchor.Id.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(anchor.Id) || anchor.Query != request.Key(context) ||
                anchor.Publication < 0 || anchor.Rights < 0) throw Invalid();
            return request with { After = anchor };
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException) { throw Invalid(); }
    }

    private string Key(CatalogQuery context) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { context, query = this with { After = null } })));

    public string? Next(CatalogQuery context, Snapshot snapshot, CatalogWindow window)
    {
        if (!window.More) return null;
        var cursor = new PageAnchor(Key(context), snapshot.PublicationVersion, snapshot.RightsVersion,
            window.Ids.Last(), window.Until);
        return WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(cursor));
    }

    public CatalogWindow Select(Snapshot snapshot, CatalogView view, DateTimeOffset now)
    {
        var source = CatalogQuery.Select(snapshot.Variants, this);
        bool Filter(Variant v)
        {
            if (Drivers.Length != 0 || Enclosures.Length != 0 || MaxWeight != null)
            {
                var fields = view.Fields(v, forFilter: true).Select(f => f.Value).ToArray();
                if (Drivers.Length > 0 && !fields.Any(f => f.Kind == "driver" && Drivers.Contains(f.Label)) ||
                    Enclosures.Length > 0 && !fields.Any(f => f.Kind == "enclosure" && Enclosures.Contains(f.Label)) ||
                    MaxWeight != null && !fields.Any(f => f.Kind == "weight" && f.Number <= MaxWeight)) return false;
            }
            return (!InStock || view.Offers(v.Id).Any(o => o.Quote.Stock > 0)) &&
                (MaxTotal == null || view.Product(v).LowestTotal <= MaxTotal);
        }
        var eligible = source.Where(Filter).ToArray();
        var until = snapshot.Listings.Where(view.Applies).SelectMany(l => new[]
            { snapshot.Grants[l.Source].ExpiresAt, l.Quote.ObservedAt + CatalogView.MaxAge, l.Quote.ObservedAt })
            .Concat(snapshot.Fields.Where(f => f.Searchable).SelectMany(f => f.Proofs).Select(p => p.ExpiresAt))
            .Where(t => t > now).Append(now.AddMinutes(5)).Min();
        if (Facets)
            return new([], false, until, eligible.Select(x => x.Brand).Distinct().Order(StringComparer.Ordinal).ToArray(),
                eligible.Select(x => x.Form).Distinct().Order(StringComparer.Ordinal).ToArray());
        var sorted = eligible.OrderBy(v => ByPrice ? view.Product(v).LowestTotal ?? decimal.MaxValue : 0)
            .ThenBy(v => Term.Length != 0 && CatalogQuery.Normalize(v.Model) == Term ? 0 : 1)
            .ThenBy(v => v.Model, StringComparer.Ordinal).ThenBy(v => v.Id, StringComparer.Ordinal)
            .Select(v => v.Id).ToArray();
        var index = After == null ? 0 : Array.IndexOf(sorted, After.Id) + 1;
        return new(sorted.Skip(index).Take(Limit).ToArray(), sorted.Length > index + Limit, until, [], [],
            After != null && index == 0);
    }
}
