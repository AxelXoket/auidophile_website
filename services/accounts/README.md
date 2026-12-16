# Accounts and Personal Collections

The [account API contract](../../contracts/accounts-api.yaml) defines account operations. Guests can use the public catalog. A first Google sign-in creates a free account. Signing in again with the same Google identity restores the same private collection. The service does not store the Google email address, profile photo, or access token. The validated provider and subject hash count as personal data.

| Operation | Guest | Free | Premium |
| --- | --- | --- | --- |
| Public catalog and temporary comparisons | Available | Available | Available |
| Add, list, and remove items in a personal collection | 401 | Available | Available |
| Chat, research, research stream, and price tracking | 401 | 403 | 503 |

A 503 response means processing is unavailable. The service starts no payment, research job, or notification. It checks Premium access against the database on every operation. Saved headphones remain in the collection when membership expires.

## Local Verification

The [root verification commands](../../README.md#verification) run the [account tests](../../tests/postgres/AccountTests.cs) over real HTTPS with a temporary PostgreSQL database. The [local identity fixture](../../tests/postgres/AccountHost.cs) issues one-time codes and signed responses. A Google connection and credentials are unnecessary for these tests.

## Standalone Service

Use a separate, persistent PostgreSQL 18.7 environment. Apply [001](../../database/001_catalog.sql) once, then apply [002](../../database/002_accounts.sql). The first migration creates cluster-level roles. The second stops without deleting data if old test records lack a verified account. The application role should only belong to `catalog_account`. Do not grant admin, BYPASSRLS, or schema modification privileges. The publication process populates products in the same database. The account service only sees published variant IDs.

1. Create a web client for [Google OpenID Connect](https://developers.google.com/identity/openid-connect/openid-connect). Register the bare HTTPS origin plus `/auth/google/callback` as its redirect URI. The origin must contain no path or query.
2. Set `ACCOUNT_ORIGIN`, `ACCOUNT_DATABASE`, `GOOGLE_CLIENT_ID`, and `GOOGLE_CLIENT_SECRET`. Use a secret store for the database connection string and client secret. Remote PostgreSQL requires `SSL Mode=VerifyFull`. Configure the Kestrel HTTPS certificate in the runtime environment.
3. Run the commands below from the repository root. Route catalog requests to the public service. Preserve the external HTTPS origin and Host on account requests. Keep callback queries, cookies, and request verification tokens out of logs.

```powershell
dotnet restore services/accounts/Accounts.csproj --locked-mode
dotnet build services/accounts/Accounts.csproj --no-restore
dotnet services/accounts/bin/Debug/net10.0/Accounts.dll
```

## Request Flow

- `GET /auth/google` starts sign-in. A successful callback redirects to `GET /api/v1/me`. The response includes the membership and the request verification token.
- Writes require the same session's cookies and the `X-CSRF-Token` header. The service resolves account identity and membership itself.
- `PUT /api/v1/collection/{id}` saves a published variant once. `GET /api/v1/collection` lists the saved variants. A delisted variant returns `available: false` and can still be removed with `DELETE /api/v1/collection/{id}`.
- `POST /api/v1/logout` ends the current session. `DELETE /api/v1/me` permanently deletes the account, all sessions, and the personal collection.

## Deployment Limits

The session cookie lasts at most eight hours for the single-process setup. Its keys are kept in memory. Users sign in again after a restart. The collection stays in PostgreSQL. Give account access only to the trusted database role. This service sets the session context. Before a production launch, verify the live Google callback, shared key management for multiple processes, session cleanup, rate limits, and database restoration.
