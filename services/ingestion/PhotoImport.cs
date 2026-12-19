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

public sealed class PhotoImport(HttpClient http, Func<IPhotoGrant> open)
{
    public PhotoImport(HttpClient http, NpgsqlDataSource data) : this(http, () => new GrantLock(data)) { }

    private sealed class GrantLock(NpgsqlDataSource data) : IPhotoGrant
    {
        private NpgsqlConnection? connection;
        private NpgsqlTransaction? transaction;

        public async Task<bool> Hold(string source, long version, CancellationToken cancel)
        {
            connection ??= await data.OpenConnectionAsync(cancel);
            transaction ??= await connection.BeginTransactionAsync(cancel);
            await using var cmd = new NpgsqlCommand("SELECT ingestion.hold_photo($1,$2)", connection, transaction);
            cmd.Parameters.AddWithValue(source);
            cmd.Parameters.AddWithValue(version);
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

    public async Task<string> Fetch(string id, string directory, string site, CancellationToken cancel)
    {
        var entry = PhotoLibrary.Approvals().SingleOrDefault(x => x.Variant.Id == id);
        if (entry == null || !FeedClient.IsEndpoint(entry.Original, out var url) ||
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
            await using (var permission = open())
            {
                if (!await permission.Hold(key, entry.GrantVersion, token)) return "denied";
                if (new FileInfo(target).LinkTarget != null) return "conflict";
                if (Path.Exists(target))
                {
                    await using var saved = OpenLocal(target, FileShare.Read);
                    existing = await Matches(saved, entry.Sha256, token) ? "unchanged" : "conflict";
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
            if (bytes.Length is < 4 or > PhotoLibrary.MaximumBytes ||
                headers.ContentLength is long length && bytes.Length != length ||
                Convert.ToHexStringLower(SHA256.HashData(bytes.Span)) != entry.Sha256) return "invalid";

            await using var final = open();
            if (!await final.Hold(key, entry.GrantVersion, token)) return "denied";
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
                if (!await final.Hold(key, entry.GrantVersion, token)) return "denied";
                await using var staged = OpenLocal(pending, FileShare.Delete);
                if (!await Matches(staged, entry.Sha256, token)) return "invalid";
                if (!await final.Hold(key, entry.GrantVersion, token)) return "denied";
                token.ThrowIfCancellationRequested();
                File.Move(pending, target, overwrite: false);
                created = false;
                return "stored";
            }
            finally { if (created) File.Delete(pending); }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return "timeout"; }
        catch (HttpRequestException) { return "unavailable"; }
        catch (IOException) when (Path.Exists(target)) { return "conflict"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "file_error"; }
    }
}
