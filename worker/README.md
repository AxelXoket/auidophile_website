# Automatic Catalog Refresh

The worker discovers headphones from approved HTTPS product lists. A manufacturer and independent source must corroborate the same product before it enters the catalog. This connector processes complete list documents. General web search, public retailer pages, HTML, and pagination are outside its scope. Live sources are unconfigured by default.

## Local Verification

Run the [root verification commands](../README.md#verification). The [refresh tests](../tests/postgres/RefreshTests.cs) simulate a manufacturer and shop with local responses. The [worker command tests](../tests/postgres/WorkerTests.cs) run separate processes with temporary PostgreSQL. The expected totals are 515 EUR and 505 EUR, in that order. The server stops at the end of the test.

## Processes

For a persistent test environment, use PostgreSQL 18.7. Apply [001](../database/001_catalog.sql), [002](../database/002_accounts.sql), [003](../database/003_refresh.sql), and [004](../database/004_verified_catalog.sql) once, in order, within one cluster. If the first two migrations are already present, start with 003. The setup role must be able to create roles and assume `catalog_migration`. Migration 004 replaces the public read view within one transaction. Take a separate backup before applying migrations.

Give each process its own login role and `CATALOG_DATABASE`. Keep credentials out of source files. Use `SSL Mode=VerifyFull` for remote connections. Use separate accounts for collection, publication, and reads. Service accounts must have no permission to administer the database, modify schemas, or grant source rights.

| Command | Database role | Operation |
| --- | --- | --- |
| `collect` | `catalog_ingestion` | Fetch a due source and queue its validated contents |
| `publish` | `catalog_projection` | Check the source version and rights again, then update the projection |
| `serve` | `catalog_reader` | Serve the read-only catalog on loopback |

Build from the repository root. Run the last three commands in separate processes, each with its role's connection string.

```powershell
dotnet restore worker/CatalogWorker.csproj --locked-mode
dotnet build worker/CatalogWorker.csproj --no-restore
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll collect
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll publish
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll serve
```

`collect --once` and `publish --once` process at most one job. They return `idle` if no job is available. The continuous worker waits one second when idle and five seconds after a database error. Stop a worker with Ctrl+C. Pending jobs survive a restart when the database persists.

`serve` listens on `127.0.0.1:5080` by default. Set `CATALOG_PORT=0` to select a free port. The first output line gives the listening address. Point `CATALOG_PHOTOS` to the directory containing [reviewed originals](../services/ingestion/README.md#product-photos). Feed images require separate review. The public catalog API does not handle account sessions.

## Source Approval

Verify access, storage, public display, search, and commercial use permissions separately. This connector requires all five. Price history and alerts need additional permissions. Record the grant, source root, and shipping terms. Assign the same root ID to mirrors from the same supplier. Each feed covers one brand, market, delivery country, and currency. Use separate endpoints and grants for different markets.

The following example is for a test database. The reserved `.example` address has no live feed. A valid document alone confers no rights. Register the grant before the source in an authorized migration session.

```sql
BEGIN;
SET LOCAL ROLE catalog_migration;
SELECT rights.change_grant('maker', 1, 1 | 4 | 32 | 64 | 128, now() + interval '1 hour');
INSERT INTO ingestion.feed
    (source, grant_version, endpoint, root_key, evidence_ref, manufacturer, brand,
     market, ship_to, currency, interval_seconds)
VALUES
    ('maker', 1, 'https://maker.example/catalog', 'factory', 'test-permission-1',
     true, 'Sample', 'DE', 'FR', 'EUR', 600);
COMMIT;
```

[Usage](../contracts/Catalog.cs) defines the flag values. The commercial-use permission applies regardless of revenue. With a history grant, verified price samples are retained for the source. Without a history grant, only the timestamp and digest of the latest price remain to prevent stale offers from returning. To reuse a source for a new organization or purpose, revoke the existing grant and register a higher version.

## Supported Product List

This [ItemList](https://schema.org/ItemList) profile expects a complete list in one response. The example uses [Product](https://schema.org/Product) and its optional [Offer](https://schema.org/Offer). The feed contract includes `shipping`, `tax`, `deliveryConfirmed`, and UTC update timestamps. Delivery and costs stay unknown when the seller cannot supply the required information.

```json
{
  "@context": "https://schema.org",
  "@type": "ItemList",
  "dateModified": "2026-01-01T12:00:00Z",
  "numberOfItems": 1,
  "itemListElement": [{
    "@type": "Product",
    "gtin": "4006381333931",
    "mpn": "A1",
    "brand": { "name": "Sample" },
    "model": "Aurora 1",
    "category": "Over-Ear Headphones",
    "offers": {
      "@type": "Offer",
      "dateModified": "2026-01-01T11:59:00Z",
      "url": "https://shop.example/item",
      "priceCurrency": "EUR",
      "price": 500,
      "shipping": 15,
      "tax": 0,
      "inventoryLevel": { "value": 3 },
      "deliveryConfirmed": true
    }
  }]
}
```

- This example represents a shop. A manufacturer can omit `offers` when confirming the product only. The product URL domain must match the source domain. The connector does not open product URLs.
- A GTIN is a string with 8, 12, 13, or 14 digits and a valid check digit. Short forms are padded to 14 digits. The check digit verifies the number format. Manufacturer code, brand, model, and form must also agree. Supported categories are `Over-Ear Headphones`, `In-Ear Headphones`, and `True Wireless Earbuds`. Other categories need review.
- Empty, partial, duplicated, or invalid documents cannot replace the last snapshot. The same applies above 2 MiB or 2,000 products. A product omitted from a new list loses that source's current evidence. Register complete lists without mixed categories.
- Corroboration requires a manufacturer and a second document with a different source root, domain, and normalized content digest. Changing titles or order is insufficient. Identical lists count as a single piece of evidence even if they come from independent sources. A conflict excludes the product from the public catalog. Personal collection records remain.

## Refresh and Recovery

The collector connects directly to the approved HTTPS address. The connector disables cookies and proxies. It rejects redirects, private network destinations, and query parameters. This version requires a public IPv4 address. Product timestamps come from the source's UTC observation. A 304 confirms the same content and preserves the price timestamp. Offers leave current results after 30 minutes. Evidence expires after two days without confirmation.

The collector allows one download per source at a time. Downloads have a 15-second timeout and jobs have a 45-second lease. Another worker may take a job after the lease expires. The expired worker's result is rejected. For 429 and 503, the scheduler uses the longest delay from Retry-After, the source interval, and backoff. A gap in one source does not stall others. Publication, price samples, and queue acknowledgment use one transaction.

A grant version change removes the affected feed record, claims, queued document, and samples. Expired rights disappear immediately from reads. The next collection cycle performs physical cleanup. A 200 or 304 response with `Cache-Control: no-store` removes the feed record. Reactivation needs renewed approval.

Use an authorized session to monitor jobs without printing prices or credentials.

```sql
SELECT source, status, failures, published, checked_at, next_at, lease_end
FROM ingestion.feed ORDER BY next_at;
SELECT source, revision, occurred_at FROM ingestion.outbox ORDER BY occurred_at;
SELECT c.id, count(*) AS claims FROM projection.live_claim c
WHERE NOT EXISTS (SELECT FROM projection.verified v WHERE v.id = c.id) GROUP BY c.id;
```

`invalid` means a format or scope error. `conflict` means different content at the same timestamp. `older` means the document timestamp regressed. `rejected` means a validation failure before publication. The worker does not persist invalid content or log document bodies or credentials. The scheduler retries after the source issue is corrected.

## Limits

This connector gathers verified product identities and prices. Free text, forum comments, sound descriptions, measurements, and images require separate usage rights and verification. Each query currently reads the full catalog projection as one JSON document. Large catalogs, high traffic, and uninterrupted production operation have no measured target. Before public deployment, test load, restoration, and network egress controls separately.
