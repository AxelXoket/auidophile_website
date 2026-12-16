BEGIN;
SET LOCAL ROLE catalog_migration;

-- Directory entries are review material. No public catalog view reads them.
CREATE TABLE ingestion.directory (
    source text PRIMARY KEY REFERENCES rights.source ON DELETE CASCADE CHECK (source IN ('phone-path','opra')),
    grant_version bigint NOT NULL, lease uuid, lease_end timestamptz, next_at timestamptz NOT NULL DEFAULT now(),
    status text NOT NULL DEFAULT 'ready', checked_at timestamptz, etag text, digest text,
    items integer NOT NULL DEFAULT 0
);
CREATE TABLE ingestion.candidate (
    source text REFERENCES ingestion.directory ON DELETE CASCADE, external_id text NOT NULL,
    brand text NOT NULL, model text NOT NULL, kind text NOT NULL, evidence text,
    PRIMARY KEY (source,external_id)
);
CREATE INDEX candidate_model ON ingestion.candidate(lower(brand),lower(model));

CREATE FUNCTION ingestion.rotate_directory() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
    DELETE FROM ingestion.directory WHERE source=NEW.source;
    IF (NEW.allowed & 224)=224 AND NEW.expires_at>clock_timestamp() THEN
        INSERT INTO ingestion.directory(source,grant_version) VALUES(NEW.source,NEW.version);
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER directory_grant AFTER INSERT OR UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (NEW.source IN ('phone-path','opra')) EXECUTE FUNCTION ingestion.rotate_directory();

CREATE FUNCTION ingestion.next_directory() RETURNS TABLE (directory_id text, tag text, token uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
    DELETE FROM ingestion.directory d USING rights.source r
    WHERE d.source=r.source AND r.expires_at<=statement_timestamp();
    RETURN QUERY WITH job AS (
        SELECT d.source FROM ingestion.directory d JOIN rights.source r USING(source)
        WHERE d.grant_version=r.version AND r.expires_at>statement_timestamp() AND (r.allowed & 224)=224
          AND d.next_at<=statement_timestamp() AND (d.lease_end IS NULL OR d.lease_end<=statement_timestamp())
        ORDER BY d.next_at,d.source LIMIT 1 FOR UPDATE OF d SKIP LOCKED
    )
    UPDATE ingestion.directory d SET lease=gen_random_uuid(),lease_end=clock_timestamp()+interval '90 seconds'
    FROM job WHERE d.source=job.source RETURNING d.source,d.etag,d.lease;
END $$;

CREATE FUNCTION ingestion.finish_directory(k text,t uuid,result text,tag text,fingerprint text,items_json jsonb,delay integer)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE job ingestion.directory%ROWTYPE; n integer;
BEGIN
    SELECT d.* INTO job FROM ingestion.directory d JOIN rights.source r USING(source)
    WHERE d.source=k AND d.lease=t AND d.grant_version=r.version AND (r.allowed & 224)=224
        AND r.expires_at>clock_timestamp() FOR UPDATE OF d;
    IF NOT FOUND OR job.lease_end<=clock_timestamp() THEN RETURN 'stale'; END IF;
    IF result IS NULL OR result NOT IN ('withdrawn','received','unchanged','invalid','timeout','unavailable','busy')
        OR length(tag)>256 THEN
        result := 'invalid';
    ELSIF result='withdrawn' THEN
        DELETE FROM ingestion.directory WHERE source=k;
        RETURN result;
    ELSIF result='received' THEN
        n := CASE WHEN jsonb_typeof(items_json)='array' THEN jsonb_array_length(items_json) END;
        IF fingerprint IS NULL OR fingerprint !~ '^[a-f0-9]{64}$' OR n IS NULL OR n NOT BETWEEN 1 AND 20000
            OR n < job.items * 0.8 THEN result := 'invalid';
        ELSIF job.digest=fingerprint THEN result := 'unchanged';
        ELSIF EXISTS (
            SELECT FROM jsonb_array_elements(items_json) e
            WHERE jsonb_typeof(e)<>'object'
               OR NOT (e ?& ARRAY['Id','Brand','Model','Kind'])
               OR e - ARRAY['Id','Brand','Model','Kind','Evidence'] <> '{}'
               OR EXISTS (SELECT FROM jsonb_each(e) f
                 WHERE f.key<>'Evidence' AND (jsonb_typeof(f.value)<>'string'
                   OR length(btrim(f.value #>> '{}')) NOT BETWEEN 1 AND 128
                   OR f.value #>> '{}' ~ '[[:cntrl:]]'))
               OR (k='phone-path' AND (e->>'Id' !~ '^https://thephonepath[.]com/headphones/[A-Za-z0-9_-]+/$'
                   OR e->>'Kind' NOT IN ('iem','over-ear','electrostatic')
                   OR (e->>'Evidence' IS NOT NULL AND (length(e->>'Evidence')>1024
                     OR e->>'Evidence' !~ '^https://[a-zA-Z0-9.-]+/[^?#[:cntrl:]]*$'))))
               OR (k='opra' AND (e->>'Id' !~ '^[a-z0-9_&-]+::[a-z0-9_&-]+$'
                   OR e->>'Kind' NOT IN ('over_the_ear','in_ear','on_ear','earbuds')
                   OR e->>'Evidence' IS NOT NULL))
        ) OR n<>(SELECT count(DISTINCT e->>'Id') FROM jsonb_array_elements(items_json) e)
        OR (k='opra' AND EXISTS (
            SELECT external_id FROM ingestion.candidate WHERE source=k
            EXCEPT SELECT e->>'Id' FROM jsonb_array_elements(items_json) e
        )) THEN result := 'invalid';
        ELSE
            DELETE FROM ingestion.candidate WHERE source=k;
            INSERT INTO ingestion.candidate(source,external_id,brand,model,kind,evidence)
            SELECT k,e->>'Id',e->>'Brand',e->>'Model',e->>'Kind',e->>'Evidence'
                FROM jsonb_array_elements(items_json) e;
            result := 'imported';
        END IF;
    ELSIF result='unchanged' AND (job.etag IS NULL OR job.etag IS DISTINCT FROM tag) THEN
        result := 'invalid';
    END IF;
    UPDATE ingestion.directory SET status=result,lease=NULL,lease_end=NULL,
        next_at=clock_timestamp()+CASE WHEN result IN ('imported','unchanged') THEN interval '24 hours'
            ELSE make_interval(secs=>greatest(3600,delay)) END,
        checked_at=CASE WHEN result IN ('imported','unchanged') THEN clock_timestamp() ELSE checked_at END,
        etag=CASE WHEN result IN ('imported','unchanged') THEN tag ELSE etag END,
        digest=CASE WHEN result='imported' THEN fingerprint ELSE digest END,
        items=CASE WHEN result='imported' THEN n ELSE items END
    WHERE source=k;
    RETURN result;
END $$;
GRANT EXECUTE ON FUNCTION ingestion.next_directory, ingestion.finish_directory TO catalog_ingestion;

CREATE VIEW ingestion.review WITH (security_barrier=true) AS
SELECT c.*,d.grant_version,d.checked_at,d.digest FROM ingestion.candidate c
JOIN ingestion.directory d USING(source) JOIN rights.source r USING(source)
WHERE d.grant_version=r.version AND (r.allowed & 224)=224 AND r.expires_at>statement_timestamp()
    AND d.checked_at>statement_timestamp()-interval '48 hours';
GRANT USAGE ON SCHEMA ingestion TO catalog_rights;
GRANT SELECT ON ingestion.review TO catalog_rights;
COMMIT;
