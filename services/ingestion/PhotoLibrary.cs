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

    private Dictionary<string, Original> files = new();

    public PhotoLibrary(string directory) : this(directory, Approvals()) { }

    internal PhotoLibrary(string directory, Approval[] approved)
    {
        root = Path.GetFullPath(directory);
        entries = approved;
        Refresh(CancellationToken.None);
    }

    public IReadOnlyDictionary<string, ProductPhoto> Current => current;

    internal const int MaximumBytes = 16 * 1024 * 1024;
    internal sealed record Review(string OriginalSha256, string Sha256, string Recipe);
    internal sealed record Approval(Variant Variant, string Source, string Original, string Credit,
        string License, string Sha256, int Width, int Height, long GrantVersion, int Quality = 0,
        bool EditAllowed = false, Review? Presentation = null);

    public static bool FullHd(int width, int height) =>
        Math.Max(width, height) >= 1920 && Math.Min(width, height) >= 1080;

    internal static Approval[] Approvals()
    {
        using var stream = typeof(PhotoLibrary).Assembly.GetManifestResourceStream("Ingestion.approved-photos.json")!;
        return Reviewed(JsonSerializer.Deserialize<Approval[]>(stream)!);
    }

    internal static Approval[] Reviewed(params Approval[] items)
    {
        var variants = new Dictionary<string, Variant>(StringComparer.Ordinal);
        var digests = new HashSet<string>(StringComparer.Ordinal);
        bool Add(string hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower) && digests.Add(hash);
        foreach (var entry in items)
        {
            var product = entry.Variant;
            if (string.IsNullOrWhiteSpace(product.Id) ||
                (!variants.TryAdd(product.Id, product) && variants[product.Id] != product) ||
                entry.Width <= 0 || entry.Height <= 0 || entry.GrantVersion < 1 || entry.Quality < 0 ||
                string.IsNullOrWhiteSpace(entry.Credit) || !Secure(entry.Source) ||
                !Secure(entry.Original) || !Secure(entry.License) || !Add(entry.Sha256))
                throw new InvalidDataException("Incomplete photo approval.");
            if (entry.Presentation is { } edit && (!entry.EditAllowed || edit.Recipe != PhotoPreview.Recipe ||
                edit.OriginalSha256 != entry.Sha256 || !Add(edit.Sha256) ||
                !PhotoPreview.CanProcess(entry.Width, entry.Height)))
                throw new InvalidDataException("Invalid presentation approval.");
        }
        return items.OrderByDescending(e => FullHd(e.Width, e.Height))
            .ThenByDescending(e => e.Quality).ThenByDescending(e => (long)e.Width * e.Height)
            .ThenBy(e => e.Sha256, StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyDictionary<string, ProductPhoto> Load(string directory) => new PhotoLibrary(directory).Current;

    public void Refresh(CancellationToken cancel)
    {
        lock (update)
        {
            var next = new Dictionary<string, Original>();
            foreach (var entry in entries)
            {
                Inspect(entry.Sha256, entry.Width, entry.Height);
                if (entry.Presentation != null && next.ContainsKey(entry.Sha256))
                {
                    var (width, height) = PhotoPreview.Size(entry.Width, entry.Height);
                    Inspect(entry.Presentation.Sha256, width, height);
                }
            }
            cancel.ThrowIfCancellationRequested();
            if (next.Count == files.Count && next.All(k => files.GetValueOrDefault(k.Key) == k.Value)) return;

            var index = entries.Where(e => next.ContainsKey(e.Sha256)).GroupBy(e => e.Variant.Id)
                .ToFrozenDictionary(group => group.Key, group =>
                {
                    var choices = group.Select(e => Build(e, next)).ToArray();
                    return choices[0] with { Alternatives = choices[1..] };
                });
            cancel.ThrowIfCancellationRequested();
            files = next;
            current = index;

            void Inspect(string hash, int width, int height)
            {
                cancel.ThrowIfCancellationRequested();
                var file = files.GetValueOrDefault(hash);
                if (file?.Available() != true) file = Original.Verify(Path.Combine(root, hash + ".jpg"), hash, width, height);
                if (file != null) next.Add(hash, file);
            }
        }
    }

    private static ProductPhoto Build(Approval entry, Dictionary<string, Original> files)
    {
        var source = files[entry.Sha256];
        var origin = new PhotoOrigin(entry.Sha256, entry.Width, entry.Height);
        PhotoInfo Info(string hash, int width, int height, string? recipe) =>
            new($"/media/products/{entry.Variant.Id}/{hash}.jpg", width, height,
                entry.Source, entry.Credit, entry.License) { Original = origin, Processing = recipe };

        var original = new ProductPhoto(entry.Variant, entry.Sha256, entry.GrantVersion,
            Info(entry.Sha256, entry.Width, entry.Height, null), source.Available, source.ReadAsync);
        if (entry.Presentation is not { } edit || !files.TryGetValue(edit.Sha256, out var derived))
            return original;

        var (width, height) = PhotoPreview.Size(entry.Width, entry.Height);
        return original with
        {
            Presentation = new(entry.Variant, edit.Sha256, entry.GrantVersion, Info(edit.Sha256, width, height, edit.Recipe),
                () => source.Available() && derived.Available(), async cancel =>
                    await source.Matches(cancel) ? await derived.ReadAsync(cancel) : default)
        };
    }

    private sealed class Original(string path, string digest, int length, DateTime modified)
    {
        private volatile bool changed;

        private static bool Regular(FileInfo file) =>
            file.Exists && file.LinkTarget is null && file.Directory?.LinkTarget is null;

        public static Original? Verify(string path, string digest, int width, int height)
        {
            try
            {
                var file = new FileInfo(path);
                if (!Regular(file) || file.Length is < 4 or > MaximumBytes) return null;
                using var input = File.OpenRead(path);
                Verifications.Add(1);
                if (input.Length != file.Length) return null;
                var bytes = new byte[(int)file.Length];
                input.ReadExactly(bytes);
                if (!JpegFrame.Matches(bytes, width, height) || Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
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

        public async ValueTask<bool> Matches(CancellationToken cancel)
        {
            if (!Available()) return false;
            try
            {
                await using var input = File.OpenRead(path);
                if (input.Length == length && Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancel)) == digest)
                    return true;
                changed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return false;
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
