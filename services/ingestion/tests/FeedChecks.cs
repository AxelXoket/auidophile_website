using Catalog.Ingestion;
using static Check;

public static class FeedChecks
{
    public static Task Run() => Case("feed", () =>
    {
        var now = DateTimeOffset.UnixEpoch;
        var rows = SampleFeed.Read(now).ToArray();
        That(rows.Length >= 5 && rows.Select(r => r.Sequence).SequenceEqual(Enumerable.Range(1, rows.Length).Select(i => (long)i)));
        That(rows.All(r => r.Quote.ObservedAt <= now));
        That(rows.Any(r => r.Kind == "case") && rows.Any(r => r.Quote.Price is null));
        That(rows.SequenceEqual(SampleFeed.Read(now)));
        return Task.CompletedTask;
    });
}
