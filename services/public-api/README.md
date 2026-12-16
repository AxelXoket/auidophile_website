# Catalog API

Pass the language, seller market, shipping destination, and currency separately as defined in the [OpenAPI contract](../../contracts/public-api.yaml). For example, use `lang=en&market=DE&shipTo=FR&currency=EUR`. The API validates the format of country and currency codes. It returns an empty list when no offers match. Currency conversion is unavailable.

- `GET /api/v1/products` and `GET /api/v1/filters` combine choices within a field and intersect choices across fields.
- `GET /api/v1/search?q=HE1K+Stealth&lang=en&market=DE&shipTo=FR&currency=EUR` resolves a model abbreviation. When a query of at least five characters has no exact match, the API tries a single-letter correction. Digits are preserved. Search results hide prices for sources that have no search permission. Model names come from the verified catalog.
- `GET /api/v1/products/{id}` returns a variant. Its subpaths are `offers`, `price-history`, and `measurements`. The demo has no measurements. Each offer is classified as domestic, confirmed import, or another market.
- `POST /api/v1/comparisons` accepts two to five distinct IDs in order, for example `{"ids":["s12-pro","he1000se"]}`. The API does not save the selection.

Shared caching is disabled for all responses. Price history is not used to trigger alerts. The [HTTP checks](tests/ApiChecks.cs) start a real server on a temporary local port. See [Verification](../../README.md#verification).

Product lists, searches, details, and comparisons include a `photo` field. When present, `photo.url` points to the original JPEG on the same server. Keep the [license and source](../ingestion/README.md#product-photos) visible with the photo. Direct photo requests still check the current grant, model, and file digest. Missing or withdrawn content returns 404. An unavailable catalog view returns 503.

## Database Reads

The HTTP service calls [read_model.slice](../../database/008_catalog_reads.sql) with the requested variant IDs and offer destination. A single statement reads the publication version, active grants, and matching data. Only the price history endpoint requests historical samples. Detail and comparison requests limit the variant IDs. List, filter, and search still load the eligible variants before filtering in the service. They have no server-side pagination. The full catalog view remains available for snapshot checks.
