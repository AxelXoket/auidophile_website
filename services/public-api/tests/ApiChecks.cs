using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Catalog.Contracts;
using Catalog.PublicApi;
using Microsoft.AspNetCore.WebUtilities;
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
            foreach (var query in new[] { "HE-1000+Stealth", "he1000+stelth", "HE1K+Stealth", "HE1000+Steatlh" })
            {
                var result = (await Request("search" + Query + "&q=" + query)).AsArray().Single()!;
                That((string)result["variant"]!["id"]! == "he1000-stealth");
            }
            That((await Request("search" + Query + "&q=HE1001se")).AsArray().Count == 0);
            That((await Request("search" + Query + "&q=HE1000se")).AsArray().Count == 1);
            That((await Request("search" + Query + "&q=HE100")).AsArray().Count == 0);
            foreach (var brand in new[] { "hiifman", "hifimn", "hi%CC%87fiman" })
                That((await Request("search" + Query + "&q=" + brand)).AsArray().Count == 3);
            That((await Request("search" + Query + "&q=kablosuz")).AsArray().Count == 1);
        });
        await Case("localized_form_search", async () =>
        {
            foreach (var query in new[] { "wireless-in-ear", "Kablosuz+kulak+içi" })
                That((string)(await Request("search" + Query + "&q=" + query)).AsArray().Single()!["variant"]!["id"]! == "airpods-pro-3");
        });
        await Case("cursor_destination", () =>
        {
            var original = source.Read(clock.Now);
            var context = new CatalogQuery("tr", "DE", "FR", "EUR");
            BrowseRequest page = new("tr", "", "", [], [], [], [], null, null, false, true, 2, false, null);
            var quotes = original.Listings.Where(x => x.Quote.VariantId == "ananda-stealth");
            var both = original with { Listings = [.. quotes.Select(x => x with
                { Quote = x.Quote with { ObservedAt = clock.Now.AddMinutes(x.Quote.Destination.ShipTo == "TR" ? -29 : -28) } })] };
            var window = page.Select(both, new(both, context, clock.Now), clock.Now);
            That(window.More && window.Until == clock.Now.AddMinutes(2));
            return Task.CompletedTask;
        });
        await Case("cursor_validation", async () =>
        {
            using var page = await client.GetAsync("products" + Query + "&limit=1");
            var token = (string)JsonNode.Parse(await page.Content.ReadAsStringAsync())!["nextCursor"]!;
            var cursor = JsonNode.Parse(WebEncoders.Base64UrlDecode(token))!;
            cursor["Id"] = "bad\0id";
            await Request("products" + Query + "&limit=1&after=" +
                WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(cursor)), 422);
        });
        await Case("catalog_pages", async () =>
        {
            async Task<JsonNode> Page(string query)
            {
                using var response = await client.GetAsync("products" + query);
                response.EnsureSuccessStatusCode();
                return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            }
            foreach (var sort in new[] { "name", "price-asc" })
            {
                string path = Query + "&sort=" + sort;
                var expected = (await Request("products" + path)).AsArray();
                var actual = new List<string>();
                string? next = null;
                do
                {
                    var page = await Page(path + "&limit=2" + (next == null ? "" : "&after=" + next));
                    var rows = page["data"]!.AsArray();
                    That(rows.Count is 1 or 2);
                    actual.AddRange(rows.Select(r => (string)r!["variant"]!["id"]!));
                    That(actual.Count <= expected.Count);
                    next = (string?)page["nextCursor"];
                } while (next != null);
                That(actual.Count == 5 && actual.Distinct().Count() == 5);
                That(actual.SequenceEqual(expected.Select(p => (string)p!["variant"]!["id"]!)));
            }
            var first = await Page(Query + "&limit=1");
            string continuation = Query + "&limit=1&after=" + (string)first["nextCursor"]!;
            foreach (var (before, after) in new[] { ("shipTo=FR","shipTo=TR"), ("market=DE","market=US"),
                ("currency=EUR","currency=USD"), ("lang=tr","lang=en"), ("limit=1","limit=2") })
                await Request("products" + continuation.Replace(before, after), 422);
            await Request("products" + continuation + "&brand=apple", 422);
            foreach (var wrong in new[] { "limit=0", "limit=51", "limit=2&limit=3", "inStock=yes",
                "maxWeight=-1", "maxTotal=2.5.6", "after=AAAA" })
                await Request("products" + Query + "&" + wrong, wrong.Contains('&') ? 400 : 422);
            That((decimal)(await Request("products" + Query + "&maxTotal=514")).AsArray().Single()!["lowestTotal"]! == 135);
            That((await Request("products" + Query + "&maxTotal=515")).AsArray()
                .Any(x => (decimal?)x!["lowestTotal"] == 515));
            clock.Now = clock.Now.AddMinutes(5);
            await Request("products" + continuation, 409);
            clock.Now = clock.Now.AddMinutes(-5);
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
            var page = JsonNode.Parse(await client.GetStringAsync("products" + Query + "&limit=2"))!;
            var cursor = (string)page["nextCursor"]!;
            That((await Request(Offers + Query)).AsArray().Count == 1);
            source.SetGrant("demo", new(2, Usage.None, clock.Now.AddDays(1)));
            await Request("products" + Query + "&limit=2&after=" + cursor, 409);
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
