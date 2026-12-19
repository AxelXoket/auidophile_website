using System.Security.Cryptography;
using System.Text;

namespace Catalog.Contracts;

public sealed record PhotoOrigin(string Sha256, int Width, int Height);

public sealed record PhotoInfo(string Url, int Width, int Height, string Source, string Credit, string License)
{
    public PhotoOrigin? Original { get; init; }
    public string? Processing { get; init; }
    public string Kind => Processing == null ? "original" : "enhanced";
}

public sealed record ProductPhoto(Variant Variant, string Sha256, long GrantVersion, PhotoInfo Info,
    Func<bool> Available, Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> ReadAsync)
{
    public ProductPhoto? Presentation { get; init; }
    public IReadOnlyList<ProductPhoto> Alternatives { get; init; } = [];
    public string GrantKey => Key(Variant.Id, Info.Original?.Sha256 ?? Sha256);

    public IEnumerable<ProductPhoto> Originals()
    {
        yield return this;
        foreach (var other in Alternatives) yield return other;
    }

    public ProductPhoto? Select(Snapshot snapshot, Variant variant, DateTimeOffset now, bool search)
    {
        foreach (var source in Originals())
        {
            if (source.Info.Processing != null || source.Info.Original is { } origin && origin.Sha256 != source.Sha256 ||
                !source.Visible(snapshot, variant, now, search)) continue;
            var preview = source.Presentation;
            return preview?.Info.Processing != null && preview.Info.Original?.Sha256 == source.Sha256 &&
                preview.GrantVersion == source.GrantVersion && preview.Visible(snapshot, variant, now, search)
                ? preview : source;
        }
        return null;
    }

    public static string Key(string variant, string digest) => "photo:" + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(variant + ":" + digest)));

    public const Usage Required = Usage.Read | Usage.Store | Usage.Display | Usage.Media | Usage.Commercial;

    public bool Visible(Snapshot snapshot, Variant variant, DateTimeOffset now, bool search) =>
        variant == Variant && snapshot.Grants.TryGetValue(GrantKey, out var grant) &&
        grant.Allows(GrantVersion, Required | (search ? Usage.Search : Usage.None) |
            (Info.Processing == null ? Usage.None : Usage.EditMedia), now) && Available();
}
