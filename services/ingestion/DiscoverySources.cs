using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace Catalog.Ingestion;

public sealed record Candidate(string Id, string Brand, string Model, string Kind, string? Evidence);
public sealed record DiscoveryResult(string Status, string? Tag = null, string? Digest = null,
    Candidate[]? Items = null, int WaitSeconds = 0);

public sealed class DiscoverySources(HttpClient http)
{
    public const string Phone = "phone-path";
    public const string Opra = "opra";
    private const int MaxProducts = 20000;
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 12 };
    private static string Text(JsonElement row, string key, int max = 128)
    {
        if (!row.TryGetProperty(key, out var item) || item.GetString() is not { } value ||
            string.IsNullOrWhiteSpace(value) || value.Length > max || value.Any(char.IsControl))
            throw new InvalidDataException();
        return value.Trim();
    }

    private static IEnumerable<Candidate> PhonePath(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes, Options);
        var root = doc.RootElement;
        var rows = root.GetProperty("data");
        if (Text(root, "licence_url") != "https://creativecommons.org/licenses/by/4.0/" ||
            root.GetProperty("headphones").GetInt32() != rows.GetArrayLength()) throw new InvalidDataException();
        foreach (var row in rows.EnumerateArray())
        {
            var id = Text(row, "page", 256);
            var kind = Text(row, "type");
            if (!Regex.IsMatch(id, @"\Ahttps://thephonepath\.com/headphones/[a-zA-Z0-9_-]+/\z") ||
                kind is not ("iem" or "over-ear" or "electrostatic")) throw new InvalidDataException();
            // The manufacturer link is evidence metadata. It is never followed.
            var link = row.TryGetProperty("source_url", out var url) ? url.GetString() : null;
            var evidence = link is { Length: <= 1024 } && Uri.TryCreate(link, UriKind.Absolute, out var parsed) &&
                parsed.Scheme == "https" && parsed.UserInfo == "" && parsed.HostNameType == UriHostNameType.Dns
                ? parsed.GetLeftPart(UriPartial.Path) : null;
            yield return new(id, Text(row, "brand"), Text(row, "model"), kind, evidence);
        }
    }

    private static IEnumerable<Candidate> OpraRows(ReadOnlyMemory<byte> bytes)
    {
        var brands = new Dictionary<string, string>(StringComparer.Ordinal);
        var products = new List<(string Id, string Vendor, string Model, string Kind)>();
        while (bytes.Length != 0)
        {
            int end = bytes.Span.IndexOf((byte)'\n');
            var line = end < 0 ? bytes : bytes[..end];
            bytes = end < 0 ? default : bytes[(end + 1)..];
            if (line.Length > 65536) throw new InvalidDataException();
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line, Options);
            var row = doc.RootElement;
            var type = Text(row, "type");
            if (type == "eq") continue;
            var data = row.GetProperty("data");
            var id = Text(row, "id");
            if (type == "vendor")
            {
                if (brands.Count >= MaxProducts || !brands.TryAdd(id, Text(data, "name")))
                    throw new InvalidDataException();
                continue;
            }
            if (type != "product" || Text(data, "type") != "headphones") continue;
            var kind = Text(data, "subtype");
            if (kind is not ("over_the_ear" or "in_ear" or "on_ear" or "earbuds") || products.Count >= MaxProducts ||
                !Regex.IsMatch(id, @"\A[a-z0-9_&-]+::[a-z0-9_&-]+\z"))
                throw new InvalidDataException();
            products.Add((id, Text(data, "vendor_id"), Text(data, "name"), kind));
        }
        foreach (var item in products)
            yield return new(item.Id, brands[item.Vendor], item.Model, item.Kind, null);
    }

    public async Task<DiscoveryResult> Fetch(string source, string? tag, CancellationToken ct)
    {
        var (url, limit, media) = source switch
        {
            Phone => ("https://thephonepath.com/data/headphones.json", ProductFeed.MaxBytes, "application/json"),
            Opra => ("https://raw.githubusercontent.com/opra-project/OPRA/main/dist/database_v1.jsonl",
                24 * 1024 * 1024, "text/plain"),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (EntityTagHeaderValue.TryParse(tag, out var previous) && previous.Tag != "*")
            request.Headers.IfNoneMatch.Add(previous);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var headers = response.Headers;
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var delay = headers.RetryAfter?.Delta ?? (headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
                return new("busy", WaitSeconds: (int)Math.Clamp(delay?.TotalSeconds ?? 0, 0, int.MaxValue));
            }
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotModified)) return new("unavailable");
            if (headers.CacheControl?.NoStore == true) return new("withdrawn");
            if (response.StatusCode == HttpStatusCode.NotModified)
                return request.Headers.IfNoneMatch.Count != 1 || headers.ETag != null && previous?.Tag != headers.ETag.Tag
                    ? new("invalid") : new("unchanged", tag);
            var body = response.Content;
            if (body.Headers.ContentType?.MediaType != media || body.Headers.ContentEncoding.Count > 0 ||
                body.Headers.ContentRange != null || body.Headers.ContentLength > limit) return new("invalid");
            await body.LoadIntoBufferAsync(limit, deadline.Token);
            var bytes = await body.ReadAsByteArrayAsync(deadline.Token);
            if (bytes.Length == 0 || bytes.Length > limit ||
                body.Headers.ContentLength is long length && length != bytes.Length) return new("invalid");
            var rows = (source == Phone ? PhonePath(bytes) : OpraRows(bytes)).Take(MaxProducts + 1).ToArray();
            if (rows.Length is 0 or > MaxProducts || rows.DistinctBy(x => x.Id).Count() != rows.Length)
                return new("invalid");
            var next = headers.ETag?.ToString();
            return new("received", next is { Length: <= 256 } && next != "*" ? next : null,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), rows);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new("timeout"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { return new("unavailable"); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or
            KeyNotFoundException or InvalidDataException) { return new("invalid"); }
    }

    public async Task<string> Refresh(NpgsqlDataSource data, CancellationToken ct)
    {
        string source;
        string? tag;
        Guid token;
        await using (var acquire = data.CreateCommand("SELECT * FROM ingestion.next_directory()"))
        await using (var reader = await acquire.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return "idle";
            source = reader.GetString(0);
            tag = reader.IsDBNull(1) ? null : reader.GetString(1);
            token = reader.GetGuid(2);
        }
        var result = await Fetch(source, tag, ct);
        await using var cmd = data.CreateCommand("SELECT ingestion.finish_directory($1,$2,$3,$4,$5,$6,$7)");
        cmd.Parameters.AddWithValue(source);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(result.Status);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)result.Tag ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)result.Digest ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb,
            result.Items == null ? DBNull.Value : JsonSerializer.Serialize(result.Items));
        cmd.Parameters.AddWithValue(result.WaitSeconds);
        return (string)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
