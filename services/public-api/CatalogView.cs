using System.Numerics;
using System.Text.Json.Serialization;
using Catalog.Contracts;

namespace Catalog.PublicApi;

public sealed record PriceEstimate(string Currency, decimal? Price, decimal? Total, ReferenceRate? Rate);

public sealed record Offer(string Source, long GrantVersion, DateTimeOffset ExpiresAt, Quote Quote,
    string Section, decimal? Total, bool AlertEligible)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PriceEstimate? Estimate { get; init; }
}

public sealed class CatalogView(Snapshot snapshot, CatalogQuery context, DateTimeOffset now, bool search = false,
    IReadOnlyDictionary<string, ProductPhoto>? photos = null)
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);
    private ILookup<string, Listing>? byVariant;
    private readonly Destination requested = new(context.Market, context.ShipTo, context.SourceCurrency ?? context.Currency);

    internal bool Applies(Listing item) => item.Quote.Destination == requested &&
        snapshot.Grants.TryGetValue(item.Source, out var grant) &&
        grant.Allows(item.GrantVersion, search ? Usage.Search | Usage.Display : Usage.Display, now);

    public IEnumerable<Offer> Offers(string id, bool history = false)
    {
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
            bool eligible = !history && context.SourceCurrency == null && total.HasValue && q.Stock > 0 &&
                grant.Allows(item.GrantVersion, Usage.Notify, now);
            yield return new(item.Source, item.GrantVersion, grant.ExpiresAt, q, section, total, eligible)
            {
                Estimate = Estimate(item, total, history ? q.ObservedAt : now)
            };
        }
    }

    private PriceEstimate? Estimate(Listing listing, decimal? total, DateTimeOffset at)
    {
        if (context.SourceCurrency == null) return null;
        var target = context.Currency;
        var rate = listing.Reference;
        if (rate == null || rate.FromCurrency != requested.Currency || rate.ToCurrency != target ||
            rate.PublishedAt > at || rate.ValidUntil <= at || rate.ExpiresAt <= now ||
            rate.Multiplier is <= 0 or > 1000000 || rate.Digits is < 0 or > 4)
            return new(target, null, null, null);

        return new(target, ConvertAmount(listing.Quote.Price, rate), ConvertAmount(total, rate), rate);
    }

    private static decimal? ConvertAmount(decimal? amount, ReferenceRate rate)
    {
        if (amount is not decimal value || value is < 0 or > 3000000000m) return null;
        // A decimal product can round to a midpoint before the final currency rounding.
        static BigInteger Coefficient(decimal number)
        {
            Span<int> words = stackalloc int[4];
            decimal.GetBits(number, words);
            return (BigInteger)(uint)words[2] << 64 | (BigInteger)(uint)words[1] << 32 | (uint)words[0];
        }
        var units = BigInteger.Pow(10, rate.Digits);
        var divisor = BigInteger.Pow(10, value.Scale + rate.Multiplier.Scale);
        var scaled = Coefficient(value) * Coefficient(rate.Multiplier) * units;
        var result = BigInteger.DivRem(scaled, divisor, out var remainder);
        if (2 * remainder > divisor || 2 * remainder == divisor && !result.IsEven) result++;
        return (decimal)result / (decimal)units;
    }

    public PublishedField[] Fields(Variant variant, Variant[]? comparison = null, bool forFilter = false)
    {
        var selected = snapshot.Fields.Where(f => (!forFilter || f.Searchable) &&
            f.Value.Valid() && f.Proofs is { Length: > 0 } &&
            f.Proofs.All(proof => proof.ObservedAt <= now && now < proof.ExpiresAt)).ToLookup(f => f.Variant);
        ComparisonLimit[] Limits(FieldValue value)
        {
            if (comparison == null || value.Curve == null) return [];
            var result = new List<ComparisonLimit>();
            foreach (var other in comparison.Where(v => v != variant))
            {
                var differences = selected[other].Where(f => f.Value.Kind == value.Kind)
                    .Select(f => value.Curve.Difference(f.Value.Curve!)).ToArray();
                var reason = differences.Length == 0 ? "missing" : differences.Contains(null) ? null : differences[0];
                if (reason != null) result.Add(new(other.Id, reason));
            }
            return result.ToArray();
        }
        return selected[variant].Select(f => new PublishedField(f.Value, f.Proofs, Limits(f.Value))).ToArray();
    }

    public Product Product(Variant variant) => Product(variant, []);

    private DeviceSupport? Compatibility(string id)
    {
        if (search || snapshot.Window != null || snapshot.Compatibility.IsDefaultOrEmpty) return null;
        var support = snapshot.Compatibility.FirstOrDefault(x => x.VariantId == id);
        if (support == null) return null;
        var current = support.Results.Where(x => x.Proofs is [_, _] &&
            x.Proofs.All(p => p.ObservedAt <= now && now < p.ExpiresAt)).ToArray();
        return current.Length == 0 ? null : support with { Results = current };
    }

    public Product Product(Variant variant, Variant[] comparison)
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
        var text = search || snapshot.Window != null ? [] : snapshot.Editorial.Where(t =>
            t.VariantId == variant.Id && t.Lang == context.Lang && now < t.ExpiresAt).ToArray();
        return new(variant, type, total,
            photo?.Visible(snapshot, variant, now, search) == true ? photo.Info : null,
            snapshot.Fields.IsDefaultOrEmpty ? [] : Fields(variant, comparison),
            search ? [] : snapshot.Reviews.Where(r => r.VariantId == variant.Id &&
                r.ObservedAt <= now && now < r.ExpiresAt).ToArray(), Compatibility(variant.Id))
            { Editorial = text.Length == 0 ? null : text };
    }
}

public sealed record Product(Variant Variant, string FormLabel, decimal? LowestTotal, PhotoInfo? Photo,
    PublishedField[] Fields, ReviewReference[] Reviews, DeviceSupport? Compatibility)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogText[]? Editorial { get; init; }
}
