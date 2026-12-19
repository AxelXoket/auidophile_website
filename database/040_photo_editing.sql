BEGIN;
SET LOCAL ROLE catalog_migration;

-- Editing is opt-in for a specific original. Other grants keep their existing mask.
ALTER TABLE rights.source DROP CONSTRAINT source_allowed_check,
    ADD CONSTRAINT source_allowed_check CHECK (
        allowed BETWEEN 0 AND 2047 OR
        (source ~ '^photo:[0-9a-f]{64}$' AND allowed BETWEEN 2048 AND 4095)
    );

-- A local offset must not turn the final representable UTC day into year 10000.
ALTER FUNCTION read_model.photo_grants(bigint,bigint,jsonb) SET timezone TO 'UTC';

-- Detail, search, editing and editing for search all require the same original.
CREATE FUNCTION ingestion.hold_photo_use(origin text, revision bigint, extra integer) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE expiry timestamptz;
BEGIN
    IF origin IS NULL OR origin !~ '^photo:[0-9a-f]{64}$' OR
        extra IS NULL OR extra NOT IN (0,4,2048,2052) THEN RETURN false; END IF;
    SELECT expires_at INTO expiry FROM rights.source
        WHERE source=origin AND version=revision AND (allowed & 241)=241 AND (allowed & extra)=extra
        FOR SHARE;
    RETURN FOUND AND expiry < timestamptz '10000-01-01 00:00:00+00' AND expiry>clock_timestamp();
END $$;
REVOKE ALL ON FUNCTION ingestion.hold_photo_use FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ingestion.hold_photo_use TO catalog_ingestion;

CREATE OR REPLACE FUNCTION ingestion.hold_photo(origin text, revision bigint) RETURNS boolean
LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT ingestion.hold_photo_use(origin,revision,0)
$$;
COMMIT;
