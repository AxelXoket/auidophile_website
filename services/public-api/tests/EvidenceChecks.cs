using Catalog.Contracts;
using Catalog.PublicApi;
using static Check;

public static class EvidenceChecks
{
    public static async Task Run()
    {
        var now = DateTimeOffset.UnixEpoch;
        var seed = DemoServer.Seed(now).Read(now);
        var target = seed.Variants[0];
        var protocol = new Measurement("sweep", "1", "fixture", "standard", "1", "new-pad",
            "left", "raw", 0.1m, [new(20, 0), new(100, -1)]);
        var value = new FieldValue("v1", "frequency-response", "dB", Curve: protocol);
        var proof = new SourceProof("lab", "https://lab.invalid/a", 1, 1, "1", new string('a', 64), now, now.AddHours(1));
        await Case("field_search_access", () =>
        {
            var context = new CatalogQuery("en", "DE", "FR", "EUR");
            BrowseRequest request = new("en", "", "", [], [], [], [], 125, null, false, false, 10, false, null);
            var weight = new FieldValue("v1", "weight", "g", 125);
            var field = new VerifiedField(target, weight, [proof]);
            var snapshot = seed with { Fields = [field] };
            var view = new CatalogView(snapshot, context, now);
            That(view.Fields(target).Single().Value == weight);
            That(request.Select(snapshot, view, now).Ids.Length == 0);
            snapshot = seed with { Fields = [field with { Searchable = true }] };
            That(request.Select(snapshot, new(snapshot, context, now), now).Ids.Single() == target.Id);
            var later = now.AddHours(1);
            That(request.Select(snapshot, new(snapshot, context, later), later).Ids.Length == 0);
            return Task.CompletedTask;
        });
        await Case("physical_units", () =>
        {
            That(value.Valid() && !value.Curve!.Valid("distortion"));
            That(!(value with { Unit = "%" }).Valid());
            That(!(value with { Number = 1 }).Valid());
            foreach (var series in new Sample[][] {
                [], [new(1, 0)], [new(0, 0), new(1, 0)], [new(1, 0), new(1, 1)], [new(2, 1), new(1, 1)],
                [new(1, 0), new(200001, 0)], [new(1, 0), new(2, -301)] })
                That(!(protocol with { Points = series }).Valid(value.Kind));
            That(!(protocol with { Uncertainty = -1 }).Valid(value.Kind));
            That((protocol with { Uncertainty = null }).Valid(value.Kind));
            That(new FieldValue("1", "weight", "g", 250).Valid());
            That(!new FieldValue("1", "weight", "g", 0).Valid());
            That(!new FieldValue("1", "driver", "category", Label: "unreviewed").Valid());
            return Task.CompletedTask;
        });
        await Case("measurement_comparison", () =>
        {
            foreach (var (change, reason) in new (Measurement, string)[] {
                (protocol with { Rig = "other" }, "rig"), (protocol with { Calibration = "other" }, "calibration"),
                (protocol with { Method = "other" }, "method"), (protocol with { MethodVersion = "2" }, "method"),
                (protocol with { Software = "2" }, "software"), (protocol with { Fit = "worn" }, "fit"),
                (protocol with { Channel = "mean" }, "channel"), (protocol with { Baseline = "target" }, "baseline") })
            {
                var snapshot = seed with { Fields = [
                    new(target, value, [proof]), new(seed.Variants[1], value with { Curve = change }, [proof]),
                    new(seed.Variants[2], value, [proof]), new(seed.Variants[3], value, [proof with { ExpiresAt = now }]),
                    new(seed.Variants[4] with { Model = "another" }, value, [proof])] };
                var view = new CatalogView(snapshot, new("en","DE","FR","EUR"), now);
                var field = view.Product(target, [.. seed.Variants]).Fields.Single();
                That(field.Value.Curve!.Points[0].Value == 0);
                That(field.IncompatibleWith.SequenceEqual(new ComparisonLimit[] {
                    new(seed.Variants[1].Id, reason), new(seed.Variants[3].Id, "missing"), new(seed.Variants[4].Id, "missing") }));
                That(view.Fields(seed.Variants[3]).Length == 0 && view.Fields(seed.Variants[4]).Length == 0);
            }
            return Task.CompletedTask;
        });
    }
}
