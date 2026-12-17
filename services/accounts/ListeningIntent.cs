using Catalog.Contracts;

namespace Catalog.Accounts;

internal static class ListeningIntent
{
    private static readonly Dictionary<string, string[]> Terms = new()
    {
        ["bass"] = ["bass", "bas", "subbass"],
        ["vocals"] = ["vocal", "vocals", "vokal", "vokaller"],
        ["treble"] = ["treble", "tiz", "tizler"],
        ["comfort"] = ["comfortable", "comfort", "rahat", "konfor"],
        ["isolation"] = ["isolation", "noise", "anc", "yalıtım"],
        ["wireless"] = ["wireless", "bluetooth", "kablosuz"],
        ["weight"] = ["weight", "mass", "ağırlık", "ağırlığı"],
        ["driver"] = ["driver", "sürücü"],
        ["enclosure"] = ["enclosure", "gövde"],
        ["impedance"] = ["impedance", "empedans"],
        ["sensitivity"] = ["sensitivity", "hassasiyet"],
        ["price"] = ["price", "cost", "fiyat", "indirim", "deal"],
        ["measurement"] = ["measurement", "measurements", "ölçüm", "ölçümler"],
        ["compare"] = ["compare", "versus", "vs", "kıyasla", "karşılaştır"]
    };

    private static string? ReviewTopic(HashSet<string> words, string[] topics)
    {
        if (words.Overlaps(["sponsored", "sponsor", "affiliate", "coupon", "promo", "reklam", "kupon",
                "http", "https", "www", "discount", "referral"])) return null;
        if (words.Overlaps(["recall", "safety", "güvenlik"])) return "safety";
        if (!words.Overlaps(["changed", "updated", "new", "incorrect", "wrong", "dropped", "recurring",
                "yeni", "değişti", "güncellendi", "hatalı", "yanlış", "düştü", "kronik"])) return null;
        if (words.Overlaps(["revision", "hardware", "revizyon", "donanım"])) return "revision";
        if (words.Overlaps(["fault", "failure", "defect", "arıza", "sorun"])) return "issue";
        if (words.Overlaps(["firmware", "yazılım"])) return "firmware";
        var fields = topics.Where(t => t is "weight" or "driver" or "enclosure" or "impedance"
            or "sensitivity" or "price").ToArray();
        return fields is [var topic] ? topic : null;
    }

    // Only known preferences and bounded catalog filters enter the queue.
    public static ResearchIntent? Parse(ResearchRequest body)
    {
        static bool Code(string? s, int length) => s != null && s.Length == length && s.All(char.IsAsciiLetterUpper);
        var ids = body.VariantIds ?? [];
        if (string.IsNullOrWhiteSpace(body.Question) || body.Question.Length > 2000 ||
            body.Lang is not ("tr" or "en") || ids.Length > 5 ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            ids.Any(id => id is not { Length: > 0 and <= 128 } ||
                id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) ||
            body.Maximum is <= 0 or > 100000000 || body.Maximum != null && body.Destination == null ||
            body.Destination is { } d && (!Code(d.Market, 2) || !Code(d.ShipTo, 2) || !Code(d.Currency, 3)))
            return null;
        var words = System.Text.RegularExpressions.Regex.Split(body.Question.ToLowerInvariant(), @"[^\p{L}\p{M}\p{Nd}]+")
            .ToHashSet(StringComparer.Ordinal);
        var topics = Terms.Where(p => p.Value.Any(words.Contains)).Select(p => p.Key).ToArray();
        return new(ids, topics, body.Lang, body.Destination, body.Maximum,
            ids.Length == 1 ? ReviewTopic(words, topics) : null);
    }
}
