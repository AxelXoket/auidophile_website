BEGIN;
SET LOCAL ROLE catalog_migration;

ALTER FUNCTION ingestion.complete RENAME TO finish_lease;
REVOKE EXECUTE ON FUNCTION ingestion.finish_lease FROM catalog_ingestion;
CREATE FUNCTION ingestion.complete(origin text, token uuid, revision bigint, outcome text,
    wait_seconds integer, tag text, doc jsonb)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE result text;
BEGIN
    result := ingestion.finish_lease(origin,token,revision,outcome,wait_seconds,tag,doc);
    -- A 200 response replaces the validator even when the body has not changed.
    IF outcome='received' AND result='unchanged' THEN
        UPDATE ingestion.feed SET etag=tag WHERE source=origin AND etag IS DISTINCT FROM tag;
    END IF;
    RETURN result;
END $$;
GRANT EXECUTE ON FUNCTION ingestion.complete TO catalog_ingestion;
COMMIT;
