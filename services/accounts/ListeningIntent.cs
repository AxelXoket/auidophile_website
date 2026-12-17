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

    private static bool Valid(ListeningPreference? rule)
    {
        if (rule is null || rule.Importance is not ("must" or "prefer" or "ignore")) return false;
        if (rule.Field == "weight")
            return rule.Value == null && (rule.Importance == "ignore"
                ? rule.MaximumGrams == null : rule.MaximumGrams is > 0 and <= 5000);
        if (rule.MaximumGrams != null) return false;
        bool ignore = rule.Importance == "ignore";
        if (ignore && rule.Value != null) return false;
        return rule.Field switch
        {
            "form" => ignore || rule.Value is "over-ear" or "on-ear" or "in-ear" or "wireless-in-ear",
            "driver" => ignore || rule.Value is "planar" or "dynamic" or "armature" or "electrostatic" or "hybrid",
            "enclosure" => ignore || rule.Value is "open" or "closed" or "semi-open",
            "bass" or "vocals" or "treble" or "soundstage" or "comfort" or "isolation" or "leakage" or "fit"
                => ignore || rule.Value is "unspecified" or "commute" or "studio" or "office" or "home"
                    or "exercise" or "glasses" or "foam-tips" or "silicone-tips" or "stock-pads"
                    or "replacement-pads" or "long-term",
            _ => false
        };
    }

    // Only known preferences and bounded catalog filters enter the queue.
    public static ResearchIntent? Parse(ResearchRequest body)
    {
        static bool Code(string? s, int length) => s != null && s.Length == length && s.All(char.IsAsciiLetterUpper);
        var ids = body.VariantIds ?? [];
        var rules = body.Preferences ?? [];
        if (rules.Length > 12 || !rules.All(Valid) || rules.DistinctBy(r => r.Field).Count() != rules.Length)
            return null;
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
        var topics = Terms.Where(p => p.Value.Any(words.Contains) &&
            !rules.Any(r => r.Field == p.Key && r.Importance == "ignore"))
            .Select(p => p.Key).ToArray();
        var active = rules.Where(r => r.Importance != "ignore").OrderBy(r => r.Field, StringComparer.Ordinal).ToArray();
        if (topics.Contains("wireless") && active.Any(r =>
            r is { Field: "form", Importance: "must", Value: not "wireless-in-ear" })) return null;
        return new(ids, topics, body.Lang, body.Destination, body.Maximum,
            ids.Length == 1 ? ReviewTopic(words, topics) : null,
            Preferences: active.Length == 0 ? null : active);
    }
}
