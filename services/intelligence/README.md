# Research jobs

The [account API](../../contracts/accounts-api.yaml) accepts Premium requests. A separate process reads jobs from PostgreSQL. The local provider uses verified catalog data. It makes no external model, search or payment requests.

## Catalog Evidence

Apply migration [013](../../database/013_advice.sql) before starting the updated worker. Drain existing jobs first. Earlier reports lack an evidence fingerprint and stay hidden. The service checks the current shortlist at dispatch, completion and read time. A changed fingerprint hides the report. Resubmit with a new key to request fresh results.

Wireless and budget requirements apply before the 40-product shortlist. A budget only accepts a fresh, in-stock, confirmed offer with price, shipping and tax for the requested market, destination and currency. The cheapest eligible total wins, with product ID breaking ties. No currency conversion is implied. A match at exactly the maximum qualifies.

Request weight, driver, enclosure, sensitivity or impedance to see current findings with source links. Each scalar or category needs independent agreement and permission for search and summarization. Product details and offers are attached when reading the report. Only the account API can show a matching wireless product from the current collection. Personal collections never enter a model request.

The [evidence tests](../../tests/postgres/AdviceTests.cs) use synthetic offers, two accounts and expiring grants. No listening score, comfort rating or upgrade benefit is inferred from specifications.

## Catalog Follow-up

After [014](../../database/014_catalog_checks.sql), a completed chat about one identified product can suggest a [catalog check](../publication/README.md#catalog-checks). The [English and Turkish terms](../accounts/ListeningIntent.cs) identify a narrow set of possible changes. The queue never receives chat text, an account, a job ID or a proposed value. Checks require the product to appear in the verified response and have a bound hardware revision. Firmware, price, revision, safety and issue reports require separate review. A message cannot change an offer, publish a warning or trigger an external search.

## Review Evidence

After [015](../../database/015_opinions.sql), new deep research jobs include `choices[].opinions` in the [private response](../../contracts/accounts-api.yaml). Chat has no such section. The service assembles it from [reviewed documents](../publication/README.md#review-documents). It requires display, search and summarization rights in addition to the collection rights. An external route also requires transfer permission. Model calls receive no review text or contributor identifiers. Source removal or an evidence change hides the old report.

The service takes the latest 120 eligible observations per product. `truncated` flags a longer history. Within each topic and listening condition, a repeated source root, contributor group, original document or digest cannot cast another vote. The newest accepted observation wins. Within those 120 observations, a discarded copy cannot exclude a different older view. A burst of copies can still push older views beyond the sample limit. Each group separates expert and community reports and shows dates, hardware revision, positive, negative and mixed counts with their references. Counts describe this sample only. They cannot establish a defect rate. The [tests](../../tests/postgres/OpinionTests.cs) include conflicting views, shared roots, deletion, remote permissions and expiry.

## Decision Evidence

After [017](../../database/017_decision.sql), newly reserved deep reports include `brief.version` 1. Earlier reports and chat keep their original response shape. Refreshing an earlier report starts a new job in the current format. The question is represented by recognized topics and structured filters. Unrecognized text is discarded.

The brief lists up to 40 eligible products in catalog order. A rank from 1 to 5 points to a selection. An alternative has no rank. For explicitly requested products, the report distinguishes a wireless requirement, missing evidence, an unverified delivered total and an offer over budget. Only the last exclusion includes the authorized price that ruled it out. A missing total cannot establish stock or affordability. An offer indicates availability at observation time. No purchase or delivery is guaranteed.

Each choice keeps its technical facts and [review groups](#review-evidence). The zero-based `issueGroups` indices refer to reports of issues in those groups. They do not prove a defect. The account API adds `inCollection` only for currently saved selections when the listener reads a report. A saved product is no evidence of an upgrade.

The measurement summary takes up to three reviewed setups per kind, ordered by source and digest. It includes samples at 60, 100, 1000, 3000, 6000 and 10000 Hz only when measured at that exact frequency. Open the [product measurements](../../contracts/public-api.yaml) for full curves. `incompatibleWith` lists other selections without a matching kind, unit, setup and shared frequency in this sample. Compare only the frequencies measured in both setups. Different calibration, fit, channel or baseline prevents a direct comparison. The service infers no listening preference from these samples.

The [decision tests](../../tests/postgres/DecisionTests.cs) change prices, stock, delivery, measurements and permissions during the job. A change to the evidence blocks dispatch, invalidates the response or hides a completed report. Changing a collection never changes the model input.

## Listening Preferences

Apply [018](../../database/018_preferences.sql) before enabling the [preference fields](../../contracts/accounts-api.yaml). Drain existing jobs before updating the worker. A request can carry one rule per field. For example, to require in-ear models and prefer favorable comfort reports with silicone tips, send this body to `POST /api/v1/research` with the usual Premium session, CSRF token and idempotency key.

```json
{
  "question": "Compare the available models",
  "preferences": [
    { "field": "form", "importance": "must", "value": "in-ear" },
    { "field": "comfort", "importance": "prefer", "value": "silicone-tips" },
    { "field": "weight", "importance": "prefer", "maximumGrams": 25 }
  ]
}
```

Only a confirmed match satisfies `must`. Unknown, conflicting or incomplete evidence never qualifies. Each matching `prefer` rule counts once. Ties use the delivered price, then the variant ID. An `ignore` rule takes no value and adds no weight. The service applies these rules before selecting up to 40 candidates and returning the first five. Wireless and delivered budget limits still apply. For driver, enclosure and weight, the service requires independent agreement. The maximum weight is inclusive.

For opinions, `value` picks the exact listening condition. A match means at least one approved positive observation with no conflicting or mixed observation in that condition and no truncation. It describes the published observations. The response includes `fit` by field. Deep reports explain which requested products failed a required rule. A change to the supporting sources for an exclusion hides the report even when the outcome stays the same. A refresh keeps the active rules. No percentage or music genre predicts taste.

For catalog discovery, a required form narrows the pool before checking physical evidence. Named products keep their individual exclusion reasons. Verification groups up to 64 product IDs per batch and evaluates all sources for each ID together. The ranking includes every batch before the shortlist limit applies.

Personalized research marks each candidate with `saved` at read time. The `inCollection` list covers the selected five. For comparisons, price and wireless queries, `existingMatch` can also identify a saved alternative in the shortlist when all active preferences match. A saved product with unknown or conflicting results keeps its collection marker.

Active rules stay in the private job. Even an ordered list of product forms could disclose preferences. A new request or refresh with active rules requires the local provider. A remote-only policy returns 503 before reserving funds. No profile is saved across unrelated requests. See [preference tests](../../tests/postgres/PreferenceTests.cs).

New research and chat jobs also bind live product identities to their permitted source documents and grant versions. Losing a supporting source hides the report even when other sources still confirm the product. Earlier jobs keep their original evidence format. Refresh an earlier research report to use the new checks.

## Model Boundary

The command line starts only the local worker. The [OpenRouter adapter](OpenRouterProvider.cs) has no default region, model, approval or API key. The [protocol tests](../../tests/postgres/RouterTests.cs) use an in-memory HTTP handler. They do not establish that a real provider satisfies regional restrictions or respects a spending limit.

An external route needs a dated review of the model, complete [endpoint inventory](https://openrouter.ai/docs/guides/routing/provider-selection#targeting-specific-provider-endpoints), regional processing, schema support and retention. A provider name, base slug or ambiguous prefix cannot select a route. The reviewed slug must occur once, with no more specific endpoint below it. The response provider label cannot attest to the endpoint used.

Before activation, verify the account spending limit, key fingerprint, shared routing and the effective workspace or key [region restriction](https://openrouter.ai/docs/guides/features/sovereign-ai#enforcing-in-region-routing-with-guardrails). This adapter rejects BYOK. Any future BYOK deployment needs its own region review. Recheck the full inventory and the prompt token bound for this model and request shape whenever they change. The adapter checks a supplied review, not live account settings. No real account has been approved.

The [unit price filters](https://openrouter.ai/docs/guides/routing/provider-selection#max-price) use dollars per million input and output tokens and allow no fixed request fee. The reviewed prompt bound and 128 output tokens must fit the reservation. Neither these filters nor the reservation guarantee the final invoice.

Both independent feeds must allow summaries and transfer. Manually listed products alone do not qualify. Ordinary selection sends only numbered slots and headphone types. The model can select slots. The server resolves product IDs, totals, facts and reasons.

The adapter restricts the provider, requests strict output, disables fallback, rejects redirects and caps the response at 64 KiB. A known charge survives an invalid answer. Unconfirmed charges require reconciliation. Review [provider routing](https://openrouter.ai/docs/guides/routing/provider-selection), [retention exceptions](https://openrouter.ai/docs/guides/features/zdr), [regional coverage](https://openrouter.ai/docs/guides/features/sovereign-ai) and [usage accounting](https://openrouter.ai/docs/guides/guides/usage-accounting) before enabling any external use. A ZDR request alone does not exclude safety retention or cover external search tools.

## Document Discovery

Apply [020](../../database/020_discovery.sql) before using the updated research worker. The [search adapter](WebDiscovery.cs) is available only through the internal test constructor. The command line never runs a web search. The [tests](../../tests/postgres/DiscoveryTests.cs) use synthetic documents and a local HTTP handler.

A Premium research job can request one missing specification for one verified variant without personal preferences. The supported topics are weight, driver, enclosure, impedance and sensitivity. Two independent sources must agree on the product. Each needs current identity and field grants for display, storage, commercial use, search, summaries and transfer. The worker checks the hardware revision, document versions, hosts and remaining permission window again at dispatch. Without a search scope the ordinary selection rules still apply. A mismatched approval blocks the request.

The [web plugin](https://openrouter.ai/docs/guides/features/plugins/web-search) gets one message containing the approved brand, model and topic. No original question, account details, destination or budget enter that message. The request specifies Exa in auto mode, two approved domains and at most two results. The application checks each returned URL independently. It never follows links or uses page text as catalog evidence. The report keeps the evidence gap. See [document review](../publication/README.md#document-review).

Before any live use, verify actual query forwarding, annotation and schema support, processor retention, regional coverage and search pricing separately from model routing. Check the [Business plan and Exa conditions](https://openrouter.ai/business/eu/) for European processing. The test only observes the application request. It cannot confirm what the search processor receives.

The search fee and model token allowance must fit one reservation. [Total usage cost](https://openrouter.ai/docs/cookbook/administration/usage-accounting) already includes inference. An unknown charge or a charge above the ceiling requires reconciliation. The worker checks permissions and membership after waiting for a competing ticket. An expired permission blocks the result while preserving the charge. A late receipt for the dispatched attempt can record the first observed amount after cancellation, lease expiry or account deletion. It cannot reopen the job, publish results or settle an unresolved balance.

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

## History and Refresh

After [035](../../database/035_reassessment.sql), open `GET /api/v1/research/{id}` to check a completed research job. If the evidence changed, the original report stays hidden. A settled job with a current evidence format may return `reassessment` beside `report: null`. Show it as current evidence. It contains up to five products with live evidence under the original filters and source permissions. It omits previous recommendations, their reasons, collection matches and excluded products.

The read recomputes offers, verified specifications, reviewed observations and comparable measurement samples locally. It makes no provider request, writes no report and creates no charge. When nothing qualifies, the field is absent. Assistant messages, history lists and event streams never include this summary. See the [reassessment tests](../../tests/postgres/ReassessmentTests.cs).

Apply [016](../../database/016_library.sql) after 015. An active Premium session can call `GET /api/v1/research`. The first page holds up to 20 jobs. When `next` contains an ID, use `?before=<id>` for older entries. Only research requests appear here. Open a job through its private status URL to check the latest evidence rights. A completed job may have no readable report.

The allowance includes outstanding reservations for both chat and research. An unresolved charge counts at least its reservation, or the larger observed amount. The UTC day and month use job creation time. Slot and budget counts are a snapshot. Submission checks the limits again. A disabled policy leaves existing entries readable with a null allowance.

To refresh a completed report, confirm the current `researchCeilingMicros` as `{"ceilingMicros":100}` with the actual amount in millionths of a US dollar. Send it to `POST /api/v1/research/{id}/refresh` with CSRF and a fresh idempotency key. This starts a separate reservation and reuses only the stored filters. A retry uses the same ID, body and key. A changed price, unfinished job or reused key with different input returns 409. A refresh cannot unlock a withdrawn result. See the [library tests](../../tests/postgres/ResearchLibraryTests.cs).

## Cost and recovery

The job and reservation share one transaction. The policy sets per-operation ceilings, daily and monthly limits in UTC, and a concurrent job limit per account. Amounts are integer millionths of a US dollar. A 429 response carries a retry delay. A reservation records a budget allocation without initiating payment.

The worker and database both require a known charge between zero and the reserved amount before a valid report can be published. A missing or excessive charge leaves the job without a report and the reservation open for reconciliation. Reconciliation cannot publish a rejected report.

A worker holds a 90-second lease and has a 60-second provider deadline. Before dispatch, expired work can be claimed again up to three total attempts within 30 minutes. After dispatch, a lost response stops automatic delivery. Cancelling an active job can still leave an unresolved charge. The billing role can read `billing.unresolved` and call `billing.reconcile(job_id, confirmed_micros)` after independently verifying the amount. Zero releases the reservation. A second reconciliation returns false. The billing role cannot read account questions or reports.
