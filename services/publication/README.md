# Catalog Publication

[CatalogPublisher.Apply](CatalogPublisher.cs) processes the ordered sample feed with one writer. The checkpoint waits for a missing sequence number. If an observation already stored comes back with different content under the same sequence number, it returns a conflict. It excludes replays of sequence numbers previously rejected or removed after source rights were revoked.

A conflicting offer for the same source, variant, market, destination, currency, and observation time removes the current offer and its history entry. Replays at that time are blocked until a newer observation arrives. Source accuracy requires separate evidence.

When rights change, the publisher removes records from older grant versions. Every new read checks expiry again. Previously returned copies keep the data they contained when read. The in-memory publisher supports one writer and has no persistent storage.

The [publication checks](tests/PublicationChecks.cs) cover sequence gaps, replays, invalid prices, accessories, conflicts, expiry, and revocation. See [Verification](../../README.md#verification).

[PostgresPublisher](PostgresPublisher.cs) stores source rights and the catalog projection through separate database roles. Concurrent publications lock the same checkpoint. Invalid publications leave the previous projection in place. Revoked source rows may remain in the tables until the next publication. The [public view](../../database/001_catalog.sql) excludes them immediately from new requests.
