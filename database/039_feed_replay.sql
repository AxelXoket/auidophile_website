BEGIN;
SET LOCAL ROLE catalog_migration;

ALTER FUNCTION projection.apply_next() RENAME TO apply_pending;
REVOKE EXECUTE ON FUNCTION projection.apply_pending() FROM PUBLIC, catalog_projection;

CREATE FUNCTION projection.apply_next() RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE result text;
BEGIN
    result := projection.apply_pending();
    IF NOT EXISTS (SELECT FROM ingestion.outbox) THEN RETURN result; END IF;

    -- Busy sources must not starve replay cleanup. Skip locks and keep the normal publication result.
    PERFORM 1 FROM projection.checkpoint FOR UPDATE SKIP LOCKED;
    IF NOT FOUND THEN RETURN result; END IF;
    WITH replay AS (
        SELECT e.event_id, a.expires_at
        FROM ingestion.feed f
        JOIN ingestion.outbox e ON e.source=f.source AND e.grant_version=f.grant_version
        JOIN ingestion.authorized a ON a.source=f.source AND a.grant_version=f.grant_version
        JOIN projection.feed_receipt r ON r.source=e.source AND r.grant_version=e.grant_version
            AND r.revision=e.revision AND r.event_id=e.event_id
        WHERE e.schema_version=1 AND e.revision<=f.published
        ORDER BY e.occurred_at, e.source LIMIT 1 FOR UPDATE OF f, e SKIP LOCKED
    )
    DELETE FROM ingestion.outbox e USING replay r
    WHERE e.event_id=r.event_id AND r.expires_at>clock_timestamp();
    RETURN result;
END $$;

REVOKE EXECUTE ON FUNCTION projection.apply_next() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION projection.apply_next() TO catalog_projection;
COMMIT;
