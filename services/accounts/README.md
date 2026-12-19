# Accounts and Personal Collections

The [account API contract](../../contracts/accounts-api.yaml) defines account operations. Guests can use the public catalog. A first Google sign-in creates a free account. Signing in again with the same Google identity restores the same private collection. The service does not store the Google email address, profile photo, or access token. The validated provider and subject hash count as personal data.

| Operation | Guest | Free | Premium |
| --- | --- | --- | --- |
| Public catalog and temporary comparisons | Available | Available | Available |
| Add, list, and remove items in a personal collection | 401 | Available | Available |
| Export private data or remove one history item | 401 | Fresh sign-in | Fresh sign-in |
| Chat and research jobs, reports and status events | 401 | 403 | [Requires a processing policy](../intelligence/README.md) |
| Watches and in-app notifications | 401 | 403 | [Available](#watches-and-notifications) |

The service checks membership on each private operation and before each status event. If processing is disabled, new jobs return 503. Saved headphones stay in the collection after Premium expires. Deleting the account also removes research jobs and events. A separate cost record retains the job identifier and amounts for reconciliation without the account ID or question.

## Database Startup

Use one explicit database, login and host in `ACCOUNT_DATABASE`. Require `SSL Mode=VerifyFull` except on numeric loopback (`127.0.0.1` or `::1`). Invalid connection settings return exit code 2. The service sets the search path to `pg_catalog`.

Before listening, the service uses its application pool to check a writable session, direct inherited access to `catalog_account`, row security, required functions and collection permissions. It rejects elevated role flags, other role memberships, delegation and unexpected access to application data. A failed check or database timeout returns exit code 1. The startup check has an eight-second cancellation budget. It does not monitor later permission changes. Request handlers still check access on each operation.

Use a dedicated login without creation rights in any schema, including unrelated schemas. Do not grant permission to delegate access. Keep the collection policy from migration 001 intact. Startup checks the PostgreSQL 18 rendering of its read and write predicates. Recheck this contract before a database major upgrade or a policy change.

## Active Sessions

Apply [025](../../database/025_sessions.sql) before starting this version. Call `GET /api/v1/sessions?page=1` from any signed-in account. Each private page lists up to 25 active sessions, newest first. Continue while `hasMore` is true. Opening or closing a session can change later pages. Older records can have a null sign-in time and appear last. Dates outside UTC years 0001 to 9999 stop the response with 503.

The current browser is marked in the list. The optional [mobile preference](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Sec-CH-UA-Mobile) comes from the browser that completed sign-in. Missing or invalid values appear as null. This setting cannot identify a device or grant access. The list stores no raw browser headers or IP addresses.

Coordinate [025](../../database/025_sessions.sql) with the account service update. Drain old instances first. The migration restricts the older sign-in and factor functions to the new database entry points. A Google sign-in already in progress on the older service must restart. New password checks and Google redirects carry a server-issued sequence number. Signing out everywhere cancels earlier attempts for that account, even if they are still waiting for the account lock.

To sign out everywhere, send `DELETE /api/v1/sessions` with the CSRF token within five minutes of signing in. Success clears the current cookie and invalidates all server sessions, including remembered ones, and pending sign-in challenges for that account. The collection, subscription and authenticator remain intact. A new sign-in still works. Use `POST /api/v1/logout` to end only the current session.

## Chat History

Apply [024](../../database/024_chat_history.sql). Use `GET /api/v1/preferences/chat-history` to read the setting on any signed-in account. To save future assistant requests, send `PUT` to the same path with the CSRF token and `{"save":true}`. Use `{"save":false}` for temporary messages. This is the default. Changing the setting or the subscription leaves previous requests and separate research reports untouched.

Temporary requests remain available for 24 hours after submission, subject to normal access checks. Expired items are excluded from reads and exports. Each worker poll removes up to 32 expired requests that are available for cleanup. If the worker stops, physical cleanup waits for it to resume. [Removing a history item](#remove-a-history-item) describes which payment records remain.

## Remove a History Item

Apply [023](../../database/023_history.sql). Use the request ID from the [private export](#private-account-export) or the job response. Send `DELETE /api/v1/history/{id}` with the session cookie and CSRF token within five minutes of signing in. The account can be free and research processing can be disabled. A successful request returns 204. A missing, previously removed or unrelated item returns 404.

This removes one structured request, its events and report. It also stops unfinished work. A separate refresh keeps its own copy. A response already read by a client cannot be recalled. To stop work while keeping its history, use `DELETE /api/v1/research/{id}` instead.

Removing a request releases an unsent reservation. A possible charge stays open for reconciliation. The original request date in UTC determines the quota period. Each [research worker](../intelligence/README.md) poll clears up to 100 unlocked charge links from earlier months. An account-specific key hash prevents a new charge on replay until account deletion. Use a new key for an intentional new request.

## Private Account Export

The service checks earlier saved items and listening inputs before creating a page. An invalid record returns 503 without an attachment. It cannot silently disappear from the export. A budget needs a market, delivery country and currency.

Apply [022](../../database/022_export.sql). Sign in again if the current session is five minutes old. Send the session cookie and CSRF header with `POST /api/v1/export`. Start with `{"section":"collection"}`. Each JSON attachment contains up to 25 items. If `next` is a string, send it as `after` with the same section. If a cursor disappears, the service returns 409. Restart that section. Each page reflects current data, so changes during export can affect later pages.

The [contract](../../contracts/accounts-api.yaml) covers four sections for both free and Premium accounts. Use `profile` for the sign-in method, authenticator status and plan, `collection` for saved IDs, `watches` for notification settings and `requests` for structured listening inputs. The export excludes credentials, payment references, source data and report content. No raw question is stored. The service streams no data to an external provider and keeps no export file.

Use the lowercase UUID exactly as returned for watches and requests. An invalid cursor returns 422. If access expires while a page is being built, sign in again. A malformed destination, unsupported listening term or invalid field type stops the page with 503. Neither error includes an attachment.

## Payment Records

Sales are closed. Signed-in clients read `GET /api/v1/membership/sales`. Hide purchase controls when `available` is false. No price, currency, market, checkout session or payment connector is configured. This does not affect existing access, cancellation or free collections.

[Migration 037](../../database/037_payments.sql) separates the sales ledger from research costs. Each immutable price version specifies its plan, cadence through that plan, provider, sales market, currency and positive integer amount in minor units. Create a new version to change a price. The sales market is independent of catalog and shipping filters. Only an explicitly listed price can start an internal order. A price listing cannot enable browser checkout.

- Trusted enrollment associates an existing membership reference with opaque customer and subscription IDs. The adapter must map external IDs consistently within its provider namespace.
- `catalog_payments` reserves a server-issued operation for that binding and price. Exact retries return 200, new reservations 201 and conflicting reuse 409. Resolve an uncertain charge by its original operation ID before attempting another payment.
- [PaymentInbox](PaymentInbox.cs) verifies the exact message, delivery ID and time before reading a payment change or subscription snapshot. The two channels need separate keys and database roles. These are internal messages. They do not verify a payment provider's native signature. No public payment handler is registered.
- A capture records money once per transaction. Each refund has its own key. The sum cannot exceed the capture. A refund delivered first needs reconciliation after capture. Refunds alone do not decide access.
- Only `catalog_settlement` can send a verified snapshot through the new reconciliation function. It checks the transaction, currency, amount and cadence before calling migration 021. A mismatch in currency or amount records a discrepancy without granting access or issuing a refund. A newer paid period needs a fresh, unrefunded capture. Final revocation prevents reuse of orders reserved before cancellation. Closing sales does not discard earlier orders.
- A rejected first charge leaves the order pending. A separately signed snapshot can record a price difference and bind its transaction ID to this order. A transaction already assigned to another order cannot create a second record. A matching snapshot alone cannot change access while payment is pending.
- Account deletion detaches the membership reference. The ledger can record a late capture or refund for the original order. Subscription reconciliation returns 404 and cannot restore access. Retained opaque identifiers, amounts, receipts and discrepancies may still be linkable. Approve retention, access and erasure policies before connecting any provider.

The new payment path consumes a second capture only when a confirmed period extends both the paid term and any current access. An unchanged or earlier end leaves the capture available for a corrected snapshot. Migration 021 still accepts an unchanged end for a separate signed membership update.

The ledger checks the five-minute signature window after locking the purchase and again after writes that can wait on a competing transaction. If the signature expires during that wait, the changes roll back. The adapter must authenticate the original event again before signing a new delivery.

Disputes use the payment key and share its delivery IDs. The first accepted notice binds a provider and case ID to one captured transaction. A notice before capture returns 409 and can be retried after capture. The adapter must supply an authoritative case revision. Delivery order and signature time do not determine the outcome. A repeated revision must match the original stage, amount and currency.

The latest revision records a warning, opening, win, loss, withdrawal or reversal. The disputed amount and currency may differ from the capture. A dispute does not post a second refund, change the balance or change Premium access. After account deletion, late notices stay with the detached purchase. Apply the same retention review to case IDs and their revision history before enabling live sales.

[Payment tests](../../tests/postgres/PaymentTests.cs) and [dispute tests](../../tests/postgres/DisputeTests.cs) use synthetic prices and signed messages. No payment data leaves the test process and its local database.

Use the same transaction ID for later confirmation of a failed payment. A different transaction requires a new operation. The adapter must check the original outcome before retrying. The reconciliation record binds one snapshot ID to one normalized decision across accounts. It records both expected and observed minor amounts and currencies. The discrepancy view excludes matching snapshots. It contains no raw payload.

## Membership Status

The status endpoint returns 503 for legacy dates outside UTC years 0001 through 9999. These dates grant no Premium access. Sign-in and free collections remain available. The migration leaves existing records in place. A later confirmed payment can replace an invalid period.

Apply [021](../../database/021_membership.sql) before starting this account service. Use the session cookie with `GET /api/v1/membership`. The [private response](../../contracts/accounts-api.yaml) contains `plan`, `state`, `cadence` and `paidUntil`. Use `plan` for current access. An account awaiting its first payment can be `pending`. An earlier Premium grant can be `active` without a billing schedule. A scheduled cancellation (`ending`) or renewal issue (`past_due`) keeps only the confirmed paid period. Expiry and revocation block Premium operations.

The [test setup](../../tests/postgres/MembershipTests.cs) binds an account to a random reference through a privileged enrollment operation. Only the test host registers the [signed delivery handler](Membership.cs). There is no checkout or live payment connection. Keep the delivery role separate from the account service and cost reconciliation roles.

The handler checks a signature over the event ID, delivery time and exact body before parsing up to 2,048 bytes. The timestamp must be within five minutes, including after any wait for the account lock. A verified payment can grant up to 32 days for a monthly period or 367 days for a yearly period. Both limits use elapsed time in UTC. Only explicit revocation can end existing access early. The database ignores older revisions, remembers accepted event IDs and rejects conflicting reuse. Account deletion removes the reference and receipts. No card data, request body or signature is stored.

## Watches and Notifications

Apply [012](../../database/012_alerts.sql) and run the [notification worker](../../worker/README.md#in-app-notifications) using a separate database role. The account service accepts up to 100 watches per Premium member. Use the session cookie and the CSRF token from `GET /api/v1/me` for writes. Example body for `POST /api/v1/watchlist` follows.

```json
{
  "variantId": "ananda-stealth",
  "destination": { "market": "DE", "shipTo": "FR", "currency": "EUR" },
  "topic": "price",
  "maximum": 515
}
```

The first request returns 201 and an ID. Sending the same product, destination, topic, seller and alternative again returns 200 with that ID. A new maximum replaces the old threshold. A seller filter uses the source identifier. Only `price` accepts a maximum. Only `alternative` accepts a second product ID. For other topics see the [contract](../../contracts/accounts-api.yaml).

- `GET /api/v1/watchlist` lists the current account's watches. `DELETE /api/v1/watchlist/{id}` also removes the notification.
- `GET /api/v1/notifications` shows at most one current notification per watch. `PUT /api/v1/notifications/{id}/read` marks it as read. The ID changes on a new transition.
- A price watch uses the total including shipping and tax. An alternative must cost less for the same destination. Restock needs a confirmed zero followed by available stock. Missing data never counts as a deal.
- Premium expiry blocks delivery. A renewed account resumes a paused watch by saving it again. Account deletion removes the watches. Free collections remain independent of subscription status.
- A missing or replaced model hides the notification immediately. The next worker pass pauses the watch. Review both models before saving it again.

The [integration tests](../../tests/postgres/WatchTests.cs) use synthetic products, local HTTPS and PostgreSQL. No external email, push or payment provider is involved.

## Local Verification

The [root verification commands](../../README.md#verification) run the [account tests](../../tests/postgres/AccountTests.cs) over real HTTPS with a temporary PostgreSQL database. The [local identity fixture](../../tests/postgres/AccountHost.cs) issues one-time codes and signed responses. A Google connection and credentials are unnecessary for these tests.

[Access tests](../../tests/postgres/AccessTests.cs) use local mail and challenge responses. They cover delayed delivery, email verification, password sign-in, session persistence across restarts, concurrent authenticator codes, and recovery. No provider account is required.

## Standalone Service

Use a persistent PostgreSQL 18.7 database with the [ordered migrations](../../worker/README.md#processes), including [005](../../database/005_access.sql). Migration 002 stops without deleting data if old test records lack a verified account. Give the login role only `catalog_account` membership. Do not grant admin, BYPASSRLS, or schema modification privileges. The account service sees only the published variant IDs from the catalog.

Keep credentials in a secret store. Configure all instances with the same keys and HTTPS origin.

| Setting | Purpose |
| --- | --- |
| `ACCOUNT_ORIGIN`, `ACCOUNT_DATABASE` | Bare HTTPS origin without a path or query and the account connection string. Use `SSL Mode=VerifyFull` remotely. Configure Kestrel TLS separately. |
| `ACCOUNT_INDEX_KEY` | A stable, random 32-byte key encoded as Base64. Changing it breaks credential lookups and recovery codes. |
| `ACCOUNT_KEYRING`, `ACCOUNT_CERTIFICATE`, `ACCOUNT_CERTIFICATE_PASSWORD` | Existing private, shared, absolute directory outside the checkout and a PFX file with its private key and password. Back up the ring and keys separately. |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` | Optional [Google OpenID Connect](https://developers.google.com/identity/openid-connect/openid-connect) web client. Register the origin plus `/auth/google/callback`. When disabled, `GET /auth/google` returns 503 with `application/problem+json`. The unregistered callback returns 404 with an empty body. Neither response sets a cookie. |
| `RESEND_API_KEY`, `ACCOUNT_SENDER` | [Resend](https://resend.com/docs/api-reference/emails/send-email) key and verified sender for new registrations. Missing settings return 503. |
| `TURNSTILE_SITE_KEY`, `TURNSTILE_SECRET` | [Managed Turnstile](https://developers.cloudflare.com/turnstile/get-started/server-side-validation/) site and server keys. Required challenges fail closed without them. |
| `ACCOUNT_EDGE`, `RISK_NETWORKS` | Optional exact proxy IP and comma-separated risk CIDRs. The trusted proxy must overwrite `X-Client-IP` and `X-Network-Risk`. Only `clear` lowers the edge risk. |

Run the commands below from the repository root. Route public catalog traffic separately. Preserve the external HTTPS origin and Host. Keep credentials, cookies, callback queries, verification tokens, authenticator secrets, and recovery codes out of logs.

```powershell
dotnet restore services/accounts/Accounts.csproj --locked-mode
dotnet build services/accounts/Accounts.csproj --no-restore
dotnet services/accounts/bin/Debug/net10.0/Accounts.dll
```

## Request Flow

1. Call `GET /auth/session`. Keep cookies and send `csrfToken` as `X-CSRF-Token` on JSON writes. Refresh it after sign-in.
2. Send `username`, `email`, `password`, and `confirmation` to `POST /auth/register`. Use 3 to 32 ASCII username characters and a password of 15 to 256 Unicode code points. A repeated single character is invalid. The confirmation must match exactly, including spaces. Keep the entire JSON body within 16,384 bytes. A generic 202 acknowledges the request. Enter the eight-digit code in the same browser with `POST /auth/verify-email` within ten minutes. Five incorrect attempts exhaust a ticket. Successful verification creates a free account.
3. Use `POST /auth/login` with `identifier` (username or email), `password`, and optional `remember`. Alternatively, open `GET /auth/google`. For Google with persistence or CAPTCHA, submit a form to `POST /auth/google` with `__RequestVerificationToken`, optional `remember=true`, and `captcha`. Google and local credentials create separate identities. They never merge automatically.
4. On 403 with `captcha_required`, render the widget with the returned `siteKey` and `action`. Submit its token as `captcha` on the same operation. The server checks success, origin host, action, age, and reuse. Low-risk traffic proceeds automatically. A 429 requires waiting.
5. Local success returns 204. Google success redirects to `GET /api/v1/me` for membership and a write token. Either flow can instead return 202 with `next: authenticator`. Submit a code to `POST /auth/factor` within five minutes and five attempts. A client must handle this response even on the Google callback.

Password sign-in counts attempts in separate ten-minute windows for the network and the submitted username or email address. A challenge is required after five network attempts or three attempts with the same identifier. Above 60 network attempts or 20 attempts per identifier, the service returns 429 even with a challenge token. Network risk can require a challenge earlier. These limits include successful requests. Email and username windows are separate even when both refer to the same account.

## Authenticator and Collection

Call `POST /api/v1/authenticator/setup` and import the returned URI locally or render a QR code on the device. Setup issues a five-minute `enrollment` token bound to the current session. At `POST /api/v1/authenticator/confirm`, submit that token and a six-digit code before the token expires and within five minutes of sign-in. Starting setup does not refresh the sign-in window. Only successful confirmation closes other sessions for this account.

Use a standard TOTP app with SHA-1 and a 30-second period. The server allows one time step of drift and rejects reuse. Keep the eight single-use recovery codes offline. There is no password reset or authenticator replacement flow.

- `PUT /api/v1/collection/{id}` saves a published variant once. `GET /api/v1/collection` lists the saved variants. A delisted variant returns `available: false` and can still be removed with `DELETE /api/v1/collection/{id}`.
- `POST /api/v1/logout` ends the current session. `DELETE /api/v1/me` permanently deletes the account, all sessions, and the personal collection.

## Access Events

The optional .NET event source `Catalog-Access` checks for listeners when a request enters the application.
If none are active then, the request produces no access event, even with HTTP metrics enabled.
For an eligible request, listeners active at completion can receive event 1 (`Access`).
This decision applies to the source as a whole. A replacement listener can receive the final event.
Its payload has three fields, an integer `status`, a fixed `operation` name and a fixed `outcome`.
Runtime trace metadata such as time, process and activity identifiers is separate.
A listener failure can produce a runtime diagnostic (event 0) containing exception text.
Any future export must allow only event 1 from this source and its three approved fields.
Discard diagnostics and runtime metadata before export.
There is no application log file, trace collection service or remote export here.
Review the listener, access controls, trace metadata and retention before collecting events.

A Google redirect starts the flow. Registration acceptance, email verification and a pending second factor
are separate outcomes. A sign-in event requires the application to finish issuing the session cookie
and return the expected success status. This cannot confirm that the browser received or kept the cookie.
An interrupted response keeps the interruption outcome, even after headers started.
Status zero means the application ended without a usable response code.

The same source reports denied requests, rate limits, selected input errors, server failures,
authenticator confirmation, sign-out and account removal. Denials do not identify the underlying reason.
Routine reads, unknown URLs returning 404 and requests rejected before the application pipeline
are outside this event stream. It does not provide a durable account audit trail.

## Deployment Limits

Sessions expire after eight hours by default. Selecting `remember` persists a protected session for up to 30 days with no sliding extension. The cookie contains no password. PostgreSQL holds keyed username and email digests, salted password hashes, encrypted TOTP secrets, and recovery code digests.

Registration uses a bounded in-memory queue with 64 slots and four concurrent deliveries. A process restart can lose pending requests. Jobs older than 30 seconds are discarded. Watch `registration.delivery_failures` and allow a minute before retrying. The provider receives the email address and code. Challenge verification sends the response token to Cloudflare. Direct public connections without a risk list require a challenge. VPN, tunnel, and proxy coverage depends on the configured networks and trusted edge signals.

Before deployment, verify real mail delivery, Google callback, challenge rendering, key backup and restoration, session cleanup, and rate limits across instances. This repository provides the API only.
