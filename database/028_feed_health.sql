BEGIN;
SET LOCAL ROLE catalog_migration;

ALTER TABLE ingestion.outbox
    ADD COLUMN event_type text NOT NULL DEFAULT 'feed.snapshot' CHECK (event_type='feed.snapshot'),
    ADD COLUMN correlation_id uuid NOT NULL DEFAULT gen_random_uuid();

-- A rollback may skip a slot. No event ID, source, document or price is retained.
CREATE SEQUENCE projection.feed_slot AS smallint MAXVALUE 1024 CYCLE;
CREATE TABLE projection.feed_sample (
    slot smallint PRIMARY KEY DEFAULT nextval('projection.feed_slot'),
    accepted boolean NOT NULL,
    queue_time interval,
    receipt_time interval
);

CREATE OR REPLACE FUNCTION projection.apply_next()
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE event ingestion.outbox%ROWTYPE; job ingestion.authorized%ROWTYPE;
    started timestamptz; finished timestamptz; published_ok boolean := true;
    measured boolean;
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
    started := clock_timestamp();
    IF NOT FOUND OR job.expires_at <= started THEN RETURN 'stale'; END IF;

    BEGIN
        IF NOT isfinite(event.occurred_at) OR EXISTS (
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
            modified = (event.document->>'Modified')::timestamptz, checked_at = least(event.occurred_at, started),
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
        published_ok := false;
    END;
    DELETE FROM ingestion.outbox WHERE event_id = event.event_id;
    finished := clock_timestamp();
    measured := isfinite(event.occurred_at) AND event.occurred_at<=started AND finished>=started;
    INSERT INTO projection.feed_sample(accepted,queue_time,receipt_time)
    VALUES (published_ok, CASE WHEN measured THEN started-event.occurred_at END,
        CASE WHEN measured THEN finished-event.occurred_at END)
    ON CONFLICT (slot) DO UPDATE SET accepted=excluded.accepted,
        queue_time=excluded.queue_time, receipt_time=excluded.receipt_time;
    RETURN CASE WHEN published_ok THEN 'published' ELSE 'rejected' END;
END $$;

-- Include every pending row, including those the publisher cannot select yet.
CREATE VIEW projection.feed_health WITH (security_barrier=true) AS
WITH backlog AS (
    SELECT CASE WHEN isfinite(e.occurred_at) AND e.occurred_at<=statement_timestamp()
        THEN statement_timestamp()-e.occurred_at END AS age,
        a.source IS NULL OR e.revision<>a.published+1 OR e.grant_version<>a.grant_version
            OR e.schema_version<>1 AS blocked
    FROM ingestion.outbox e LEFT JOIN ingestion.authorized a USING(source)
), pending AS (
    SELECT count(*) AS pending, count(*) FILTER(WHERE blocked) AS blocked,
        count(*) FILTER(WHERE age>interval '15 seconds') AS overdue,
        count(*)-count(age) AS invalid_pending, max(age) AS oldest
    FROM backlog
), completed AS (
    SELECT count(*) FILTER(WHERE accepted) AS published, count(*) FILTER(WHERE NOT accepted) AS rejected,
        count(queue_time) AS samples, count(*)-count(queue_time) AS invalid_samples,
        percentile_cont(0.95) WITHIN GROUP(ORDER BY queue_time) AS queue_p95,
        percentile_cont(0.95) WITHIN GROUP(ORDER BY receipt_time) AS receipt_p95
    FROM projection.feed_sample
)
SELECT pending.*, completed.* FROM pending CROSS JOIN completed;
GRANT SELECT ON projection.feed_health TO catalog_projection;
COMMIT;
