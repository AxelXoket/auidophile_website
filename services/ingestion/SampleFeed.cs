using Catalog.Contracts;

namespace Catalog.Ingestion;

public static class SampleFeed
{
    public static IEnumerable<Observation> Read(DateTimeOffset now)
    {
        long sequence = 0;
        Observation Row(string id, string model, decimal? price, string target = "FR",
            string kind = "headphone", string market = "DE", int minutes = 1) =>
            new(++sequence, "demo", 1, kind, model, new(id, new(market, target, "EUR"), price,
                target == "TR" ? null : market == target ? 0 : 15, 0, target == "TR" ? null : 3,
                target != "TR", now.AddMinutes(-minutes)));

        yield return Row("ananda-stealth", "Ananda Stealth", 540, minutes: 120);
        yield return Row("ananda-stealth", "Ananda Stealth", 500);
        yield return Row("ananda-stealth", "Ananda Stealth", 500, "TR");
        yield return Row("ananda-stealth", "Ananda Stealth", 520, "DE");
        yield return Row("ananda-stealth", "Ananda Stealth", 530, market: "FR");
        yield return Row("s12-pro", "S12 Pro", 120);
        yield return Row("he1000-stealth", "HE1000se", 1);
        yield return Row("airpods-pro-3", "AirPods Pro 3", 2, kind: "case");
        yield return Row("he1000se", "HE1000se", null);
        yield return Row("unknown", "Unknown", 5);
    }
}
