# Research jobs

The [account API](../../contracts/accounts-api.yaml) accepts Premium requests. A separate process reads jobs from PostgreSQL. The local provider can filter published variants for wireless headphones and report missing evidence. It makes no model, search, or payment requests. It cannot establish affordability or give a listening assessment.

## Run a local check

Use the [root verification commands](../../README.md#verification) to build and test the service. The [integration suite](../../tests/postgres/ResearchTests.cs) sets up temporary accounts, a local policy, and a separate worker process. For a focused run after building, use the following command.

```powershell
dotnet tests/postgres/bin/Debug/net10.0/PostgresTests.dll -noColor -reporter verbose -method Catalog.Tests.CatalogTests.ResearchProcessReadsVerifiedVariantsAndFailsClosedAfterWithdrawal
```

For a separate test database, apply the [ordered migrations](../../worker/README.md#processes). Set `RESEARCH_DATABASE` to a PostgreSQL login with only the `catalog_intelligence` role. Use `SSL Mode=VerifyFull` outside IP loopback. Keep the account and billing credentials separate.

```powershell
dotnet restore services/intelligence/Intelligence.csproj --locked-mode
dotnet build services/intelligence/Intelligence.csproj --no-restore
dotnet services/intelligence/bin/Debug/net10.0/Intelligence.dll local --once
```

A fresh database has no policy. New requests return 503 and the worker prints `idle`. The integration fixture enables the local route for synthetic accounts. Omit `--once` to poll continuously. Stop with Ctrl+C.

## Submit and resume

Use the [account session and CSRF token](../accounts/README.md). Send JSON to `POST /api/v1/assistant/messages` or `POST /api/v1/research` with a fresh random `Idempotency-Key` of 16 to 128 letters, digits, hyphens or underscores. Use the same key and body to recover a lost response. The first request returns 202, a replay returns 200, and different content under the same key returns 409. Keys are scoped to the account and operation.

```json
{"question":"Compare wireless headphones","lang":"en","variantIds":[]}
```

Include up to five distinct published variant IDs. A positive `maximum` requires a `destination` with separate `market`, `shipTo` and `currency` codes. Only recognized topics, IDs, language and filters enter the queue. Keyed digests identify the key and request. The service does not persist the original question.

Read the URL in `Location` to get job status, cost status and any current report. Append `/events` to receive status events. Save each complete event ID and send it as `Last-Event-ID` when reconnecting. A stream closes after two minutes or at a terminal event. Stop on 204. On 410, read the snapshot before resuming. Reports are never streamed. A change to catalog or rights versions hides the prior report. Use DELETE on the job URL with CSRF to cancel pending work.

## Cost and recovery

The job and reservation share one transaction. The policy sets per-operation ceilings, daily and monthly limits in UTC, and a concurrent job limit per account. Amounts are integer millionths of a US dollar. A 429 response carries a retry delay. A reservation records a budget allocation without initiating payment.

A worker holds a 90-second lease and has a 60-second provider deadline. Before dispatch, expired work can be claimed again up to three total attempts within 30 minutes. After dispatch, a lost response stops automatic delivery. Cancelling an active job can still leave an unresolved charge. The billing role can read `billing.unresolved` and call `billing.reconcile(job_id, confirmed_micros)` after independently verifying the amount. Zero releases the reservation. A second reconciliation returns false. The billing role cannot read account questions or reports.
