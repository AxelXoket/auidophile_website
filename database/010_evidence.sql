BEGIN;
SET LOCAL ROLE catalog_migration;

-- Existing grants keep their exact bit mask. Additional uses require explicit consent at both levels.
ALTER TABLE rights.source DROP CONSTRAINT source_allowed_check,
    ADD CONSTRAINT source_allowed_check CHECK (allowed BETWEEN 0 AND 2047);

-- A grant binds one field to a source revision and a reviewed origin.
CREATE TABLE rights.field_grant (
    source text NOT NULL REFERENCES rights.source,
    field text NOT NULL CHECK (field IN ('weight','impedance','sensitivity','driver','enclosure',
        'frequency-response','isolation','distortion')),
    source_version bigint NOT NULL,
    version bigint NOT NULL CHECK (version>0),
    allowed integer NOT NULL CHECK (allowed BETWEEN 0 AND 2047),
    root_key text NOT NULL CHECK (root_key ~ '^[a-z0-9_-]{1,80}$'),
    host text NOT NULL CHECK (host ~ '^[a-z0-9][a-z0-9.-]{0,251}[a-z0-9]$'),
    license text NOT NULL CHECK (length(license) BETWEEN 1 AND 96),
    expires_at timestamptz NOT NULL,
    PRIMARY KEY(source,field)
);

CREATE FUNCTION rights.set_field(origin text, name text, parent bigint, revision bigint, flags integer,
    root_id text, domain_name text, terms text, expiry timestamptz) RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE checkpoint bigint;
BEGIN
    UPDATE projection.checkpoint SET rights=rights+1 RETURNING rights INTO checkpoint;
    IF NOT EXISTS (SELECT FROM rights.source WHERE source=origin AND version=parent)
        THEN RAISE EXCEPTION 'Unknown source revision' USING ERRCODE='P1001'; END IF;
    INSERT INTO rights.field_grant AS old VALUES(origin,name,parent,revision,flags,root_id,domain_name,terms,expiry)
    ON CONFLICT (source,field) DO UPDATE SET source_version=parent,version=revision,allowed=flags,
        root_key=root_id,host=domain_name,license=terms,expires_at=expiry WHERE old.version<revision;
    IF NOT FOUND THEN RAISE EXCEPTION 'Stale field grant' USING ERRCODE='P1001'; END IF;
    RETURN checkpoint;
END $$;
GRANT EXECUTE ON FUNCTION rights.set_field TO catalog_rights;

CREATE VIEW rights.active_field AS
SELECT f.source,f.field,f.source_version,f.version,f.root_key,f.host,f.license,
    f.allowed & s.allowed AS allowed,least(f.expires_at,s.expires_at) AS expires_at
FROM rights.field_grant f JOIN rights.source s USING(source)
WHERE f.source_version=s.version AND least(f.expires_at,s.expires_at)>statement_timestamp();

CREATE VIEW projection.identity_record AS
    SELECT id,body AS variant FROM projection.variant
    UNION ALL SELECT id,variant FROM projection.verified;

CREATE TABLE projection.hardware (
    id text PRIMARY KEY,
    variant jsonb NOT NULL,
    version bigint NOT NULL CHECK (version>0),
    revision text NOT NULL CHECK (revision ~ '^[a-zA-Z0-9_.-]{1,96}$')
);
CREATE FUNCTION rights.bind_hardware(product jsonb, version_id bigint, label text) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    UPDATE projection.checkpoint SET rights=rights+1;
    IF NOT EXISTS (SELECT FROM projection.identity_record WHERE id=product->>'Id' AND variant=product)
        THEN RAISE EXCEPTION 'Wrong variant' USING ERRCODE='P1004'; END IF;
    INSERT INTO projection.hardware AS old VALUES(product->>'Id',product,version_id,label)
    ON CONFLICT (id) DO UPDATE SET variant=product,version=version_id,revision=label WHERE old.version<version_id;
    IF NOT FOUND THEN RAISE EXCEPTION 'Stale hardware revision' USING ERRCODE='P1001'; END IF;
END $$;
GRANT EXECUTE ON FUNCTION rights.bind_hardware TO catalog_rights;

CREATE TABLE projection.evidence (
    source text NOT NULL, id text NOT NULL, field text NOT NULL, sequence bigint NOT NULL CHECK(sequence>0),
    field_version bigint NOT NULL, hardware_version bigint NOT NULL,
    digest text NOT NULL CHECK (digest ~ '^[a-f0-9]{64}$'),
    url text NOT NULL CHECK (url ~ '^https://[a-z0-9.-]+/[a-zA-Z0-9._~/%+-]*$' AND length(url)<=1000),
    observed_at timestamptz NOT NULL, body jsonb NOT NULL CHECK (pg_column_size(body)<=524288),
    PRIMARY KEY(id,field,source,sequence),
    FOREIGN KEY (source,field) REFERENCES rights.field_grant
);
CREATE INDEX evidence_by_source ON projection.evidence(source,field,field_version);
CREATE TABLE projection.evidence_head (
    id text NOT NULL, field text NOT NULL, source text NOT NULL, sequence bigint NOT NULL,
    PRIMARY KEY(id,field,source),
    FOREIGN KEY(id,field,source,sequence) REFERENCES projection.evidence ON DELETE CASCADE
);
CREATE TABLE projection.review (
    id text NOT NULL, field text NOT NULL, source text NOT NULL, sequence bigint NOT NULL,
    accepted boolean NOT NULL, decided_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(id,field,source,sequence),
    FOREIGN KEY(id,field,source,sequence) REFERENCES projection.evidence ON DELETE CASCADE
);

-- Keep a replay barrier independent of both the document and its rebuildable index.
CREATE TABLE projection.field_cursor (
    id text NOT NULL, field text NOT NULL, source text NOT NULL, sequence bigint NOT NULL,
    PRIMARY KEY(id,field,source)
);
CREATE FUNCTION projection.withdraw_fields() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_TABLE_NAME='source' THEN
        DELETE FROM projection.evidence WHERE source=OLD.source;
    ELSE
        DELETE FROM projection.evidence WHERE source=OLD.source AND field=OLD.field;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER withdraw_source_fields AFTER UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_fields();
CREATE TRIGGER withdraw_field AFTER UPDATE OF version ON rights.field_grant
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_fields();

CREATE INDEX expiring_fields ON rights.field_grant(expires_at);
CREATE INDEX expiring_sources ON rights.source(expires_at);
CREATE FUNCTION projection.expire_fields() RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE removed bigint;
BEGIN
    IF NOT EXISTS (SELECT FROM rights.field_grant WHERE expires_at<=statement_timestamp())
       AND NOT EXISTS (SELECT FROM rights.source WHERE expires_at<=statement_timestamp()) THEN RETURN 0; END IF;
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    WITH expired AS (
        SELECT source,field FROM rights.field_grant WHERE expires_at<=statement_timestamp()
        UNION SELECT source,field FROM rights.field_grant JOIN rights.source s USING(source)
            WHERE s.expires_at<=statement_timestamp()
    ), batch AS (
        SELECT e.ctid FROM projection.evidence e JOIN expired USING(source,field) LIMIT 256
    )
    DELETE FROM projection.evidence e USING batch b WHERE e.ctid=b.ctid;
    GET DIAGNOSTICS removed=ROW_COUNT;
    IF removed>0 THEN UPDATE projection.checkpoint SET refresh_version=refresh_version+1; END IF;
    RETURN removed;
END $$;
GRANT EXECUTE ON FUNCTION projection.expire_fields TO catalog_projection;

CREATE FUNCTION projection.valid_value(item jsonb) RETURNS boolean
LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
DECLARE kind text:=item->>'Kind'; unit text:=item->>'Unit'; curve jsonb:=item->'Curve'; point jsonb; last_hz numeric:=0;
BEGIN
    IF item IS NULL OR jsonb_typeof(item)<>'object' OR NOT item ?& ARRAY['Revision','Kind','Unit','Number','Label','Curve']
        OR item - ARRAY['Revision','Kind','Unit','Number','Label','Curve'] <> '{}'
        OR EXISTS(SELECT FROM jsonb_each(item) WHERE key IN ('Revision','Kind','Unit') AND jsonb_typeof(value)<>'string')
        THEN RETURN false; END IF;
    IF kind IN ('weight','impedance','sensitivity') THEN
        RETURN curve='null' AND item->'Label'='null' AND jsonb_typeof(item->'Number')='number'
            AND (item->>'Number')::numeric>0 AND CASE kind
                WHEN 'weight' THEN unit='g' AND (item->>'Number')::numeric<=5000
                WHEN 'impedance' THEN unit='ohm' AND (item->>'Number')::numeric<=100000
                ELSE unit IN ('dB/V','dB/mW') AND (item->>'Number')::numeric<=300 END;
    ELSIF kind IN ('driver','enclosure') THEN
        RETURN unit='category' AND curve='null' AND item->'Number'='null' AND CASE kind
            WHEN 'driver' THEN item->>'Label' IN ('planar','dynamic','armature','electrostatic','hybrid')
            ELSE item->>'Label' IN ('open','closed','semi-open') END;
    END IF;
    IF kind NOT IN ('frequency-response','isolation','distortion') OR item->'Number'<>'null' OR item->'Label'<>'null'
        OR unit<>(CASE WHEN kind='distortion' THEN '%' ELSE 'dB' END) OR jsonb_typeof(curve)<>'object'
        OR NOT curve ?& ARRAY['Method','MethodVersion','Rig','Calibration','Software','Fit','Channel','Baseline','Uncertainty','Points']
        OR curve - ARRAY['Method','MethodVersion','Rig','Calibration','Software','Fit','Channel','Baseline','Uncertainty','Points'] <> '{}'
        OR EXISTS (SELECT FROM jsonb_each(curve) WHERE key NOT IN ('Uncertainty','Points') AND
            (jsonb_typeof(value)<>'string' OR length(btrim(value #>> '{}')) NOT BETWEEN 1 AND 96
             OR btrim(value #>> '{}')<>value #>> '{}' OR value #>> '{}' ~ '[[:cntrl:]]'))
        OR curve->>'Channel' NOT IN ('left','right','mean') OR jsonb_typeof(curve->'Points')<>'array'
        OR jsonb_array_length(curve->'Points') NOT BETWEEN 2 AND 4096
        OR (curve->'Uncertainty'<>'null' AND (jsonb_typeof(curve->'Uncertainty')<>'number'
            OR (curve->>'Uncertainty')::numeric NOT BETWEEN 0 AND 10000))
        THEN RETURN false; END IF;
    FOR point IN SELECT * FROM jsonb_array_elements(curve->'Points') LOOP
        IF jsonb_typeof(point)<>'object' OR point - ARRAY['Hz','Value']<>'{}'
            OR jsonb_typeof(point->'Hz') IS DISTINCT FROM 'number' OR jsonb_typeof(point->'Value') IS DISTINCT FROM 'number'
            OR (point->>'Hz')::numeric<=last_hz OR (point->>'Hz')::numeric>200000
            OR (point->>'Value')::numeric NOT BETWEEN -300 AND 300
            OR (kind='distortion' AND (point->>'Value')::numeric<0) THEN RETURN false; END IF;
        last_hz:=(point->>'Hz')::numeric;
    END LOOP;
    RETURN true;
EXCEPTION WHEN data_exception THEN RETURN false;
END $$;

CREATE FUNCTION projection.record_field(doc jsonb) RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    origin text:=doc->>'Source'; code text:=doc->'Variant'->>'Id'; item jsonb:=doc->'Value';
    kind text:=item->>'Kind'; seq bigint:=(doc->>'Sequence')::bigint; seen timestamptz:=(doc->>'ObservedAt')::timestamptz;
    previous projection.evidence%ROWTYPE; last_seq bigint;
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    IF NOT EXISTS (SELECT FROM rights.active_field a
        WHERE a.source=origin AND a.field=kind AND a.version=(doc->>'FieldVersion')::bigint
        AND a.source_version=(doc->>'SourceVersion')::bigint AND (a.allowed & 192)=192
        AND a.host=split_part(doc->>'Url','/',3) AND a.expires_at>clock_timestamp())
        THEN RETURN 'forbidden'; END IF;
    IF projection.valid_value(item) IS NOT TRUE OR NOT isfinite(seen) OR seen>clock_timestamp() OR
        NOT EXISTS (SELECT FROM projection.hardware h JOIN projection.identity_record v USING(id,variant)
            WHERE h.id=code AND h.variant=doc->'Variant' AND h.revision=item->>'Revision'
              AND h.version=(doc->>'HardwareVersion')::bigint)
        THEN RETURN 'invalid'; END IF;
    SELECT sequence INTO last_seq FROM projection.field_cursor WHERE id=code AND field=kind AND source=origin;
    SELECT * INTO previous FROM projection.evidence WHERE id=code AND field=kind AND source=origin AND sequence=last_seq;
    IF previous.sequence=seq THEN
        IF previous.digest=doc->>'Digest' AND previous.body=item AND previous.url=doc->>'Url'
            AND previous.observed_at=seen AND previous.field_version=(doc->>'FieldVersion')::bigint
            AND previous.hardware_version=(doc->>'HardwareVersion')::bigint THEN RETURN 'duplicate'; END IF;
        RETURN 'conflict';
    END IF;
    IF last_seq>=seq OR previous.observed_at>seen THEN RETURN 'older'; END IF;
    IF seq IS DISTINCT FROM coalesce(last_seq,0)+1 THEN RETURN 'gap'; END IF;
    INSERT INTO projection.evidence VALUES(origin,code,kind,seq,(doc->>'FieldVersion')::bigint,
        (doc->>'HardwareVersion')::bigint,doc->>'Digest',doc->>'Url',seen,item);
    INSERT INTO projection.field_cursor VALUES(code,kind,origin,seq)
        ON CONFLICT(id,field,source) DO UPDATE SET sequence=excluded.sequence;
    INSERT INTO projection.evidence_head VALUES(code,kind,origin,seq)
        ON CONFLICT(id,field,source) DO UPDATE SET sequence=excluded.sequence;
    UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    RETURN 'recorded';
EXCEPTION WHEN data_exception OR integrity_constraint_violation THEN RETURN 'invalid';
END $$;
GRANT EXECUTE ON FUNCTION projection.record_field TO catalog_projection;

CREATE VIEW projection.current_field AS
SELECT e.*,h.variant,a.root_key,a.host,a.license,a.source_version,a.allowed,a.expires_at,r.accepted
FROM projection.evidence_head p
JOIN projection.evidence e USING(id,field,source,sequence)
JOIN rights.active_field a USING(source,field)
JOIN projection.hardware h USING(id)
JOIN projection.identity_record v ON v.id=h.id AND v.variant=h.variant
LEFT JOIN projection.review r ON (r.id,r.field,r.source,r.sequence)=(e.id,e.field,e.source,e.sequence)
WHERE e.hardware_version=h.version AND e.field_version=a.version AND (a.allowed & 192)=192;

CREATE FUNCTION rights.decide_field(product text, name text, origin text, seq bigint, hash text, approve boolean)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    INSERT INTO projection.review(id,field,source,sequence,accepted)
        SELECT id,field,source,sequence,approve FROM projection.current_field
        WHERE id=product AND field=name AND source=origin AND sequence=seq AND digest=hash
            AND expires_at>clock_timestamp()
        ON CONFLICT DO NOTHING;
    IF NOT FOUND THEN RETURN false; END IF;
    UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    RETURN true;
END $$;
GRANT EXECUTE ON FUNCTION rights.decide_field TO catalog_rights;
CREATE VIEW rights.pending_field WITH (security_barrier=true) AS
    SELECT id,field,source,sequence,digest,url,body FROM projection.current_field WHERE accepted IS NULL;
GRANT SELECT ON rights.pending_field TO catalog_rights;

-- A measured curve needs review. Two copies of one document cannot verify a scalar.
CREATE FUNCTION projection.verified_fields(ids text[], required integer) RETURNS SETOF jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH active AS MATERIALIZED (
        SELECT * FROM projection.current_field WHERE id=ANY(ids) AND accepted IS DISTINCT FROM false
    ), eligible AS (
        SELECT a.* FROM active a WHERE (allowed & required)=required
            AND NOT EXISTS(SELECT FROM active b WHERE b.id=a.id AND b.field=a.field AND b.body<>a.body
                AND (a.body->'Curve'='null' OR
                    (a.body->'Curve')-ARRAY['Points','Uncertainty']=(b.body->'Curve')-ARRAY['Points','Uncertainty']))
            AND CASE WHEN a.body->'Curve'<>'null' THEN a.accepted IS TRUE ELSE EXISTS(
                SELECT FROM active b WHERE b.id=a.id AND b.field=a.field AND (b.allowed & required)=required
                    AND b.root_key<>a.root_key AND b.host<>a.host AND b.digest<>a.digest) END
    )
    SELECT jsonb_build_object('Variant',variant,'Value',body,
        'Proofs',jsonb_agg(jsonb_build_object('Source',source,'Url',url,'SourceVersion',source_version,
            'FieldVersion',field_version,'License',license,'Digest',digest,'ObservedAt',observed_at,
            'ExpiresAt',expires_at) ORDER BY source))
    FROM eligible GROUP BY id,field,variant,body ORDER BY id,field,min(source)
$$;

CREATE FUNCTION read_model.detail(ids text[], target jsonb) RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT read_model.slice(ids,target,false) || jsonb_build_object('Fields',coalesce(
        (SELECT jsonb_agg(f) FROM projection.verified_fields(ids,33) f),'[]'))
    WHERE cardinality(ids) BETWEEN 1 AND 5
$$;
GRANT EXECUTE ON FUNCTION read_model.detail TO catalog_reader;

-- Build from the journal. Readers see either the old heads or the complete replacement.
CREATE FUNCTION projection.rebuild_fields(expected_rights bigint, expected_publication bigint) RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE count_rows bigint;
BEGIN
    CREATE TEMP TABLE field_shadow ON COMMIT DROP AS
        SELECT id,field,source,max(sequence) AS sequence FROM projection.evidence GROUP BY id,field,source;
    PERFORM 1 FROM projection.checkpoint WHERE rights=expected_rights AND
        publication+refresh_version=expected_publication FOR UPDATE;
    IF NOT FOUND OR EXISTS (
        SELECT id,field,source,max(sequence) FROM projection.evidence GROUP BY id,field,source
        EXCEPT TABLE pg_temp.field_shadow
    ) THEN RAISE EXCEPTION 'Stale rebuild' USING ERRCODE='P1002'; END IF;
    INSERT INTO projection.evidence_head SELECT * FROM pg_temp.field_shadow
        ON CONFLICT(id,field,source) DO UPDATE SET sequence=excluded.sequence;
    GET DIAGNOSTICS count_rows=ROW_COUNT;
    RETURN count_rows;
END $$;
GRANT EXECUTE ON FUNCTION projection.rebuild_fields TO catalog_projection;
COMMIT;
