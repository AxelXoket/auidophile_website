BEGIN;
SET LOCAL ROLE catalog_migration;

ALTER TABLE rights.field_grant DROP CONSTRAINT field_grant_field_check,
    ADD CONSTRAINT field_grant_field_check CHECK (field IN ('weight','impedance','sensitivity','driver','enclosure',
        'frequency-response','isolation','distortion','community','expert',
        'compat-audio-sharing','compat-anc','compat-transparency','compat-head-tracking','compat-spatial-audio','compat-multipoint',
        'compat-aac','compat-ldac','compat-aptx','compat-equalizer','compat-microphone'));

-- Keep version strings opaque. Both "none" values mean that the test used no companion app.
CREATE FUNCTION projection.valid_setup(item jsonb) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT item ?& ARRAY['Platform','OsVersion','Device','Firmware','Region','App','AppVersion','Transport','Setting']
        AND (SELECT count(*)=9 AND bool_and(jsonb_typeof(value)='string' AND
            value#>>'{}' ~ '^[A-Za-z0-9][A-Za-z0-9_.-]{0,47}$') FROM jsonb_each(item))
        AND item->>'Platform' IN ('ios','ipados','macos','android','windows','linux','chromeos')
        AND item->>'Region' ~ '^[A-Z]{2}$'
        AND lower(item->>'Device') NOT IN ('none','unknown','unspecified')
        AND item->>'Transport' IN ('bluetooth-classic','le-audio','usb','analog')
        AND item->>'OsVersion' ~ '[0-9]' AND item->>'Firmware' ~ '[0-9]'
        AND ((item->>'App'='none' AND item->>'AppVersion'='none')
            OR (lower(item->>'App') NOT IN ('none','unknown','unspecified') AND item->>'AppVersion' ~ '[0-9]'))
$$;

-- An opaque replay barrier outlives the source document. Each setup advances independently.
CREATE TABLE projection.compatibility_cursor (
    stream bytea PRIMARY KEY, sequence bigint NOT NULL CHECK (sequence>0), observed_at timestamptz NOT NULL
);
CREATE TABLE projection.compatibility (
    key uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    stream bytea NOT NULL REFERENCES projection.compatibility_cursor,
    sequence bigint NOT NULL,
    id text NOT NULL, hardware_version bigint NOT NULL,
    source text NOT NULL, field text NOT NULL CHECK (field LIKE 'compat-%'),
    field_version bigint NOT NULL, setup jsonb NOT NULL, supported boolean NOT NULL,
    digest text NOT NULL CHECK (digest ~ '^[a-f0-9]{64}$'),
    url text NOT NULL CHECK (url ~ '^https://[a-z0-9.-]+/[a-zA-Z0-9_~%-]+(/[a-zA-Z0-9_.~%-]+)*$' AND length(url)<=1000),
    observed_at timestamptz NOT NULL, approved boolean NOT NULL DEFAULT false,
    FOREIGN KEY(source,field) REFERENCES rights.field_grant,
    UNIQUE (stream,approved)
);
CREATE INDEX compatibility_product ON projection.compatibility(id,hardware_version,field,setup) WHERE approved;
CREATE INDEX compatibility_grant ON projection.compatibility(source,field);
CREATE INDEX compatibility_expiry ON projection.compatibility(observed_at);

CREATE FUNCTION projection.submit_compatibility(doc jsonb) RETURNS uuid
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    code text:=doc->'Variant'->>'Id'; origin text:=doc->>'Source'; feature text:='compat-'||(doc->>'Feature');
    device jsonb:=doc->'Setup'; link text:=doc->>'Url'; series bytea;
    hardware_id bigint; seq bigint; seen timestamptz; item uuid;
BEGIN
    IF jsonb_typeof(device) IS DISTINCT FROM 'object' OR jsonb_typeof(doc->'Supported') IS DISTINCT FROM 'boolean'
        THEN RETURN NULL; END IF;
    IF projection.valid_setup(device) IS NOT TRUE THEN RETURN NULL; END IF;
    IF (CASE WHEN feature IN ('compat-aac','compat-aptx','compat-ldac','compat-microphone')
            THEN device->>'Setting'='not-applicable'
            ELSE device->>'Setting'=((doc->>'Feature')||'-enabled')
                OR (doc->'Supported'='false' AND device->>'Setting'=((doc->>'Feature')||'-disabled'))
        END) IS NOT TRUE OR
        (feature='compat-audio-sharing' AND doc->'Supported'='true' AND device->>'Transport'<>'le-audio')
        THEN RETURN NULL; END IF;
    hardware_id:=(doc->>'HardwareVersion')::bigint;
    seq:=(doc->>'Sequence')::bigint;
    seen:=(doc->>'ObservedAt')::timestamptz;
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    IF NOT EXISTS (SELECT FROM projection.hardware h JOIN projection.identity_record v USING(id,variant)
        CROSS JOIN rights.active_field a
        WHERE h.id=code AND h.variant=doc->'Variant' AND h.version=hardware_id
          AND a.source=origin AND a.field=feature AND a.version=(doc->>'FieldVersion')::bigint
          AND a.source_version=(doc->>'SourceVersion')::bigint AND a.host=split_part(link,'/',3)
          AND (a.allowed & 224)=224 AND a.expires_at>clock_timestamp()
          AND seen>clock_timestamp()-interval '8760 hours' AND seen<=clock_timestamp())
        THEN RETURN NULL; END IF;
    series:=sha256(convert_to(jsonb_build_array(code,hardware_id,origin,feature,device)::text,'UTF8'));
    INSERT INTO projection.compatibility_cursor AS old VALUES(series,seq,seen)
        ON CONFLICT(stream) DO UPDATE SET sequence=seq,observed_at=seen
        WHERE old.sequence<seq AND old.observed_at<seen;
    IF NOT FOUND THEN RETURN NULL; END IF;
    DELETE FROM projection.compatibility WHERE stream=series AND NOT approved;
    INSERT INTO projection.compatibility(stream,sequence,id,hardware_version,source,field,field_version,
        setup,supported,digest,url,observed_at)
        VALUES(series,seq,code,hardware_id,origin,feature,(doc->>'FieldVersion')::bigint,
            device,(doc->>'Supported')::boolean,doc->>'Digest',link,seen) RETURNING key INTO item;
    RETURN item;
EXCEPTION WHEN data_exception OR integrity_constraint_violation THEN RETURN NULL;
END $$;
GRANT EXECUTE ON FUNCTION projection.submit_compatibility TO catalog_projection;

CREATE VIEW projection.current_compatibility AS
    SELECT c.*,h.revision,a.allowed,a.root_key,a.host,a.source_version,a.license,
        least(a.expires_at,c.observed_at+interval '8760 hours') AS expires_at
    FROM projection.compatibility c JOIN rights.active_field a USING(source,field)
    JOIN projection.hardware h USING(id) JOIN projection.identity_record v ON v.id=h.id AND v.variant=h.variant
    WHERE c.hardware_version=h.version AND c.field_version=a.version AND (a.allowed & 224)=224
        AND c.observed_at>statement_timestamp()-interval '8760 hours';

CREATE VIEW rights.compatibility_checks WITH (security_barrier=true) AS
    SELECT key,id,hardware_version,revision,source,field,sequence,setup,supported,digest,url,observed_at,approved
    FROM projection.current_compatibility;
GRANT SELECT ON rights.compatibility_checks TO catalog_rights;

CREATE FUNCTION rights.decide_compatibility(item uuid, hash text, publish boolean,
    replaces uuid DEFAULT NULL, previous_hash text DEFAULT NULL) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE series bytea;
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    IF (replaces IS NULL)<>(previous_hash IS NULL) OR (replaces IS NOT NULL AND publish IS NOT TRUE)
        THEN RETURN false; END IF;
    IF publish THEN
        SELECT stream INTO series FROM projection.current_compatibility
            WHERE key=item AND digest=hash AND NOT approved AND expires_at>clock_timestamp();
        IF NOT FOUND THEN RETURN false; END IF;
        IF replaces IS NOT NULL THEN
            -- A correction moves a document. A separate observation preserves both setups.
            DELETE FROM projection.compatibility old USING projection.compatibility fresh
            WHERE fresh.key=item AND old.key=replaces AND old.digest=previous_hash AND old.approved
              AND (old.id,old.hardware_version,old.source,old.field)=
                  (fresh.id,fresh.hardware_version,fresh.source,fresh.field)
              AND old.setup<>fresh.setup AND old.observed_at<=fresh.observed_at
              AND NOT EXISTS (SELECT FROM projection.compatibility p WHERE p.stream=old.stream AND NOT p.approved)
              AND NOT EXISTS (SELECT FROM projection.compatibility p WHERE p.stream=fresh.stream AND p.approved);
            IF NOT FOUND THEN RETURN false; END IF;
        END IF;
        DELETE FROM projection.compatibility WHERE stream=series AND approved;
        UPDATE projection.compatibility SET approved=true WHERE key=item;
    ELSIF NOT publish THEN
        DELETE FROM projection.compatibility WHERE key=item AND digest=hash;
        IF NOT FOUND THEN RETURN false; END IF;
    ELSE RETURN false;
    END IF;
    UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    RETURN true;
END $$;
GRANT EXECUTE ON FUNCTION rights.decide_compatibility TO catalog_rights;

CREATE FUNCTION projection.withdraw_compatibility() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_TABLE_NAME='source' THEN
        DELETE FROM projection.compatibility WHERE source=OLD.source;
    ELSE
        DELETE FROM projection.compatibility WHERE source=OLD.source AND field=OLD.field;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER withdraw_device_source AFTER UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_compatibility();
CREATE TRIGGER withdraw_device_field AFTER UPDATE OF version ON rights.field_grant
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_compatibility();

ALTER FUNCTION projection.expire_fields() RENAME TO expire_documents;
REVOKE EXECUTE ON FUNCTION projection.expire_documents FROM catalog_projection;
CREATE FUNCTION projection.expire_fields() RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE removed bigint; devices bigint;
BEGIN
    removed:=projection.expire_documents();
    IF removed>=256 OR NOT EXISTS (
        SELECT FROM projection.compatibility WHERE observed_at<=statement_timestamp()-interval '8760 hours'
        UNION ALL
        SELECT FROM rights.field_grant f JOIN rights.source s USING(source)
        WHERE f.field LIKE 'compat-%' AND least(s.expires_at,f.expires_at)<=statement_timestamp()
            AND EXISTS (SELECT FROM projection.compatibility c WHERE (c.source,c.field)=(f.source,f.field))
    ) THEN RETURN removed; END IF;
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    WITH stale AS (
        SELECT c.key FROM projection.compatibility c LEFT JOIN rights.active_field a USING(source,field)
        WHERE c.field_version IS DISTINCT FROM a.version OR c.observed_at<=statement_timestamp()-interval '8760 hours'
        ORDER BY c.observed_at,c.key LIMIT 256-removed
    )
    DELETE FROM projection.compatibility c USING stale s WHERE c.key=s.key;
    GET DIAGNOSTICS devices=ROW_COUNT;
    IF devices>0 THEN UPDATE projection.checkpoint SET refresh_version=refresh_version+1; END IF;
    RETURN removed+devices;
END $$;
GRANT EXECUTE ON FUNCTION projection.expire_fields TO catalog_projection;

-- Compare only identical setups. Choose the most recent independent pair per result.
CREATE FUNCTION projection.device_support(ids text[]) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH checked AS MATERIALIZED (
        SELECT id,revision,field,setup,supported,source,observed_at,root_key,host,digest,allowed,
            jsonb_build_object('Source',source,'Url',url,'SourceVersion',source_version,
                'FieldVersion',field_version,'License',license,'Digest',digest,
                'ObservedAt',observed_at,'ExpiresAt',expires_at) AS proof
        FROM projection.current_compatibility WHERE id=ANY(ids) AND approved
    ), pairs AS (
        SELECT DISTINCT ON (id,field,setup) id,a.revision,field,setup,a.supported,
            jsonb_build_array(a.proof,b.proof) AS proofs,least(a.observed_at,b.observed_at) AS seen
        FROM checked a JOIN checked b USING(id,field,setup)
        WHERE a.source<b.source AND a.root_key<>b.root_key AND a.host<>b.host AND a.digest<>b.digest
            AND (a.allowed & b.allowed & 1)=1
            AND NOT EXISTS (SELECT FROM checked c WHERE c.id=a.id AND c.field=a.field AND c.setup=a.setup
                AND c.supported<>a.supported)
        ORDER BY id,field,setup,seen DESC,a.source,b.source
    ), ranked AS (
        SELECT *,row_number() OVER (PARTITION BY id ORDER BY seen DESC,field,setup) AS position FROM pairs
    ), products AS (
        SELECT id,revision,count(*)>24 AS truncated,
            jsonb_agg(jsonb_build_object('Feature',substr(field,8),'Setup',setup,'Supported',supported,'Proofs',proofs)
                ORDER BY position) FILTER (WHERE position<=24) AS results
        FROM ranked GROUP BY id,revision
    )
    SELECT coalesce(jsonb_agg(jsonb_build_object('VariantId',id,'Revision',revision,
        'Truncated',truncated,'Results',results) ORDER BY id),'[]') FROM products
$$;

ALTER FUNCTION read_model.detail(text[],jsonb) RENAME TO document_detail;
REVOKE EXECUTE ON FUNCTION read_model.document_detail FROM catalog_reader;
CREATE FUNCTION read_model.detail(ids text[], target jsonb) RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT read_model.document_detail(ids,target) || jsonb_build_object('Compatibility',projection.device_support(ids))
    WHERE cardinality(ids) BETWEEN 1 AND 5
$$;
GRANT EXECUTE ON FUNCTION read_model.detail TO catalog_reader;
COMMIT;
