using System.Collections.Frozen;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text.Json;
using Catalog.Contracts;

namespace Catalog.Ingestion;

public sealed class PhotoLibrary
{
    private static readonly Meter Meter = new("Catalog.Ingestion.Photos");
    private static readonly Counter<long> Verifications = Meter.CreateCounter<long>("catalog.photo.verifications");
    private readonly string root;
    private readonly Lock update = new();
    private readonly Approval[] entries;
    private volatile IReadOnlyDictionary<string, ProductPhoto> current = FrozenDictionary<string, ProductPhoto>.Empty;

    public PhotoLibrary(string directory)
    {
        root = Path.GetFullPath(directory);
        entries = Approvals().ToArray();
        Refresh(CancellationToken.None);
    }

    public IReadOnlyDictionary<string, ProductPhoto> Current => current;

    internal const int MaximumBytes = 16 * 1024 * 1024;
    internal sealed record Approval(Variant Variant, string Source, string Original, string Credit,
        string License, string Sha256, int Width, int Height, long GrantVersion);

    public static bool FullHd(int width, int height) =>
        Math.Max(width, height) >= 1920 && Math.Min(width, height) >= 1080;

    internal static IEnumerable<Approval> Approvals()
    {
        var assembly = typeof(PhotoLibrary).Assembly;
        using var stream = assembly.GetManifestResourceStream("Ingestion.approved-photos.json")!;
        var entries = JsonSerializer.Deserialize<Approval[]>(stream)!;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!ids.Add(entry.Variant.Id) || !FullHd(entry.Width, entry.Height) || entry.GrantVersion < 1 ||
                string.IsNullOrWhiteSpace(entry.Credit) || !Secure(entry.Source) ||
                !Secure(entry.Original) || !Secure(entry.License) ||
                entry.Sha256.Length != 64 || !entry.Sha256.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Incomplete photo approval.");
            yield return entry;
        }
    }

    public static IReadOnlyDictionary<string, ProductPhoto> Load(string directory) => new PhotoLibrary(directory).Current;

    public void Refresh(CancellationToken cancel)
    {
        lock (update)
        {
            var before = current;
            Dictionary<string, ProductPhoto>? changed = null;
            foreach (var entry in entries)
            {
                cancel.ThrowIfCancellationRequested();
                var id = entry.Variant.Id;
                var prior = before.GetValueOrDefault(id);
                if (prior?.Available() == true) continue;

                var path = Path.Combine(root, entry.Sha256 + ".jpg");
                var original = Original.Verify(path, entry.Sha256);
                if (original is null && prior is null) continue;
                changed ??= new(before);
                if (original is null)
                {
                    changed.Remove(id);
                    continue;
                }

                var info = new PhotoInfo($"/media/products/{id}/{entry.Sha256}.jpg",
                    entry.Width, entry.Height, entry.Source, entry.Credit, entry.License);
                changed[id] = new(entry.Variant, entry.Sha256, entry.GrantVersion, info,
                    original.Available, original.ReadAsync);
            }
            // A request sees one complete index even if a scan stops halfway through.
            cancel.ThrowIfCancellationRequested();
            if (changed != null) current = changed.ToFrozenDictionary();
        }
    }

    private sealed class Original(string path, string digest, int length, DateTime modified)
    {
        private volatile bool changed;

        private static bool Regular(FileInfo file) =>
            file.Exists && file.LinkTarget is null && file.Directory?.LinkTarget is null;

        public static Original? Verify(string path, string digest)
        {
            try
            {
                var file = new FileInfo(path);
                if (!Regular(file) || file.Length is < 4 or > MaximumBytes) return null;
                using var input = File.OpenRead(path);
                Verifications.Add(1);
                if (input.Length != file.Length || Convert.ToHexStringLower(SHA256.HashData(input)) != digest)
                    return null;
                return new(path, digest, (int)file.Length, file.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        public bool Available()
        {
            if (changed) return false;
            try
            {
                var file = new FileInfo(path);
                return Regular(file) && file.Length == length && file.LastWriteTimeUtc == modified;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (!Available()) return default;
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (file.Length != length) return default;
                var bytes = new byte[length];
                await file.ReadExactlyAsync(bytes, cancel);
                cancel.ThrowIfCancellationRequested();
                if (file.Length != length || Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
                {
                    // A replacement may preserve both the file length and timestamp.
                    changed = true;
                    return default;
                }
                return bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
        }
    }

    private static bool Secure(string url) => Uri.TryCreate(url, UriKind.Absolute, out var value) &&
        value.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(value.UserInfo);
}
