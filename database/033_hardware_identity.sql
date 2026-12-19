BEGIN;
SET LOCAL ROLE catalog_migration;

-- A feed may correct its part number without changing its public model or GTIN.
-- An old live binding has no recorded part. Require a new revision to attest it.
ALTER TABLE projection.hardware ADD COLUMN part_key bytea;
CREATE VIEW projection.model_identity AS
    SELECT id,body AS variant,NULL::bytea AS part_key FROM projection.variant
    UNION ALL SELECT id,variant,sha256(convert_to(mpn,'UTF8')) FROM projection.verified;

CREATE OR REPLACE VIEW projection.identity_record AS
    SELECT m.id,m.variant FROM projection.model_identity m
    JOIN projection.hardware h USING(id,variant)
    WHERE h.part_key IS NOT DISTINCT FROM m.part_key;

CREATE OR REPLACE FUNCTION rights.bind_hardware(product jsonb, version_id bigint, label text) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE part bytea;
BEGIN
    UPDATE projection.checkpoint SET rights=rights+1;
    SELECT part_key INTO part FROM projection.model_identity WHERE id=product->>'Id' AND variant=product;
    IF NOT FOUND THEN RAISE EXCEPTION 'Wrong variant' USING ERRCODE='P1004'; END IF;
    INSERT INTO projection.hardware AS old(id,variant,version,revision,part_key)
        VALUES(product->>'Id',product,version_id,label,part)
    ON CONFLICT(id) DO UPDATE SET variant=product,version=version_id,revision=label,part_key=part
        WHERE old.version<version_id;
    IF NOT FOUND THEN RAISE EXCEPTION 'Stale hardware revision' USING ERRCODE='P1001'; END IF;
END $$;

-- Both identity and field grants must allow search, summaries and transfer.
CREATE OR REPLACE FUNCTION projection.search_scope(code text, subject text) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
    WITH inputs AS MATERIALIZED (
        SELECT h.version,h.revision,h.variant,c.source,c.manufacturer,c.root_key,c.origin,c.digest,
            a.source_version,a.version AS field_version,f.published,
            least(a.expires_at,f.checked_at+interval '2 days') AS expiry
        FROM projection.hardware h JOIN projection.verified v USING(id,variant)
        JOIN projection.live_claim c USING(id,variant,mpn)
        JOIN rights.active_field a ON a.source=c.source AND a.field=subject
        JOIN ingestion.authorized f ON f.source=c.source
        WHERE h.id=code AND subject IN ('weight','driver','enclosure','impedance','sensitivity')
            AND h.part_key=sha256(convert_to(v.mpn,'UTF8'))
            AND a.root_key=c.root_key AND a.host=c.origin AND (a.allowed & c.allowed & 1509)=1509
    )
    SELECT jsonb_build_object('id',code,'topic',subject,'revision',m.revision,
        'maker',m.origin,'other',s.origin,'firstSource',m.source,'secondSource',s.source,
        'expiresAt',least(m.expiry,s.expiry),'key',research.proof(jsonb_build_array(code,subject,
            m.version,m.variant,m.source,m.source_version,m.field_version,m.published,m.digest,
            s.source,s.source_version,s.field_version,s.published,s.digest)))
    FROM inputs m JOIN inputs s ON m.manufacturer AND m.root_key<>s.root_key
        AND m.origin<>s.origin AND m.digest<>s.digest
    WHERE NOT EXISTS (SELECT FROM projection.verified_fields(ARRAY[code],485) fact
        WHERE fact#>>'{Value,Kind}'=subject)
    ORDER BY m.source,s.source LIMIT 1
$$;

-- Invalidate existing private and public reads when legacy live bindings become unavailable.
UPDATE projection.checkpoint SET rights=rights+1
WHERE EXISTS (SELECT FROM projection.hardware h
    WHERE NOT EXISTS (SELECT FROM projection.variant v WHERE v.id=h.id AND v.body=h.variant));
COMMIT;
