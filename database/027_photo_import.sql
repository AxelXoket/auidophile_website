BEGIN;
SET LOCAL ROLE catalog_migration;

-- Only the reviewed source row is held while one original is installed.
CREATE FUNCTION ingestion.hold_photo(origin text, revision bigint) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE expiry timestamptz;
BEGIN
    IF origin IS NULL OR origin !~ '^photo:[0-9a-f]{64}$' THEN RETURN false; END IF;
    SELECT expires_at INTO expiry FROM rights.source
        WHERE source=origin AND version=revision AND (allowed & 241)=241
        FOR SHARE;
    RETURN FOUND AND isfinite(expiry) AND expiry>clock_timestamp();
END $$;
GRANT EXECUTE ON FUNCTION ingestion.hold_photo TO catalog_ingestion;
COMMIT;
