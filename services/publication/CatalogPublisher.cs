using System.Collections.Immutable;
using Catalog.Contracts;

namespace Catalog.Publication;

public enum Outcome { Published, Excluded, Duplicate, Gap, Conflict }

public sealed class CatalogPublisher
{
    private readonly Dictionary<long, Observation> processed = [];
    private long checkpoint;
    private readonly Dictionary<(string, string, Destination), Listing> current = [];
    private readonly Dictionary<(string, string, Destination), DateTimeOffset> conflicts = [];
    private readonly List<Listing> history = [];
    private readonly Dictionary<string, Grant> grants = [];
    private long rightsVersion;

    public CatalogPublisher(IEnumerable<Variant> variants)
    {
        Variants = variants.ToImmutableDictionary(v => v.Id);
    }

    private ImmutableDictionary<string, Variant> Variants { get; }

    public int RetainedRecords => current.Count + history.Count + processed.Count;

    public bool SetGrant(string source, Grant grant)
    {
        if (grants.TryGetValue(source, out var previous) && previous.Version >= grant.Version)
            return false;

        grants[source] = grant;
        foreach (var sequence in processed.Where(x => x.Value.Source == source).Select(x => x.Key).ToArray())
            processed.Remove(sequence);
        foreach (var key in current.Keys.Where(k => k.Item1 == source).ToArray())
            current.Remove(key);
        history.RemoveAll(item => item.Source == source);
        foreach (var key in conflicts.Keys.Where(k => k.Item1 == source).ToArray())
            conflicts.Remove(key);
        rightsVersion++;
        return true;
    }

    // The demo consumes one ordered stream. Gaps must be filled before advancing.
    public Outcome Apply(Observation row, DateTimeOffset now)
    {
        if (processed.TryGetValue(row.Sequence, out var prior))
            return prior == row ? Outcome.Duplicate : Outcome.Conflict;
        if (row.Sequence <= checkpoint)
            return Outcome.Excluded;
        if (row.Sequence != checkpoint + 1L)
            return Outcome.Gap;

        var q = row.Quote;
        var key = (row.Source, q.VariantId, q.Destination);
        var listing = new Listing(row.Source, row.GrantVersion, q);
        checkpoint = row.Sequence;
        if (row.Kind != "headphone" || !Variants.TryGetValue(q.VariantId, out var variant) ||
            variant.Model != row.Model || q.Price is null or <= 0 || q.Shipping < 0 || q.Tax < 0 ||
            q.Stock < 0 || q.ObservedAt > now || !grants.TryGetValue(row.Source, out var grant) ||
            !grant.Allows(row.GrantVersion, Usage.Display, now))
            return Outcome.Excluded;

        processed.Add(row.Sequence, row);
        if (conflicts.TryGetValue(key, out var cutoff) && q.ObservedAt <= cutoff)
            return Outcome.Conflict;
        if (current.TryGetValue(key, out var last))
        {
            if (last == listing || last.Quote.ObservedAt > q.ObservedAt)
                return Outcome.Excluded;
            if (last.Quote.ObservedAt == q.ObservedAt)
            {
                conflicts[key] = q.ObservedAt;
                current.Remove(key);
                history.Remove(last);
                return Outcome.Conflict;
            }
        }
        current[key] = listing;
        if (grant.Allows(row.GrantVersion, Usage.History, now))
            history.Add(listing);
        return Outcome.Published;
    }

    public Snapshot Read(DateTimeOffset now)
    {
        bool Visible(Listing item) => grants[item.Source].Allows(item.GrantVersion, Usage.Display, now);
        return new(checkpoint, rightsVersion,
            [.. Variants.Values.OrderBy(v => v.Id, StringComparer.Ordinal)], grants.ToImmutableDictionary(),
            [.. current.Values.Where(Visible)], [.. history.Where(Visible)]);
    }
}
