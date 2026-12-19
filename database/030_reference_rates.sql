BEGIN;
SET LOCAL ROLE catalog_migration;

-- One reviewed source per direction. A change of license removes its entire series.
CREATE TABLE rights.rate_pair (
    base_code text CHECK (base_code ~ '^[A-Z]{3}$'),
    target_code text CHECK (target_code ~ '^[A-Z]{3}$' AND target_code<>base_code),
    source text NOT NULL REFERENCES rights.source,
    grant_version bigint NOT NULL,
    digits smallint NOT NULL CHECK (digits BETWEEN 0 AND 4),
    reference_url text NOT NULL CHECK (reference_url ~ '^https://[a-z0-9.-]+/[A-Za-z0-9_./-]*$'
        AND length(reference_url)<=1024),
    PRIMARY KEY (base_code,target_code)
);
CREATE INDEX rate_source ON rights.rate_pair(source);
CREATE TABLE projection.rate (
    base_code text, target_code text,
    published_at timestamptz NOT NULL,
    valid_until timestamptz NOT NULL,
    multiplier numeric NOT NULL,
    digest text NOT NULL CHECK (digest ~ '^[a-f0-9]{64}$'),
    PRIMARY KEY (base_code,target_code,published_at),
    FOREIGN KEY (base_code,target_code) REFERENCES rights.rate_pair ON DELETE CASCADE
);

CREATE FUNCTION rights.withdraw_rates() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    DELETE FROM rights.rate_pair WHERE source=OLD.source;
    RETURN NEW;
END $$;
CREATE TRIGGER withdraw_rates AFTER UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION rights.withdraw_rates();

-- Display, history, commercial use, storage and read access are all required.
CREATE VIEW rights.active_rates AS
    SELECT p.*,s.expires_at FROM rights.rate_pair p JOIN rights.source s USING(source)
    WHERE s.version=p.grant_version AND (s.allowed & 227)=227
        AND s.expires_at>statement_timestamp() AND s.expires_at<'10000-01-01 00:00:00+00';

CREATE FUNCTION rights.allow_rates(origin text, revision bigint, native text, display text,
    places integer, attribution text) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    UPDATE projection.checkpoint SET rights=rights+1;
    INSERT INTO rights.rate_pair(base_code,target_code,source,grant_version,digits,reference_url)
    SELECT native,display,source,version,places,attribution FROM rights.source
    WHERE source=origin AND version=revision AND (allowed & 227)=227
        AND expires_at>clock_timestamp() AND expires_at<'10000-01-01 00:00:00+00';
    IF NOT FOUND THEN RAISE EXCEPTION 'Missing exchange license' USING ERRCODE='P1005'; END IF;
END $$;
GRANT EXECUTE ON FUNCTION rights.allow_rates TO catalog_rights;

CREATE FUNCTION projection.record_rate(origin text, revision bigint, native text, display text,
    published timestamptz, until_at timestamptz, factor numeric, document_hash text)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    IF NOT EXISTS (
        SELECT FROM rights.active_rates p WHERE p.source=origin AND p.grant_version=revision
            AND p.base_code=native AND p.target_code=display AND p.expires_at>clock_timestamp()
    ) THEN RETURN 'forbidden'; END IF;
    IF (published>='0001-01-01 00:00:00+00' AND published<=clock_timestamp()
        AND until_at>published AND until_at<'10000-01-01 00:00:00+00'
        AND factor>0 AND factor<=1000000 AND scale(factor)<=10
        AND document_hash ~ '^[a-f0-9]{64}$') IS NOT TRUE THEN RETURN 'invalid'; END IF;
    INSERT INTO projection.rate VALUES(native,display,published,until_at,factor,document_hash)
        ON CONFLICT DO NOTHING;
    IF FOUND THEN RETURN 'recorded'; END IF;
    IF EXISTS (SELECT FROM projection.rate WHERE base_code=native AND target_code=display
        AND published_at=published AND valid_until=until_at AND multiplier=factor AND digest=document_hash)
        THEN RETURN 'duplicate'; END IF;
    RETURN 'conflict';
END $$;
GRANT EXECUTE ON FUNCTION projection.record_rate TO catalog_projection;

-- Look up the latest publication first. A gap must not revive an older rate.
CREATE FUNCTION read_model.priced_product(product text, target jsonb, history boolean, display text)
RETURNS jsonb LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
WITH page AS MATERIALIZED (
    SELECT read_model.slice(ARRAY[product],target,history) AS payload,
           CASE WHEN history THEN 'History' ELSE 'Listings' END AS field
    WHERE product IS NOT NULL AND history IS NOT NULL AND display ~ '^[A-Z]{3}$'
), offers AS (
    -- Floor sub-microsecond ticks before casting so a future rate cannot win by rounding.
    SELECT item,position_no,CASE WHEN history THEN regexp_replace(item#>>'{Quote,ObservedAt}',
        '([.][0-9]{6})[0-9]+','\1')::timestamptz
        ELSE statement_timestamp() END AS at_time
    FROM page CROSS JOIN LATERAL jsonb_array_elements(payload->field) WITH ORDINALITY o(item,position_no)
), priced AS (
    SELECT position_no, CASE WHEN r.valid_until>at_time THEN item || jsonb_build_object('Reference',
        jsonb_build_object('FromCurrency',p.base_code,'ToCurrency',p.target_code,
            'Source',p.source,'GrantVersion',p.grant_version,'Url',p.reference_url,
            'Digits',p.digits,'ExpiresAt',p.expires_at,'ValidUntil',r.valid_until,
            'PublishedAt',r.published_at,'Multiplier',r.multiplier,'Digest',r.digest))
        ELSE item END AS body
    FROM offers LEFT JOIN rights.active_rates p
        ON p.base_code=target->>'Currency' AND p.target_code=display
    LEFT JOIN LATERAL (
        SELECT published_at,valid_until,multiplier,digest FROM projection.rate r
        WHERE r.base_code=p.base_code AND r.target_code=p.target_code
            AND r.published_at<=offers.at_time AND r.published_at<=statement_timestamp()
        ORDER BY r.published_at DESC LIMIT 1
    ) r ON true
)
SELECT jsonb_set(payload,ARRAY[field],coalesce(
    (SELECT jsonb_agg(body ORDER BY position_no) FROM priced),'[]')) FROM page
$$;
GRANT EXECUTE ON FUNCTION read_model.priced_product TO catalog_reader;

ALTER FUNCTION projection.expire_fields() RENAME TO expire_discovery;
REVOKE EXECUTE ON FUNCTION projection.expire_discovery FROM catalog_projection;
CREATE FUNCTION projection.expire_fields() RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE removed bigint; expired bigint;
BEGIN
    removed:=projection.expire_discovery();
    IF removed>=256 OR NOT EXISTS (
        SELECT FROM rights.rate_pair p JOIN rights.source s USING(source)
        WHERE s.expires_at<=statement_timestamp()
    ) THEN RETURN removed; END IF;
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    WITH stale AS (
        SELECT r.ctid FROM rights.rate_pair p JOIN rights.source s USING(source)
        JOIN projection.rate r USING(base_code,target_code)
        WHERE s.expires_at<=statement_timestamp() LIMIT 256-removed
    )
    DELETE FROM projection.rate r USING stale x WHERE r.ctid=x.ctid;
    GET DIAGNOSTICS expired=ROW_COUNT;
    RETURN removed+expired;
END $$;
GRANT EXECUTE ON FUNCTION projection.expire_fields TO catalog_projection;
COMMIT;
