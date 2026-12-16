BEGIN;
SET LOCAL ROLE catalog_migration;

CREATE INDEX history_by_variant ON projection.price_sample(id,source,observed_at);
CREATE INDEX curated_by_variant ON projection.listing(variant_id,destination,history);
CREATE INDEX curated_current ON projection.listing(destination,variant_id) WHERE NOT history;

-- Read all fields at one statement timestamp, without sharing results across grants or destinations.
CREATE FUNCTION read_model.slice(ids text[], target jsonb, want_history boolean)
RETURNS jsonb LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
WITH active AS MATERIALIZED (
    SELECT * FROM rights.source WHERE (allowed & 1)=1 AND expires_at>statement_timestamp()
), approved AS MATERIALIZED (
    SELECT * FROM projection.verified WHERE ids IS NULL OR id=ANY(ids)
), variants AS (
    SELECT id,body AS variant FROM projection.variant WHERE ids IS NULL OR id=ANY(ids)
    UNION ALL SELECT id,variant FROM approved
), offers AS (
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
        'Version',version,'Allowed',allowed,'ExpiresAt',expires_at)) FROM active),'{}'),
    'Listings',CASE WHEN want_history OR target IS NULL THEN '[]'::jsonb
        ELSE coalesce((SELECT jsonb_agg(body ORDER BY source,id) FROM offers),'[]') END,
    'History',CASE WHEN want_history THEN coalesce(
        (SELECT jsonb_agg(body ORDER BY observed_at,source) FROM offers),'[]') ELSE '[]'::jsonb END
) FROM projection.checkpoint s WHERE s.fingerprint IS NOT NULL OR s.refresh_version>0
$$;
GRANT EXECUTE ON FUNCTION read_model.slice TO catalog_reader;
COMMIT;
