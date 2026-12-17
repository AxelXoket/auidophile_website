BEGIN;
SET LOCAL ROLE catalog_migration;

ALTER TABLE billing.reservation ADD COLUMN removed_attempt bigint
    CHECK (removed_attempt IS NULL OR (removed_attempt>0 AND dispatched_at IS NOT NULL AND search_attempt IS NULL));

CREATE TABLE research.removed (
    member_id uuid NOT NULL REFERENCES accounts.member ON DELETE CASCADE,
    key_hash bytea NOT NULL CHECK (octet_length(key_hash)=32),
    charge_id uuid REFERENCES billing.reservation(job_id),
    charged_at timestamptz,
    PRIMARY KEY (member_id,key_hash),
    CHECK ((charge_id IS NULL)=(charged_at IS NULL))
);
CREATE INDEX removed_charges ON research.removed(member_id,charged_at) WHERE charge_id IS NOT NULL;
CREATE INDEX removed_month ON research.removed(charged_at,member_id) WHERE charge_id IS NOT NULL;
ALTER TABLE research.removed ENABLE ROW LEVEL SECURITY;
ALTER TABLE research.removed FORCE ROW LEVEL SECURITY;
CREATE POLICY removed_operations ON research.removed TO catalog_migration USING (true);

CREATE FUNCTION research.removal_key(action text, k bytea) RETURNS bytea
LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog,pg_temp AS $$
    SELECT sha256(convert_to(action,'UTF8')||k)
$$;

-- The caller locks the member first. Deleting the job also settles unsent work and removes events.
CREATE FUNCTION research.discard(uid uuid,task uuid) RETURNS boolean
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE sent_attempt bigint; request_hash bytea; day_start timestamptz;
BEGIN
    DELETE FROM research.job WHERE id=task AND member_id=uid
        RETURNING research.removal_key(operation,request_key),date_trunc('day',created_at,'UTC'),generation
        INTO request_hash,day_start,sent_attempt;
    IF NOT FOUND THEN RETURN false; END IF;
    -- Search already records its own attempt when it dispatches.
    UPDATE billing.reservation SET removed_attempt=sent_attempt
        WHERE job_id=task AND dispatched_at IS NOT NULL AND search_attempt IS NULL
            AND status='ReconciliationRequired' AND observed IS NULL AND sent_attempt>0;
    -- Keep only the replay marker when there is no current charge to count.
    IF day_start<date_trunc('month',clock_timestamp(),'UTC') OR EXISTS (
        SELECT FROM billing.reservation WHERE job_id=task AND spent=0
    ) THEN
        day_start:=NULL;
    END IF;
    INSERT INTO research.removed(member_id,key_hash,charge_id,charged_at)
        VALUES(uid,request_hash,CASE WHEN day_start IS NOT NULL THEN task END,day_start);
    RETURN true;
END $$;

CREATE FUNCTION accounts.remove_request(token bytea, task uuid) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid:=nullif(current_setting('app.account_id',true),'')::uuid;
    deadline timestamptz;
BEGIN
    PERFORM 1 FROM accounts.member WHERE id=uid FOR NO KEY UPDATE;
    SELECT least(expires_at,issued_at+interval '5 minutes') INTO deadline FROM accounts.session
        WHERE digest=token AND account_id=uid AND issued_at IS NOT NULL AND issued_at<=clock_timestamp()
        FOR SHARE;
    IF deadline IS NULL OR deadline<=clock_timestamp() THEN RETURN 403; END IF;
    IF NOT research.discard(uid,task) THEN RETURN 404; END IF;
    -- A job, receipt or independent refresh can delay deletion beyond the sign-in window.
    IF deadline<=clock_timestamp() THEN RAISE EXCEPTION USING ERRCODE='P0403'; END IF;
    RETURN 204;
EXCEPTION WHEN SQLSTATE 'P0403' THEN RETURN 403;
END $$;
GRANT EXECUTE ON FUNCTION accounts.remove_request TO catalog_account;

-- Read the latest reconciliation amount for both the reservation decision and the library.
CREATE FUNCTION research.usage_for(uid uuid, stamp timestamptz)
RETURNS TABLE(today numeric,month numeric,in_progress bigint)
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH records AS (
        SELECT id,created_at,state IN ('Running','Queued') AS active
        FROM research.job
        WHERE member_id=uid AND (created_at>=date_trunc('month',stamp,'UTC') OR state IN ('Running','Queued'))
        UNION ALL
        SELECT charge_id,charged_at,false FROM research.removed
        WHERE member_id=uid AND charge_id IS NOT NULL AND charged_at>=date_trunc('month',stamp,'UTC')
    )
    SELECT coalesce(sum(coalesce(r.spent,greatest(r.observed,r.ceiling))) FILTER
            (WHERE j.created_at>=date_trunc('day',stamp,'UTC')),0),
        coalesce(sum(coalesce(r.spent,greatest(r.observed,r.ceiling))) FILTER
            (WHERE j.created_at>=date_trunc('month',stamp,'UTC')),0),
        count(*) FILTER (WHERE j.active)
    FROM records j JOIN billing.reservation r ON r.job_id=j.id
$$;

CREATE OR REPLACE FUNCTION research.reserve(token bytea, action text, k bytea, body_hash bytea, request jsonb)
RETURNS TABLE(code integer, task uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid; existing research.job%ROWTYPE; limits billing.policy%ROWTYPE;
    now_at timestamptz; amount bigint; used_today numeric; used_month numeric; active integer;
BEGIN
    uid:=accounts.premium_member(token,true);
    IF uid IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
    SELECT * INTO existing FROM research.job WHERE member_id=uid AND operation=action AND request_key=k;
    IF FOUND THEN
        IF existing.fingerprint=body_hash THEN RETURN QUERY SELECT 200,existing.id;
        ELSE RETURN QUERY SELECT 409,NULL::uuid; END IF;
        RETURN;
    END IF;
    IF EXISTS (SELECT FROM research.removed
        WHERE member_id=uid AND key_hash=research.removal_key(action,k)) THEN
        RETURN QUERY SELECT 409,NULL::uuid; RETURN;
    END IF;
    SELECT * INTO limits FROM billing.policy FOR SHARE;
    IF NOT FOUND THEN RETURN QUERY SELECT 503,NULL::uuid; RETURN; END IF;
    IF accounts.premium_member(token,true) IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
    IF jsonb_typeof(request->'variantIds') IS DISTINCT FROM 'array' OR EXISTS (
        SELECT FROM jsonb_array_elements_text(request->'variantIds') AS selected(id)
        WHERE NOT EXISTS (SELECT FROM read_model.variant_ids v WHERE v.id=selected.id)
    ) THEN RETURN QUERY SELECT 422,NULL::uuid; RETURN; END IF;
    amount:=CASE WHEN action='assistant' THEN limits.assistant ELSE limits.research END;
    now_at:=clock_timestamp();
    SELECT today,month,in_progress INTO used_today,used_month,active FROM research.usage_for(uid,now_at);
    IF active>=limits.concurrency OR used_today+amount>limits.daily OR used_month+amount>limits.monthly THEN
        RETURN QUERY SELECT 429,NULL::uuid; RETURN;
    END IF;
    INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,created_at)
        VALUES(uid,action,k,body_hash,request,limits.provider,now_at) RETURNING id INTO task;
    INSERT INTO billing.reservation(job_id,ceiling) VALUES(task,amount);
    code:=202;
    RETURN NEXT;
END $$;

CREATE OR REPLACE FUNCTION research.library(token bytea, cursor_id uuid) RETURNS jsonb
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
    )
    SELECT (SELECT coalesce(jsonb_agg(jsonb_build_object('id',id,'createdAt',created_at,'state',state)
        ORDER BY created_at DESC,id DESC),'[]') FROM rows),
        (SELECT jsonb_build_object('asOf',stamp,'researchCeilingMicros',p.research,
        'dailyRemainingMicros',greatest(0,p.daily-t.today),'monthlyRemainingMicros',greatest(0,p.monthly-t.month),
        'openSlots',greatest(0,p.concurrency-t.in_progress))
        FROM research.usage_for(uid,stamp) t CROSS JOIN billing.policy p) INTO page,quota;
    IF accounts.premium_member(token,false) IS DISTINCT FROM uid THEN RETURN jsonb_build_object('code',403); END IF;
    RETURN jsonb_build_object('items',page-20,'next',CASE WHEN jsonb_array_length(page)>20 THEN page#>'{19,id}' END,
        'allowance',quota);
END $$;

CREATE OR REPLACE FUNCTION research.settle_result(task uuid,attempt bigint,outcome text,actual bigint,answer jsonb)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE expiry timestamptz; item research.job%ROWTYPE; sent boolean;
BEGIN
    SELECT m.premium_until INTO expiry FROM accounts.member m JOIN research.job j ON j.member_id=m.id
        WHERE j.id=task FOR SHARE OF m;
    SELECT * INTO item FROM research.job WHERE id=task FOR UPDATE;
    IF NOT FOUND THEN
        -- A late receipt can inform reconciliation, never recreate the deleted job.
        UPDATE billing.reservation SET observed=actual
            WHERE job_id=task AND removed_attempt=attempt AND status='ReconciliationRequired'
                AND observed IS NULL AND actual>=0 AND outcome IN ('Completed','Failed','Interrupted');
        RETURN false;
    END IF;
    IF item.state<>'Running' OR item.generation IS DISTINCT FROM attempt
        OR item.lease_end<=clock_timestamp() THEN RETURN false; END IF;
    IF outcome IS NULL OR outcome NOT IN ('Completed','Interrupted','Failed') OR actual<0 THEN RETURN false; END IF;
    SELECT dispatched_at IS NOT NULL INTO sent FROM billing.reservation WHERE job_id=task;
    IF NOT sent AND (outcome<>'Failed' OR actual>0) THEN RETURN false; END IF;
    IF NOT membership.entitled(expiry,clock_timestamp()) THEN
        outcome:='Cancelled';
    ELSIF outcome='Completed' AND research.valid_report(answer,item.rights_version,item.publication_version) IS NOT TRUE THEN
        outcome:='Failed';
    END IF;
    UPDATE research.job SET state=outcome,sequence=sequence+1,lease_end=NULL,
        report=CASE WHEN outcome='Completed' THEN answer END
        WHERE id=task;
    PERFORM billing.close_reservation(task,actual,outcome='Completed');
    RETURN true;
END $$;

-- Remove old account-to-charge links in bounded batches, even on an idle worker.
ALTER FUNCTION research.claim(text) RENAME TO next_job;
REVOKE EXECUTE ON FUNCTION research.next_job FROM catalog_intelligence;
CREATE FUNCTION research.claim(route text)
RETURNS TABLE(task uuid,attempt bigint,operation text,intent jsonb,ceiling bigint)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    WITH expired AS (
        SELECT member_id,key_hash FROM research.removed
        WHERE charge_id IS NOT NULL AND charged_at<date_trunc('month',statement_timestamp(),'UTC')
        ORDER BY charged_at,member_id LIMIT 100 FOR UPDATE SKIP LOCKED
    )
    UPDATE research.removed r SET charge_id=NULL,charged_at=NULL
        FROM expired e WHERE (r.member_id,r.key_hash)=(e.member_id,e.key_hash);
    RETURN QUERY SELECT * FROM research.next_job(route);
END $$;
GRANT EXECUTE ON FUNCTION research.claim TO catalog_intelligence;
COMMIT;
