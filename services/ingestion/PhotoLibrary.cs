using System.Security.Cryptography;
using System.Text.Json;
using Catalog.Contracts;

namespace Catalog.Ingestion;

public static class PhotoLibrary
{
    private sealed record Approval(Variant Variant, string Source, string Original, string Credit,
        string License, string Sha256, int Width, int Height, long GrantVersion);

    public static bool FullHd(int width, int height) =>
        Math.Max(width, height) >= 1920 && Math.Min(width, height) >= 1080;

    public static IReadOnlyDictionary<string, ProductPhoto> Load(string directory)
    {
        var assembly = typeof(PhotoLibrary).Assembly;
        using var stream = assembly.GetManifestResourceStream("Ingestion.approved-photos.json")!;
        var entries = JsonSerializer.Deserialize<Approval[]>(stream)!;
        var photos = new Dictionary<string, ProductPhoto>();
        foreach (var entry in entries)
        {
            if (!FullHd(entry.Width, entry.Height) || entry.GrantVersion < 1 ||
                string.IsNullOrWhiteSpace(entry.Credit) || !Secure(entry.Source) ||
                !Secure(entry.Original) || !Secure(entry.License) ||
                entry.Sha256.Length != 64 || !entry.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Incomplete photo approval.");

            // The review binds the decoded dimensions and the exact variant to these original bytes.
            var path = Path.Combine(directory, entry.Sha256 + ".jpg");
            var bytes = ReadOriginal(path);
            if (bytes is null) continue;
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.Sha256) continue;

            var id = entry.Variant.Id;
            var info = new PhotoInfo($"/media/products/{id}/{entry.Sha256}.jpg",
                entry.Width, entry.Height, entry.Source, entry.Credit, entry.License);
            photos.Add(id, new(entry.Variant, entry.Sha256, entry.GrantVersion, info, bytes));
        }
        return photos;
    }

    private static byte[]? ReadOriginal(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).LinkTarget is not null) return null;
            using var file = File.OpenRead(path);
            var length = file.Length;
            if (length is < 4 or > 16777216) return null;
            var bytes = new byte[length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Secure(string url) => Uri.TryCreate(url, UriKind.Absolute, out var value) &&
        value.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(value.UserInfo);
}
