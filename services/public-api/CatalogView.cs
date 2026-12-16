using Catalog.Contracts;

namespace Catalog.PublicApi;

public sealed record Offer(string Source, long GrantVersion, DateTimeOffset ExpiresAt, Quote Quote,
    string Section, decimal? Total, bool AlertEligible);

public sealed class CatalogView(Snapshot snapshot, CatalogQuery context, DateTimeOffset now, bool search = false,
    IReadOnlyDictionary<string, ProductPhoto>? photos = null)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);
    private ILookup<string, Listing>? byVariant;

    public IEnumerable<Offer> Offers(string id, bool history = false)
    {
        var requested = new Destination(context.Market, context.ShipTo, context.Currency);
        var required = Usage.Display;
        if (history) required |= Usage.History;
        if (search) required |= Usage.Search;
        IEnumerable<Listing> items = history ? snapshot.History :
            (byVariant ??= snapshot.Listings.ToLookup(x => x.Quote.VariantId, StringComparer.Ordinal))[id];
        foreach (var item in items)
        {
            var q = item.Quote;
            if (q.VariantId != id || q.Destination != requested || q.ObservedAt > now ||
                !history && now - q.ObservedAt >= MaxAge ||
                !snapshot.Grants.TryGetValue(item.Source, out var grant) ||
                !grant.Allows(item.GrantVersion, required, now))
                continue;

            bool local = context.Market == context.ShipTo;
            string section = local ? "local" : q.DeliveryConfirmed ? "import" : "other";
            decimal? total = q.DeliveryConfirmed ? q.Price + q.Shipping + q.Tax : null;
            bool eligible = !history && total.HasValue && q.Stock > 0 &&
                grant.Allows(item.GrantVersion, Usage.Notify, now);
            yield return new(item.Source, item.GrantVersion, grant.ExpiresAt, q, section, total, eligible);
        }
    }

    public Product Product(Variant variant)
    {
        var type = (context.Lang, variant.Form) switch
        {
            ("tr", "over-ear") => "Kulak çevreleyen",
            ("tr", "in-ear") => "Kulak içi",
            ("tr", "wireless-in-ear") => "Kablosuz kulak içi",
            _ => variant.Form
        };
        var total = Offers(variant.Id).Where(o => o.Quote.Stock > 0).Min(o => o.Total);
        var photo = photos?.GetValueOrDefault(variant.Id);
        return new(variant, type, total,
            photo?.Visible(snapshot, variant, now, search) == true ? photo.Info : null);
    }
}

public sealed record Product(Variant Variant, string FormLabel, decimal? LowestTotal, PhotoInfo? Photo);
