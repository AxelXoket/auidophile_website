BEGIN;
SET LOCAL ROLE catalog_migration;

-- Notices are checked against two live feeds, independently of any hardware revision.
ALTER TABLE projection.claim_decision ALTER COLUMN hardware DROP NOT NULL,
    ADD CONSTRAINT decision_hardware CHECK (hardware IS NOT NULL OR kind='notice');

CREATE FUNCTION projection.record_context_decision() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_TABLE_NAME='notice' THEN
        IF TG_OP='INSERT' THEN
            INSERT INTO projection.claim_decision(id,topic,kind,state,ticket,policy)
            SELECT NEW.variant_id,NEW.topic,'notice','accepted',NEW.id,rights FROM projection.checkpoint;
        ELSE
            INSERT INTO projection.claim_decision(id,topic,kind,state,ticket,policy)
            SELECT OLD.variant_id,OLD.topic,'notice','withdrawn',OLD.id,rights FROM projection.checkpoint;
        END IF;
    ELSIF TG_OP='DELETE' THEN
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,ticket,policy)
        SELECT OLD.id,OLD.topic,'opinion','withdrawn',OLD.hardware_version,OLD.key,rights FROM projection.checkpoint;
    ELSE
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,ticket,decided_at,pending)
        VALUES(NEW.id,NEW.topic,'opinion','accepted',NEW.hardware_version,NEW.key,NEW.reviewed_at,pg_current_xact_id());
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER claim_notice AFTER INSERT OR DELETE ON alerts.notice
    FOR EACH ROW EXECUTE FUNCTION projection.record_context_decision();
CREATE TRIGGER claim_opinion AFTER UPDATE OF reviewed_at ON projection.opinion
    FOR EACH ROW WHEN (OLD.reviewed_at IS NULL AND NEW.reviewed_at IS NOT NULL)
    EXECUTE FUNCTION projection.record_context_decision();
CREATE TRIGGER claim_opinion_removed AFTER DELETE ON projection.opinion
    FOR EACH ROW WHEN (OLD.reviewed_at IS NOT NULL) EXECUTE FUNCTION projection.record_context_decision();

ALTER FUNCTION rights.current_claims(text,jsonb) RENAME TO product_claims;
REVOKE EXECUTE ON FUNCTION rights.product_claims FROM catalog_rights;
CREATE FUNCTION rights.current_claims(product text,target jsonb DEFAULT NULL)
RETURNS TABLE(variant_id text, topic text, value jsonb, unit text, evidence jsonb, risk text,
    observed_at timestamptz,valid_until timestamptz,publication bigint,policy bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
WITH catalog AS MATERIALIZED (
    SELECT * FROM rights.product_claims(product,target)
), identity AS (
    SELECT * FROM catalog WHERE topic='identity'
), views AS MATERIALIZED (
    -- Follow the same selection, deduplication and disclosure rules as a local report.
    SELECT research.opinions(product,'local') AS doc FROM identity
), context AS (
    SELECT 'opinion-'||(g->>'topic') AS topic,
        (g-'references')||jsonb_build_object('truncated',doc->'truncated') AS value,
        g->'references' AS evidence,'subjective' AS risk,(g->>'earliest')::timestamptz AS seen,
        (SELECT min((r->>'expiresAt')::timestamptz) FROM jsonb_array_elements(g->'references') r) AS expiry
    FROM views CROSS JOIN LATERAL jsonb_array_elements(doc->'groups') g
    UNION ALL
    SELECT 'notice-'||n.topic,jsonb_build_object('Ticket',n.id,'Destination',d.destination,
        'StartsAt',n.starts_at,'EndsAt',n.ends_at),
        jsonb_build_array(
            jsonb_build_object('Source',n.maker,'SourceVersion',n.maker_version,'Digest',encode(n.maker_digest,'hex'),
                'Root',m.root_key,'Allowed',m.allowed),
            jsonb_build_object('Source',n.merchant,'SourceVersion',n.merchant_version,'Digest',encode(n.merchant_digest,'hex'),
                'Root',s.root_key,'Allowed',s.allowed)),
        'high',NULL::timestamptz,least(n.ends_at,d.until_at)
    FROM alerts.notice n JOIN alerts.documents d ON d.id=n.variant_id AND d.maker=n.maker AND d.merchant=n.merchant
        AND d.maker_version=n.maker_version AND d.merchant_version=n.merchant_version
        AND d.topic=n.topic AND d.maker_digest=n.maker_digest AND d.merchant_digest=n.merchant_digest
    JOIN projection.live_claim m ON m.source=n.maker AND m.id=n.variant_id
    JOIN projection.live_claim s ON s.source=n.merchant AND s.id=n.variant_id
    WHERE n.variant_id=product AND d.destination=target
        AND n.starts_at<=statement_timestamp() AND least(n.ends_at,d.until_at)>statement_timestamp()
)
SELECT * FROM catalog
UNION ALL
SELECT product,c.topic,c.value,NULL::text,c.evidence,c.risk,c.seen,least(c.expiry,i.valid_until),
    i.publication,i.policy
FROM context c CROSS JOIN identity i
$$;
GRANT EXECUTE ON FUNCTION rights.current_claims TO catalog_rights;
COMMIT;
