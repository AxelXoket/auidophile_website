BEGIN;
CREATE ROLE catalog_intelligence NOLOGIN;
CREATE ROLE catalog_billing NOLOGIN;
CREATE SCHEMA research AUTHORIZATION catalog_migration;
CREATE SCHEMA billing AUTHORIZATION catalog_migration;
SET LOCAL ROLE catalog_migration;

-- No policy means no provider calls. Amounts are integer millionths of a US dollar.
CREATE TABLE billing.policy (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    provider text NOT NULL CHECK (provider IN ('local','openrouter')),
    assistant bigint NOT NULL CHECK (assistant > 0),
    research bigint NOT NULL CHECK (research >= assistant),
    daily bigint NOT NULL CHECK (daily >= research),
    monthly bigint NOT NULL CHECK (monthly >= research),
    concurrency integer NOT NULL CHECK (concurrency BETWEEN 1 AND 100)
);

-- A reservation contains no member ID or prompt. Unresolved costs survive account erasure.
CREATE TABLE billing.reservation (
    job_id uuid PRIMARY KEY,
    ceiling bigint NOT NULL CHECK (ceiling > 0),
    status text NOT NULL DEFAULT 'Reserved' CHECK (status IN
        ('Reserved','Settled','Released','PartiallySettled','ReconciliationRequired')),
    spent bigint CHECK (spent >= 0),
    observed bigint CHECK (observed >= 0),
    dispatched_at timestamptz,
    CHECK ((spent IS NULL) = (status IN ('Reserved','ReconciliationRequired'))),
    CHECK (status <> 'Released' OR spent=0)
);

CREATE TABLE research.job (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    member_id uuid NOT NULL REFERENCES accounts.member ON DELETE CASCADE,
    operation text NOT NULL CHECK (operation IN ('assistant','research')),
    request_key bytea NOT NULL CHECK (octet_length(request_key)=32),
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint)=32),
    intent jsonb NOT NULL CHECK (jsonb_typeof(intent)='object' AND pg_column_size(intent)<=16384),
    provider text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    state text NOT NULL DEFAULT 'Queued' CHECK (state IN
        ('Queued','Running','Completed','Failed','Interrupted','Cancelled')),
    generation bigint NOT NULL DEFAULT 0,
    lease_end timestamptz,
    sequence bigint NOT NULL DEFAULT 3,
    report jsonb CHECK (jsonb_typeof(report)='object' AND pg_column_size(report)<=65536),
    rights_version bigint,
    publication_version bigint,
    UNIQUE(member_id,operation,request_key),
    CHECK ((state='Running') = (lease_end IS NOT NULL)),
    CHECK ((state='Completed') = (report IS NOT NULL))
);
CREATE INDEX member_job_time ON research.job(member_id,created_at);
CREATE INDEX job_ready ON research.job(provider,created_at,id) WHERE state='Queued';
CREATE INDEX job_timeout ON research.job(lease_end) WHERE state='Running';
CREATE TABLE research.event (
    job_id uuid NOT NULL REFERENCES research.job ON DELETE CASCADE,
    sequence bigint NOT NULL,
    state text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (job_id,sequence)
);

ALTER TABLE research.job ENABLE ROW LEVEL SECURITY;
ALTER TABLE research.job FORCE ROW LEVEL SECURITY;
ALTER TABLE research.event ENABLE ROW LEVEL SECURITY;
ALTER TABLE research.event FORCE ROW LEVEL SECURITY;
ALTER TABLE billing.reservation ENABLE ROW LEVEL SECURITY;
ALTER TABLE billing.reservation FORCE ROW LEVEL SECURITY;
-- Runtime roles can only execute narrow entry points. Workers have no table grants.
CREATE POLICY job_operations ON research.job TO catalog_migration USING (true);
CREATE POLICY event_operations ON research.event TO catalog_migration USING (true);
CREATE POLICY reservation_operations ON billing.reservation TO catalog_migration USING (true);

CREATE FUNCTION research.track() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='INSERT' THEN
        INSERT INTO research.event(job_id,sequence,state)
        VALUES(NEW.id,1,'Created'),(NEW.id,2,'Authorized'),(NEW.id,3,'Queued');
    ELSIF TG_OP='DELETE' THEN
        UPDATE billing.reservation SET
            status=CASE WHEN dispatched_at IS NULL THEN 'Released' ELSE 'ReconciliationRequired' END,
            spent=CASE WHEN dispatched_at IS NULL THEN 0 END
        WHERE job_id=OLD.id AND status='Reserved';
    ELSIF NEW.sequence<>OLD.sequence THEN
        INSERT INTO research.event(job_id,sequence,state) VALUES(NEW.id,NEW.sequence,NEW.state);
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER research_history AFTER INSERT OR UPDATE OR DELETE ON research.job
    FOR EACH ROW EXECUTE FUNCTION research.track();

-- Always lock the member before a job. Check the clock after waiting for that lock.
CREATE FUNCTION accounts.premium_member(token bytea, writing boolean) RETURNS uuid
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid; expiry timestamptz;
BEGIN
    SELECT account_id INTO uid FROM accounts.session WHERE digest=token;
    IF uid IS NULL OR uid IS DISTINCT FROM nullif(current_setting('app.account_id', true),'')::uuid
        THEN RETURN NULL; END IF;
    IF writing THEN
        SELECT premium_until INTO expiry FROM accounts.member WHERE id=uid FOR NO KEY UPDATE;
    ELSE
        SELECT premium_until INTO expiry FROM accounts.member WHERE id=uid FOR SHARE;
    END IF;
    IF expiry IS NULL OR expiry<=clock_timestamp() OR NOT EXISTS
        (SELECT FROM accounts.session WHERE digest=token AND account_id=uid AND expires_at>clock_timestamp())
        THEN RETURN NULL; END IF;
    RETURN uid;
END $$;

CREATE FUNCTION research.enabled(token bytea) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS(SELECT FROM billing.policy) OR EXISTS(
        SELECT FROM accounts.session s JOIN research.job j ON j.member_id=s.account_id
        WHERE s.digest=token AND s.expires_at>statement_timestamp())
$$;

CREATE FUNCTION research.submit(token bytea, action text, k bytea, body_hash bytea, request jsonb)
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
    SELECT * INTO limits FROM billing.policy FOR SHARE;
    IF NOT FOUND THEN RETURN QUERY SELECT 503,NULL::uuid; RETURN; END IF;
    IF accounts.premium_member(token,true) IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
    IF jsonb_typeof(request->'variantIds') IS DISTINCT FROM 'array' OR EXISTS (
        SELECT FROM jsonb_array_elements_text(request->'variantIds') AS selected(id)
        WHERE NOT EXISTS (SELECT FROM read_model.variant_ids v WHERE v.id=selected.id)
    ) THEN RETURN QUERY SELECT 422,NULL::uuid; RETURN; END IF;
    amount:=CASE WHEN action='assistant' THEN limits.assistant ELSE limits.research END;
    now_at:=clock_timestamp();
    SELECT coalesce(sum(coalesce(r.spent,greatest(r.observed,r.ceiling))) FILTER (WHERE j.created_at>=date_trunc('day',now_at,'UTC')),0),
        coalesce(sum(coalesce(r.spent,greatest(r.observed,r.ceiling))) FILTER (WHERE j.created_at>=date_trunc('month',now_at,'UTC')),0),
        count(*) FILTER(WHERE j.state IN ('Running','Queued'))
    INTO used_today,used_month,active FROM research.job j JOIN billing.reservation r ON r.job_id=j.id
    WHERE j.member_id=uid AND (j.created_at>=date_trunc('month',now_at,'UTC') OR j.state IN ('Running','Queued'));
    IF active>=limits.concurrency OR used_today+amount>limits.daily OR used_month+amount>limits.monthly THEN
        RETURN QUERY SELECT 429,NULL::uuid; RETURN;
    END IF;
    INSERT INTO research.job(member_id,operation,request_key,fingerprint,intent,provider,created_at)
        VALUES(uid,action,k,body_hash,request,limits.provider,now_at) RETURNING id INTO task;
    INSERT INTO billing.reservation(job_id,ceiling) VALUES(task,amount);
    code:=202;
    RETURN NEXT;
END $$;

CREATE FUNCTION billing.close_reservation(task uuid,actual bigint,success boolean) RETURNS void
LANGUAGE sql SET search_path=pg_catalog,pg_temp AS $$
    UPDATE billing.reservation SET
        status=CASE WHEN dispatched_at IS NULL THEN 'Released'
            WHEN actual IS NULL OR actual>ceiling THEN 'ReconciliationRequired'
            WHEN actual=0 AND NOT success THEN 'Released'
            WHEN success OR actual>=ceiling THEN 'Settled' ELSE 'PartiallySettled' END,
        observed=actual,
        spent=CASE WHEN dispatched_at IS NULL THEN 0 WHEN actual<=ceiling THEN actual END
    WHERE job_id=task AND status='Reserved'
$$;

CREATE FUNCTION billing.reconcile(task uuid,actual bigint) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF actual IS NULL OR actual<0 THEN RETURN false; END IF;
    UPDATE billing.reservation SET spent=actual,
        status=CASE WHEN actual=0 THEN 'Released' WHEN actual<ceiling THEN 'PartiallySettled' ELSE 'Settled' END
    WHERE job_id=task AND status='ReconciliationRequired';
    RETURN FOUND;
END $$;

CREATE VIEW billing.unresolved WITH (security_barrier=true) AS
    SELECT job_id,ceiling,observed,dispatched_at FROM billing.reservation WHERE status='ReconciliationRequired';

CREATE FUNCTION research.stop(task uuid,reason text) RETURNS boolean
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    UPDATE research.job SET state=reason,sequence=sequence+1,lease_end=NULL
        WHERE id=task AND state IN ('Queued','Running');
    IF NOT FOUND THEN RETURN false; END IF;
    PERFORM billing.close_reservation(task,NULL,false);
    RETURN true;
END $$;

CREATE FUNCTION research.cancel(token bytea,task uuid) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid;
BEGIN
    uid:=accounts.premium_member(token,true);
    IF uid IS NULL THEN RETURN 403; END IF;
    IF NOT EXISTS(SELECT FROM research.job WHERE id=task AND member_id=uid) THEN RETURN 404; END IF;
    PERFORM research.stop(task,'Cancelled');
    RETURN 204;
END $$;

CREATE FUNCTION research.withdraw() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF NEW.premium_until IS NULL OR NEW.premium_until<=clock_timestamp()
        OR OLD.premium_until IS NULL OR OLD.premium_until<=clock_timestamp() THEN
        PERFORM research.stop(id,'Cancelled') FROM research.job
            WHERE member_id=NEW.id AND state IN ('Queued','Running') ORDER BY id;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER end_research AFTER UPDATE OF premium_until ON accounts.member
    FOR EACH ROW EXECUTE FUNCTION research.withdraw();

CREATE FUNCTION research.disable_route() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='DELETE' OR NEW.provider<>OLD.provider THEN
        PERFORM research.stop(id,'Cancelled') FROM research.job
            WHERE provider=OLD.provider AND state IN ('Queued','Running') ORDER BY id;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER retire_route AFTER DELETE OR UPDATE OF provider ON billing.policy
    FOR EACH ROW EXECUTE FUNCTION research.disable_route();

-- The job row is the durable work item. Dispatch is recorded before any external side effect.
CREATE FUNCTION research.claim(route text)
RETURNS TABLE(task uuid,attempt bigint,operation text,intent jsonb,ceiling bigint)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item research.job%ROWTYPE; expiry timestamptz; started timestamptz;
BEGIN
    FOR item IN SELECT j.* FROM research.job j
        WHERE j.provider=route AND (j.state='Queued' OR (j.state='Running' AND j.lease_end<=clock_timestamp()))
        ORDER BY j.created_at,j.id LIMIT 32
    LOOP
        SELECT premium_until INTO expiry FROM accounts.member WHERE id=item.member_id FOR SHARE SKIP LOCKED;
        IF NOT FOUND THEN CONTINUE; END IF;
        SELECT j.* INTO item FROM research.job j WHERE j.id=item.id AND
            (j.state='Queued' OR (j.state='Running' AND j.lease_end<=clock_timestamp())) FOR UPDATE SKIP LOCKED;
        IF NOT FOUND THEN CONTINUE; END IF;
        SELECT r.dispatched_at,r.ceiling INTO started,ceiling FROM billing.reservation r WHERE r.job_id=item.id;
        IF expiry IS NULL OR expiry<=clock_timestamp() THEN
            PERFORM research.stop(item.id,'Cancelled');
        ELSIF started IS NOT NULL THEN
            PERFORM research.stop(item.id,'Interrupted');
        ELSIF item.generation>=3 OR item.created_at<=clock_timestamp()-interval '30 minutes' THEN
            PERFORM research.stop(item.id,'Failed');
        ELSIF EXISTS (SELECT FROM billing.policy WHERE provider=route) THEN
            UPDATE research.job SET state='Running',generation=generation+1,sequence=sequence+1,
                lease_end=clock_timestamp()+interval '90 seconds' WHERE id=item.id RETURNING generation INTO attempt;
            task:=item.id; operation:=item.operation; intent:=item.intent;
            RETURN NEXT;
            RETURN;
        END IF;
    END LOOP;
END $$;

CREATE FUNCTION research.context(task uuid,attempt bigint) RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH job AS (
        SELECT j.*, m.premium_until FROM research.job j JOIN accounts.member m ON m.id=j.member_id
        WHERE j.id=task AND j.state='Running' AND j.generation=attempt AND j.lease_end>statement_timestamp()
            AND m.premium_until>statement_timestamp()
    ), choices AS (
        SELECT id,body FROM projection.variant
        UNION ALL SELECT id,variant FROM projection.verified
    )
    SELECT jsonb_build_object('rights',p.rights,'version',p.publication+p.refresh_version,'variants',
        coalesce((SELECT jsonb_agg(jsonb_build_object('id',v.id,'brand',v.body->>'Brand',
            'model',v.body->>'Model','form',v.body->>'Form') ORDER BY v.id) FROM (
            SELECT id,body FROM choices
            WHERE jsonb_array_length(j.intent->'variantIds')=0 OR (j.intent->'variantIds') ? id
            ORDER BY id LIMIT 40) v),'[]'::jsonb))
    FROM projection.checkpoint p CROSS JOIN job j
$$;

CREATE FUNCTION research.valid_report(answer jsonb,rights bigint,publication bigint)
RETURNS boolean LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (SELECT FROM projection.checkpoint p WHERE p.rights=$2 AND p.publication+p.refresh_version=$3)
        AND jsonb_typeof(answer->'choices')='array'
        AND NOT EXISTS (
            SELECT FROM jsonb_array_elements(answer->'choices') choice
            WHERE NOT EXISTS (SELECT FROM read_model.variant_ids v WHERE v.id=choice->>'variantId'))
$$;

CREATE FUNCTION research.dispatch(task uuid,attempt bigint,rights bigint,publication bigint) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE expiry timestamptz; item research.job%ROWTYPE;
BEGIN
    SELECT m.premium_until INTO expiry FROM accounts.member m JOIN research.job j ON j.member_id=m.id
        WHERE j.id=task FOR SHARE OF m;
    SELECT * INTO item FROM research.job WHERE id=task FOR UPDATE;
    IF NOT FOUND OR item.state<>'Running' OR item.generation IS DISTINCT FROM attempt
        OR item.lease_end<=clock_timestamp() THEN RETURN false; END IF;
    IF expiry IS NULL OR expiry<=clock_timestamp() THEN
        PERFORM research.stop(task,'Cancelled'); RETURN false;
    END IF;
    IF NOT EXISTS (SELECT FROM billing.policy WHERE provider=item.provider)
        OR NOT EXISTS (SELECT FROM projection.checkpoint p WHERE p.rights=$3 AND p.publication+p.refresh_version=$4)
        THEN RETURN false; END IF;
    UPDATE billing.reservation SET dispatched_at=clock_timestamp()
        WHERE job_id=task AND status='Reserved' AND dispatched_at IS NULL;
    IF NOT FOUND THEN RETURN false; END IF;
    UPDATE research.job SET rights_version=$3,publication_version=$4 WHERE id=task;
    RETURN true;
END $$;

CREATE FUNCTION research.finish(task uuid,attempt bigint,outcome text,actual bigint,answer jsonb)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE expiry timestamptz; item research.job%ROWTYPE; sent boolean;
BEGIN
    SELECT m.premium_until INTO expiry FROM accounts.member m JOIN research.job j ON j.member_id=m.id
        WHERE j.id=task FOR SHARE OF m;
    SELECT * INTO item FROM research.job WHERE id=task FOR UPDATE;
    IF NOT FOUND OR item.state<>'Running' OR item.generation IS DISTINCT FROM attempt
        OR item.lease_end<=clock_timestamp() THEN RETURN false; END IF;
    IF outcome IS NULL OR outcome NOT IN ('Completed','Interrupted','Failed') OR actual<0 THEN RETURN false; END IF;
    SELECT dispatched_at IS NOT NULL INTO sent FROM billing.reservation WHERE job_id=task;
    IF NOT sent AND (outcome<>'Failed' OR actual>0) THEN RETURN false; END IF;
    IF expiry IS NULL OR expiry<=clock_timestamp() THEN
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

CREATE FUNCTION research.read_job(token bytea,task uuid,after_seq bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid; item research.job%ROWTYPE; charge billing.reservation%ROWTYPE;
BEGIN
    uid:=accounts.premium_member(token,false);
    IF uid IS NULL THEN RETURN jsonb_build_object('code',403); END IF;
    SELECT * INTO item FROM research.job WHERE id=task AND member_id=uid FOR SHARE;
    IF NOT FOUND THEN RETURN jsonb_build_object('code',404); END IF;
    IF accounts.premium_member(token,false) IS NULL THEN RETURN jsonb_build_object('code',403); END IF;
    IF after_seq<0 OR after_seq>item.sequence OR (after_seq>0 AND NOT EXISTS
        (SELECT FROM research.event WHERE job_id=task AND sequence=after_seq))
        THEN RETURN jsonb_build_object('code',410); END IF;
    SELECT * INTO charge FROM billing.reservation WHERE job_id=task;
    RETURN jsonb_build_object('id',task,'operation',item.operation,'state',item.state,'sequence',item.sequence,
        'cost',jsonb_build_object('state',charge.status,'ceilingMicros',charge.ceiling,'spentMicros',charge.spent),
        'report',CASE WHEN after_seq IS NULL AND research.valid_report(item.report,item.rights_version,item.publication_version)
            THEN item.report END,
        'events',CASE WHEN after_seq IS NOT NULL THEN coalesce((
            SELECT jsonb_agg(jsonb_build_object('sequence',sequence,'state',state,'time',occurred_at) ORDER BY sequence)
            FROM research.event WHERE job_id=task AND sequence>after_seq),'[]') END);
END $$;

GRANT USAGE ON SCHEMA research TO catalog_account,catalog_intelligence;
GRANT EXECUTE ON FUNCTION research.enabled,research.submit,research.read_job,research.cancel TO catalog_account;
GRANT EXECUTE ON FUNCTION research.claim,research.context,research.dispatch,research.finish TO catalog_intelligence;
GRANT USAGE ON SCHEMA billing TO catalog_billing;
GRANT SELECT ON billing.unresolved TO catalog_billing;
GRANT EXECUTE ON FUNCTION billing.reconcile TO catalog_billing;
COMMIT;
