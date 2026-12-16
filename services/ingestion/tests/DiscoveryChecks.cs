using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Ingestion;
using static Check;
using static FeedFixture;

public static class DiscoveryChecks
{
    private static FeedDocument Read(JsonObject list) => ProductFeed.Parse(Bytes(list), Source("shop"), Now);

    private static void Reject(Action<JsonNode> change)
    {
        var list = List(Now);
        change(Product(list));
        Reject(Bytes(list));
    }

    private static void Reject(byte[] data)
    {
        try { ProductFeed.Parse(data, Source("shop"), Now); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException) { return; }
        throw new InvalidOperationException("Unexpected acceptance.");
    }

    public static async Task Run()
    {
        await Case("discovery_identity", () =>
        {
            var list = List(Now);
            var item = Read(list).Items.Single();
            That(item.Variant.Id == Id && item.Variant.Form == "over-ear" && item.Mpn == "A1");
            Product(list)["gtin"] = "04006381333931";
            That(Read(list).Items.Single() == item);
            Product(list)["gtin13"] = "4006381333931";
            That(Read(list).Items.Single() == item);
            Product(list).AsObject().Remove("gtin");
            That(Read(list).Items.Single() == item);
            Reject(p => p["gtin13"] = "04006381333931");
            Reject(p => p["gtin12"] = "036000291452");
            foreach (var code in new[] { "4006381333932", "400638133393", "00000000", "40063813339A1" })
                Reject(p => p["gtin"] = code);
            Reject(p => p["brand"] = "Another");
            Reject(p => p["mpn"] = "");
            Reject(p => p["model"] = "Aurora 1 Cable");
            Reject(p => p["category"] = "Ear Pads");
            Reject(p => p["@type"] = "ProductGroup");
            return Task.CompletedTask;
        });
        await Case("discovery_integrity", () =>
        {
            var list = List(Now);
            list["numberOfItems"] = 2;
            Reject(Bytes(list));
            list["itemListElement"]!.AsArray().Add(Product(list).DeepClone());
            Reject(Bytes(list));
            Reject(Bytes(List(Now.AddSeconds(1))));
            var valid = List(Now).ToJsonString();
            Reject(Encoding.UTF8.GetBytes(valid.Insert(1, "\"numberOfItems\":1,")));
            Reject(Encoding.UTF8.GetBytes(valid.Replace("https://schema.org", "https://untrusted.example")));
            var padded = Encoding.UTF8.GetBytes(valid.PadRight(ProductFeed.MaxBytes));
            That(ProductFeed.Parse(padded, Source("shop"), Now).Items.Length == 1);
            Reject([.. padded, 32]);
            return Task.CompletedTask;
        });
        await Case("discovery_prices", () =>
        {
            var list = List(Now);
            var offer = Product(list)["offers"]!;
            offer["shipping"] = null;
            offer["inventoryLevel"] = new JsonObject { ["value"] = 0 };
            var quote = Read(list).Items.Single().Quote!;
            That(quote.Shipping == null && quote.Tax == 0 && quote.Stock == 0 && quote.Price == 500);
            That(quote.Destination == Source("shop").Destination && quote.Url == "https://shop.example/item");
            That(Read(List(Now, null)).Items.Single().Quote == null);
            Reject(p => p["offers"]!["priceCurrency"] = "USD");
            Reject(p => p["offers"]!["url"] = "https://elsewhere.example/item");
            Reject(p => p["offers"]!["price"] = 0);
            Reject(p => p["offers"]!["price"] = "10,0");
            Reject(p => p["offers"]!["shipping"] = -1);
            Reject(p => p["offers"]!["inventoryLevel"]!["value"] = -1);
            Reject(p => p["offers"]!["availability"] = "https://schema.org/OutOfStock");
            return Task.CompletedTask;
        });
        await Case("feed_boundary", () =>
        {
            foreach (var ip in new[] { "127.0.0.1", "169.254.169.254", "10.0.0.1", "100.64.1.1", "172.16.0.1",
                         "172.31.0.1", "192.168.1.1", "198.18.0.1", "224.0.0.1", "::1", "::ffff:127.0.0.1" })
                That(!FeedClient.PublicAddress(IPAddress.Parse(ip)));
            foreach (var ip in new[] { "172.15.1.1", "172.32.1.1", "100.63.1.1", "100.128.1.1" })
                That(FeedClient.PublicAddress(IPAddress.Parse(ip)));
            foreach (var url in new[] { "http://shop.example", "https://test:pw@shop.example",
                        "https://shop.example:8080", "https://127.0.0.1", "https://shop.example/?q=1" })
                That(!FeedClient.IsEndpoint(url, out _));
            That(FeedClient.IsEndpoint(Source().Endpoint, out _));
            return Task.CompletedTask;
        });
        await Case("feed_http", async () =>
        {
            var calls = 0;
            using var http = new HttpClient(new Transport(req =>
            {
                That(req.RequestUri!.AbsoluteUri == Source("shop").Endpoint);
                That(req.Headers.Authorization == null && !req.Headers.Contains("Cookie"));
                switch (++calls)
                {
                    case 1: return Response(List(Now));
                    case 2:
                        That(req.Headers.IfNoneMatch.Single().Tag == "\"v1\"");
                        return new(HttpStatusCode.NotModified);
                    case 3: return new(HttpStatusCode.NotModified);
                    case 4: return new(HttpStatusCode.TooManyRequests)
                        { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(600)),
                            CacheControl = new() { NoStore = true } } };
                    case 5: return new(HttpStatusCode.Redirect) { Headers = { Location = new("https://other.example") } };
                    case 6: return new(HttpStatusCode.OK) { Content = new StringContent("<html>") };
                    case 7: return new(HttpStatusCode.OK) { Content = new StringContent(new string(' ', ProductFeed.MaxBytes + 1), Encoding.UTF8, "application/json") };
                    case 8: throw new HttpRequestException();
                    default: throw new OperationCanceledException();
                }
            }));
            var client = new FeedClient(http, TimeProvider.System);
            Task<FetchResult> Fetch(string? tag = null) => client.Fetch(Source("shop"), tag, default);
            var first = await Fetch();
            That(first.Status == "received" && first.Document!.Items.Length == 1);
            That((await Fetch(first.Etag)).Status == "unchanged");
            That((await Fetch()).Status == "http_error");
            That(await Fetch() == new FetchResult("busy", RetrySeconds: 600));
            foreach (var expected in new[] { "http_error", "invalid", "invalid", "network_error", "timeout" })
                That((await Fetch()).Status == expected);
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            try { await client.Fetch(Source(), null, stopped.Token); }
            catch (OperationCanceledException) { That(calls == 9); return; }
            throw new InvalidOperationException("Ignored cancellation.");
        });
    }
}
