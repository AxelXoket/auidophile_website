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
        await Case("reference_price", () =>
        {
            var original = source.Read(clock.Now);
            var row = original.Listings.Single(l => l.Quote.VariantId == "s12-pro");
            var rate = new ReferenceRate("rates", 1, "https://rates.example/day", new string('a', 64),
                "EUR", "TRY", 2, 0.1m, clock.Now, clock.Now.AddHours(1), clock.Now.AddDays(1));
            var query = new CatalogQuery("en", "DE", "FR", "TRY") { SourceCurrency = "EUR" };
            Offer Estimate(Quote quote, ReferenceRate? reference)
            {
                var snapshot = original with { Listings = [row with { Quote = quote, Reference = reference }] };
                return new CatalogView(snapshot, query, clock.Now).Offers(quote.VariantId).Single();
            }

            var item = row.Quote with { Price = 0.05m, Shipping = 0.05m, Tax = 0m };
            var offer = Estimate(item, rate);
            That(offer is { Total: 0.10m, AlertEligible: false, Estimate: { Price: 0m, Total: 0.01m } });
            That(Estimate(item with { Price = 0.15m }, rate).Estimate!.Price == 0.02m);
            That(Estimate(item with { Price = 0.0500000000000000000000000001m }, rate).Estimate!.Price == 0.01m);
            That(Estimate(item with { Price = 0.0499999999999999999999999999m }, rate).Estimate!.Price == 0);
            That(Estimate(item with { Price = 15 }, rate with { Digits = 0 }).Estimate!.Price == 2);
            That(Estimate(item with { Price = 1000000000m },
                rate with { Digits = 4, Multiplier = 1000000m }).Estimate!.Price == 1000000000000000m);
            foreach (var missing in new[] { item with { Tax = null }, item with { Shipping = null },
                item with { DeliveryConfirmed = false } })
                That(Estimate(missing, rate) is { Total: null, Estimate: { Price: 0m, Total: null } });

            foreach (var invalid in new ReferenceRate?[] { null, rate with { FromCurrency = "USD" },
                rate with { ToCurrency = "USD" }, rate with { PublishedAt = clock.Now.AddTicks(1) },
                rate with { ValidUntil = clock.Now }, rate with { ExpiresAt = clock.Now },
                rate with { Multiplier = 0 }, rate with { Multiplier = 1000000.1m },
                rate with { Digits = -1 }, rate with { Digits = 5 } })
                That(Estimate(item, invalid) is { Total: 0.10m, Estimate: { Price: null, Total: null, Rate: null } });
            return Task.CompletedTask;
        });
        await Case("catalog_text_scope", () =>
        {
            var active = source.Read(clock.Now);
            var variant = active.Variants[0];
            var note = new CatalogText(variant.Id, "v1", "en", "description", "Open fit", "notes",
                "https://notes.invalid/product", "license", new('a', 64), clock.Now.AddHours(-1), clock.Now.AddTicks(1));
            var snapshot = active with { Editorial = [note, note with { Lang = "tr" },
                note with { VariantId = active.Variants[1].Id }, note with { ExpiresAt = clock.Now }] };
            CatalogQuery context = new("en", "DE", "FR", "EUR");
            Product Read(Snapshot data, bool search = false) =>
                new CatalogView(data, context, clock.Now, search).Product(variant, []);
            That(Read(snapshot).Editorial is [var visible] && visible == note);
            That(Read(snapshot, search: true).Editorial == null);
            That(Read(snapshot with { Window = new([], false, clock.Now.AddMinutes(1), [], []) }).Editorial == null);
            That(!JsonSerializer.SerializeToNode(Read(active))!.AsObject().ContainsKey("Editorial"));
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
        await Case("reference_query", async () =>
        {
            foreach (var path in new[] { Offers, History })
            {
                var data = await Request(path + Query);
                That(JsonNode.DeepEquals(data, await Request(path + Query + "&sourceCurrency=eur")));
                var foreign = Query.Replace("EUR", "TRY") + "&sourceCurrency=eur";
                var results = (await Request(path + foreign)).AsArray();
                That(data.AsArray().Count > 0 && results.Count == data.AsArray().Count);
                for (int i = 0; i < results.Count; i++)
                {
                    var estimate = results[i]!["estimate"]!.AsObject();
                    That(!data[i]!.AsObject().ContainsKey("estimate") &&
                        JsonNode.DeepEquals(data[i]!["quote"], results[i]!["quote"]));
                    That((string)estimate["currency"]! == "TRY" && estimate.Count == 4 &&
                        estimate["price"] == null && estimate["total"] == null && estimate["rate"] == null);
                    That(!(bool)results[i]!["alertEligible"]!);
                }
                await Request(path + Query + "&sourceCurrency=US1", 422);
                await Request(path + Query + "&sourceCurrency=EUR&sourceCurrency=GBP", 400);
            }
            await Request(Detail + Query + "&sourceCurrency=USD", 400);
            await Request("products" + Query + "&sourceCurrency=USD", 400);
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
