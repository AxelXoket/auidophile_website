BEGIN;
SET LOCAL ROLE catalog_migration;

-- Keep one normalized input per published feed, under the same withdrawal rules.
CREATE TABLE ingestion.current_input (
    source text PRIMARY KEY REFERENCES ingestion.feed ON DELETE CASCADE,
    grant_version bigint NOT NULL, revision bigint NOT NULL,
    items jsonb NOT NULL CHECK (jsonb_array_length(items) BETWEEN 1 AND 2000)
);

CREATE FUNCTION ingestion.remember_publication() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    INSERT INTO ingestion.current_input
    SELECT NEW.source, NEW.grant_version, NEW.published, e.document->'Items'
    FROM ingestion.outbox e WHERE e.source=NEW.source AND e.revision=NEW.published
        AND e.grant_version=NEW.grant_version
    ON CONFLICT (source) DO UPDATE SET revision=excluded.revision,
        grant_version=excluded.grant_version, items=excluded.items;
    IF NOT FOUND THEN RAISE EXCEPTION 'Missing feed input' USING ERRCODE='P1004'; END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER remember_feed AFTER UPDATE OF published ON ingestion.feed
    FOR EACH ROW WHEN (OLD.published<>NEW.published) EXECUTE FUNCTION ingestion.remember_publication();

-- Earlier events were consumed. Only seed from licensed rows. A rebuild still checks
-- each content key and the full quote digest, including the observation time.
INSERT INTO ingestion.current_input
SELECT f.source,f.grant_version,f.published,
       jsonb_agg(jsonb_build_object('Variant',c.variant,'Mpn',c.mpn,'Quote',c.quote) ORDER BY c.id)
FROM ingestion.authorized f JOIN projection.claim c USING(source)
WHERE f.published>0 AND f.expires_at>clock_timestamp()
GROUP BY f.source,f.grant_version,f.published;

CREATE VIEW ingestion.rebuild_sources AS
    SELECT source,grant_version,published,content_key,checked_at,expires_at
    FROM ingestion.authorized WHERE published>0;

CREATE FUNCTION projection.rebuild_catalog(expected_rights bigint, expected_publication bigint, batch jsonb,
    live_only boolean DEFAULT false)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    state projection.checkpoint%ROWTYPE;
    changed boolean;
BEGIN
    SELECT * INTO STRICT state FROM projection.checkpoint;
    IF expected_rights IS DISTINCT FROM state.rights OR
       expected_publication IS DISTINCT FROM state.publication+state.refresh_version THEN
        RAISE EXCEPTION 'Stale catalog version' USING ERRCODE='P1002';
    END IF;
    IF live_only IS NULL OR (live_only AND batch IS NOT NULL) OR
       (NOT live_only AND (sha256(convert_to(batch::text,'UTF8')) IS DISTINCT FROM state.fingerprint
        OR (batch IS NULL AND (state.publication<>0 OR EXISTS (SELECT FROM projection.variant))))) THEN
        RAISE EXCEPTION 'Different curated input' USING ERRCODE='P1003';
    END IF;

    CREATE TEMP TABLE variant_input ON COMMIT DROP AS
        SELECT v->>'Id' AS id, v AS body FROM jsonb_array_elements(batch->'Variants') v;
    CREATE TEMP TABLE listing_input ON COMMIT DROP AS
        SELECT item->>'Source' AS source, (item->>'GrantVersion')::bigint AS grant_version,
               item#>>'{Quote,VariantId}' AS variant_id, item#>'{Quote,Destination}' AS destination,
               (item#>>'{Quote,ObservedAt}')::timestamptz AS observed_at, history,item AS body
        FROM (
            SELECT false AS history, jsonb_array_elements(batch->'Listings') AS item
            UNION ALL
            SELECT true, jsonb_array_elements(batch->'History')
        ) rows;

    CREATE TEMP TABLE feed_input ON COMMIT DROP AS TABLE ingestion.rebuild_sources;
    CREATE TEMP TABLE claim_input ON COMMIT DROP AS
        SELECT f.source, v#>>'{Variant,Id}' AS id, v->'Variant' AS variant, v->>'Mpn' AS mpn,
               nullif(v->'Quote','null') AS quote, v AS item
        FROM pg_temp.feed_input f JOIN ingestion.current_input i ON
            (i.source,i.grant_version,i.revision)=(f.source,f.grant_version,f.published)
        CROSS JOIN LATERAL jsonb_array_elements(i.items) v;
    CREATE UNIQUE INDEX ON pg_temp.claim_input (source,id);
    IF EXISTS (
        SELECT FROM pg_temp.feed_input f LEFT JOIN (
            SELECT source, sha256(convert_to(
                jsonb_agg(item #- '{Quote,ObservedAt}' ORDER BY id)::text,'UTF8')) AS digest
            FROM pg_temp.claim_input GROUP BY source
        ) c USING(source) WHERE c.digest IS NULL OR c.digest IS DISTINCT FROM f.content_key
    ) OR EXISTS (
        SELECT FROM pg_temp.claim_input c LEFT JOIN projection.last_quote q USING(source,id)
        WHERE c.quote IS NOT NULL AND (
            q.digest IS DISTINCT FROM sha256(convert_to(c.quote::text,'UTF8'))
            OR q.observed_at IS DISTINCT FROM (c.quote->>'ObservedAt')::timestamptz)
    ) THEN RAISE EXCEPTION 'Unverified feed input' USING ERRCODE='P1004'; END IF;

    -- The cursor is independent of the display index. Never fall back to an older approval.
    CREATE TEMP TABLE head_input ON COMMIT DROP AS
        SELECT e.id,e.field,e.source,max(e.sequence) AS sequence,a.expires_at
        FROM projection.evidence e JOIN rights.active_field a USING(source,field)
        WHERE e.field_version=a.version AND (a.allowed & 192)=192
        GROUP BY e.id,e.field,e.source,a.expires_at;
    IF EXISTS (
        SELECT FROM pg_temp.head_input h LEFT JOIN projection.field_cursor k USING(id,field,source)
        WHERE h.sequence IS DISTINCT FROM k.sequence
    ) THEN RAISE EXCEPTION 'Missing or inconsistent field cursor' USING ERRCODE='P1004'; END IF;

    PERFORM 1 FROM projection.checkpoint WHERE rights=expected_rights AND
        publication+refresh_version=expected_publication AND published_rights=state.published_rights
        AND fingerprint IS NOT DISTINCT FROM state.fingerprint FOR UPDATE;
    IF NOT FOUND THEN RAISE EXCEPTION 'Stale rebuild' USING ERRCODE='P1002'; END IF;
    -- A no-store removal or an unchanged document can move independently of the checkpoint.
    PERFORM 1 FROM ingestion.feed WHERE published>0 ORDER BY source FOR SHARE;
    IF EXISTS (
        (TABLE pg_temp.feed_input EXCEPT TABLE ingestion.rebuild_sources)
        UNION ALL
        (TABLE ingestion.rebuild_sources EXCEPT TABLE pg_temp.feed_input)
    ) THEN RAISE EXCEPTION 'Feed changed during rebuild' USING ERRCODE='P1002'; END IF;

    MERGE INTO projection.claim c USING pg_temp.claim_input i
        ON c.source=i.source AND c.id=i.id
        WHEN MATCHED AND (c.variant,c.mpn,c.quote) IS DISTINCT FROM (i.variant,i.mpn,i.quote)
            THEN UPDATE SET variant=i.variant,mpn=i.mpn,quote=i.quote
        WHEN NOT MATCHED THEN INSERT VALUES(i.source,i.id,i.variant,i.mpn,i.quote)
        WHEN NOT MATCHED BY SOURCE THEN DELETE;
    changed:=FOUND;

    IF batch IS NOT NULL THEN
        DELETE FROM projection.listing l WHERE NOT EXISTS (
            SELECT FROM pg_temp.listing_input i WHERE i.source=l.source AND i.variant_id=l.variant_id
                AND i.destination=l.destination AND i.observed_at=l.observed_at AND i.history=l.history
                AND i.grant_version=l.grant_version AND i.body=l.body);
        changed:=changed OR FOUND;
        MERGE INTO projection.variant v USING pg_temp.variant_input i ON v.id=i.id
            WHEN MATCHED AND v.body<>i.body THEN UPDATE SET body=i.body
            WHEN NOT MATCHED THEN INSERT(id,body) VALUES(i.id,i.body)
            WHEN NOT MATCHED BY SOURCE THEN DELETE;
        changed:=changed OR FOUND;
        INSERT INTO projection.listing TABLE pg_temp.listing_input ON CONFLICT DO NOTHING;
        changed:=changed OR FOUND;
    END IF;

    MERGE INTO projection.evidence_head h USING pg_temp.head_input i
        ON h.id=i.id AND h.field=i.field AND h.source=i.source
        WHEN MATCHED AND h.sequence<>i.sequence THEN UPDATE SET sequence=i.sequence
        WHEN NOT MATCHED THEN INSERT VALUES(i.id,i.field,i.source,i.sequence)
        WHEN NOT MATCHED BY SOURCE THEN DELETE;
    changed:=changed OR FOUND;

    IF EXISTS (SELECT FROM pg_temp.listing_input i LEFT JOIN rights.source s USING(source)
           WHERE i.grant_version IS DISTINCT FROM s.version OR (s.allowed & 1)=0
               OR (i.history AND (s.allowed & 2)=0) OR s.expires_at<=clock_timestamp())
        OR EXISTS (SELECT FROM pg_temp.feed_input WHERE expires_at<=clock_timestamp())
        OR EXISTS (SELECT FROM pg_temp.head_input WHERE expires_at<=clock_timestamp())
    THEN RAISE EXCEPTION 'Expired rebuild grant' USING ERRCODE='P1005'; END IF;
    IF changed THEN
        UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    END IF;
    RETURN changed;
END $$;
GRANT EXECUTE ON FUNCTION projection.rebuild_catalog TO catalog_projection;
COMMIT;
