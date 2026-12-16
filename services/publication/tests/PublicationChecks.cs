using Catalog.Contracts;
using Catalog.Publication;
using static Check;

public static class PublicationChecks
{
    public static async Task Run()
    {
        var now = DateTimeOffset.UnixEpoch;
        var grant = new Grant(1, Usage.Display | Usage.History, now.AddHours(1));
        CatalogPublisher Create()
        {
            var publisher = new CatalogPublisher([new("a", "Brand", "A", "in-ear"), new("b", "Brand", "B", "in-ear")]);
            publisher.SetGrant("src", grant);
            return publisher;
        }

        var first = new Observation(1, "src", 1, "headphone", "A",
            new("a", new("DE", "TR", "EUR"), 500, null, null, null, false, now));
        await Case("sequence", () =>
        {
            var p = Create();
            var next = first with { Sequence = 2, Quote = first.Quote with { ObservedAt = now.AddMinutes(-1) } };
            That(p.Apply(next, now) == Outcome.Gap && p.Read(now).PublicationVersion == 0);
            That(p.Apply(first, now) == Outcome.Published);
            That(p.Apply(first, now) == Outcome.Duplicate);
            That(p.Apply(first with { Kind = "case" }, now) == Outcome.Conflict);
            That(p.Apply(next, now) == Outcome.Excluded);
            var view = p.Read(now);
            That(view.PublicationVersion == 2 && view.History.Length == 1 && view.Listings.Single().Quote == first.Quote);
            return Task.CompletedTask;
        });
        await Case("reject_invalid", () =>
        {
            var p = Create();
            Observation[] invalid = [
                first with { Kind = "case" }, first with { Model = "A Pro" },
                first with { Source = "unknown" }, first with { GrantVersion = 2 },
                first with { Quote = first.Quote with { Price = null } },
                first with { Quote = first.Quote with { Price = 0 } },
                first with { Quote = first.Quote with { Shipping = -1 } },
                first with { Quote = first.Quote with { Tax = -1 } },
                first with { Quote = first.Quote with { Stock = -1 } },
                first with { Quote = first.Quote with { ObservedAt = now.AddTicks(1) } }
            ];
            for (int i = 0; i < invalid.Length; i++)
                That(p.Apply(invalid[i] with { Sequence = i + 1 }, now) == Outcome.Excluded);
            That(p.Read(now).History.IsEmpty && p.Read(now).Listings.IsEmpty);
            return Task.CompletedTask;
        });
        await Case("expiry", () =>
        {
            var p = Create();
            p.Apply(first, now);
            That(p.Read(grant.ExpiresAt.AddTicks(-1)).Listings.Length == 1);
            That(p.Read(grant.ExpiresAt).Listings.IsEmpty && p.Read(grant.ExpiresAt).History.IsEmpty);
            That(p.Apply(first with { Sequence = 2 }, grant.ExpiresAt) == Outcome.Excluded);
            return Task.CompletedTask;
        });
        await Case("conflict", () =>
        {
            var p = Create();
            p.Apply(first, now);
            var conflict = first with { Sequence = 2, Quote = first.Quote with { Price = 501 } };
            That(p.Apply(conflict, now) == Outcome.Conflict);
            That(p.Read(now).Listings.IsEmpty && p.Read(now).History.IsEmpty);
            That(p.Apply(first with { Sequence = 3 }, now) != Outcome.Published);
            var other = first with { Sequence = 4, Model = "B", Quote = first.Quote with { VariantId = "b" } };
            That(p.Apply(other, now) == Outcome.Published && p.Read(now).Listings.Single().Quote.VariantId == "b");
            return Task.CompletedTask;
        });

        await Case("revocation", () =>
        {
            var p = Create();
            That(p.Apply(first, now) == Outcome.Published);
            That(p.Read(now).History.Length == 1);
            That(p.RetainedRecords > 0);
            That(p.SetGrant("src", new(2, Usage.None, grant.ExpiresAt)));
            That(p.RetainedRecords == 0 && p.Read(now).PublicationVersion == 1);
            That(!p.SetGrant("src", grant));
            That(p.Read(now).Listings.IsEmpty && p.Read(now).History.IsEmpty);
            That(p.SetGrant("src", grant with { Version = 3 }));
            That(p.Apply(first with { Sequence = 2 }, now) == Outcome.Excluded);
            That(p.Read(now).Listings.IsEmpty);
            return Task.CompletedTask;
        });
    }
}
