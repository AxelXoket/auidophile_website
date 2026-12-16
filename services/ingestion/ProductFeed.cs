using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Catalog.Contracts;

namespace Catalog.Ingestion;

public sealed record FeedSource(string Source, string Endpoint, string Brand, Destination Destination);
public sealed record ProductClaim(Variant Variant, string Mpn, Quote? Quote);
public sealed record FeedDocument(DateTimeOffset Modified, string Digest, ProductClaim[] Items);

public static class ProductFeed
{
    public const int MaxBytes = 2 * 1024 * 1024;

    public static FeedDocument Parse(ReadOnlyMemory<byte> bytes, FeedSource source, DateTimeOffset now)
    {
        if (bytes.Length is 0 or > MaxBytes) throw Invalid();
        using var doc = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 12 });
        var root = doc.RootElement;
        var list = Field(root, "itemListElement");
        if (Text(root, "@context") != "https://schema.org" || Text(root, "@type") != "ItemList" ||
            list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > 2000 ||
            Field(root, "numberOfItems") is not { ValueKind: JsonValueKind.Number } count ||
            !count.TryGetInt32(out var size) || size != list.GetArrayLength())
            throw Invalid();
        var modified = Timestamp(root, now);
        var items = new Dictionary<string, ProductClaim>();
        foreach (var entry in list.EnumerateArray())
        {
            var product = Text(entry, "@type") == "ListItem" ? Field(entry, "item") : entry;
            if (Text(product, "@type") != "Product") throw Invalid();
            var brand = Field(product, "brand");
            var name = brand.ValueKind == JsonValueKind.Object ? Text(brand, "name") : Text(product, "brand");
            if (name != source.Brand) throw Invalid();
            var form = Text(product, "category") switch
            {
                "Over-Ear Headphones" => "over-ear",
                "In-Ear Headphones" => "in-ear",
                "True Wireless Earbuds" => "wireless-in-ear",
                _ => throw Invalid()
            };
            var model = Text(product, "model");
            var mpn = Text(product, "mpn");
            if (!Regex.IsMatch(mpn, @"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,79}\z") ||
                Regex.IsMatch(model + " " + mpn,
                    @"\b(cables?|case|pads?|adapter|dac|amp|amplifier|bundle|replacement|headband)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw Invalid();
            var id = "gtin-" + Identifier(product);
            var variant = new Variant(id, name, model, form);
            var offer = product.TryGetProperty("offers", out var value)
                ? ReadOffer(value, id, source, modified) : null;
            if (!items.TryAdd(id, new(variant, mpn, offer))) throw Invalid();
        }
        return new(modified, Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), [.. items.Values]);
    }

    private static string Identifier(JsonElement product)
    {
        string? found = null;
        foreach (var field in product.EnumerateObject())
        {
            if (field.Name is not ("gtin" or "gtin8" or "gtin12" or "gtin13" or "gtin14")) continue;
            var raw = Text(product, field.Name);
            if (field.Name != "gtin" && field.Name != $"gtin{raw.Length}") throw Invalid();
            var current = Gtin(raw);
            if (found != null && found != current) throw Invalid();
            found = current;
        }
        return found ?? throw Invalid();
    }

    private static string Gtin(string value)
    {
        if (value.Length is not (8 or 12 or 13 or 14) || !value.All(char.IsAsciiDigit) || value.All(c => c == '0'))
            throw Invalid();
        var sum = 0;
        for (int i = 0; i < value.Length; i++)
            sum += (value[^(i + 1)] - '0') * (i % 2 == 0 ? 1 : 3);
        if (sum % 10 != 0) throw Invalid();
        return value.PadLeft(14, '0');
    }

    private static Quote ReadOffer(JsonElement value, string id, FeedSource source, DateTimeOffset modified)
    {
        if (Text(value, "@type") != "Offer" || Text(value, "priceCurrency") != source.Destination.Currency ||
            !FeedClient.IsEndpoint(Text(value, "url", 1024), out var url) ||
            url!.IdnHost != new Uri(source.Endpoint).IdnHost) throw Invalid();

        var price = Money(value, "price");
        if (price is null or <= 0) throw Invalid();
        var stock = value.TryGetProperty("inventoryLevel", out var level)
            ? Field(level, "value") : default;
        int? quantity = stock.ValueKind == JsonValueKind.Undefined ? null :
            stock.ValueKind == JsonValueKind.Number && stock.TryGetInt32(out var units) && units >= 0
                ? units : throw Invalid();
        if (value.TryGetProperty("availability", out _))
        {
            switch (Text(value, "availability"))
            {
                case "https://schema.org/OutOfStock" when quantity is null or 0: quantity = 0; break;
                case "https://schema.org/InStock" when quantity != 0: break;
                default: throw Invalid();
            }
        }

        var delivered = value.TryGetProperty("deliveryConfirmed", out var confirmed) &&
            (confirmed.ValueKind is JsonValueKind.True or JsonValueKind.False ? confirmed.GetBoolean() : throw Invalid());
        return new(id, source.Destination, price, Money(value, "shipping"), Money(value, "tax"), quantity,
            delivered, Timestamp(value, modified), url.AbsoluteUri);
    }

    private static decimal? Money(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var price) || price.ValueKind == JsonValueKind.Null) return null;
        var text = price.ValueKind == JsonValueKind.String ? price.GetString()! : price.GetRawText();
        return Regex.IsMatch(text, @"\A(0|[1-9][0-9]{0,9})(\.[0-9]{1,4})?\z") &&
            decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) &&
            amount <= 1_000_000_000m ? amount : throw Invalid();
    }

    private static DateTimeOffset Timestamp(JsonElement obj, DateTimeOffset maximum)
    {
        var text = Text(obj, "dateModified");
        if (!text.EndsWith('Z') || !Field(obj, "dateModified").TryGetDateTimeOffset(out var time) ||
            time > maximum || time.Year < 2000 || time.Ticks % 10 != 0) throw Invalid();
        return time;
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : throw Invalid();

    private static string Text(JsonElement obj, string key, int limit = 128)
    {
        var field = Field(obj, key);
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: > 0 } text ||
            text.Length > limit || text.Trim() != text || text.Any(char.IsControl)) throw Invalid();
        return text;
    }

    private static InvalidDataException Invalid() => new("Incomplete or invalid product feed.");
}
