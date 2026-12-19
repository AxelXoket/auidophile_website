BEGIN;
SET LOCAL ROLE catalog_migration;

-- Decision metadata can outlive a license. Never store document content or a URL here.
CREATE TABLE projection.claim_decision (
    number bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    id text NOT NULL, topic text NOT NULL, kind text NOT NULL, state text NOT NULL,
    hardware bigint NOT NULL, source text, evidence_no bigint, ticket uuid, locale text,
    decided_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    publication bigint, policy bigint, pending xid8
);
CREATE INDEX claim_timeline ON projection.claim_decision(id,number DESC);
CREATE INDEX pending_decisions ON projection.claim_decision(pending) WHERE pending IS NOT NULL;
CREATE INDEX decision_document ON projection.claim_decision(id,topic,source,evidence_no,number DESC)
    WHERE evidence_no IS NOT NULL;
CREATE INDEX decision_ticket ON projection.claim_decision(ticket) WHERE ticket IS NOT NULL;

-- Older check rows have a real decision time but no reliable publication checkpoint.
INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,decided_at)
SELECT id,topic,'check',decision,hardware_version,decided_at
FROM projection.check_history ORDER BY decided_at,id,topic,hardware_version,decision;

CREATE FUNCTION projection.record_decision() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE removed uuid;
BEGIN
    IF TG_TABLE_NAME='check_history' THEN
        -- A published check follows both field writes and their checkpoint increments.
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,decided_at,publication,policy)
        SELECT NEW.id,NEW.topic,'check',NEW.decision,NEW.hardware_version,NEW.decided_at,
            CASE WHEN NEW.decision='published' THEN c.publication+c.refresh_version END,c.rights
        FROM projection.checkpoint c;
    ELSIF TG_TABLE_NAME='review' THEN
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,source,evidence_no,decided_at,pending)
        SELECT NEW.id,NEW.field,'review',CASE WHEN NEW.accepted THEN 'accepted' ELSE 'rejected' END,
            e.hardware_version,NEW.source,NEW.sequence,NEW.decided_at,pg_current_xact_id()
        FROM projection.evidence e WHERE (e.id,e.field,e.source,e.sequence)=(NEW.id,NEW.field,NEW.source,NEW.sequence);
    ELSIF TG_OP='DELETE' THEN
        -- Revocation is immediate. Cleanup can run without a publication increment.
        IF TG_TABLE_NAME='editorial' THEN removed:=OLD.ticket;
        ELSE removed:=OLD.key; END IF;
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,ticket,policy)
        SELECT OLD.id,OLD.field,TG_TABLE_NAME,'withdrawn',OLD.hardware_version,removed,c.rights
        FROM projection.checkpoint c;
    ELSIF TG_TABLE_NAME='editorial' THEN
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,source,ticket,locale,decided_at,pending)
        VALUES(NEW.id,NEW.field,'editorial','accepted',NEW.hardware_version,NEW.source,NEW.ticket,NEW.lang,
            NEW.reviewed_at,pg_current_xact_id());
    ELSIF TG_TABLE_NAME='compatibility' THEN
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,source,ticket,pending)
        VALUES(NEW.id,NEW.field,'compatibility','accepted',NEW.hardware_version,NEW.source,NEW.key,pg_current_xact_id());
    ELSE
        INSERT INTO projection.claim_decision(id,topic,kind,state,hardware,source,evidence_no,pending)
        VALUES(NEW.id,NEW.field,'field','recorded',NEW.hardware_version,NEW.source,NEW.sequence,pg_current_xact_id());
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER claim_check AFTER INSERT ON projection.check_history
    FOR EACH ROW EXECUTE FUNCTION projection.record_decision();
CREATE TRIGGER claim_record AFTER INSERT ON projection.evidence
    FOR EACH ROW EXECUTE FUNCTION projection.record_decision();
CREATE TRIGGER claim_review AFTER INSERT ON projection.review
    FOR EACH ROW EXECUTE FUNCTION projection.record_decision();
CREATE TRIGGER claim_reversal AFTER UPDATE OF accepted ON projection.review
    FOR EACH ROW WHEN (NEW.accepted<>OLD.accepted) EXECUTE FUNCTION projection.record_decision();
CREATE TRIGGER claim_device AFTER UPDATE OF approved ON projection.compatibility
    FOR EACH ROW WHEN (NEW.approved AND NOT OLD.approved) EXECUTE FUNCTION projection.record_decision();
CREATE TRIGGER claim_device_removed AFTER DELETE ON projection.compatibility
    FOR EACH ROW WHEN (OLD.approved) EXECUTE FUNCTION projection.record_decision();
CREATE TRIGGER claim_text AFTER INSERT OR UPDATE OR DELETE ON projection.editorial
    FOR EACH ROW EXECUTE FUNCTION projection.record_decision();

-- Bind only writes in this transaction to the first successful increment that follows them.
CREATE FUNCTION projection.finish_decisions() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    UPDATE projection.claim_decision SET pending=NULL,publication=NEW.publication+NEW.refresh_version,policy=NEW.rights
    WHERE pending=pg_current_xact_id();
    RETURN NULL;
END $$;
CREATE TRIGGER finish_decisions AFTER UPDATE OF refresh_version ON projection.checkpoint
    FOR EACH ROW WHEN (NEW.refresh_version>OLD.refresh_version) EXECUTE FUNCTION projection.finish_decisions();

CREATE FUNCTION rights.claim_history(product text, before_number bigint DEFAULT NULL)
RETURNS TABLE(number bigint, topic text, kind text, state text, hardware bigint, ticket uuid,
    locale text, decided_at timestamptz, publication bigint, policy bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT d.number,d.topic,d.kind,d.state,d.hardware,d.ticket,d.locale,d.decided_at,d.publication,d.policy
    FROM projection.claim_decision d
    WHERE d.id=product AND d.pending IS NULL AND (before_number IS NULL OR d.number<before_number)
    ORDER BY d.number DESC LIMIT 50
$$;

-- A feed event is consumed after its checkpoint changes. Keep one receipt per source revision.
CREATE TABLE projection.feed_receipt (
    source text REFERENCES ingestion.feed ON DELETE CASCADE,
    grant_version bigint NOT NULL, revision bigint NOT NULL, event_id uuid UNIQUE NOT NULL,
    publication bigint NOT NULL, policy bigint NOT NULL, decided_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (source,grant_version,revision)
);
CREATE FUNCTION projection.feed_decided() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    INSERT INTO projection.feed_receipt(source,grant_version,revision,event_id,publication,policy)
    SELECT OLD.source,OLD.grant_version,OLD.revision,OLD.event_id,c.publication+c.refresh_version,c.rights
    FROM ingestion.feed f CROSS JOIN projection.checkpoint c
    WHERE f.source=OLD.source AND f.published=OLD.revision AND f.grant_version=OLD.grant_version
        AND f.status='published' AND f.digest=OLD.document->>'Digest'
    ON CONFLICT (source,grant_version,revision) DO NOTHING;
    RETURN NULL;
END $$;
CREATE TRIGGER claim_feed AFTER DELETE ON ingestion.outbox
    FOR EACH ROW EXECUTE FUNCTION projection.feed_decided();

-- Build evidence from the same authorized sources as public reads, never from historical payloads.
CREATE FUNCTION rights.current_claims(product text, target jsonb DEFAULT NULL)
RETURNS TABLE(variant_id text, topic text, value jsonb, unit text, evidence jsonb, risk text,
    observed_at timestamptz,valid_until timestamptz,publication bigint,policy bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
WITH feed AS MATERIALIZED (
    SELECT c.source,c.variant,c.quote,a.checked_at,a.grant_version,a.allowed,
        least(a.expires_at,a.checked_at+interval '2 days') AS expiry,
        jsonb_build_object('Source',c.source,'SourceVersion',c.grant_version,'Root',c.root_key,
            'Host',c.origin,'Allowed',c.allowed,'Event',r.event_id,'Revision',a.published,
            'Publication',r.publication,'Policy',r.policy,'CheckedAt',a.checked_at,
            'ExpiresAt',least(a.expires_at,a.checked_at+interval '2 days')) AS proof
    FROM projection.live_claim c JOIN projection.verified v USING(id,variant,mpn)
    JOIN ingestion.authorized a USING(source,grant_version)
    LEFT JOIN projection.feed_receipt r ON (r.source,r.grant_version,r.revision)=(a.source,a.grant_version,a.published)
    WHERE c.id=product
), checked AS MATERIALIZED (
    -- One remaining proof cannot carry the decision for an obsolete pair.
    SELECT p.id,p.field,p.hardware_version,e.body,d.publication
    FROM projection.check_proof p
    JOIN projection.current_field e USING(id,field,source,sequence,hardware_version)
    JOIN projection.catalog_check k ON (k.id,k.topic,k.hardware_version)=(p.id,p.field,p.hardware_version)
    JOIN projection.claim_decision d ON (d.id,d.topic,d.hardware)=(p.id,p.field,p.hardware_version)
    WHERE p.id=product AND k.decision='published' AND d.kind='check' AND d.state='published'
        AND e.accepted IS DISTINCT FROM false AND (e.allowed & 225)=225
    GROUP BY p.id,p.field,p.hardware_version,e.body,d.publication HAVING count(*)=2
), entries AS (
    SELECT 'identity' AS topic,f.variant AS value,NULL::text AS unit,
        jsonb_agg(f.proof ORDER BY f.source) AS evidence,'high' AS risk,
        min(f.checked_at) AS observed_at,min(f.expiry) AS valid_until
    FROM feed f GROUP BY f.variant
    UNION ALL
    SELECT 'identity',v.body,NULL,'[]'::jsonb,'curated',NULL,NULL
    FROM projection.variant v WHERE v.id=product
    UNION ALL
    SELECT 'offer',jsonb_build_object('Price',q->'Price','Destination',target,'Stock',p.stock,'Total',p.total),
        target->>'Currency',jsonb_build_array(coalesce(f.proof,jsonb_build_object('Source',s.source,
            'SourceVersion',s.version,'Allowed',s.allowed,'ExpiresAt',s.expires_at))),
        'low',p.seen,least(p.expires,p.seen+interval '30 minutes',f.expiry)
    FROM projection.current_prices(target,1,ARRAY[product]) p JOIN rights.source s USING(source)
    LEFT JOIN feed f USING(source)
    LEFT JOIN projection.listing l ON l.source=p.source AND l.variant_id=product AND l.destination=target
        AND l.observed_at=p.seen AND l.grant_version=s.version AND NOT l.history
    CROSS JOIN LATERAL (SELECT coalesce(l.body->'Quote',f.quote) AS q) x
    WHERE q IS NOT NULL AND q->'Destination'=target
    UNION ALL
    SELECT doc->'Value'->>'Kind',doc->'Value',doc->'Value'->>'Unit',details.proofs,'high',details.seen,details.expiry
    FROM projection.verified_fields(ARRAY[product],33) doc
    CROSS JOIN LATERAL (
        SELECT jsonb_agg(proof||jsonb_build_object('Sequence',e.sequence,'Root',e.root_key,
            'Allowed',e.allowed,'Decision',d.number,'Publication',d.publication,
            'CheckPublication',verified.publication,'ReviewedAt',r.decided_at) ORDER BY e.source) AS proofs,
            min(e.observed_at) AS seen,min(e.expires_at) AS expiry
        FROM jsonb_array_elements(doc->'Proofs') proof
        JOIN projection.current_field e ON e.id=product AND e.field=doc->'Value'->>'Kind'
            AND e.source=proof->>'Source' AND e.digest=proof->>'Digest' AND e.body=doc->'Value'
        LEFT JOIN projection.review r USING(id,field,source,sequence)
        LEFT JOIN projection.check_proof p USING(id,field,source,sequence,hardware_version)
        LEFT JOIN checked verified ON (verified.id,verified.field,verified.hardware_version,verified.body)
            =(p.id,p.field,p.hardware_version,e.body)
        LEFT JOIN LATERAL (
            SELECT b.number,b.publication FROM projection.claim_decision b
            WHERE (b.id,b.topic,b.source,b.evidence_no)=(e.id,e.field,e.source,e.sequence)
                AND b.hardware=e.hardware_version AND b.kind IN ('field','review') AND b.pending IS NULL
            ORDER BY b.number DESC LIMIT 1
        ) d ON true
    ) details
    WHERE jsonb_array_length(details.proofs)=jsonb_array_length(doc->'Proofs')
    UNION ALL
    SELECT e.field,jsonb_build_object('Text',e.body,'Lang',e.lang),NULL,
        jsonb_build_array(jsonb_build_object('Source',e.source,'SourceVersion',a.source_version,
            'FieldVersion',e.field_version,'Ticket',e.ticket,'Digest',e.digest,'Url',e.url,
            'Root',a.root_key,'License',a.license,'Allowed',a.allowed,'Publication',d.publication,
            'ReviewedAt',e.reviewed_at,'ExpiresAt',e.expires_at)), 'editorial',NULL,e.expires_at
    FROM projection.current_text e JOIN rights.active_field a USING(source,field)
    LEFT JOIN projection.claim_decision d ON d.ticket=e.ticket AND d.kind='editorial'
        AND d.source=e.source AND d.topic=e.field AND d.locale=e.lang
        AND d.state='accepted' AND d.id=e.id AND d.hardware=e.hardware_version AND d.pending IS NULL
    WHERE e.id=product
    UNION ALL
    SELECT 'compat-'||(item->>'Feature'),item-'Proofs',NULL,pair.proofs,'high',pair.seen,pair.expiry
    FROM jsonb_array_elements(projection.device_support(ARRAY[product])) device,
        LATERAL jsonb_array_elements(device->'Results') item
    CROSS JOIN LATERAL (
        SELECT jsonb_agg(proof||jsonb_build_object('Ticket',e.key,'Sequence',e.sequence,
            'Root',e.root_key,'Allowed',e.allowed,'Publication',d.publication) ORDER BY e.source) AS proofs,
            min(e.observed_at) AS seen,min(e.expires_at) AS expiry
        FROM jsonb_array_elements(item->'Proofs') proof
        JOIN projection.current_compatibility e ON e.id=product AND e.source=proof->>'Source'
            AND e.field='compat-'||(item->>'Feature') AND e.digest=proof->>'Digest' AND e.approved
            AND e.setup=item->'Setup' AND e.supported=(item->>'Supported')::boolean
        LEFT JOIN projection.claim_decision d ON d.ticket=e.key AND d.kind='compatibility'
            AND d.source=e.source AND d.topic=e.field
            AND d.state='accepted' AND d.hardware=e.hardware_version AND d.id=e.id AND d.pending IS NULL
    ) pair WHERE jsonb_array_length(pair.proofs)=2
)
SELECT product,e.topic,e.value,e.unit,e.evidence,e.risk,e.observed_at,
    least(e.valid_until,(SELECT min(expiry) FROM feed)),s.publication+s.refresh_version,s.rights
FROM entries e CROSS JOIN projection.checkpoint s ORDER BY e.topic,e.evidence->0->>'Source'
$$;
GRANT EXECUTE ON FUNCTION rights.current_claims,rights.claim_history TO catalog_rights;
COMMIT;
