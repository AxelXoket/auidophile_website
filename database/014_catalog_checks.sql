BEGIN;
CREATE ROLE catalog_checks NOLOGIN;
SET LOCAL ROLE catalog_migration;
GRANT USAGE ON SCHEMA projection TO catalog_checks;

-- A question can request verification. It cannot supply a value or a source.
CREATE TABLE projection.catalog_check (
    id text NOT NULL, hardware_version bigint NOT NULL, topic text NOT NULL,
    opened date NOT NULL DEFAULT (statement_timestamp() AT TIME ZONE 'UTC')::date,
    decision text NOT NULL CHECK (decision IN ('open','review','published','dismissed','withdrawn')),
    PRIMARY KEY (id,hardware_version,topic),
    CHECK (topic IN ('weight','driver','enclosure','impedance','sensitivity',
        'firmware','price','revision','safety','issue'))
);
CREATE INDEX check_inbox ON projection.catalog_check(opened,id,topic)
    WHERE decision IN ('open','review');

CREATE TABLE projection.check_history (
    id text NOT NULL, hardware_version bigint NOT NULL, topic text NOT NULL, decision text NOT NULL,
    decided_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(id,hardware_version,topic,decision)
);
CREATE FUNCTION projection.check_changed() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    INSERT INTO projection.check_history(id,hardware_version,topic,decision)
        VALUES(NEW.id,NEW.hardware_version,NEW.topic,NEW.decision);
    RETURN NEW;
END $$;
CREATE TRIGGER check_changed AFTER INSERT OR UPDATE OF decision ON projection.catalog_check
    FOR EACH ROW EXECUTE FUNCTION projection.check_changed();

CREATE FUNCTION projection.suggest_check() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE code text:=NEW.intent#>>'{variantIds,0}'; subject text:=NEW.intent->>'reviewTopic';
BEGIN
    IF NEW.operation<>'assistant' OR jsonb_array_length(NEW.intent->'variantIds')<>1
        OR subject IS NULL OR subject NOT IN ('weight','driver','enclosure','impedance','sensitivity',
            'price','firmware','safety','issue','revision')
        OR NOT EXISTS (SELECT FROM jsonb_array_elements(NEW.report->'choices') item
            WHERE item->>'variantId'=code) THEN RETURN NEW; END IF;

    INSERT INTO projection.catalog_check(id,hardware_version,topic,decision)
        SELECT h.id,h.version,subject,
            CASE WHEN subject IN ('revision','firmware','safety','issue','price') OR EXISTS (
                SELECT FROM projection.current_field e WHERE e.id=h.id AND e.field=subject)
                THEN 'review' ELSE 'open' END
        FROM projection.hardware h JOIN projection.identity_record v USING(id,variant)
        WHERE h.id=code
        ON CONFLICT DO NOTHING;
    RETURN NEW;
END $$;
CREATE TRIGGER suggest_check AFTER UPDATE OF state ON research.job
    FOR EACH ROW WHEN (OLD.state='Running' AND NEW.state='Completed' AND NEW.intent ? 'reviewTopic')
    EXECUTE FUNCTION projection.suggest_check();

CREATE VIEW projection.pending_checks WITH (security_barrier=true) AS
    SELECT c.* FROM projection.catalog_check c JOIN projection.hardware h USING(id)
    JOIN projection.identity_record v ON (v.id,v.variant)=(h.id,h.variant)
    WHERE c.hardware_version=h.version AND c.decision IN ('open','review');
GRANT SELECT ON projection.pending_checks TO catalog_checks;

-- Refer to the journal rather than duplicating revocable document content.
CREATE TABLE projection.check_proof (
    id text NOT NULL, hardware_version bigint NOT NULL, field text NOT NULL, source text NOT NULL,
    sequence bigint NOT NULL, PRIMARY KEY(id,hardware_version,field,source),
    FOREIGN KEY(id,hardware_version,field) REFERENCES projection.catalog_check(id,hardware_version,topic),
    FOREIGN KEY(id,field,source,sequence) REFERENCES projection.evidence ON DELETE CASCADE
);

CREATE FUNCTION projection.proof_withdrawn() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    UPDATE projection.catalog_check SET decision='withdrawn'
        WHERE id=OLD.id AND hardware_version=OLD.hardware_version AND topic=OLD.field AND decision='published';
    RETURN OLD;
END $$;
CREATE TRIGGER check_lost_proof AFTER DELETE ON projection.check_proof
    FOR EACH ROW EXECUTE FUNCTION projection.proof_withdrawn();

CREATE FUNCTION projection.source_matches(doc jsonb) RETURNS boolean
LANGUAGE sql VOLATILE SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (
        SELECT FROM projection.live_claim c
        JOIN projection.verified v USING(id,variant,mpn)
        JOIN projection.hardware h USING(id,variant)
        JOIN rights.active_field a ON a.source=c.source AND a.field=doc#>>'{Value,Kind}'
        WHERE c.source=doc->>'Source' AND c.variant=doc->'Variant'
            AND c.grant_version=(doc->>'SourceVersion')::bigint AND a.version=(doc->>'FieldVersion')::bigint
            AND h.version=(doc->>'HardwareVersion')::bigint AND h.revision=doc#>>'{Value,Revision}'
            AND a.root_key=c.root_key AND a.host=c.origin AND a.host=split_part(doc->>'Url','/',3)
            AND (a.allowed & 225)=225 AND a.expires_at>clock_timestamp()
            AND (doc->>'ObservedAt')::timestamptz BETWEEN clock_timestamp()-interval '2 days' AND clock_timestamp()
            AND projection.valid_value(doc->'Value') AND doc->>'Digest' ~ '^[a-f0-9]{64}$')
$$;

-- Only independent, trusted publication inputs can fill a missing scalar. Never auto-replace a field.
CREATE FUNCTION projection.verify_check(primary_doc jsonb, secondary_doc jsonb) RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    code text:=primary_doc#>>'{Variant,Id}'; subject text:=primary_doc#>>'{Value,Kind}';
    revision_id bigint; doc jsonb; status text;
BEGIN
    revision_id:=(primary_doc->>'HardwareVersion')::bigint;
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    SELECT decision INTO status FROM projection.catalog_check
        WHERE id=code AND hardware_version=revision_id AND topic=subject FOR UPDATE;
    IF NOT FOUND THEN RETURN 'unknown'; END IF;
    IF status='published' AND NOT EXISTS (
        SELECT FROM projection.verified_fields(ARRAY[code],33) f
        JOIN projection.check_proof p ON p.id=code AND p.field=subject AND p.hardware_version=revision_id
        JOIN projection.current_field e USING(id,field,source,sequence,hardware_version)
        WHERE f->'Value'=e.body AND e.accepted IS DISTINCT FROM false AND (e.allowed & 225)=225
            AND e.expires_at>clock_timestamp()
        HAVING count(*)=2) THEN RETURN 'withdrawn'; END IF;
    IF status='published' AND NOT EXISTS (
        SELECT FROM projection.check_proof p JOIN projection.current_field e USING(id,field,source,sequence,hardware_version)
        JOIN (VALUES (primary_doc),(secondary_doc)) input(value) ON p.source=value->>'Source'
        WHERE p.id=code AND p.hardware_version=revision_id AND p.field=subject
            AND e.body=value->'Value' AND e.variant=value->'Variant' AND e.url=value->>'Url'
            AND e.sequence=(value->>'Sequence')::bigint AND e.digest=value->>'Digest'
            AND e.observed_at=(value->>'ObservedAt')::timestamptz
            AND e.field_version=(value->>'FieldVersion')::bigint AND e.source_version=(value->>'SourceVersion')::bigint
            AND e.hardware_version=(value->>'HardwareVersion')::bigint
        HAVING count(DISTINCT p.source)=2) THEN RETURN 'conflict'; END IF;
    IF status<>'open' THEN RETURN status; END IF;
    IF primary_doc->'Variant' IS DISTINCT FROM secondary_doc->'Variant'
        OR primary_doc->'HardwareVersion' IS DISTINCT FROM secondary_doc->'HardwareVersion'
        OR subject IS DISTINCT FROM secondary_doc#>>'{Value,Kind}'
        OR NOT projection.source_matches(primary_doc) OR NOT projection.source_matches(secondary_doc)
        OR primary_doc->>'Digest'=secondary_doc->>'Digest'
        OR NOT EXISTS (
            SELECT FROM projection.live_claim a JOIN projection.live_claim b USING(id,variant,mpn)
            WHERE a.id=code AND a.source=primary_doc->>'Source' AND b.source=secondary_doc->>'Source'
                AND a.manufacturer AND a.root_key<>b.root_key AND a.origin<>b.origin AND a.digest<>b.digest)
        THEN RETURN 'invalid'; END IF;
    IF primary_doc->'Value'<>secondary_doc->'Value' OR EXISTS (
        SELECT FROM projection.current_field WHERE id=code AND field=subject) THEN
        UPDATE projection.catalog_check SET decision='review'
            WHERE id=code AND hardware_version=revision_id AND topic=subject;
        RETURN 'review';
    END IF;
    FOREACH doc IN ARRAY ARRAY[primary_doc,secondary_doc] LOOP
        IF projection.record_field(doc)<>'recorded' THEN
            RAISE EXCEPTION 'Incomplete evidence' USING ERRCODE='P1014'; END IF;
        INSERT INTO projection.check_proof VALUES(code,revision_id,subject,doc->>'Source',(doc->>'Sequence')::bigint);
    END LOOP;
    IF NOT EXISTS (SELECT FROM projection.verified_fields(ARRAY[code],33) f
        WHERE f->'Value'=primary_doc->'Value') THEN
        RAISE EXCEPTION 'Unverified field' USING ERRCODE='P1014'; END IF;
    UPDATE projection.catalog_check SET decision='published'
        WHERE id=code AND hardware_version=revision_id AND topic=subject;
    RETURN 'published';
EXCEPTION WHEN SQLSTATE 'P1014' OR data_exception OR integrity_constraint_violation THEN RETURN 'invalid';
END $$;
GRANT EXECUTE ON FUNCTION projection.verify_check TO catalog_checks;

CREATE FUNCTION rights.close_check(product text, revision_id bigint, subject text) RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE status text;
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    SELECT decision INTO status FROM projection.catalog_check
        WHERE id=product AND hardware_version=revision_id AND topic=subject FOR UPDATE;
    IF NOT FOUND THEN RETURN 'unknown'; END IF;
    IF status='published' THEN
        INSERT INTO projection.review(id,field,source,sequence,accepted)
            SELECT id,field,source,sequence,false FROM projection.check_proof
            WHERE id=product AND hardware_version=revision_id AND field=subject
            ON CONFLICT (id,field,source,sequence) DO UPDATE SET accepted=false,decided_at=clock_timestamp();
        UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
        status:='withdrawn';
    ELSIF status IN ('open','review') THEN status:='dismissed';
    ELSE RETURN status;
    END IF;
    UPDATE projection.catalog_check SET decision=status
        WHERE id=product AND hardware_version=revision_id AND topic=subject;
    RETURN status;
END $$;
GRANT EXECUTE ON FUNCTION rights.close_check TO catalog_rights;
COMMIT;
