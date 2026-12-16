using Catalog.Contracts;
using Microsoft.AspNetCore.Http;

namespace Catalog.PublicApi;

public sealed record CatalogQuery(string Lang, string Market, string ShipTo, string Currency)
{
    public static CatalogQuery Parse(IQueryCollection query, bool browse, bool search)
    {
        foreach (var (key, values) in query)
        {
            bool filter = browse && key is "brand" or "form";
            if (!(key is "lang" or "market" or "shipTo" or "currency" ||
                filter || browse && key == "sort" || search && key == "q"))
                throw new BadHttpRequestException("Unknown parameter.");
            if (!filter && values.Count != 1)
                throw new BadHttpRequestException("Duplicate parameter.");
            if (values.Count > 16 || values.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 100))
                throw Invalid();
        }

        string Code(string name, int length)
        {
            var value = query[name].ToString();
            if (value.Length != length || !value.All(char.IsAsciiLetter))
                throw Invalid();
            return value.ToUpperInvariant();
        }

        var lang = Code("lang", 2).ToLowerInvariant();
        if (lang is not ("tr" or "en") || query["sort"].ToString() is not ("" or "name" or "price-asc") ||
            search && Normalize(query["q"].ToString()).Length == 0)
            throw Invalid();
        return new(lang, Code("market", 2), Code("shipTo", 2), Code("currency", 3));
    }

    private static BadHttpRequestException Invalid() => new("Invalid parameter.", 422);

    public static string Normalize(string text) =>
        new(text.Replace('ı', 'i').Replace('İ', 'i').ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    public static IEnumerable<Variant> Select(IEnumerable<Variant> variants, IQueryCollection query)
    {
        var term = Normalize(query["q"].ToString()).Replace("he1k", "he1000", StringComparison.Ordinal);
        bool Matches(string key, string value) => !query.ContainsKey(key) ||
            query[key].Any(x => string.Equals(x?.Trim(), value, StringComparison.OrdinalIgnoreCase));

        var filtered = variants.Where(v => Matches("brand", v.Brand) && Matches("form", v.Form));
        if (term.Length == 0) return filtered;
        var exact = filtered.Where(v => Normalize(v.Brand + v.Model).Contains(term, StringComparison.Ordinal)).ToArray();
        if (exact.Length > 0 || term.Length < 5) return exact;
        return filtered.Where(v => OneLetterOff(term, Normalize(v.Model)) ||
            OneLetterOff(term, Normalize(v.Brand + v.Model)));
    }

    // Only correct letters. A changed model number can mean a different headphone.
    private static bool OneLetterOff(string a, string b)
    {
        if (a.Length > b.Length) (a, b) = (b, a);
        if (b.Length - a.Length > 1) return false;
        int i = 0;
        while (i < a.Length && a[i] == b[i]) i++;
        if (i == b.Length || !char.IsLetter(b[i])) return false;
        if (a.Length < b.Length) return a.AsSpan(i).SequenceEqual(b.AsSpan(i + 1));
        return char.IsLetter(a[i]) && a.AsSpan(i + 1).SequenceEqual(b.AsSpan(i + 1));
    }
}
