using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Catalog.Contracts;

public sealed record Variant(string Id, string Brand, string Model, string Form);
public sealed record Destination(string Market, string ShipTo, string Currency);
public sealed record Quote(string VariantId, Destination Destination, decimal? Price,
    decimal? Shipping, decimal? Tax, int? Stock, bool DeliveryConfirmed, DateTimeOffset ObservedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url = null);

public sealed record Observation(long Sequence, string Source, long GrantVersion,
    string Kind, string Model, Quote Quote);

[Flags]
public enum Usage
{
    None = 0, Display = 1, History = 2, Search = 4, Notify = 8,
    Media = 16, Commercial = 32, Store = 64, Read = 128,
    Summarize = 256, Embed = 512, Transfer = 1024, EditMedia = 2048
}

public sealed record Grant(long Version, Usage Allowed, DateTimeOffset ExpiresAt)
{
    public bool Allows(long version, Usage usage, DateTimeOffset now) =>
        Version == version && now < ExpiresAt && usage != Usage.None && Allowed.HasFlag(usage);
}

public sealed record ReferenceRate(string Source, long GrantVersion, string Url, string Digest,
    string FromCurrency, string ToCurrency, int Digits, decimal Multiplier,
    DateTimeOffset PublishedAt, DateTimeOffset ValidUntil, DateTimeOffset ExpiresAt);

public sealed record Listing(string Source, long GrantVersion, Quote Quote)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReferenceRate? Reference { get; init; }
}
public sealed record ReviewReference(string VariantId, string Revision, string Category, string Source,
    string Url, DateTimeOffset ObservedAt, DateTimeOffset ExpiresAt, string License);

public sealed record CatalogText(string VariantId, string Revision, string Lang, string Kind, string Body,
    string Source, string Url, string License, string Digest, DateTimeOffset ReviewedAt, DateTimeOffset ExpiresAt);

public sealed record Snapshot(long PublicationVersion, long RightsVersion,
    ImmutableArray<Variant> Variants, ImmutableDictionary<string, Grant> Grants,
    ImmutableArray<Listing> Listings, ImmutableArray<Listing> History)
{
    public ImmutableArray<VerifiedField> Fields { get; init; } = [];
    public ImmutableArray<ReviewReference> Reviews { get; init; } = [];
    public ImmutableArray<CatalogText> Editorial { get; init; } = [];
    public ImmutableArray<DeviceSupport> Compatibility { get; init; } = [];
    public CatalogWindow? Window { get; init; }
}

public sealed record CatalogWindow(string[] Ids, bool More, DateTimeOffset Until, string[] Brands, string[] Forms,
    bool Missing = false);
