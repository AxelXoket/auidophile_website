BEGIN;
CREATE ROLE catalog_observer NOLOGIN NOBYPASSRLS;
CREATE SCHEMA operations AUTHORIZATION catalog_migration;
SET LOCAL ROLE catalog_migration;

-- Only aggregate state crosses this boundary. The two queries have different costs.
CREATE FUNCTION operations.stats() RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH pending AS (
        SELECT CASE WHEN isfinite(created_at) AND created_at<=statement_timestamp()
            THEN statement_timestamp()-created_at END AS age
        FROM research.job WHERE state='Queued'
            AND (temporary_until IS NULL OR temporary_until>statement_timestamp())
    ), jobs AS (
        SELECT count(*) AS queued, count(*)-count(age) AS invalid,
            floor(extract(epoch FROM max(age)))::bigint AS oldest FROM pending
    ), active AS (
        SELECT count(*) AS running, count(*) FILTER(WHERE lease_end<=statement_timestamp()) AS overdue
        FROM research.job WHERE state='Running'
            AND (temporary_until IS NULL OR temporary_until>statement_timestamp())
    ), feeds AS (
        SELECT count(*) AS total, count(e.source) AS pending, count(*) FILTER(WHERE failures>0) AS failing,
            count(*) FILTER(WHERE checked_at IS NULL) AS unchecked,
            count(*) FILTER(WHERE NOT isfinite(checked_at) OR checked_at>statement_timestamp()) AS invalid,
            count(*) FILTER(WHERE isfinite(checked_at)
                AND checked_at<=statement_timestamp()-interval '2 days') AS stale
        FROM ingestion.authorized a
        LEFT JOIN ingestion.outbox e USING (source,grant_version)
    )
    SELECT jsonb_build_object(
        'research',jsonb_build_object('queued',jobs.queued,'oldestSeconds',jobs.oldest,
            'invalidTimes',jobs.invalid,'running',active.running,'expiredLeases',active.overdue,
            'expiredChats',(SELECT count(*) FROM research.job WHERE temporary_until<=statement_timestamp())),
        'watchesDue',(SELECT count(*) FROM alerts.watch w JOIN accounts.member m ON w.member_id=m.id
            WHERE w.next_at<=statement_timestamp() AND membership.entitled(m.premium_until,statement_timestamp())),
        'feeds',jsonb_build_object('authorized',feeds.total,'pending',feeds.pending,'failing',feeds.failing,
            'unchecked',feeds.unchecked,'invalidTimes',feeds.invalid,'stale',feeds.stale),
        'publication',jsonb_build_object('pending',h.pending,'blocked',h.blocked,'overdue',h.overdue,
            'invalidTimes',h.invalid_pending,'oldestSeconds',floor(extract(epoch FROM h.oldest))::bigint,
            'published',h.published,'rejected',h.rejected,'samples',h.samples,'invalidSamples',h.invalid_samples,
            'queueP95Ms',ceil(1000*extract(epoch FROM h.queue_p95))::bigint,
            'receiptP95Ms',ceil(1000*extract(epoch FROM h.receipt_p95))::bigint))
    FROM jobs CROSS JOIN active CROSS JOIN feeds CROSS JOIN projection.feed_health h
$$;

-- A removed account can still have outstanding charges. Never join these totals to current jobs.
CREATE FUNCTION operations.costs() RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT jsonb_build_object(
        'reserved',count(*) FILTER(WHERE status='Reserved'),
        'reservedMicros',coalesce(sum(ceiling) FILTER(WHERE status='Reserved'),0),
        'released',count(*) FILTER(WHERE status='Released'),
        'settled',count(*) FILTER(WHERE status='Settled'),
        'partial',count(*) FILTER(WHERE status='PartiallySettled'),
        'spentMicros',coalesce(sum(spent) FILTER(WHERE status IN ('Settled','PartiallySettled')),0),
        'unresolved',count(*) FILTER(WHERE status='ReconciliationRequired'),
        'unknownAmounts',count(*) FILTER(WHERE status='ReconciliationRequired' AND observed IS NULL),
        'observedMicros',sum(observed) FILTER(WHERE status='ReconciliationRequired'))
    FROM billing.reservation
$$;

REVOKE ALL ON FUNCTION operations.stats(),operations.costs() FROM PUBLIC;
GRANT USAGE ON SCHEMA operations TO catalog_observer;
GRANT EXECUTE ON FUNCTION operations.stats(),operations.costs() TO catalog_observer;
COMMIT;
