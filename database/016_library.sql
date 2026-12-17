BEGIN;
SET LOCAL ROLE catalog_migration;

CREATE INDEX research_library ON research.job(member_id,created_at DESC,id DESC)
    WHERE operation='research';
ALTER TABLE research.job ADD COLUMN refresh_of uuid REFERENCES research.job(id) ON DELETE SET NULL,
    ADD CONSTRAINT research_refresh_source CHECK (refresh_of IS NULL OR
        (operation='research' AND refresh_of<>id));
CREATE INDEX research_refresh_origin ON research.job(refresh_of) WHERE refresh_of IS NOT NULL;

-- Keep only a private index here. Every report read still checks live evidence.
CREATE FUNCTION research.library(token bytea, cursor_id uuid) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
DECLARE
    uid uuid:=accounts.premium_member(token,false);
    cursor_time timestamptz;
    page jsonb; quota jsonb; stamp timestamptz;
BEGIN
    IF uid IS NULL THEN RETURN jsonb_build_object('code',403); END IF;
    IF cursor_id IS NOT NULL THEN
        SELECT created_at INTO cursor_time FROM research.job
        WHERE id=cursor_id AND member_id=uid AND operation='research';
        IF NOT FOUND THEN RETURN jsonb_build_object('code',404); END IF;
    END IF;
    -- The page and usage counters must describe the same set of running jobs.
    stamp:=clock_timestamp();
    WITH rows AS (
        SELECT id,created_at,state FROM research.job
        WHERE member_id=uid AND operation='research'
            AND (cursor_id IS NULL OR (created_at,id)<(cursor_time,cursor_id))
        ORDER BY created_at DESC,id DESC LIMIT 21
    ), totals AS (
        SELECT coalesce(sum(coalesce(r.spent,greatest(r.observed,r.ceiling))) FILTER
                (WHERE j.created_at>=date_trunc('day',stamp,'UTC')),0) AS today,
            coalesce(sum(coalesce(r.spent,greatest(r.observed,r.ceiling))) FILTER
                (WHERE j.created_at>=date_trunc('month',stamp,'UTC')),0) AS month,
            count(*) FILTER(WHERE j.state IN ('Running','Queued')) AS active
        FROM research.job j JOIN billing.reservation r ON r.job_id=j.id
        WHERE j.member_id=uid AND (j.created_at>=date_trunc('month',stamp,'UTC')
            OR j.state IN ('Running','Queued'))
    )
    SELECT (SELECT coalesce(jsonb_agg(jsonb_build_object('id',id,'createdAt',created_at,'state',state)
        ORDER BY created_at DESC,id DESC),'[]') FROM rows),
        (SELECT jsonb_build_object('asOf',stamp,'researchCeilingMicros',p.research,
        'dailyRemainingMicros',greatest(0,p.daily-t.today),'monthlyRemainingMicros',greatest(0,p.monthly-t.month),
        'openSlots',greatest(0,p.concurrency-t.active))
        FROM totals t CROSS JOIN billing.policy p) INTO page,quota;
    IF accounts.premium_member(token,false) IS DISTINCT FROM uid THEN RETURN jsonb_build_object('code',403); END IF;
    RETURN jsonb_build_object('items',page-20,'next',CASE WHEN jsonb_array_length(page)>20 THEN page#>'{19,id}' END,
        'allowance',quota);
END $$;

-- Reuse the original reservation transaction. A replay never evaluates a newer price.
CREATE FUNCTION research.refresh(token bytea, original uuid, k bytea, body_hash bytea, accepted bigint)
RETURNS TABLE(code integer, task uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid:=accounts.premium_member(token,true);
    previous research.job%ROWTYPE; existing research.job%ROWTYPE; amount bigint;
BEGIN
    IF uid IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
    SELECT * INTO previous FROM research.job WHERE id=original AND member_id=uid AND operation='research';
    IF NOT FOUND THEN RETURN QUERY SELECT 404,NULL::uuid; RETURN; END IF;
    IF previous.state<>'Completed' THEN RETURN QUERY SELECT 409,NULL::uuid; RETURN; END IF;
    SELECT * INTO existing FROM research.job WHERE member_id=uid AND operation='research' AND request_key=k;
    IF FOUND THEN
        IF existing.fingerprint=body_hash AND existing.refresh_of=original AND EXISTS (
            SELECT FROM billing.reservation r WHERE r.job_id=existing.id AND r.ceiling=accepted
        ) THEN RETURN QUERY SELECT 200,existing.id;
        ELSE RETURN QUERY SELECT 409,NULL::uuid; END IF;
        RETURN;
    END IF;
    SELECT research INTO amount FROM billing.policy FOR SHARE;
    IF accounts.premium_member(token,true) IS DISTINCT FROM uid THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
    IF amount IS NULL THEN RETURN QUERY SELECT 503,NULL::uuid; RETURN; END IF;
    IF amount IS DISTINCT FROM accepted THEN RETURN QUERY SELECT 409,NULL::uuid; RETURN; END IF;
    SELECT s.code,s.task INTO code,task FROM research.submit(token,'research',k,body_hash,
        (previous.intent-'reviewTopic')||'{"deep":true}'::jsonb) s;
    IF code=202 THEN
        UPDATE research.job SET refresh_of=original WHERE id=task;
    END IF;
    RETURN NEXT;
END $$;
GRANT EXECUTE ON FUNCTION research.library,research.refresh TO catalog_account;
COMMIT;
