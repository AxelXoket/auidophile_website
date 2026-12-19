BEGIN;
SET LOCAL ROLE catalog_migration;

-- Read all fields at one statement timestamp, without sharing results across grants or destinations.
CREATE OR REPLACE FUNCTION read_model.slice(ids text[], target jsonb, want_history boolean)
RETURNS jsonb LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
WITH active AS NOT MATERIALIZED (
    SELECT * FROM rights.source WHERE (allowed & 1)=1 AND expires_at>statement_timestamp()
), approved AS MATERIALIZED (
    SELECT * FROM projection.verified WHERE ids IS NULL OR id=ANY(ids)
), variants AS (
    SELECT id,body AS variant FROM projection.variant WHERE ids IS NULL OR id=ANY(ids)
    UNION ALL SELECT id,variant FROM approved
), offers AS MATERIALIZED (
    SELECT l.source,l.variant_id AS id,l.observed_at,l.body
    FROM projection.listing l JOIN active a USING(source)
    WHERE l.grant_version=a.version AND l.history=want_history AND l.destination=target
      AND (NOT want_history OR (a.allowed & 2)=2) AND (ids IS NULL OR l.variant_id=ANY(ids))
    UNION ALL
    SELECT c.source,c.id,NULL::timestamptz,
        jsonb_build_object('Source',c.source,'GrantVersion',c.grant_version,'Quote',c.quote)
    FROM projection.live_claim c JOIN approved USING(id)
    WHERE NOT want_history AND c.quote->'Destination'=target
    UNION ALL
    SELECT h.source,h.id,h.observed_at,
        jsonb_build_object('Source',h.source,'GrantVersion',c.grant_version,'Quote',h.quote)
    FROM projection.price_sample h JOIN approved USING(id,variant,mpn)
    JOIN projection.live_claim c USING(id,source)
    WHERE want_history AND h.id=ANY(ids) AND h.quote->'Destination'=target AND (c.allowed & 2)=2
)
SELECT jsonb_build_object(
    'PublicationVersion',s.publication+s.refresh_version,'RightsVersion',s.rights,
    'Variants',coalesce((SELECT jsonb_agg(variant ORDER BY id) FROM variants),'[]'),
    'Grants',coalesce((SELECT jsonb_object_agg(source,jsonb_build_object(
        'Version',version,'Allowed',allowed,'ExpiresAt',expires_at)) FROM active
        WHERE source IN (SELECT source FROM offers)),'{}'),
    'Listings',CASE WHEN want_history OR target IS NULL THEN '[]'::jsonb
        ELSE coalesce((SELECT jsonb_agg(body ORDER BY source,id) FROM offers),'[]') END,
    'History',CASE WHEN want_history THEN coalesce(
        (SELECT jsonb_agg(body ORDER BY observed_at,source) FROM offers),'[]') ELSE '[]'::jsonb END
) FROM projection.checkpoint s WHERE s.fingerprint IS NOT NULL OR s.refresh_version>0
$$;

-- Only the reviewed originals for this page are resolved in a second statement.
-- A version change or loss of the exact variant invalidates the combined response.
CREATE FUNCTION read_model.photo_grants(publication_id bigint, rights_id bigint, photos jsonb)
RETURNS jsonb LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
WITH input AS (
    SELECT CASE WHEN jsonb_typeof(photos)='array' THEN photos END AS entries
), requested AS MATERIALIZED (
    SELECT p->'Variant' AS variant, p#>>'{Variant,Id}' AS id,
        'photo:'||encode(sha256(convert_to((p#>>'{Variant,Id}')||':'||(p->>'Sha256'),'UTF8')),'hex') AS source
    FROM input, jsonb_array_elements(CASE WHEN jsonb_array_length(entries) BETWEEN 1 AND 50 THEN entries END) p
    WHERE p->'Sha256'='null'::jsonb OR
        (jsonb_typeof(p->'Sha256')='string' AND p->>'Sha256' ~ '^[0-9a-f]{64}$')
), current_variants AS (
    SELECT id,body AS variant FROM projection.variant WHERE id IN (SELECT id FROM requested)
    UNION ALL
    SELECT id,variant FROM projection.verified WHERE id IN (SELECT id FROM requested)
)
SELECT coalesce((SELECT jsonb_object_agg(r.source,jsonb_build_object(
        'Version',r.version,'Allowed',r.allowed,'ExpiresAt',r.expires_at))
    FROM requested q JOIN rights.source r USING(source)
    -- Read, Store, Display, Media and Commercial. Search is additionally checked on the search route.
    WHERE (r.allowed & 241)=241 AND r.expires_at>statement_timestamp()),'{}'::jsonb)
FROM projection.checkpoint s
WHERE s.publication+s.refresh_version=publication_id AND s.rights=rights_id
    AND EXISTS (SELECT FROM requested WHERE source IS NOT NULL)
    AND (SELECT count(DISTINCT id) FROM requested)=(SELECT jsonb_array_length(entries) FROM input)
    AND NOT EXISTS (SELECT FROM requested q WHERE NOT EXISTS (
        SELECT FROM current_variants v WHERE v.id=q.id AND v.variant=q.variant))
$$;
GRANT EXECUTE ON FUNCTION read_model.photo_grants TO catalog_reader;
COMMIT;
