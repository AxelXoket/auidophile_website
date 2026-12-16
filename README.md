<h1 align="center">Audiophile</h1>
<p align="center"><strong>A headphone catalog for verified products and offers</strong></p>

---

Audiophile verifies headphone listings against manufacturer and independent sources, then publishes matching models and current offers. The local demo uses synthetic listings. The account service stores personal headphone collections separately from the public catalog.

## Features

- Browse and search verified variants. Filter by form and compare up to five products.
- Read offers by seller market, shipping destination, and currency. Offers disappear from current results when they expire.
- Show reviewed original photos with their source and license. See [Product Photos](services/ingestion/README.md#product-photos).
- Save a persistent personal collection after signing in. Free accounts can save headphones. Chat and deep research are Premium features with no processing provider connected yet.

## Architecture

```text
Approved product lists -> Collection and validation -> PostgreSQL publication -> Public catalog API
                                             Separate account service -> Personal collections
```

The [catalog worker](worker/README.md) runs separate collection, publication, and read processes. Publication checks source rights and product evidence before updating the catalog. The [account service](services/accounts/README.md) reads published variant IDs and controls access to private collections.

## Privacy and Security

The public API serves catalog data and does not handle account sessions. The account service uses HTTPS and does not store Google email addresses, profile photos, or access tokens. The local demo listens on loopback and uses test data. See the [account service instructions](services/accounts/README.md) for deployment requirements.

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

C# and .NET 10, ASP.NET Core, and PostgreSQL 18.7. The public and account APIs have separate OpenAPI 3.1 contracts.

## Repository Layout

| Directory | Purpose |
| --- | --- |
| [contracts](contracts/Catalog.cs) | Shared types and [API contracts](contracts/) |
| [database](database/001_catalog.sql) | Schemas, roles, publication, and the public read view |
| [demo](demo/Program.cs) | Local catalog entry point for synthetic data |
| [ingestion](services/ingestion/README.md) | Sample observations and review of original photos |
| [publication](services/publication/README.md) | Variant, price, sequence, and source-rights checks |
| [public-api](services/public-api/README.md) | Catalog, offers, and comparisons |
| [accounts](services/accounts/README.md) | Sessions, personal collections, and membership access |
| [worker](worker/README.md) | Collection, publication, and public API processes |
| [tests](tests/Program.cs) | Service behavior checks and integration tests |

## API Endpoints

The [catalog API guide](services/public-api/README.md) covers filters, search, product details, offers, and comparisons. See the [public contract](contracts/public-api.yaml) and [account contract](contracts/accounts-api.yaml) for request and response schemas.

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

The catalog is published as one projection and read as one document. Pagination and incremental publishing remain future work.

The demo contains no live feed configuration. Its prices, stock, and dates are synthetic. Do not use them to make purchase decisions. The demo has no login, persistent account, or payment flow. The temporary database uses local connections without TLS. Keep the demo off the public internet.

## Troubleshooting

- If current offers disappear, restart the demo. Offers expire 30 minutes after observation, and the fixtures start one minute old.
- Each PostgreSQL demo run creates a temporary container with a random port and separate role passwords. A normal shutdown removes its data. If a forced shutdown leaves a container running, stop only the container whose ID matches the startup log.
- The demo reports PostgreSQL errors in PostgreSQL mode. Use `--demo` to request in-memory data explicitly.
