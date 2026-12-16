using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.Ingestion;

public static class FeedFixture
{
    public const string Id = "gtin-04006381333931";
    public static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public static FeedSource Source(string name = "maker") =>
        new(name, $"https://{name}.example/catalog", "Sample", new Destination("DE", "FR", "EUR"));

    public static JsonObject List(DateTimeOffset now, decimal? price = 500, string site = "shop")
    {
        string timestamp = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ",
            System.Globalization.CultureInfo.InvariantCulture);
        var product = new JsonObject
        {
            ["@type"] = "Product", ["model"] = "Aurora 1", ["gtin"] = "4006381333931",
            ["brand"] = new JsonObject { ["name"] = "Sample" }, ["mpn"] = "A1",
            ["category"] = "Over-Ear Headphones"
        };
        if (price != null)
            product["offers"] = new JsonObject
            {
                ["@type"] = "Offer", ["url"] = $"https://{site}.example/item",
                ["price"] = price, ["priceCurrency"] = "EUR", ["dateModified"] = timestamp,
                ["shipping"] = 15, ["tax"] = 0, ["deliveryConfirmed"] = true,
                ["inventoryLevel"] = new JsonObject { ["value"] = 3 }
            };
        return new JsonObject
        {
            ["@context"] = "https://schema.org", ["@type"] = "ItemList", ["numberOfItems"] = 1,
            ["dateModified"] = timestamp, ["itemListElement"] = new JsonArray(product)
        };
    }

    public static JsonNode Product(JsonObject list) => list["itemListElement"]![0]!;
    public static byte[] Bytes(JsonObject list) => Encoding.UTF8.GetBytes(list.ToJsonString());
    public static HttpResponseMessage Response(JsonObject list, string tag = "\"v1\"") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(list.ToJsonString(), Encoding.UTF8, "application/ld+json"),
            Headers = { ETag = new(tag) }
        };

    public sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }
}
