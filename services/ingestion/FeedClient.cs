using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace Catalog.Ingestion;

public sealed record FetchResult(string Status, FeedDocument? Document = null, string? Etag = null,
    int RetrySeconds = 0);

public sealed class FeedClient(HttpClient http, TimeProvider clock)
{
    public static HttpClient CreateTransport() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(5), MaxResponseHeadersLength = 32,
        ConnectCallback = async (context, cancel) =>
        {
            var host = context.DnsEndPoint;
            var addresses = await Dns.GetHostAddressesAsync(host.Host, AddressFamily.InterNetwork, cancel);
            if (host.Port != 443 || addresses.Length == 0 || !addresses.All(PublicAddress))
                throw new HttpRequestException("Unapproved feed address.");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                // Use the validated addresses without another DNS lookup.
                await socket.ConnectAsync(addresses, host.Port, cancel);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    });

    public static bool PublicAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] < 224 && b[0] is not (0 or 10 or 127) && (b[0], b[1], b[2]) is not
            ((100, >= 64 and <= 127, _) or (169, 254, _) or (172, >= 16 and <= 31, _) or
             (192, 0, 0 or 2) or (192, 88, 99) or (192, 168, _) or (198, 18 or 19, _) or
             (198, 51, 100) or (203, 0, 113));
    }

    public static bool IsEndpoint(string raw, out Uri? url) =>
        Uri.TryCreate(raw, UriKind.Absolute, out url) && url.Scheme == Uri.UriSchemeHttps &&
        url.IsDefaultPort && url.HostNameType == UriHostNameType.Dns && url.Host.Contains('.') &&
        !url.IsLoopback && url.UserInfo == "" && url.Fragment == "" && url.Query == "" &&
        !url.Host.EndsWith('.') && !raw.Contains('\\') && !raw.Any(char.IsControl);

    public async Task<FetchResult> Fetch(FeedSource source, string? etag, CancellationToken cancel)
    {
        if (!IsEndpoint(source.Endpoint, out var endpoint)) return new("invalid");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/ld+json, application/json");
        if (etag != null && EntityTagHeaderValue.TryParse(etag, out var tag) && tag.Tag != "*")
            request.Headers.IfNoneMatch.Add(tag);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotModified &&
                response.Headers.CacheControl?.NoStore == true) return new("withdrawn");
            if (response.StatusCode == HttpStatusCode.NotModified && request.Headers.IfNoneMatch.Count == 1)
                return response.Headers.ETag is { } current && current.Tag != request.Headers.IfNoneMatch.Single().Tag
                    ? new("invalid") : new("unchanged");
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var retry = response.Headers.RetryAfter;
                var wait = retry?.Delta ?? (retry?.Date - clock.GetUtcNow()) ?? TimeSpan.Zero;
                return new("busy", RetrySeconds: (int)Math.Clamp(Math.Ceiling(wait.TotalSeconds), 0, int.MaxValue));
            }
            if (response.StatusCode != HttpStatusCode.OK) return new("http_error");
            var headers = response.Content.Headers;
            if (headers.ContentType?.MediaType?.ToLowerInvariant() is not ("application/json" or "application/ld+json")
                || headers.ContentLength > ProductFeed.MaxBytes || headers.ContentEncoding.Count > 0 ||
                headers.ContentRange != null)
                return new("invalid");
            await response.Content.LoadIntoBufferAsync(ProductFeed.MaxBytes, token);
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            var document = ProductFeed.Parse(bytes, source, clock.GetUtcNow());
            var next = response.Headers.ETag?.ToString();
            return new("received", document, next is { Length: <= 256 } && next != "*" ? next : null);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return new("timeout"); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException
            or FormatException) { return new("invalid"); }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { return new("network_error"); }
    }
}
