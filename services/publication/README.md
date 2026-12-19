# Catalog Publication

[CatalogPublisher.Apply](CatalogPublisher.cs) processes the ordered sample feed with one writer. The checkpoint waits for a missing sequence number. If an observation already stored comes back with different content under the same sequence number, it returns a conflict. It excludes replays of sequence numbers previously rejected or removed after source rights were revoked.

A conflicting offer for the same source, variant, market, destination, currency, and observation time removes the current offer and its history entry. Replays at that time are blocked until a newer observation arrives. Source accuracy requires separate evidence.

When rights change, the publisher removes records from older grant versions. Every new read checks expiry again. Previously returned copies keep the data they contained when read. The in-memory publisher supports one writer and has no persistent storage.

The [publication checks](tests/PublicationChecks.cs) cover sequence gaps, replays, invalid prices, accessories, conflicts, expiry, and revocation. See [Verification](../../README.md#verification).

## Publication decisions

Apply [032](../../database/032_claims.sql) after 031. Use the rights role for a single product. For example, inspect the current evidence and the first page of decisions in the same snapshot.

```sql
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SELECT * FROM rights.current_claims('s12-pro', '{"Market":"DE","ShipTo":"FR","Currency":"EUR"}');
SELECT * FROM rights.claim_history('s12-pro');
COMMIT;
```

Omit the destination to exclude prices. A result includes the observation time when known, the unit where applicable, the current publication and rights versions, and the evidence still permitted for use. A live result expires no later than its earliest identity proof. Always recheck rights when reading. A review, rejection or correction can take effect sooner. Offer totals stay unknown when shipping cannot be confirmed.

Feed receipts identify a published revision. Recorded field observations alone do not prove a specification. An automatic check identifies its publication only while both original proofs still qualify. Corrections can keep the value visible with different proof. Curated models have no feed receipts. Risk labels describe the type of review, and do not grant publication rights.

The history lists up to 50 decisions, newest number first. Pass the last number as the second argument to fetch older rows. It retains decision metadata for fields, checks, text and approved device documents. It stores no document body, URL or model response. Cleanup can record a withdrawal after reads have already stopped. Earlier check decisions retain their original time and have unknown publication and rights versions. Existing feeds gain a receipt on their next published revision.

Apply [034](../../database/034_context_claims.sql) after 033 to include reviewed opinions and current notices. The local summary considers up to 120 recent observations and filters copies before grouping. It omits private contributor and original-document identifiers. A notice needs both current receipts, its exact destination and an active delivery period. A notice approval has its own ticket and does not advance the public catalog version. It has no hardware number or catalog publication number in history. Consent to receive a notice is checked separately during delivery.

## Hardware identity

Apply [033](../../database/033_hardware_identity.sql) before resuming the workers. Recheck live part numbers and call `rights.bind_hardware` with a higher revision for existing live bindings. Their original manufacturer part number was never recorded. Until then, hardware evidence and research that depends on the binding are unavailable. Existing curated bindings remain usable. A later change of part number requires a new review even if the public name and GTIN match. A price update with the same part number preserves the binding.

See the [migration test](../../tests/postgres/ClaimMigrationTests.cs) and [decision tests](../../tests/postgres/ClaimTests.cs).

## Reviewed catalog text

Apply [031](../../database/031_catalog_text.sql) after the earlier migrations. Only the rights role can publish approved plain text. Review the wording, source license, exact citation and hardware revision first. Keep personal details and private conversations out of the text. An excerpt reflects its source's view. It cannot certify a specification or change a price.

1. Bind the exact variant with `rights.bind_hardware`. Register the source and a separate field grant for each of `description`, `keywords` and `review-excerpt`. Both grants must permit reading, storage, display and commercial use. Give search permission separately at both levels to index the words.
2. Read the current ticket for the variant, language and field from `rights.text_revision`. Use null only for a slot that has never been written. Call `rights.publish_text` with the variant ID, hardware version, language, field, source, source version, field version, HTTPS citation, NFC text, lowercase SHA-256 of its UTF-8 bytes and the previous ticket. The citation host must match the field grant. The call returns the new ticket.
3. Use `rights.remove_text` with the ID, language, field and exact ticket to withdraw the entry. A withdrawn slot retains its revision and preceding ticket without a copy of the text. Recheck the latest revision after a conflict. Do not retry an old approval against a fresh ticket.

Changes to a source, field or hardware version withdraw affected entries. Natural expiry blocks new reads immediately. The expiry worker shares its 256-row cleanup budget across fields. See [search behavior](../public-api/README.md#catalog-text) and [approval tests](../../tests/postgres/CatalogTextTests.cs).

## Reference rates

[Migration 030](../../database/030_reference_rates.sql) accepts one approved source per ordered currency pair. After source review, the rights role calls `rights.allow_rates` with its exact grant revision, base currency, display currency, number of decimal places and attribution URL. Read, storage, display, history and commercial use must all be permitted.

The projection role records the direct multiplier, publication instant, exclusive validity end and SHA-256 document digest with `projection.record_rate`. A factor means display units per base unit. An exact replay returns `duplicate`. A different fact at the same instant returns `conflict` and leaves the original unchanged. There is no network rate provider configured. Do not infer a reciprocal rate, fill a market closure or extend an expired publication.

A grant revision removes the pair and its series. Natural expiry hides the rates immediately. The expiry worker deletes stored observations within its shared batch limit. Rate changes leave native price samples intact. See [API behavior](../public-api/README.md#reference-prices) and [database tests](../../tests/postgres/ExchangeTests.cs).

## Rebuild a catalog

[Migration 029](../../database/029_projection_rebuild.sql) keeps the latest normalized items for each published feed. An accepted revision replaces the previous input in the publication transaction. A rejected or queued revision cannot replace it. A withdrawal or a no-store response removes the input with the feed. Authorization excludes expired grants at read time. The existing feed cleanup removes expired rows. Earlier installations seed the input from still-authorized claims. The rebuild checks the ordered content key and the last quote digest and time before using that input.

Run [RebuildCatalogAsync](PostgresPublisher.cs) with a dedicated publication connection in a fresh transaction. Supply the rights and publication versions from the same current catalog read. For a full rebuild pass the original curated snapshot and `liveOnly: false`. Use a null snapshot for a catalog that never had a curated publication. The stored fingerprint must match the original package. A combined API response includes live offers and cannot substitute for that package. If a curated source can no longer be used, pass a null package and `liveOnly: true` to repair feed claims and field heads while leaving all curated rows untouched. Use a newly authorized publication to replace withdrawn curated offers.

The function stages separate temporary tables. It locks the checkpoint, checks both versions and the curated publication identity again, and rechecks the feed set, observation times and grants. Readers continue to use the previous committed state during the swap. Commit after success. A changed projection advances the public version once. An unchanged projection returns false. Use one call per transaction. Roll back on any failure.

| SQL state | Next step |
|---|---|
| P1002 | Read a fresh checkpoint and check the package again. |
| P1003 | Locate the exact original package and its fingerprint. |
| P1004 | Check input, quote and field records against authorized source data. |
| P1005 | Verify current rights. Do not retry with an expired grant. |

[Rebuild tests](../../tests/postgres/RebuildTests.cs) cover rollback, concurrent publication, two simultaneous repairs, expiring grants, read isolation and delivery destinations. A projection rebuild does not replace a backup. It cannot recover missing historical samples, lost timestamps for removed offers, erased evidence or lost decisions. Restore those sources from a verified backup and replay withdrawals and erasures before serving the result.

## Evidence and revisions

The [field migration](../../database/010_evidence.sql) keeps the reviewed hardware revision and source terms separate from the document supplied by the publisher. The rights role binds the exact variant with `rights.bind_hardware` and grants use of each property with `rights.set_field`. The existing source grant must also remain current. A display grant alone cannot authorize storage, indexing, summaries, embeddings or external transfer.

`PostgresPublisher.RecordFieldAsync` takes one [field event](../../contracts/Evidence.cs) at a time. Sequences start at one per product, field and source. A duplicate has no effect. Gaps, conflicting replays and older observations cannot replace the current row. Technical attributes need two agreeing documents from distinct hosts and independent roots. Measurement curves require an explicit review of the exact sequence and digest through `rights.decide_field`. A conflicting observation blocks display until resolved. The [integration tests](../../tests/postgres/EvidenceTests.cs) use synthetic evidence.

Each source or field grant revision removes the corresponding observations and reviews in the same transaction. Only sequence numbers survive to reject duplicate delivery. Expired observations disappear from reads immediately. Run the [expiry worker](../../worker/README.md#field-retention) to remove their stored content. Rebuilding current pointers requires matching rights and publication versions. Reads check the current grants and hardware. Do not load documents without a retention agreement.

Measurements from different setups remain distinct. Conflicting values under the same setup require a decision. Comparisons look for a matching setup across all published curves for each selected variant.

[PostgresPublisher](PostgresPublisher.cs) stores source rights and the catalog projection through separate database roles. Concurrent publications lock the same checkpoint. Invalid publications leave the previous projection in place. Revoked source rows may remain in the tables until the next publication. The [public view](../../database/001_catalog.sql) excludes them immediately from new requests.

## Review Documents

Apply [015](../../database/015_opinions.sql) after 014. Use a separate field grant for `expert` or `community`. Both the source and field must allow reading, storage and commercial use. A trusted collector checks the document, hashes its bytes and passes one [OpinionEvent](../../contracts/Evidence.cs) to the [worker](../../worker/README.md#review-intake). The publication role can submit a record but cannot approve it. The database checks the hardware, grant revisions, observation time, category and URL. Only canonical HTTPS paths of the form `/posts/123`, `/threads/123` or `/reviews/123` on the registered host qualify. Profile links, query strings and quoted text are excluded.

With the rights connection, inspect `rights.pending_opinion`. Confirm the source, digest, usage terms, hardware, observation date and classification against the document. Call `rights.review_opinion(key, digest, contributor_group, document_group)` using the exact pending key and digest. Use opaque UUIDs for related contributors and original documents across sources. Do not derive these from names or mail addresses. Keep uncertain matches pending or remove them with `rights.remove_opinion(key, digest)`. The same removal works after approval. The review step relies on this independent verification. A submitted digest alone cannot establish authorship or accuracy.

Public [references](../public-api/README.md#database-reads) and [private reports](../intelligence/README.md#review-evidence) recheck rights. A change to the source or field grant version removes its observations. Natural expiry hides documents before the [retention worker](../../worker/README.md#field-retention) removes them. The maximum observation age is 365 days. A shorter grant wins.

## Document Review

With [020](../../database/020_discovery.sql), the `catalog_checks` role can inspect up to 100 pending entries in expiry order. Each ticket covers one variant and one specification. Review the documents separately under the applicable licenses. Only approved HTTPS hosts with a numeric document ID under `/support/` or `/manuals/` qualify. The [search worker](../intelligence/README.md#document-discovery) does not fetch documents.

```sql
SELECT ticket, id, topic, urls, expires_at FROM projection.search_inbox();
SELECT projection.close_search($1);
```

Bind the reviewed ticket UUID to `$1`. A false result means the ticket is no longer open or has changed. Read the queue again. Closing a ticket never publishes a fact. Use the separate [evidence process](#evidence-and-revisions) to submit and verify observations.

Each ticket shows the first pending link per source in arrival order. A later link for the same source waits behind it. Closing removes only the visible links, keeps their digests to suppress repeats and issues the next ticket in the same transaction. No new search is needed. A repeated response leaves the visible ticket unchanged.

A scope can hold up to 64 reviewed and pending documents combined. The queue accepts new links in order until the remaining slots fill. A changed scope starts a new set. Permission or document changes hide stale entries, including waiting links. Grant revisions remove affected entries immediately. Expired records share the [cleanup limit](../../worker/README.md#field-retention).

## Device Compatibility

Apply [019](../../database/019_compatibility.sql) and bind the exact product and hardware revision as in [field verification](#evidence-and-revisions). Use `rights.set_field` for each licensed feature, for example `compat-anc`. Both the source and feature grants must allow reading, storage and commercial use. Public evidence also requires display rights. A grant for a technical specification or review does not cover device checks.

The [compatibility command](../../worker/README.md#device-intake) accepts observations from a trusted collector. Inspect `rights.compatibility_checks` with the separate rights connection. Compare the digest against the original document bytes. Verify the source, root, revision, URL, time, feature, outcome and every [test condition](../public-api/README.md#device-support). Reject entries with missing prerequisites, copied observations or conditional behavior the setup cannot represent.

- Use `rights.decide_compatibility(key, digest, true)` to approve one observation. An approved update to the same setup replaces that source's prior result. A pending observation cannot displace an approved result.
- When a corrected setup replaces a mistaken observation for the same product, hardware, feature and source, pass the previous key and digest as the fourth and fifth arguments. Both changes commit together. Resolve newer pending edits and existing destination results first. A separate test on another device or software version needs no replacement arguments.
- Use `rights.decide_compatibility(key, digest, false)` to discard a proposal or withdraw a published observation. Withdraw affected entries separately if a correction changes the product or feature. Check the returned boolean for every decision.

Sequence and observation time must both advance per source, variant, hardware version, feature and setup. Grant revisions remove affected records. The replay check keeps only a stream hash, sequence and observation time. Reads stop at the earlier of grant expiry and 365 days from observation. The [expiry worker](../../worker/README.md#field-retention) removes expired records in the shared cleanup batch.

## Catalog Checks

Apply [014](../../database/014_catalog_checks.sql) and use a separate login with only `catalog_checks` membership. Read pending topics through `projection.pending_checks`. The queue contains a product ID, hardware version, topic, UTC date and decision. Repeated messages cannot add votes or supply evidence.

For an open topic, provide two independently collected [FieldEvent](../../contracts/Evidence.cs) objects as one JSON array, manufacturer first. Use the property names in the contract. Pipe the array to `dotnet run --project worker --no-restore -- verify` with the checks connection in `CATALOG_DATABASE`. Input is limited to 16 KiB. No web requests or model calls are made. Only trusted collectors should have this connection. They must compute document digests from the source bytes and verify licensing before submitting the observations.

Both active feeds must identify the same variant and manufacturer code. Documents must come from independent hosts and roots, have distinct digests, be at most two days old and agree on the hardware and value. Only a missing scalar or category can be filled. A conflicting value or existing field goes to review. Neither a single document nor a failed second write publishes anything.

The command returns `published` or `review` on success. Invalid, unknown, dismissed, withdrawn and conflicting submissions return a nonzero exit. The rights role can call `rights.close_check(product, hardware_version, topic)` to dismiss a check or withdraw its exact observations. Later observations remain independent. Grant changes remove affected documents. [Database and worker tests](../../tests/postgres/CatalogReviewTests.cs) cover publication, replay, provenance, withdrawal and access.

When a grant expires, public reads hide the affected value and repeat verification returns `withdrawn` immediately. The stored decision remains unchanged until the [expiry worker](../../worker/README.md#field-retention) removes the expired observation. That transaction records one withdrawal. Later cleanup passes cannot repeat it.
