# Automatic Catalog Refresh

The worker discovers candidates in two public directories and separately processes approved HTTPS product lists. A manufacturer and independent source must corroborate the same product before it enters the catalog. The product connector expects complete documents. General web search, retailer HTML, and pagination are outside its scope. Automatic downloads require explicit source grants.

## Field Retention

Use the publication connection with `catalog_projection` membership and migration [010](../database/010_evidence.sql). Run `dotnet run --project worker --no-restore -- expire` to remove expired observations in batches of at most 256. Add `--once` for a single pass. Output is `expired` or `idle`. Reads enforce expiry even when the process is offline. The database handles grant revisions synchronously.

## Review Intake

Apply [015](../database/015_opinions.sql) and set `CATALOG_DATABASE` to the publication connection. Pipe one UTF-8 JSON [OpinionEvent](../contracts/Evidence.cs) to `dotnet run --project worker --no-restore -- opinion`. Use the exact property names and an observation timestamp with a UTC offset. Input is limited to 16 KiB and 15 seconds. The worker accepts a classified record from a trusted collector. It never fetches the link. A successful insert prints `pending`. A duplicate, invalid record or expired grant cannot publish a document. Follow the [review procedure](../services/publication/README.md#review-documents) with a separate rights connection. The existing expiry process also handles review documents.

## Device Intake

Set `CATALOG_DATABASE` to the publication connection. Pipe one UTF-8 [CompatibilityEvent](../contracts/Evidence.cs) to `dotnet run --project worker --no-restore -- compatibility`. The process accepts up to 16 KiB within 15 seconds. Use the exact property names, a UTC observation time, a lowercase SHA-256 document digest and an approved HTTPS URL. The process never retrieves the URL. A successful submission prints `pending`. Follow the [review procedure](../services/publication/README.md#device-compatibility).

Use the [public contract](../contracts/public-api.yaml) for feature and platform codes. In the example setup below, `Feature` is `anc`. The `Setting` names that exact feature followed by `-enabled` or `-disabled`. A disabled setting cannot confirm support. Only codec and microphone checks use `not-applicable`. For audio sharing, positive evidence requires `le-audio` and `audio-sharing-enabled`. Use `none` for both app fields only when tested without a companion app. Leave unverifiable configurations out.

```json
{
  "Platform": "android", "OsVersion": "14.1", "Device": "test-phone",
  "Firmware": "A12", "Region": "DE", "App": "test-app", "AppVersion": "3.1",
  "Transport": "le-audio", "Setting": "anc-enabled"
}
```

## Local Verification

Run the [root verification commands](../README.md#verification). The [refresh tests](../tests/postgres/RefreshTests.cs) simulate a manufacturer and shop with local responses. The [worker command tests](../tests/postgres/WorkerTests.cs) run separate processes with temporary PostgreSQL. The expected totals are 515 EUR and 505 EUR, in that order. The server stops at the end of the test.

## Processes

Use PostgreSQL 18.7 and take a separate backup. The setup role needs permission to create roles and assume `catalog_migration`. Apply each migration once in numerical order in a single database. Resume at the first missing migration. Stop earlier service versions before upgrading. In particular, 005 removes application access to the previous direct sign-in function.

| Migration | Change |
| --- | --- |
| [001](../database/001_catalog.sql), [002](../database/002_accounts.sql) | Cluster roles, catalog, accounts, and private collections |
| [003](../database/003_refresh.sql), [004](../database/004_verified_catalog.sql) | Refresh jobs, evidence checks, and transactional replacement of the public view |
| [005](../database/005_access.sql) | Local credentials, verification, throttling, authenticators, and sessions |
| [006](../database/006_feed_validator.sql) | Keep the latest ETag even when a 200 response has the same body |
| [007](../database/007_directories.sql) | Directory grants, leases, and private review records |
| [008](../database/008_catalog_reads.sql) | Indexes and [targeted reads](../services/public-api/README.md#database-reads) |
| [009](../database/009_research.sql) | [Premium jobs](../services/intelligence/README.md), event history, and cost reservations |
| [010](../database/010_evidence.sql) | [Field evidence](../services/publication/README.md#evidence-and-revisions), review decisions and current hardware revisions |
| [011](../database/011_browse.sql) | [Catalog paging](../services/public-api/README.md#paging-and-filters) and indexed search keys. The migration creates the bundled PostgreSQL `pg_trgm` extension in a dedicated schema. |
| [012](../database/012_alerts.sql) | [Watches and in-app notifications](../services/accounts/README.md#watches-and-notifications) |
| [013](../database/013_advice.sql) | [Research evidence and budget checks](../services/intelligence/README.md#catalog-evidence) |
| [014](../database/014_catalog_checks.sql) | [Catalog checks from completed conversations](../services/publication/README.md#catalog-checks) |
| [015](../database/015_opinions.sql) | [Reviewed source documents](../services/publication/README.md#review-documents) |
| [016](../database/016_library.sql) | [Research history and refresh](../services/intelligence/README.md#history-and-refresh) |
| [017](../database/017_decision.sql) | [Decision evidence and measurements](../services/intelligence/README.md#decision-evidence) |
| [018](../database/018_preferences.sql) | [Private listening preferences](../services/intelligence/README.md#listening-preferences) |
| [019](../database/019_compatibility.sql) | [Reviewed device support](../services/publication/README.md#device-compatibility) |
| [020](../database/020_discovery.sql) | [Research document discovery](../services/intelligence/README.md#document-discovery) |
| [021](../database/021_membership.sql) | [Membership status and verified changes](../services/accounts/README.md#membership-status) |
| [022](../database/022_export.sql) | [Private account export](../services/accounts/README.md#private-account-export) |
| [023](../database/023_history.sql) | [Remove one history item](../services/accounts/README.md#remove-a-history-item) |
| [024](../database/024_chat_history.sql) | [Chat retention and cleanup](../services/accounts/README.md#chat-history) |
| [025](../database/025_sessions.sql) | [Active sessions and sign-out](../services/accounts/README.md#active-sessions) |
| [026](../database/026_page_grants.sql) | [Page and photo permissions](../services/public-api/README.md#database-reads) |
| [027](../database/027_photo_import.sql) | [Original photo import](#original-photo-import) |
| [028](../database/028_feed_health.sql) | [Feed timing](#feed-timing) |
| [029](../database/029_projection_rebuild.sql) | [Rebuild the catalog](../services/publication/README.md#rebuild-a-catalog) |
| [030](../database/030_reference_rates.sql) | [Reference rates](../services/publication/README.md#reference-rates) |
| [031](../database/031_catalog_text.sql) | [Reviewed catalog text](../services/publication/README.md#reviewed-catalog-text) |
| [032](../database/032_claims.sql) | [Publication decisions](../services/publication/README.md#publication-decisions) |
| [033](../database/033_hardware_identity.sql) | [Hardware identity](../services/publication/README.md#hardware-identity) |
| [034](../database/034_context_claims.sql) | [Opinions and notices](../services/publication/README.md#publication-decisions) |
| [035](../database/035_reassessment.sql) | [Updated research evidence](../services/intelligence/README.md#history-and-refresh) |
| [036](../database/036_operations.sql) | [Operation summaries](#operation-summaries) |
| [037](../database/037_payments.sql) | [Payment records and closed sales](../services/accounts/README.md#payment-records) |
| [038](../database/038_payment_summary.sql) | [Payment summary](#operation-summaries) |
| [039](../database/039_feed_replay.sql) | [Repeated feed events](#refresh-and-recovery) |
| [040](../database/040_photo_editing.sql) | [Optional photo processing](#original-photo-import) |

Give each process its own login role and `CATALOG_DATABASE`. Keep credentials out of source files. Use `SSL Mode=VerifyFull` for remote connections. Use separate accounts for collection, publication, and reads. Service accounts must have no permission to administer the database, modify schemas, or grant source rights.

| Command | Database role | Operation |
| --- | --- | --- |
| `preview phone-path` or `preview opra` | None | Fetch one live public document and print its status, count, and digest |
| `discover` | `catalog_ingestion` | Refresh approved directory candidates for private review |
| `photos <variant>` | `catalog_ingestion` | Install one approved original into a managed photo directory |
| `enhance <variant> [--search]` | `catalog_ingestion` | Prepare a local JPEG for review |
| `collect` | `catalog_ingestion` | Fetch a due source and queue its validated contents |
| `publish` | `catalog_projection` | Check the source version and rights again, then update the projection |
| `expire` | `catalog_projection` | Remove expired field evidence |
| `notify` | `catalog_alerts` | Evaluate one due Premium watch per transaction |
| `verify` | `catalog_checks` | Check one pair of licensed field observations from standard input |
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

Before opening a listener, `serve` checks a single PostgreSQL target with an explicit database and login. Set `SSL Mode=VerifyFull` for every host except the literal addresses `127.0.0.1` and `::1`. This includes `localhost`.

Give the login only direct, inherited membership in `catalog_reader` without delegation. Keep other application schemas private. The check requires access to all five public read functions and rejects administrative roles, schema creation and table or column write grants in application schemas. Reader connections default to read-only transactions. Invalid configuration exits with code 2. A failed database check exits with code 1. Neither prints a listening address.

This startup check does not monitor subsequent permission changes or data freshness. Keep database permissions restricted and restart the reader after changing its login or role grants.

## In-App Notifications

Set `CATALOG_DATABASE` to the separate `catalog_alerts` connection. Run `dotnet run --project worker --no-restore -- notify` for continuous processing or append `--once` for a single watch. A pass returns `idle`, `evaluated` or `notified`. The next check for that watch is due after one minute. The worker cannot read account tables or deliver external messages.

Current offers require read, storage, commercial display and notification rights. The inbox checks eligibility again before returning any notification. The synthetic demo grant excludes notifications.

Launch, product updates, recurring issues, firmware and promotion dates require a separate review. A publisher registers the SHA-256 digest of each topic document with `projection.record_receipt` for that source and variant. A reviewer with `catalog_rights` checks both documents and their effective dates outside the service, then calls `rights.approve_notice` with both digests. A feed alone cannot approve a topic. Changes to either feed, grant, evidence expiry or product identity can suppress a notification. There is no automated claim that a document supports the topic based only on its hash.

## Original Photo Import

Review the [original and its license](../services/ingestion/README.md#product-photos) before recording a grant. For an approved variant and lowercase SHA-256 digest, the source key is `photo:` followed by the lowercase SHA-256 of the UTF-8 bytes of `variant:digest`. The current grant version must match the approval. Require read, storage, display, media and commercial rights. Search requires separate permission.

Use the ingestion connection and a pre-existing, trusted `CATALOG_PHOTOS` directory. Only import and optional preparation need write access. Set `CATALOG_CONTACT_SITE` to a public HTTPS project origin that provides a contact page, without a path, trailing slash or credentials. The origin appears in the outgoing HTTP header. Follow the [source identification policy](https://foundation.wikimedia.org/wiki/Policy:Wikimedia_Foundation_User-Agent_Policy).

Run this command only after authorizing the source. It can contact the approved server.

```powershell
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll photos airpods-pro-3
```

The command accepts an exact variant ID. It tries approved sources in [review order](../services/ingestion/README.md#product-photos), skipping denied or unavailable sources. When a variant has several sources, it also resolves the best search-eligible file. Both routes can share the same original. It uses the embedded original URL, rejects redirects and checks dimensions and content digest. It releases the database connection during HTTP and rechecks the grant before staging and installing the file. The target is never overwritten. `stored` and `unchanged` return exit code 0. Review a `conflict` separately. An unavailable source or missing permission returns 1. Missing settings return 2. There is no automatic retry.

For an eligible lower-resolution original, grant `EditMedia` (2048) in addition to the original permissions and set `CATALOG_FFMPEG` to a trusted absolute FFmpeg executable path. Run `dotnet worker/bin/Debug/net10.0/CatalogWorker.dll enhance <variant>` with the same database and directory. Add `--search` to prepare the best eligible search source when its grant differs. The optional command accepts local bytes only. It checks the output by decoding it again before installation. The `soft-luma-v1` recipe applies mild denoising, proportional Lanczos scaling, a small contrast adjustment and luma sharpening. It limits enlargement to twice each dimension and the long edge to 4096 pixels. Larger sources stay unchanged. The worker releases grant locks during encoding and checks rights again before writing a separate file. No edit rights are inferred from display rights.

`original` leaves the original intact. `review` prints the two digests, dimensions and recipe. Both exit with 0. No output becomes visible until [visual review and approval](../services/ingestion/README.md#product-photos). A conflict, failed verification or permission loss returns 1. Missing configuration returns 2.

The running `serve` process picks up installed files on the next [photo scan](../services/ingestion/README.md#product-photos). Changing the embedded approval record requires a new build and restart. New requests still require a current grant. The import command leaves existing files in place. Apply the source retention policy to the directory and backups independently, including any staging file left after a process crash.

## Directory Discovery

After building the worker, run either preview from the repository root. Previews access the internet without a database. They print a count of source records. Two sources can contain the same model.

```powershell
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll preview phone-path
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll preview opra
```

| Source | File and license | Maximum response |
| --- | --- | --- |
| `phone-path` | [The Phone Path](https://thephonepath.com/data/), [headphones.json](https://thephonepath.com/data/headphones.json), [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) | 2 MiB |
| `opra` | [OPRA](https://github.com/opra-project/OPRA), [database_v1.jsonl](https://raw.githubusercontent.com/opra-project/OPRA/main/dist/database_v1.jsonl), [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/) | 24 MiB |

Review current terms before granting read, storage, and commercial use. Keep attribution, modification notices, and any share-alike requirements with the source. The directory adapter extracts source IDs, brands, models, types, and optional evidence links. It discards EQ settings, images, prices, and raw bodies. These candidates never enter the public API through discovery.

For an authorized temporary database only, use `catalog_rights` for the grant and review query. Choose a higher grant version for an existing source. Changing the version clears its candidates.

```sql
SELECT rights.change_grant('phone-path', 1, 224, now() + interval '1 hour');
SELECT rights.change_grant('opra', 1, 224, now() + interval '1 hour');
```

Use the ingestion connection for these commands. Run the first command once per due source, or run the second continuously.

```powershell
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll discover --once
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll discover
```

Check the result with `SELECT source, count(*) FROM ingestion.review GROUP BY source`. A successful import returns `imported`. The next refresh is due in 24 hours. An unchanged response renews confirmation. With no due source the worker returns `idle` or waits 60 seconds in continuous mode. Requests time out after 45 seconds. Leases expire after 90 seconds. Candidates disappear from review when rights expire or confirmation reaches 48 hours.

The worker refuses empty input, over 20,000 items, duplicate IDs, more than a 20% drop in count, or any missing prior OPRA ID. Review legitimate removals before granting a new version. See [directory tests](../tests/postgres/DirectoryTests.cs).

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
- A GTIN is a string with 8, 12, 13, or 14 digits and a valid check digit. Short forms are padded to 14 digits. All supplied values in `gtin`, `gtin8`, `gtin12`, `gtin13`, and `gtin14` must agree after normalization. The check digit verifies the number format. Manufacturer code, brand, model, and form must also agree. Supported categories are `Over-Ear Headphones`, `In-Ear Headphones`, and `True Wireless Earbuds`. Other categories need review.
- Empty, partial, duplicated, or invalid documents cannot replace the last snapshot. The same applies above 2 MiB or 2,000 products. A product omitted from a new list loses that source's current evidence. Register complete lists without mixed categories.
- Corroboration requires a manufacturer and a second document with a different source root, domain, and normalized content digest. Changing titles or order is insufficient. Identical lists count as a single piece of evidence even if they come from independent sources. A conflict excludes the product from the public catalog. Personal collection records remain.

## Refresh and Recovery

Normal collection queues the next revision. A restored delivery can occupy the source's only queue slot. After migration 039, each pass runs normal publication first, then releases at most one unlocked slot for a repeated delivery. The source, grant version, revision and event ID must match an existing receipt. The receipt contains no document digest. It requires a current grant and a supported schema. A revision gap or an unproven event stays queued. Cleanup keeps the normal result, including `idle`, and adds no publication or timing sample. A later collection can submit the next revision.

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

## Feed Timing

Run `SELECT * FROM projection.feed_health` with the publication connection. Each queued snapshot has an event ID, a correlation ID, the type `feed.snapshot`, a source, a revision, a schema version, a grant version and a queue timestamp. Migration 028 supplies the type and correlation ID for existing events. Apply it while the workers are stopped. Adding the default can rewrite the queue.

- `pending` counts all queued events. `blocked` includes grant, revision and schema mismatches. Waits for row locks contribute to `oldest` and `overdue` even if an event is eligible. The overdue threshold is 15 seconds.
- `queue_p95` measures time from queue insertion until the publisher holds the required locks. `receipt_p95` includes processing through removal of the event. Both exclude commit and delivery to an HTTP client. A separate end-to-end check must match the expected product and price in a response.
- The database keeps 1,024 rotating slots with durations and an acceptance flag. A rollback can skip a slot. `published` and `rejected` count the occupied slots, including invalid timings. A committed rejection counts separately from the next attempt. An unchanged document, a rolled back transaction or a withdrawn grant adds no sample.
- `samples` counts valid timings. Empty percentiles are null. Inspect `invalid_pending` and `invalid_samples` for clock anomalies. An event with a finite future time can still publish after validation, with its confirmation time capped at the start of processing. A nonfinite timestamp is rejected. Investigate overdue or blocked work even when completed samples are fast.

## Operation Summaries

Migration 036 creates a non-login role called `catalog_observer`. Migration 038 adds a payment summary to the two existing functions. Use a separate, unprivileged login with inherited membership in that role alone. Set `CATALOG_OBSERVER_DATABASE` with an explicit host, database and username. Use `SSL Mode=VerifyFull` outside loopback. Keep the connection string out of command history. The commands ignore `CATALOG_DATABASE`.

Each command checks the login before reading the summary. Direct or inherited privileges on application tables, views or individual columns stop the command with exit code 1 and empty standard output. The check covers the named application schemas and new schemas managed by the migration role. It does not continuously monitor grants after the check.

| Command | One JSON document |
| --- | --- |
| `dotnet run --project worker --no-restore -- stats` | Queued jobs, running jobs including expired leases, expired chats awaiting cleanup, due watches for active members, authorized feed checks and [publication timing](#feed-timing). `feeds.pending` counts authorized feeds with an event under their current grant. `publication.pending` includes the entire backlog, even events that have lost permission. |
| `dotnet run --project worker --no-restore -- costs` | Counts and whole millionths of a US dollar across all retained reservations, including charges after account removal |
| `dotnet run --project worker --no-restore -- payments` | Purchase counts, oldest valid pending age, reconciliation differences, refund mismatches and current dispute counts |

Expired chats are excluded from queued and running counts. Oldest age uses valid times only. A missing age or percentile is null. A feed with no check, an invalid check time, or a check at least two days old has a separate count. Failing feeds can overlap those counts.

Run `costs` on demand. It scans the reservation ledger. `spentMicros` combines settled and partially settled charges. `reservedMicros` holds reserved ceilings. `observedMicros` sums reported amounts still awaiting reconciliation and is null when none are known. Check `unknownAmounts` for missing amounts. Do not add these figures together as a bill.

Run `payments` on demand with restricted access. It scans retained payment records, including those detached from an account. A refunded purchase still counts as captured. Future and infinite pending timestamps increase `invalidPendingTimes`. Without a valid pending timestamp, `oldestPendingSeconds` is null.

Each distinct reconciliation receipt counts once. A currency difference takes precedence over an amount difference. These historical counts can remain after reconciliation. `refundMismatches` counts purchases whose recorded refund differs from the sum of their refund entries. Disputes count once per provider and case at the highest revision. The command reports no amounts or identifiers and changes no balances or access.

Exit 0 prints one validated summary. Exit 2 indicates a configuration error. Exit 1 indicates an unavailable summary. An error produces no summary. See [command and access tests](../tests/postgres/OperationsTests.cs).

The `Catalog.Worker` meter emits `catalog.worker.runs` and `catalog.worker.duration` in seconds for refresh, publication, discovery, expiry and notification attempts. The only labels are operation and outcome. `notified` means an inbox transition was recorded. `evaluated` means a check completed without a new notification. Process counters reset on restart. Attach a [metrics listener](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/metrics-instrumentation) to consume them. No remote exporter is configured.

Duration buckets include 0.25, 0.30 and 0.35 seconds. Collectors may override [instrument advice](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.metrics.instrumentadvice-1.histogrambucketboundaries). Use raw request durations for acceptance percentiles. Worker time is separate from API latency.

## Limits

Free text, forum comments, sound descriptions, measurements, and images require separate usage rights and verification. List and search reads still scale with the eligible catalog size. Large catalogs, high traffic, and uninterrupted production operation have no measured target. Before public deployment, test load, restoration, and network egress controls separately.
