<h1 align="center">The Audiophile Catalog</h1>
<p align="center"><strong>A headphone catalog for verified products and offers</strong></p>

---

The Audiophile Catalog verifies headphone listings against manufacturer and independent sources, then publishes matching models and current offers. The local demo uses synthetic listings. The account service stores personal headphone collections separately from the public catalog.

## Features

- [Browse and search](services/public-api/README.md#paging-and-filters) verified variants by form, driver, enclosure, weight, stock and delivered price. Compare specifications and compatible measurements for up to five products.
- [Preview two live directories](worker/README.md#directory-discovery) or refresh a private review list. Directory matches alone cannot publish products or prices.
- Sign in with Google or verify an email address and sign in with a username or email and password. Add an authenticator app and generate one-time recovery codes.
- Read offers by seller market, shipping destination, and currency. Offers disappear from current results when they expire.
- Prefer native Full HD photos, credit each source and label any approved enhancement. See [Product Photos](services/ingestion/README.md#product-photos).
- Save a personal collection with a free or Premium account. Premium members can submit chat and research jobs when processing is enabled. The [local worker](services/intelligence/README.md) uses catalog data only.
- Check a budget against delivered prices and see [verified specifications](services/intelligence/README.md#catalog-evidence) with source dates. A matching wireless product already in the collection is identified at read time.
- Set [Premium watches](services/accounts/README.md#watches-and-notifications) for delivered prices, restocks, cheaper alternatives and reviewed updates.

## Architecture

```text
Approved product lists -> Collection and validation -> PostgreSQL publication -> Public catalog API
Headphone directories -> Private review list
                                             Separate account service -> Personal collections
                                                   Premium requests -> Job queue -> Research worker
```

The [catalog worker](worker/README.md) runs separate discovery, collection, publication, and read processes. Publication checks source rights and product evidence before updating the catalog. The [account service](services/accounts/README.md) reads published variant IDs and controls access to private collections.

## Privacy and Security

Both APIs send `Cache-Control: private, no-store`, disable MIME sniffing and omit the referrer. Their content security policy blocks embedded pages, resource loading, base URL changes and form submissions. Unexpected errors return a generic 500 problem before the first byte. An interrupted stream closes without a second response body. The separate web client needs its own policy.

The public API serves catalog data and does not handle account sessions. The account service uses HTTPS and does not store Google email addresses, profile photos, or access tokens. Local registration sends a verification code through a configured mail provider. Risky requests require a verified challenge. The local demo listens on loopback and uses test data. See the [account service instructions](services/accounts/README.md) for deployment requirements.

## Quick Start

Install .NET SDK 10.0.405 and use PowerShell from the repository root. Choose the PostgreSQL demo or the in-memory demo before running the commands. For PostgreSQL, start Docker with Linux containers. For the in-memory demo, skip `docker pull` and replace `--postgres` with `--demo` in the launch command. [Prepare the original product photos](services/ingestion/README.md#product-photos) before running tests that use them.

```powershell
dotnet --version
docker pull postgres:18.7
dotnet restore demo/Demo.csproj --locked-mode -m:1
dotnet build demo/Demo.csproj --no-restore -m:1 -p:UseSharedCompilation=false
dotnet demo/bin/Debug/net10.0/Demo.dll --postgres
```

Open a second PowerShell window and check one listing with two delivery destinations.

```powershell
$url = 'http://127.0.0.1:5080/api/v1/products/ananda-stealth/offers?lang=en&market=DE&currency=EUR'
(Invoke-RestMethod "$url&shipTo=FR").data
(Invoke-RestMethod "$url&shipTo=TR").data
```

France returns a total of 515 EUR. The total for Turkey is empty because shipping and stock are unconfirmed. Stop the server with Ctrl+C.

## Stack

C# and .NET 10, ASP.NET Core, and PostgreSQL 18.7. The public and account APIs have separate OpenAPI 3.1 contracts. Source Link is disabled because the GitHub provider in SDK 10.0.405 rejects 64-character Git revisions. The repository uses SHA-256.

## Repository Layout

| Directory | Purpose |
| --- | --- |
| [contracts](contracts/Catalog.cs) | Shared types and [API contracts](contracts/) |
| [database](database/) | Schemas, roles, publication, and catalog reads. See [migration order](worker/README.md#processes) |
| [demo](demo/Program.cs) | Local catalog entry point for synthetic data |
| [ingestion](services/ingestion/README.md) | Sample observations and review of original photos |
| [publication](services/publication/README.md) | Variant, price, sequence, and source-rights checks |
| [public-api](services/public-api/README.md) | Catalog, offers, and comparisons |
| [accounts](services/accounts/README.md) | Sessions, personal collections, and membership access |
| [intelligence](services/intelligence/README.md) | Research jobs, status events, reservations, and settlement |
| [worker](worker/README.md) | Discovery, collection, publication, and public API processes |
| [tests](tests/Program.cs) | Service behavior checks and integration tests |

## API Endpoints

The [catalog API guide](services/public-api/README.md) covers filters, search, product details, offers, and comparisons. See the [public contract](contracts/public-api.yaml) and [account contract](contracts/accounts-api.yaml) for request and response schemas.

## Database Metrics

Npgsql reports database command time in seconds through `db.client.operation.duration`.
Six application paths set a fixed `db.client.connection.pool.name` label for this metric.
They use `catalog.read`, `catalog.worker`, `catalog.observer`, `accounts`, `membership` and `research`.
The local PostgreSQL demo and test connections fall outside this list.
The accounts, research and catalog worker checks use a single probe query per data source.
They do not measure the number of commands in a full workflow.
The driver also reports the database system, server address and port.
Before enabling any export, keep only approved pool names and discard the other labels.
No exporter is configured here.

## HTTP Metrics

Both API processes expose the `Catalog.Http` meter. Subscribe to `catalog.http.requests` for counts and `catalog.http.duration` for elapsed seconds. No exporter or storage is configured. The measurements use four labels.

| Label | Meaning |
| --- | --- |
| `service` | `catalog` or `accounts` |
| `operation` | A fixed action such as `products`, `password` or `google_callback`. Unclassified requests use `other`. |
| `status` | Application response code from 100 to 599, or zero if unavailable |
| `state` | `complete`, `cancelled`, `timeout` or `faulted` |

Read the status and state together. An interruption before headers start records zero. An empty success keeps the code selected by the application. A handled error can finish as `503 complete`. A stream that fails after its 200 headers keeps 200 and records the final state.

Timing ends when the application returns or throws. It cannot confirm delivery to the client. Requests rejected by Kestrel before the application runs are outside this meter.

These labels exclude request paths, query values, account identifiers, credentials, headers, bodies and exception details. The built-in ASP.NET Core metrics have a separate set of labels. Review the instruments and labels before configuring an exporter.

## Verification

Run the catalog checks and PostgreSQL integration tests from the root. The PostgreSQL tests use the original photo files locally and do not download them.

```powershell
dotnet restore tests/Checks.csproj --locked-mode -m:1
dotnet restore tests/postgres/PostgresTests.csproj --locked-mode -m:1
dotnet build tests/Checks.csproj --no-restore -m:1 -p:UseSharedCompilation=false
dotnet build tests/postgres/PostgresTests.csproj --no-restore -m:1 -p:UseSharedCompilation=false
dotnet tests/bin/Debug/net10.0/Checks.dll --photos
dotnet tests/postgres/bin/Debug/net10.0/PostgresTests.dll -noColor -reporter verbose
```

## Known Limitations

PostgreSQL selects [catalog pages and filter options](services/public-api/README.md#database-reads). Broad searches can still scan many candidates. See [operation summaries](worker/README.md#operation-summaries) for queue and source health.

There is no browser interface. A live directory entry does not establish store availability, a price, or permission to display a product photo.

The demo contains no live feed configuration. Its prices, stock, and dates are synthetic. Do not use them to make purchase decisions. The demo has no login, persistent account, or payment flow. The temporary database uses local connections without TLS. Keep the demo off the public internet.

## Troubleshooting

- If current offers disappear, restart the demo. Offers expire 30 minutes after observation, and the fixtures start one minute old.
- Each PostgreSQL demo run creates a temporary container with a random port and separate role passwords. A normal shutdown removes its data. If a forced shutdown leaves a container running, stop only the container whose ID matches the startup log.
- The demo reports PostgreSQL errors in PostgreSQL mode. Use `--demo` to request in-memory data explicitly.
