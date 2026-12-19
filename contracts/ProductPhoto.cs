using System.Security.Cryptography;
using System.Text;

namespace Catalog.Contracts;

public sealed record PhotoInfo(string Url, int Width, int Height, string Source, string Credit, string License);

public sealed record ProductPhoto(Variant Variant, string Sha256, long GrantVersion, PhotoInfo Info,
    Func<bool> Available, Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> ReadAsync)
{
    public string GrantKey => Key(Variant.Id, Sha256);

    public static string Key(string variant, string digest) => "photo:" + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(variant + ":" + digest)));

    public const Usage Required = Usage.Read | Usage.Store | Usage.Display | Usage.Media | Usage.Commercial;

    public bool Visible(Snapshot snapshot, Variant variant, DateTimeOffset now, bool search) =>
        variant == Variant && snapshot.Grants.TryGetValue(GrantKey, out var grant) &&
        grant.Allows(GrantVersion, search ? Required | Usage.Search : Required, now) && Available();
}
