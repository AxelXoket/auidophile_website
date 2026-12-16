BEGIN;
CREATE ROLE catalog_alerts NOLOGIN;
CREATE SCHEMA alerts AUTHORIZATION catalog_migration;
SET LOCAL ROLE catalog_migration;

-- Each watch holds its latest transition. The inbox does not retain source prices or personal addresses.
CREATE TABLE alerts.watch (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    member_id uuid NOT NULL REFERENCES accounts.member ON DELETE CASCADE,
    variant_id text NOT NULL,
    identity_key bytea NOT NULL,
    destination jsonb NOT NULL,
    topic text NOT NULL CHECK (topic IN ('price','restock','alternative','launch','update','issue',
        'firmware','promotion-start','promotion-end')),
    seller text,
    alternative text,
    maximum numeric CHECK (maximum>0 AND maximum<=1000000000 AND scale(maximum)<=4),
    next_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    active boolean,
    event_id uuid UNIQUE,
    match_key bytea,
    occurred_at timestamptz,
    read_at timestamptz,
    latest_start timestamptz,
    latest_notice uuid,
    CHECK ((topic='price')=(maximum IS NOT NULL)),
    CHECK ((topic='alternative')=(alternative IS NOT NULL) AND alternative IS DISTINCT FROM variant_id),
    UNIQUE NULLS NOT DISTINCT(member_id,variant_id,destination,topic,seller,alternative)
);
CREATE INDEX pending_watches ON alerts.watch(next_at,id);
ALTER TABLE alerts.watch ENABLE ROW LEVEL SECURITY;
ALTER TABLE alerts.watch FORCE ROW LEVEL SECURITY;
CREATE POLICY watch_operations ON alerts.watch TO catalog_migration USING (true);

-- A product feed identifies the variant. A separate receipt identifies evidence for one topic.
CREATE TABLE alerts.receipt (
    source text NOT NULL REFERENCES ingestion.feed ON DELETE CASCADE,
    variant_id text NOT NULL,
    topic text NOT NULL,
    grant_version bigint NOT NULL,
    feed_digest bytea NOT NULL,
    digest bytea PRIMARY KEY CHECK (octet_length(digest)=32 AND digest<>feed_digest),
    expires_at timestamptz NOT NULL CHECK (isfinite(expires_at))
);
CREATE INDEX topic_receipts ON alerts.receipt(variant_id,topic,source);

CREATE FUNCTION projection.record_receipt(product text, kind text, source_id text, revision bigint,
    fingerprint bytea, valid_until timestamptz) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    INSERT INTO alerts.receipt
    SELECT source,id,kind,grant_version,digest,fingerprint,valid_until FROM projection.live_claim
    WHERE id=product AND source=source_id AND grant_version=revision AND (allowed & 8)=8
        AND digest<>fingerprint AND valid_until>clock_timestamp()
    ON CONFLICT DO NOTHING;
    RETURN FOUND;
END $$;
GRANT EXECUTE ON FUNCTION projection.record_receipt TO catalog_projection;

-- The rights role attests to the two references after reviewing the underlying documents.
CREATE TABLE alerts.notice (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    variant_id text NOT NULL,
    topic text NOT NULL CHECK (topic IN ('launch','update','issue','firmware','promotion-start','promotion-end')),
    maker text NOT NULL, merchant text NOT NULL,
    maker_version bigint NOT NULL, merchant_version bigint NOT NULL,
    maker_digest bytea NOT NULL REFERENCES alerts.receipt ON DELETE CASCADE,
    merchant_digest bytea NOT NULL REFERENCES alerts.receipt ON DELETE CASCADE,
    starts_at timestamptz NOT NULL, ends_at timestamptz NOT NULL,
    CHECK (starts_at<ends_at AND isfinite(starts_at) AND isfinite(ends_at)),
    UNIQUE(variant_id,topic,maker_digest,merchant_digest,starts_at)
);

CREATE VIEW alerts.documents AS
    SELECT v.id, m.source AS maker, s.source AS merchant, m.grant_version AS maker_version,
        s.grant_version AS merchant_version, a.topic, a.digest AS maker_digest, b.digest AS merchant_digest,
        jsonb_build_object('Market',f.market,'ShipTo',f.ship_to,'Currency',f.currency) AS destination,
        least(a.expires_at,b.expires_at,f.expires_at,g.expires_at,
            f.checked_at+interval '2 days',g.checked_at+interval '2 days') AS until_at
    FROM projection.verified v JOIN projection.live_claim m USING(id,variant,mpn)
    JOIN projection.live_claim s USING(id,variant,mpn)
    JOIN ingestion.authorized f ON f.source=s.source JOIN ingestion.authorized g ON g.source=m.source
    JOIN alerts.receipt a ON a.source=m.source AND a.variant_id=v.id AND a.grant_version=m.grant_version
        AND a.feed_digest=m.digest
    JOIN alerts.receipt b ON b.source=s.source AND b.variant_id=v.id AND b.grant_version=s.grant_version
        AND b.feed_digest=s.digest AND b.topic=a.topic
    WHERE m.manufacturer AND NOT s.manufacturer AND m.root_key<>s.root_key AND m.origin<>s.origin
        AND m.digest<>s.digest AND (m.allowed & 8)=8 AND (s.allowed & 8)=8;

CREATE FUNCTION rights.approve_notice(product text, kind text, manufacturer text, shop text,
    first_hash bytea, second_hash bytea, starts timestamptz, ends timestamptz) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    INSERT INTO alerts.notice(variant_id,topic,maker,merchant,maker_version,merchant_version,
        maker_digest,merchant_digest,starts_at,ends_at)
    SELECT id,kind,maker,merchant,maker_version,merchant_version,maker_digest,merchant_digest,starts,ends
    FROM alerts.documents WHERE id=product AND topic=kind AND maker=manufacturer AND merchant=shop
        AND maker_digest=first_hash AND merchant_digest=second_hash AND until_at>clock_timestamp()
        AND ends>clock_timestamp()
    ON CONFLICT DO NOTHING;
    RETURN FOUND;
END $$;
GRANT EXECUTE ON FUNCTION rights.approve_notice TO catalog_rights;

-- Bind consent to the exact models, even when a later publication reuses an ID.
CREATE FUNCTION alerts.identity_key(product text, other text) RETURNS bytea
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH products AS (
        SELECT id,body AS variant,NULL::text AS mpn FROM projection.variant
            WHERE id IN (product,other)
        UNION ALL
        SELECT id,variant,mpn FROM projection.verified WHERE id IN (product,other)
    )
    SELECT sha256(convert_to(jsonb_agg(jsonb_build_array(id,variant,mpn) ORDER BY id)::text,'UTF8'))
        FROM products HAVING count(*)=CASE WHEN other IS NULL OR other=product THEN 1 ELSE 2 END
$$;

CREATE FUNCTION alerts.save(token bytea, product text, kind text, target jsonb, seller_key text,
    other text, threshold numeric) RETURNS TABLE(code integer, saved uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid:=accounts.premium_member(token,true); prior alerts.watch%ROWTYPE; result uuid; models bytea;
BEGIN
    IF uid IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
    IF target IS NULL OR jsonb_typeof(target)<>'object' OR target-ARRAY['Market','ShipTo','Currency']<>'{}'
       OR (target->>'Market' ~ '^[A-Z]{2}$' AND target->>'ShipTo' ~ '^[A-Z]{2}$' AND
           target->>'Currency' ~ '^[A-Z]{3}$') IS NOT TRUE
       OR (seller_key IS NOT NULL AND seller_key !~ '^[a-zA-Z0-9_.-]{1,128}$')
       THEN RETURN QUERY SELECT 422,NULL::uuid; RETURN; END IF;
    SELECT * INTO prior FROM alerts.watch WHERE member_id=uid AND variant_id=product AND topic=kind
        AND destination=target AND seller IS NOT DISTINCT FROM seller_key
        AND alternative IS NOT DISTINCT FROM other FOR UPDATE;
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    models:=alerts.identity_key(product,other);
    IF accounts.premium_member(token,true) IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
    IF models IS NULL THEN RETURN QUERY SELECT 404,NULL::uuid; RETURN; END IF;
    IF prior.id IS NOT NULL THEN
        IF prior.maximum IS DISTINCT FROM threshold OR prior.next_at='infinity' OR prior.identity_key<>models THEN
            UPDATE alerts.watch SET maximum=threshold,identity_key=models,next_at=clock_timestamp(),active=NULL,event_id=NULL,
                match_key=NULL,occurred_at=NULL,read_at=NULL WHERE id=prior.id;
        END IF;
        RETURN QUERY SELECT 200,prior.id; RETURN;
    END IF;
    IF (SELECT count(*) FROM alerts.watch WHERE member_id=uid)>=100
        THEN RETURN QUERY SELECT 429,NULL::uuid; RETURN; END IF;
    INSERT INTO alerts.watch(member_id,variant_id,identity_key,topic,destination,seller,alternative,maximum)
        VALUES(uid,product,models,kind,target,seller_key,other,threshold) RETURNING id INTO result;
    RETURN QUERY SELECT 201,result;
EXCEPTION WHEN check_violation OR not_null_violation THEN RETURN QUERY SELECT 422,NULL::uuid;
END $$;

-- A missing observation cannot rearm a price crossing or prove an out-of-stock interval.
CREATE FUNCTION alerts.observe(w alerts.watch)
RETURNS TABLE(hit boolean, evidence bytea, details jsonb, starts_at timestamptz, notice_id uuid, pause boolean)
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF alerts.identity_key(w.variant_id,w.alternative) IS DISTINCT FROM w.identity_key THEN
        RETURN QUERY SELECT false,NULL::bytea,NULL::jsonb,NULL::timestamptz,NULL::uuid,true;
        RETURN;
    END IF;
    IF w.topic IN ('price','restock','alternative') THEN
        RETURN QUERY
        WITH offers AS MATERIALIZED (
            SELECT p.*,a.version FROM projection.current_prices(w.destination,233,
                ARRAY[w.variant_id,w.alternative]) p JOIN rights.source a USING(source)
            WHERE p.seen<=clock_timestamp() AND p.seen>clock_timestamp()-interval '30 minutes'
                AND p.expires>clock_timestamp() AND (w.seller IS NULL OR p.source=w.seller)
        ), best AS (
            SELECT DISTINCT ON (id) * FROM offers WHERE stock>0 AND total IS NOT NULL
            ORDER BY id,total,source
        )
        SELECT CASE WHEN b.id IS NULL THEN
                CASE WHEN EXISTS(SELECT FROM offers WHERE id=w.variant_id AND stock=0)
                    AND NOT EXISTS(SELECT FROM offers WHERE id=w.variant_id AND stock IS DISTINCT FROM 0)
                    THEN false END
            WHEN w.topic='price' THEN b.total<=w.maximum
            WHEN w.topic='restock' THEN true
            ELSE alt.total<b.total END,
            sha256(convert_to(jsonb_build_array(b.source,b.version,alt.source,alt.version)::text,'UTF8')),
            jsonb_build_object('source',b.source,'total',b.total,'observedAt',b.seen,
                'alternativeSource',alt.source,'alternativeTotal',alt.total),NULL::timestamptz,NULL::uuid,false
        FROM (SELECT 1) seed LEFT JOIN best b ON b.id=w.variant_id LEFT JOIN best alt ON alt.id=w.alternative;
    ELSE
        RETURN QUERY
        SELECT true,sha256(uuid_send(n.id)),jsonb_build_object('maker',n.maker,'source',n.merchant,
            'startsAt',n.starts_at,'endsAt',n.ends_at),n.starts_at,n.id,false
        FROM alerts.notice n JOIN alerts.documents d ON d.id=n.variant_id AND d.maker=n.maker AND d.merchant=n.merchant
            AND d.maker_version=n.maker_version AND d.merchant_version=n.merchant_version
            AND d.topic=n.topic AND d.maker_digest=n.maker_digest AND d.merchant_digest=n.merchant_digest
        WHERE n.variant_id=w.variant_id AND n.topic=w.topic AND d.destination=w.destination
            AND (w.seller IS NULL OR n.merchant=w.seller) AND d.until_at>clock_timestamp()
            AND n.starts_at<=clock_timestamp() AND n.ends_at>clock_timestamp()
        ORDER BY n.starts_at DESC,n.id DESC LIMIT 1;
    END IF;
END $$;

CREATE FUNCTION alerts.process_next() RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE w alerts.watch%ROWTYPE; current_member uuid; expiry timestamptz;
    observation record; signal boolean;
BEGIN
    -- Match the account lock order used by revocation, erasure and watch edits.
    SELECT m.id,m.premium_until INTO current_member,expiry FROM alerts.watch a
        JOIN accounts.member m ON m.id=a.member_id
        WHERE a.next_at<=statement_timestamp() AND m.premium_until>statement_timestamp()
        ORDER BY a.next_at,a.id LIMIT 1 FOR SHARE OF m SKIP LOCKED;
    IF NOT FOUND THEN RETURN 'idle'; END IF;
    SELECT * INTO w FROM alerts.watch WHERE member_id=current_member AND next_at<=statement_timestamp()
        ORDER BY next_at,id LIMIT 1 FOR UPDATE SKIP LOCKED;
    IF NOT FOUND THEN RETURN 'idle'; END IF;
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    SELECT * INTO observation FROM alerts.observe(w);
    IF expiry<=clock_timestamp() THEN RETURN 'idle'; END IF;
    signal:=observation.hit IS TRUE AND CASE
        WHEN w.topic='restock' THEN w.active IS FALSE
        WHEN w.topic IN ('price','alternative') THEN
            w.active IS DISTINCT FROM true OR w.match_key IS DISTINCT FROM observation.evidence
        ELSE w.latest_start IS NULL OR
            (observation.starts_at,observation.notice_id)>(w.latest_start,w.latest_notice) END;
    UPDATE alerts.watch SET next_at=CASE WHEN observation.pause THEN 'infinity'::timestamptz
            ELSE clock_timestamp()+interval '1 minute' END,
        active=CASE WHEN w.topic='restock' THEN observation.hit ELSE coalesce(observation.hit,w.active) END,
        latest_start=CASE WHEN signal THEN observation.starts_at ELSE w.latest_start END,
        latest_notice=CASE WHEN signal THEN observation.notice_id ELSE w.latest_notice END,
        event_id=CASE WHEN signal THEN gen_random_uuid() WHEN observation.hit IS FALSE THEN NULL ELSE w.event_id END,
        occurred_at=CASE WHEN signal THEN clock_timestamp() ELSE w.occurred_at END,
        match_key=CASE WHEN signal THEN observation.evidence ELSE w.match_key END,
        read_at=CASE WHEN signal THEN NULL ELSE w.read_at END
    WHERE id=w.id;
    RETURN CASE WHEN signal THEN 'notified' ELSE 'evaluated' END;
END $$;

CREATE FUNCTION alerts.destination_json(value jsonb) RETURNS jsonb
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
    SELECT jsonb_build_object('market',value->>'Market','shipTo',value->>'ShipTo','currency',value->>'Currency')
$$;

CREATE FUNCTION alerts.list_items(token bytea, inbox boolean) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid:=accounts.premium_member(token,false); items jsonb;
BEGIN
    IF uid IS NULL THEN RETURN NULL; END IF;
    IF inbox THEN
        SELECT jsonb_agg(jsonb_build_object('id',a.event_id,'watchId',a.id,'variantId',a.variant_id,
            'topic',a.topic,'destination',alerts.destination_json(a.destination),'alternative',a.alternative,
            'occurredAt',a.occurred_at,'read',a.read_at IS NOT NULL,'details',o.details)
            ORDER BY a.occurred_at DESC,a.event_id)
        INTO items FROM alerts.watch a CROSS JOIN LATERAL alerts.observe(a) o
        WHERE a.member_id=uid AND a.event_id IS NOT NULL AND o.hit AND a.match_key=o.evidence;
    ELSE
        SELECT jsonb_agg(jsonb_build_object('id',id,'variantId',variant_id,'topic',topic,'destination',alerts.destination_json(destination),
            'seller',seller,'alternative',alternative,'maximum',maximum,'paused',next_at='infinity') ORDER BY id)
        INTO items FROM alerts.watch WHERE member_id=uid;
    END IF;
    IF accounts.premium_member(token,false) IS NULL THEN RETURN NULL; END IF;
    RETURN coalesce(items,'[]');
END $$;

CREATE FUNCTION alerts.modify(token bytea, key uuid, mark_read boolean) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid:=accounts.premium_member(token,true); w alerts.watch%ROWTYPE;
BEGIN
    IF uid IS NULL THEN RETURN 403; END IF;
    IF mark_read THEN
        SELECT * INTO w FROM alerts.watch WHERE member_id=uid AND event_id=key FOR UPDATE;
        IF NOT FOUND OR NOT EXISTS(SELECT FROM alerts.observe(w) WHERE hit AND evidence=w.match_key)
            THEN RETURN 404; END IF;
        IF accounts.premium_member(token,true) IS NULL THEN RETURN 403; END IF;
        UPDATE alerts.watch SET read_at=coalesce(read_at,clock_timestamp()) WHERE id=w.id;
    ELSE
        PERFORM 1 FROM alerts.watch WHERE member_id=uid AND id=key FOR UPDATE;
        IF NOT FOUND THEN RETURN 404; END IF;
        IF accounts.premium_member(token,true) IS NULL THEN RETURN 403; END IF;
        DELETE FROM alerts.watch WHERE member_id=uid AND id=key;
    END IF;
    RETURN 204;
END $$;

CREATE FUNCTION alerts.pause_member() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF OLD.premium_until IS NULL OR OLD.premium_until<=clock_timestamp()
        OR NEW.premium_until IS NULL OR NEW.premium_until<=clock_timestamp() THEN
        UPDATE alerts.watch SET next_at='infinity',active=NULL,event_id=NULL,match_key=NULL,
            occurred_at=NULL,read_at=NULL WHERE member_id=NEW.id;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER pause_alerts AFTER UPDATE OF premium_until ON accounts.member
    FOR EACH ROW EXECUTE FUNCTION alerts.pause_member();
GRANT USAGE ON SCHEMA alerts TO catalog_account,catalog_alerts;
GRANT EXECUTE ON FUNCTION alerts.save,alerts.list_items,alerts.modify TO catalog_account;
GRANT EXECUTE ON FUNCTION alerts.process_next TO catalog_alerts;
COMMIT;
