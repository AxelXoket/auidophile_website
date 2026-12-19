using System.Text;
using System.Text.Json.Serialization;
using Catalog.Contracts;
using Microsoft.AspNetCore.Http;

namespace Catalog.PublicApi;

public sealed record CatalogQuery(string Lang, string Market, string ShipTo, string Currency)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceCurrency { get; init; }

    public static CatalogQuery Parse(IQueryCollection query, bool browse, bool search, bool prices = false)
    {
        foreach (var (key, values) in query)
        {
            bool filter = browse && key is "brand" or "form" or "driver" or "enclosure";
            if (!(key is "lang" or "market" or "shipTo" or "currency" ||
                filter || browse && key is "sort" or "limit" or "after" or "maxTotal" or "maxWeight" or "inStock"
                || search && key == "q" || prices && key == "sourceCurrency"))
                throw new BadHttpRequestException("Unknown parameter.");
            if (!filter && values.Count != 1)
                throw new BadHttpRequestException("Duplicate parameter.");
            if (values.Count > 16 || values.Any(v => string.IsNullOrWhiteSpace(v) ||
                    v.Length > (key == "after" ? 1024 : 100) || v.Any(char.IsControl)))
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
        var display = Code("currency", 3);
        var original = query.ContainsKey("sourceCurrency") ? Code("sourceCurrency", 3) : display;
        return new(lang, Code("market", 2), Code("shipTo", 2), display)
        {
            SourceCurrency = original == display ? null : original
        };
    }

    private static BadHttpRequestException Invalid() => new("Invalid parameter.", 422);

    public static string Normalize(string text) =>
        string.Concat(text.Normalize().Replace('ı', 'i').Replace('İ', 'i').ToLowerInvariant()
            .EnumerateRunes().Where(Rune.IsLetterOrDigit));

    public static string SearchTerm(string query) =>
        Normalize(query).Replace("he1k", "he1000", StringComparison.Ordinal);

    public static IEnumerable<Variant> Select(IEnumerable<Variant> variants, BrowseRequest request)
    {
        var term = request.Term;
        static bool Matches(string[] values, string value) =>
            values.Length == 0 || values.Contains(value, StringComparer.OrdinalIgnoreCase);
        var filtered = variants.Where(v => Matches(request.Brands, v.Brand) && Matches(request.Forms, v.Form));
        if (term.Length == 0) return filtered;
        var digits = term.EnumerateRunes().Where(Rune.IsDigit).ToArray();
        if (digits.Length != 0)
            filtered = filtered.Where(v => v.Model.EnumerateRunes().Where(Rune.IsDigit).SequenceEqual(digits)
                || Normalize(v.Id) == term);
        var exact = filtered.Where(v => Normalize(v.Brand + v.Model).Contains(term, StringComparison.Ordinal)
            || Normalize(v.Id) == term || Normalize(v.Form) == term || (v.Form,term) is
            ("wireless-in-ear", "kablosuz" or "kablosuzkulakiçi" or "wireless") or
            ("in-ear", "kulakiçi") or ("over-ear", "kulakçevreleyen")).ToArray();
        if (exact.Length > 0 || term.Length < 5) return exact;
        return filtered.Where(v => OneLetterOff(term, Normalize(v.Brand)) || OneLetterOff(term, Normalize(v.Model)) ||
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
        return char.IsLetter(a[i]) && (a.AsSpan(i + 1).SequenceEqual(b.AsSpan(i + 1)) ||
            i + 1 < a.Length && a[i] == b[i + 1] && b[i] == a[i + 1] &&
            a.AsSpan(i + 2).SequenceEqual(b.AsSpan(i + 2)));
    }
}
