using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Catalog.Contracts;
using Npgsql;

namespace Catalog.Ingestion;

public interface IPhotoGrant : IAsyncDisposable
{
    Task<bool> Hold(string source, long version, CancellationToken cancel);
}

public sealed class PhotoImport(HttpClient http, Func<IPhotoGrant> open, Func<IPhotoGrant>? search = null)
{
    public PhotoImport(HttpClient http, NpgsqlDataSource data) : this(http, () => new GrantLock(data), () => new GrantLock(data, search: true)) { }

    internal sealed class GrantLock(NpgsqlDataSource data, bool editing = false, bool search = false) : IPhotoGrant
    {
        private NpgsqlConnection? connection;
        private NpgsqlTransaction? transaction;

        public async Task<bool> Hold(string source, long version, CancellationToken cancel)
        {
            connection ??= await data.OpenConnectionAsync(cancel);
            transaction ??= await connection.BeginTransactionAsync(cancel);
            await using var cmd = new NpgsqlCommand("SELECT ingestion.hold_photo_use($1,$2,$3)", connection, transaction);
            cmd.Parameters.AddWithValue(source);
            cmd.Parameters.AddWithValue(version);
            var extra = (editing ? Usage.EditMedia : Usage.None) | (search ? Usage.Search : Usage.None);
            cmd.Parameters.AddWithValue((int)extra);
            return await cmd.ExecuteScalarAsync(cancel) is true;
        }

        public async ValueTask DisposeAsync()
        {
            try { if (transaction != null) await transaction.DisposeAsync(); }
            finally { if (connection != null) await connection.DisposeAsync(); }
        }
    }

    // Keep a single bounded body, including when a source omits Content-Length.
    private sealed class PhotoBuffer(byte[] bytes, CancellationToken stop) : MemoryStream(bytes)
    {
        private void Check(int count)
        {
            stop.ThrowIfCancellationRequested();
            if (count > Capacity - Position) throw new HttpRequestException("Photo exceeds its size limit.");
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }
    }

    private static FileStream OpenLocal(string path, FileShare share) =>
        new(path, FileMode.Open, FileAccess.Read, share, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<bool> Matches(FileStream input, string digest, CancellationToken token) =>
        input.Length is >= 4 and <= PhotoLibrary.MaximumBytes &&
        Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token)) == digest;

    internal static async Task<string> Install(DirectoryInfo root, ReadOnlyMemory<byte> bytes, string digest,
        IPhotoGrant final, string key, long revision, CancellationToken token)
    {
        var target = Path.Combine(root.FullName, digest + ".jpg");
        var pending = Path.Combine(root.FullName, Path.GetRandomFileName());
        var created = false;
        try
        {
            await using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                created = true;
                await file.WriteAsync(bytes, token);
            }
            if (!await final.Hold(key, revision, token)) return "denied";
            await using var staged = OpenLocal(pending, FileShare.Delete);
            if (!await Matches(staged, digest, token)) return "invalid";
            if (!await final.Hold(key, revision, token)) return "denied";
            token.ThrowIfCancellationRequested();
            File.Move(pending, target, overwrite: false);
            created = false;
            return "stored";
        }
        finally { if (created) File.Delete(pending); }
    }

    public Task<string> Fetch(string id, string directory, string site, CancellationToken cancel) =>
        Fetch(id, directory, site, cancel, PhotoLibrary.Approvals());

    internal async Task<string> Fetch(string id, string directory, string site, CancellationToken cancel,
        PhotoLibrary.Approval[] choices)
    {
        var candidates = choices.Where(x => x.Variant.Id == id).ToArray();
        var detail = await FirstEligible(open);
        if (search == null || candidates.Length < 2 || detail is not ("stored" or "unchanged")) return detail;

        // An original licensed for detail pages may be ineligible for search.
        var listing = await FirstEligible(search);
        return listing is "denied" or "unchanged" ? detail : listing;

        async Task<string> FirstEligible(Func<IPhotoGrant> permission)
        {
            var status = "invalid";
            foreach (var entry in candidates)
            {
                status = await FetchOne(entry, directory, site, permission, cancel);
                if (status is not ("denied" or "unavailable")) break;
            }
            return status;
        }
    }

    private async Task<string> FetchOne(PhotoLibrary.Approval entry, string directory, string site,
        Func<IPhotoGrant> permit, CancellationToken cancel)
    {
        bool Valid(ReadOnlySpan<byte> bytes) => JpegFrame.Matches(bytes, entry.Width, entry.Height) &&
            Convert.ToHexStringLower(SHA256.HashData(bytes)) == entry.Sha256;
        var id = entry.Variant.Id;
        if (!FeedClient.IsEndpoint(entry.Original, out var url) ||
            !FeedClient.IsEndpoint(site, out var contact) || contact!.AbsolutePath != "/" ||
            !string.Equals(site, contact.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal))
            return "invalid";
        var root = new DirectoryInfo(directory);
        if (!root.Exists || root.LinkTarget != null) return "invalid";
        var target = Path.Combine(root.FullName, entry.Sha256 + ".jpg");
        var key = ProductPhoto.Key(id, entry.Sha256);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        try
        {
            string? existing = null;
            await using (var permission = permit())
            {
                if (!await permission.Hold(key, entry.GrantVersion, token)) return "denied";
                if (new FileInfo(target).LinkTarget != null) return "conflict";
                if (Path.Exists(target))
                {
                    await using var saved = OpenLocal(target, FileShare.Read);
                    if (saved.Length is < 4 or > PhotoLibrary.MaximumBytes) return "conflict";
                    var local = new byte[(int)saved.Length];
                    await saved.ReadExactlyAsync(local, token);
                    existing = Valid(local) ? "unchanged" : "conflict";
                    if (!await permission.Hold(key, entry.GrantVersion, token)) return "denied";
                }
            }
            token.ThrowIfCancellationRequested();
            if (existing != null) return existing;

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"CatalogPhotoReview/1.0 ({site})");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/jpeg"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode != HttpStatusCode.OK) return "unavailable";
            if (response.Headers.Contains("Cache-Control") && response.Headers.CacheControl is not
                { NoStore: false, Private: false }) return "denied";
            var body = response.Content;
            var headers = body.Headers;
            if (!string.Equals(headers.ContentType?.MediaType, "image/jpeg", StringComparison.OrdinalIgnoreCase) ||
                headers.Contains("Content-Range") || headers.Contains("Content-Encoding") ||
                headers.ContentLength is < 4 or > PhotoLibrary.MaximumBytes) return "invalid";
            var raw = new byte[PhotoLibrary.MaximumBytes];
            using var buffer = new PhotoBuffer(raw, token);
            await body.CopyToAsync(buffer, token);
            token.ThrowIfCancellationRequested();
            var bytes = raw.AsMemory(0, (int)buffer.Position);
            if (headers.ContentLength is long length && bytes.Length != length || !Valid(bytes.Span))
                return "invalid";

            await using var final = permit();
            if (!await final.Hold(key, entry.GrantVersion, token)) return "denied";
            return await Install(root, bytes, entry.Sha256, final, key, entry.GrantVersion, token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return "timeout"; }
        catch (HttpRequestException) { return "unavailable"; }
        catch (IOException) when (Path.Exists(target)) { return "conflict"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "file_error"; }
    }
}
