BEGIN;
SET LOCAL ROLE catalog_migration;

-- Publication accepts the typed projection, never arbitrary supplier attributes.
CREATE FUNCTION projection.valid_item(item jsonb, endpoint text)
RETURNS boolean LANGUAGE plpgsql IMMUTABLE SET search_path = pg_catalog AS $$
DECLARE v jsonb := item->'Variant'; q jsonb := item->'Quote'; code text := v->>'Id';
BEGIN
    IF jsonb_typeof(item) IS DISTINCT FROM 'object' OR item - ARRAY['Variant','Mpn','Quote'] <> '{}'
       OR NOT (item ?& ARRAY['Variant','Mpn','Quote']) OR jsonb_typeof(v) <> 'object'
       OR v - ARRAY['Id','Brand','Model','Form'] <> '{}'
       OR EXISTS (SELECT FROM jsonb_each(v) WHERE jsonb_typeof(value) <> 'string'
                    OR length(btrim(value #>> '{}')) NOT BETWEEN 1 AND 128)
       OR jsonb_typeof(item->'Mpn') <> 'string' OR item->>'Mpn' !~ '^[A-Za-z0-9][A-Za-z0-9._/-]{0,79}$'
       OR code !~ '^gtin-[0-9]{14}$' OR code = 'gtin-00000000000000'
       OR (SELECT sum(substr(code,i+5,1)::int * CASE WHEN i%2=1 THEN 3 ELSE 1 END)
           FROM generate_series(1,14) i) % 10 <> 0
    THEN RETURN false; END IF;
    IF q = 'null' THEN RETURN true; END IF;
    RETURN jsonb_typeof(q) = 'object'
       AND q ?& ARRAY['Price','Shipping','Tax','Stock','DeliveryConfirmed','ObservedAt','Url']
       AND q - ARRAY['VariantId','Destination','Price','Shipping','Tax','Stock','DeliveryConfirmed','ObservedAt','Url'] = '{}'
       AND jsonb_typeof(q->'Price') = 'number'
       AND NOT EXISTS (SELECT FROM jsonb_each(q) WHERE key IN ('Price','Shipping','Tax')
           AND value <> 'null' AND (jsonb_typeof(value) <> 'number'
                OR (value #>> '{}')::numeric NOT BETWEEN 0 AND 1000000000
                OR scale((value #>> '{}')::numeric) > 4))
       AND (q->'Stock' = 'null' OR (jsonb_typeof(q->'Stock') = 'number' AND (q->>'Stock')::int >= 0))
       AND jsonb_typeof(q->'DeliveryConfirmed') = 'boolean'
       AND (q->>'ObservedAt') ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,7})?(Z|[+]00:00)$'
       AND (q->>'ObservedAt')::timestamptz >= '2000-01-01T00:00:00Z'
       AND starts_with(q->>'Url', 'https://' || split_part(endpoint,'/',3) || '/')
       AND length(q->>'Url') <= 1024 AND q->>'Url' !~ '[?#[:cntrl:]]';
END $$;

CREATE FUNCTION projection.apply_next()
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE event ingestion.outbox%ROWTYPE; job ingestion.authorized%ROWTYPE;
BEGIN
    SELECT e.* INTO event FROM ingestion.outbox e JOIN ingestion.authorized f USING (source)
    WHERE e.revision = f.published + 1 AND e.grant_version = f.grant_version AND e.schema_version = 1
    ORDER BY e.occurred_at, e.source LIMIT 1;
    IF NOT FOUND THEN RETURN 'idle'; END IF;
    -- Grant changes and publication take the same lock, never during a download.
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    SELECT a.* INTO job FROM ingestion.authorized a JOIN ingestion.outbox e USING (source)
    JOIN ingestion.feed f USING (source)
    WHERE e.event_id = event.event_id AND e.revision = a.published + 1
      AND e.grant_version = a.grant_version FOR UPDATE OF f;
    IF NOT FOUND OR job.expires_at <= clock_timestamp() THEN RETURN 'stale'; END IF;

    BEGIN
        IF EXISTS (
            SELECT FROM jsonb_array_elements(event.document->'Items') item
            LEFT JOIN projection.last_quote prior ON prior.source = event.source AND prior.id = item#>>'{Variant,Id}'
            WHERE projection.valid_item(item, job.endpoint) IS NOT TRUE
               OR NOT (item->'Variant' ?& ARRAY['Id','Brand','Model','Form'])
               OR item#>>'{Variant,Brand}' IS DISTINCT FROM job.brand
               OR item#>>'{Variant,Form}' NOT IN ('in-ear','over-ear','wireless-in-ear')
               OR item->'Quote' <> 'null' AND (
                   item#>>'{Quote,VariantId}' IS DISTINCT FROM item#>>'{Variant,Id}'
                   OR item#>'{Quote,Destination}' IS DISTINCT FROM jsonb_build_object(
                       'Market', job.market, 'ShipTo', job.ship_to, 'Currency', job.currency)
                   OR (item#>>'{Quote,ObservedAt}')::timestamptz > (event.document->>'Modified')::timestamptz
                   OR (item#>>'{Quote,Price}')::numeric <= 0
                   OR (item#>>'{Quote,ObservedAt}')::timestamptz < prior.observed_at
                   OR ((item#>>'{Quote,ObservedAt}')::timestamptz = prior.observed_at
                       AND sha256(convert_to((item->'Quote')::text,'UTF8')) <> prior.digest)
               )
        ) THEN RAISE EXCEPTION 'Invalid item' USING ERRCODE = 'P1004'; END IF;

        DELETE FROM projection.claim WHERE source = event.source;
        INSERT INTO projection.claim
        SELECT event.source, item#>>'{Variant,Id}', item->'Variant', item->>'Mpn', nullif(item->'Quote', 'null')
        FROM jsonb_array_elements(event.document->'Items') item;

        INSERT INTO projection.last_quote
        SELECT source, id, (quote->>'ObservedAt')::timestamptz, sha256(convert_to(quote::text,'UTF8'))
        FROM projection.claim WHERE source = event.source AND quote IS NOT NULL
        ON CONFLICT (source,id) DO UPDATE SET observed_at = excluded.observed_at, digest = excluded.digest;

        -- Normalize order and discard volatile timestamps and untrusted page metadata.
        UPDATE ingestion.feed SET digest = event.document->>'Digest', etag = event.etag,
            content_key = (SELECT sha256(convert_to(
                jsonb_agg(item #- '{Quote,ObservedAt}' ORDER BY item#>>'{Variant,Id}')::text, 'UTF8'))
                FROM jsonb_array_elements(event.document->'Items') item),
            modified = (event.document->>'Modified')::timestamptz, checked_at = event.occurred_at,
            published = event.revision, status = 'published'
        WHERE source = event.source;
        INSERT INTO projection.price_sample
        SELECT c.source, c.id, c.variant, c.mpn, (c.quote->>'ObservedAt')::timestamptz, c.quote
        FROM projection.live_claim c JOIN projection.verified v USING (id)
        WHERE c.quote IS NOT NULL AND (c.allowed & 2) = 2
          AND EXISTS (SELECT FROM projection.claim other WHERE other.id = c.id AND other.source = event.source)
        ON CONFLICT DO NOTHING;
        UPDATE projection.checkpoint SET refresh_version = refresh_version + 1;
    EXCEPTION WHEN integrity_constraint_violation OR data_exception OR SQLSTATE 'P1004' THEN
        UPDATE ingestion.feed SET status = 'rejected', failures = failures + 1 WHERE source = event.source;
        DELETE FROM ingestion.outbox WHERE event_id = event.event_id;
        RETURN 'rejected';
    END;
    DELETE FROM ingestion.outbox WHERE event_id = event.event_id;
    RETURN 'published';
END $$;
GRANT EXECUTE ON FUNCTION projection.apply_next TO catalog_projection;

CREATE VIEW projection.live_claim AS
SELECT c.*, a.root_key, split_part(a.endpoint, '/', 3) AS origin, a.manufacturer,
       a.content_key AS digest, a.grant_version, a.allowed
FROM projection.claim c JOIN ingestion.authorized a USING (source)
WHERE a.checked_at > statement_timestamp() - interval '2 days';

-- Independent sources must agree on the exact variant. Never replace a curated ID.
CREATE VIEW projection.verified AS
SELECT id, min(variant::text)::jsonb AS variant, min(mpn) AS mpn
FROM projection.live_claim c
WHERE NOT EXISTS (SELECT FROM projection.variant v WHERE v.id = c.id)
GROUP BY id
HAVING count(DISTINCT variant) = 1 AND count(DISTINCT mpn) = 1
    AND EXISTS (
        SELECT FROM projection.live_claim m JOIN projection.live_claim b USING (id)
        WHERE m.id = c.id AND m.manufacturer
          AND m.root_key <> b.root_key AND m.origin <> b.origin AND m.digest <> b.digest
    );

CREATE OR REPLACE VIEW read_model.variant_ids WITH (security_barrier = true) AS
SELECT id FROM projection.variant UNION ALL SELECT id FROM projection.verified;

ALTER VIEW read_model.catalog RENAME TO curated;
REVOKE SELECT ON read_model.curated FROM catalog_reader;
CREATE VIEW read_model.catalog WITH (security_barrier = true) AS
WITH approved AS MATERIALIZED (SELECT * FROM projection.verified),
offers AS (
    SELECT c.source, c.grant_version, c.quote, false AS history
    FROM projection.live_claim c JOIN approved USING (id)
    WHERE c.quote IS NOT NULL
    UNION ALL
    SELECT h.source, c.grant_version, h.quote, true
    FROM projection.price_sample h JOIN approved USING (id, variant, mpn)
    JOIN projection.live_claim c USING (id, source)
    WHERE (c.allowed & 2) = 2
), listings AS (
    SELECT jsonb_build_object('Source', source, 'GrantVersion', grant_version, 'Quote', quote) AS data, history
    FROM offers ORDER BY source, quote->>'VariantId', quote->>'ObservedAt'
)
SELECT jsonb_build_object(
    'PublicationVersion', s.publication + s.refresh_version, 'RightsVersion', s.rights,
    'Variants', coalesce(m.payload->'Variants','[]') ||
        coalesce((SELECT jsonb_agg(variant ORDER BY id) FROM approved),'[]'),
    'Grants', coalesce((SELECT jsonb_object_agg(source, jsonb_build_object(
        'Version', version, 'Allowed', allowed, 'ExpiresAt', expires_at)) FROM rights.source
        WHERE (allowed & 1) = 1 AND expires_at > statement_timestamp()), '{}'),
    'Listings', coalesce(m.payload->'Listings','[]') ||
        coalesce((SELECT jsonb_agg(data) FROM listings WHERE NOT history),'[]'),
    'History', coalesce(m.payload->'History','[]') ||
        coalesce((SELECT jsonb_agg(data) FROM listings WHERE history),'[]')
) AS payload FROM projection.checkpoint s LEFT JOIN read_model.curated m ON true
WHERE s.fingerprint IS NOT NULL OR s.refresh_version > 0;

GRANT SELECT ON read_model.catalog TO catalog_reader;
COMMIT;
