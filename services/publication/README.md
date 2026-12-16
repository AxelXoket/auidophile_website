# Catalog Publication

[CatalogPublisher.Apply](CatalogPublisher.cs) processes the ordered sample feed with one writer. The checkpoint waits for a missing sequence number. If an observation already stored comes back with different content under the same sequence number, it returns a conflict. It excludes replays of sequence numbers previously rejected or removed after source rights were revoked.

A conflicting offer for the same source, variant, market, destination, currency, and observation time removes the current offer and its history entry. Replays at that time are blocked until a newer observation arrives. Source accuracy requires separate evidence.

When rights change, the publisher removes records from older grant versions. Every new read checks expiry again. Previously returned copies keep the data they contained when read. The in-memory publisher supports one writer and has no persistent storage.

The [publication checks](tests/PublicationChecks.cs) cover sequence gaps, replays, invalid prices, accessories, conflicts, expiry, and revocation. See [Verification](../../README.md#verification).

## Evidence and revisions

The [field migration](../../database/010_evidence.sql) keeps the reviewed hardware revision and source terms separate from the document supplied by the publisher. The rights role binds the exact variant with `rights.bind_hardware` and grants use of each property with `rights.set_field`. The existing source grant must also remain current. A display grant alone cannot authorize storage, indexing, summaries, embeddings or external transfer.

`PostgresPublisher.RecordFieldAsync` takes one [field event](../../contracts/Evidence.cs) at a time. Sequences start at one per product, field and source. A duplicate has no effect. Gaps, conflicting replays and older observations cannot replace the current row. Technical attributes need two agreeing documents from distinct hosts and independent roots. Measurement curves require an explicit review of the exact sequence and digest through `rights.decide_field`. A conflicting observation blocks display until resolved. The [integration tests](../../tests/postgres/EvidenceTests.cs) use synthetic evidence.

Each source or field grant revision removes the corresponding observations and reviews in the same transaction. Only sequence numbers survive to reject duplicate delivery. Expired observations disappear from reads immediately. Run the [expiry worker](../../worker/README.md#field-retention) to remove their stored content. Rebuilding current pointers requires matching rights and publication versions. Reads check the current grants and hardware. Do not load documents without a retention agreement.

Measurements from different setups remain distinct. Conflicting values under the same setup require a decision. Comparisons look for a matching setup across all published curves for each selected variant.

[PostgresPublisher](PostgresPublisher.cs) stores source rights and the catalog projection through separate database roles. Concurrent publications lock the same checkpoint. Invalid publications leave the previous projection in place. Revoked source rows may remain in the tables until the next publication. The [public view](../../database/001_catalog.sql) excludes them immediately from new requests.
