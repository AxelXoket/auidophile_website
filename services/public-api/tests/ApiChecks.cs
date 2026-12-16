using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using static Check;

public static class ApiChecks
{
    private const string Query = "?lang=tr&market=DE&shipTo=FR&currency=EUR";
    private const string Detail = "products/ananda-stealth";
    private const string Offers = Detail + "/offers";
    private const string History = Detail + "/price-history";

    public static async Task Run()
    {
        var clock = new TestClock();
        var source = DemoServer.Seed(clock.Now);
        await Case("cost_and_rights", () =>
        {
            var original = source.Read(clock.Now);
            var row = original.Listings.Single(l => l.Quote.VariantId == "s12-pro");
            var grant = original.Grants[row.Source];
            Offer[] Read(Grant active, Quote quote, bool history = false, bool search = false)
            {
                var snapshot = original with
                {
                    Grants = original.Grants.SetItem(row.Source, active),
                    Listings = [row with { Quote = quote }]
                };
                var view = new CatalogView(snapshot, new("tr", "DE", "FR", "EUR"), clock.Now, search);
                return view.Offers(quote.VariantId, history).ToArray();
            }
            var display = grant with { Allowed = Usage.Display };
            var full = grant with { Allowed = Usage.Display | Usage.Search | Usage.Notify };
            That(Read(display, row.Quote, history: true).Length == 0);
            That(Read(full, row.Quote, search: true).Single().AlertEligible);
            That(Read(full with { Version = grant.Version + 1 }, row.Quote).Length == 0);
            That(Read(full with { ExpiresAt = clock.Now }, row.Quote).Length == 0);
            That(!Read(full, row.Quote with { Stock = 0 }).Single().AlertEligible);
            That(Read(full, row.Quote with { Tax = null }).Single().Total == null);
            That(Read(full, row.Quote with { Shipping = null }).Single().Total == null);
            That(Read(full, row.Quote with { DeliveryConfirmed = false }).Single().Total == null);
            return Task.CompletedTask;
        });
        await using var app = DemoServer.Create(0, clock, source);
        await app.StartAsync();
        using var client = LoopbackClient.Create(new Uri(app.Urls.Single()));

        async Task<JsonNode> Request(string path, int status = 200, string? body = null, string type = "application/json")
        {
            using var response = body == null ? await client.GetAsync(path)
                : await client.PostAsync(path, new StringContent(body, Encoding.UTF8, type));
            if ((int)response.StatusCode != status)
                throw new InvalidOperationException($"Expected {status}, got {(int)response.StatusCode} for {path}");
            That(response.Headers.CacheControl is { NoStore: true, Private: true });
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            if (status == 200)
            {
                That((bool)json["synthetic"]! && (long)json["publicationVersion"]! > 0 && (long)json["rightsVersion"]! > 0);
                return json["data"]!;
            }
            That(response.Content.Headers.ContentType?.MediaType == "application/problem+json" &&
                (int)json["status"]! == status);
            return json;
        }

        await Case("network", async () =>
        {
            foreach (var url in new[] { "http://127.0.0.1:1/", "http://guard.invalid/" })
            {
                try { using var response = await client.GetAsync(url); }
                catch (HttpRequestException ex) when (ex.InnerException?.Message == "Blocked test destination.")
                { continue; }
                throw new InvalidOperationException("Destination guard failed.");
            }
        });
        await Case("destinations", async () =>
        {
            foreach (var country in new[] { "TR", "FR", "FR", "TR", "DE" })
            {
                var listing = (await Request(Offers + Query.Replace("FR", country))).AsArray().Single()!;
                var quote = listing["quote"]!;
                That((string)quote["destination"]!["shipTo"]! == country && !(bool)listing["alertEligible"]!);
                if (country == "FR")
                    That((int)quote["stock"]! == 3 && (decimal)quote["shipping"]! == 15 &&
                        (decimal)listing["total"]! == 515 && (string)listing["section"]! == "import");
                if (country == "TR")
                    That(quote["stock"] == null && quote["shipping"] == null && listing["total"] == null &&
                        (string)listing["section"]! == "other");
                if (country == "DE")
                    That((string)listing["section"]! == "local" && (decimal)listing["total"]! == 520);
            }
            That((await Request(Offers + Query.Replace("EUR", "USD"))).AsArray().Count == 0);
            That((decimal)(await Request(Offers + Query.Replace("DE", "FR")))[0]!["total"]! == 530);
        });
        await Case("browse", async () =>
        {
            var rows = (await Request("products" + Query + "&sort=price-asc")).AsArray();
            That(rows.Count == 5 && (decimal)rows[0]!["lowestTotal"]! == 135 &&
                (decimal)rows[1]!["lowestTotal"]! == 515 && rows.Skip(2).All(p => p!["lowestTotal"] == null));
            That((await Request("products" + Query + "&brand=apple&brand=hifiman&form=over-ear")).AsArray().Count == 3);
            That((await Request("filters" + Query))["brands"]!.AsArray().Count == 3);
            That((string)(await Request(Detail + Query))["formLabel"]! == "Kulak çevreleyen");
            That((string)(await Request(Detail + Query.Replace("tr", "en")))["formLabel"]! == "over-ear");
            That((await Request(Detail + "/measurements" + Query)).AsArray().Count == 0);
            var prices = (await Request(History + Query)).AsArray();
            That(prices.Count == 2 && (decimal)prices[0]!["total"]! == 555 && !(bool)prices[1]!["alertEligible"]!);
        });
        await Case("search_grant", async () =>
        {
            var result = (await Request("search" + Query + "&q=HİFİMAN+Ananda")).AsArray().Single()!;
            That(result["lowestTotal"] == null);
        });
        await Case("search_models", async () =>
        {
            foreach (var query in new[] { "HE-1000+Stealth", "he1000+stelth", "HE1K+Stealth" })
            {
                var result = (await Request("search" + Query + "&q=" + query)).AsArray().Single()!;
                That((string)result["variant"]!["id"]! == "he1000-stealth");
            }
            That((await Request("search" + Query + "&q=HE1001se")).AsArray().Count == 0);
            That((await Request("search" + Query + "&q=HE1000se")).AsArray().Count == 1);
        });
        await Case("validation", async () =>
        {
            await Request("products" + Query + "&shipTo=TR", 400);
            await Request("products" + Query + "&country=DE", 400);
            await Request("products" + Query.Replace("&shipTo=FR", ""), 422);
            await Request("search" + Query + "&q=---", 422);
            await Request("products/missing" + Query, 404);
            await Request("research" + Query, 404);
            await Request("comparisons" + Query, 415, "{}", "text/plain");
            await Request("comparisons" + Query, 400, "{");
            await Request("comparisons" + Query, 400, """{"ids":[],"ids":[]}""");
            await Request("comparisons" + Query, 413, new string(' ', 5000));
        });
        await Case("invalid_unicode", async () =>
            await Request("comparisons" + Query, 400, """{"ids":["s12-pro","\uD800"]}"""));
        await Case("compare", async () =>
        {
            string[] ids = ["s12-pro", "airpods-pro-3", "ananda-stealth", "he1000-stealth", "he1000se"];
            Task<JsonNode> Compare(string[] selection, int status) =>
                Request("comparisons" + Query, status, JsonSerializer.Serialize(new { ids = selection }));
            foreach (int count in new[] { 2, 3, 4, 5 })
            {
                var items = (await Compare(ids[..count], 200)).AsArray();
                That(items.Select(p => (string)p!["variant"]!["id"]!).SequenceEqual(ids[..count]));
            }
            await Compare([], 422);
            await Compare(ids[..1], 422);
            await Compare([ids[0], ids[0]], 422);
            await Compare([.. ids, "six"], 422);
            await Compare([ids[0], "unknown"], 404);
        });
        await Case("stale", async () =>
        {
            clock.Now = clock.Now.AddMinutes(29);
            That((await Request(Offers + Query)).AsArray().Count == 0);
            That((await Request(History + Query)).AsArray().Count == 2);
            clock.Now = clock.Now.AddMinutes(-29);
        });
        await Case("withdrawal", async () =>
        {
            That((await Request(Offers + Query)).AsArray().Count == 1);
            source.SetGrant("demo", new(2, Usage.None, clock.Now.AddDays(1)));
            That((await Request(Offers + Query)).AsArray().Count == 0);
            That((await Request(History + Query)).AsArray().Count == 0);
            That((await Request(Detail + Query))["lowestTotal"] == null);
        });
        await app.StopAsync();
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
