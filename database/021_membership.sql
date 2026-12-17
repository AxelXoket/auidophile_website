BEGIN;
CREATE ROLE catalog_membership NOLOGIN;
CREATE SCHEMA membership AUTHORIZATION catalog_migration;
SET LOCAL ROLE catalog_migration;

-- Only the trusted enrollment process can bind a payment reference to an account.
CREATE TABLE membership.subscription (
    member_id uuid PRIMARY KEY REFERENCES accounts.member ON DELETE CASCADE,
    reference uuid NOT NULL UNIQUE DEFAULT gen_random_uuid(),
    revision bigint NOT NULL DEFAULT 0 CHECK (revision>=0),
    state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','paid','ending','past_due','revoked')),
    cadence text CHECK (cadence IN ('monthly','yearly')),
    paid_until timestamptz,
    CHECK ((paid_until IS NULL)=(cadence IS NULL)),
    CHECK ((state IN ('pending','revoked'))=(paid_until IS NULL))
);
CREATE TABLE membership.receipt (
    event_id uuid PRIMARY KEY,
    reference uuid NOT NULL REFERENCES membership.subscription(reference) ON DELETE CASCADE,
    revision bigint NOT NULL CHECK (revision>0),
    digest bytea NOT NULL CHECK (octet_length(digest)=32),
    UNIQUE(reference,revision)
);
ALTER TABLE membership.subscription ENABLE ROW LEVEL SECURITY;
ALTER TABLE membership.subscription FORCE ROW LEVEL SECURITY;
ALTER TABLE membership.receipt ENABLE ROW LEVEL SECURITY;
ALTER TABLE membership.receipt FORCE ROW LEVEL SECURITY;
CREATE POLICY subscription_operations ON membership.subscription TO catalog_migration USING (true);
CREATE POLICY receipt_operations ON membership.receipt TO catalog_migration USING (true);

-- Historical timestamps must fit a four-digit UTC year in API responses.
CREATE FUNCTION membership.api_timestamp(value timestamptz) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog,pg_temp AS $$
    SELECT value>=timestamptz '0001-01-01 00:00:00+00' AND value<timestamptz '10000-01-01 00:00:00+00'
$$;

CREATE FUNCTION membership.entitled(expiry timestamptz, cutoff timestamptz) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT coalesce(membership.api_timestamp(expiry) AND expiry>cutoff,false)
$$;

CREATE FUNCTION membership.enroll(account uuid) RETURNS uuid
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE result uuid;
BEGIN
    PERFORM 1 FROM accounts.member WHERE id=account FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    INSERT INTO membership.subscription(member_id) VALUES(account) ON CONFLICT DO NOTHING;
    SELECT reference INTO result FROM membership.subscription WHERE member_id=account;
    RETURN result;
END $$;

CREATE FUNCTION membership.apply_event(event_key uuid,body_hash bytea,ref uuid,version_number bigint,
    new_state text,plan text,paid_through timestamptz,signed_at timestamptz) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE sub membership.subscription%ROWTYPE; account uuid; receipt membership.receipt%ROWTYPE;
    locked_at timestamptz; until_at timestamptz; current_until timestamptz;
BEGIN
    IF event_key IS NULL OR body_hash IS NULL OR octet_length(body_hash)<>32 OR ref IS NULL
        OR version_number IS NULL OR version_number<1 OR signed_at IS NULL OR NOT isfinite(signed_at)
        OR signed_at<>date_trunc('second',signed_at) OR paid_through<>date_trunc('second',paid_through)
        OR new_state IS NULL OR new_state NOT IN ('paid','ending','past_due','revoked')
        OR (new_state='revoked' AND (plan IS NOT NULL OR paid_through IS NOT NULL))
        OR (new_state<>'revoked' AND (plan IS NULL OR plan NOT IN ('monthly','yearly')
            OR paid_through IS NULL OR NOT isfinite(paid_through))) THEN RETURN 422; END IF;

    -- Lock in the same order as account deletion, research cancellation and alerts.
    SELECT m.id,m.premium_until INTO account,current_until
        FROM accounts.member m JOIN membership.subscription s ON s.member_id=m.id
        WHERE s.reference=ref FOR UPDATE OF m;
    IF NOT FOUND THEN RETURN 404; END IF;
    SELECT * INTO sub FROM membership.subscription WHERE reference=ref AND member_id=account FOR UPDATE;
    IF NOT FOUND THEN RETURN 404; END IF;
    locked_at:=clock_timestamp();
    IF abs(extract(epoch FROM date_trunc('second',locked_at)-signed_at))>300 THEN RETURN 401; END IF;

    SELECT * INTO receipt FROM membership.receipt WHERE event_id=event_key;
    IF FOUND THEN
        IF receipt.reference=ref AND receipt.revision=version_number AND receipt.digest=body_hash THEN RETURN 204; END IF;
        RETURN 409;
    END IF;
    IF version_number=sub.revision THEN RETURN 409; END IF;

    IF version_number>sub.revision AND new_state='paid' THEN
        IF paid_through<=locked_at OR paid_through>date_add(locked_at,
            CASE plan WHEN 'monthly' THEN interval '32 days' ELSE interval '367 days' END,'UTC') THEN RETURN 422; END IF;
        IF membership.api_timestamp(sub.paid_until) AND paid_through<sub.paid_until THEN RETURN 409; END IF;
        until_at:=paid_through;
    ELSIF version_number>sub.revision AND new_state IN ('ending','past_due') THEN
        -- A payment problem or scheduled cancellation cannot confer time on its own.
        IF NOT membership.api_timestamp(paid_through) OR plan IS DISTINCT FROM sub.cadence OR paid_through IS DISTINCT FROM sub.paid_until
            OR current_until IS DISTINCT FROM sub.paid_until THEN RETURN 409; END IF;
        until_at:=sub.paid_until;
    END IF;
    IF membership.api_timestamp(current_until) AND until_at<current_until THEN RETURN 409; END IF;
    -- Bind stale deliveries too. Reusing an accepted event ID must never change access.
    INSERT INTO membership.receipt VALUES(event_key,ref,version_number,body_hash)
        ON CONFLICT DO NOTHING;
    IF NOT FOUND THEN RETURN 409; END IF;
    IF version_number<sub.revision THEN RETURN 204; END IF;
    UPDATE membership.subscription SET revision=version_number,state=new_state,cadence=plan,paid_until=until_at
        WHERE member_id=account;
    UPDATE accounts.member SET premium_until=until_at WHERE id=account AND premium_until IS DISTINCT FROM until_at;
    RETURN 204;
END $$;

CREATE FUNCTION membership.status_for(token bytea) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
DECLARE expiry timestamptz; sub membership.subscription%ROWTYPE; account uuid; checked_at timestamptz;
BEGIN
    account:=nullif(current_setting('app.account_id',true),'')::uuid;
    SELECT premium_until INTO expiry FROM accounts.member WHERE id=account FOR SHARE;
    IF NOT FOUND OR NOT EXISTS (SELECT FROM accounts.session WHERE digest=token AND account_id=account
        AND expires_at>clock_timestamp()) THEN RETURN NULL; END IF;
    IF NOT membership.api_timestamp(expiry) THEN
        RAISE EXCEPTION 'Invalid subscription date.' USING ERRCODE='22008';
    END IF;
    SELECT * INTO sub FROM membership.subscription WHERE member_id=account;
    checked_at:=clock_timestamp();
    RETURN jsonb_build_object('plan',CASE WHEN membership.entitled(expiry,checked_at) THEN 'premium' ELSE 'free' END,
        'state',CASE WHEN expiry IS NOT NULL AND expiry<=checked_at THEN 'expired'
            WHEN expiry IS NOT NULL AND sub.paid_until IS DISTINCT FROM expiry THEN 'active'
            WHEN expiry IS NULL AND sub.paid_until IS NOT NULL THEN 'revoked'
            ELSE coalesce(sub.state,'none') END,
        'cadence',CASE WHEN expiry=sub.paid_until THEN sub.cadence END,'paidUntil',expiry);
END $$;

GRANT USAGE ON SCHEMA membership TO catalog_account,catalog_membership;
GRANT EXECUTE ON FUNCTION membership.status_for TO catalog_account;
GRANT EXECUTE ON FUNCTION membership.apply_event TO catalog_membership;
-- Apply the same rule to existing databases without rewriting earlier account rows.
-- Keep the original function signatures, grants and account-before-job lock order.
CREATE OR REPLACE FUNCTION accounts.enter_session(token_hash bytea, closing boolean DEFAULT false)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE member_id uuid; premium boolean;
BEGIN
    SELECT account_id INTO member_id FROM accounts.session WHERE digest = token_hash;
    IF NOT FOUND THEN RETURN NULL; END IF;
    -- Close requests serialize on the member before taking any session lock.
    IF closing THEN
        PERFORM 1 FROM accounts.member WHERE id = member_id FOR UPDATE;
    END IF;
    SELECT membership.entitled(premium_until,clock_timestamp()) INTO premium
    FROM accounts.member WHERE id = member_id FOR KEY SHARE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    PERFORM 1 FROM accounts.session
    WHERE digest = token_hash AND account_id = member_id AND expires_at > clock_timestamp()
    FOR KEY SHARE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    PERFORM set_config('app.account_id', member_id::text, true);
    RETURN premium;
END $$;

CREATE OR REPLACE FUNCTION accounts.premium_member(token bytea, writing boolean) RETURNS uuid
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
    IF NOT membership.entitled(expiry,clock_timestamp()) OR NOT EXISTS
        (SELECT FROM accounts.session WHERE digest=token AND account_id=uid AND expires_at>clock_timestamp())
        THEN RETURN NULL; END IF;
    RETURN uid;
END $$;

CREATE OR REPLACE FUNCTION research.withdraw() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF NOT membership.entitled(NEW.premium_until,clock_timestamp())
        OR NOT membership.entitled(OLD.premium_until,clock_timestamp()) THEN
        PERFORM research.stop(id,'Cancelled') FROM research.job
            WHERE member_id=NEW.id AND state IN ('Queued','Running') ORDER BY id;
    END IF;
    RETURN NULL;
END $$;

CREATE OR REPLACE FUNCTION alerts.pause_member() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF NOT membership.entitled(OLD.premium_until,clock_timestamp())
        OR NOT membership.entitled(NEW.premium_until,clock_timestamp()) THEN
        UPDATE alerts.watch SET next_at='infinity',active=NULL,event_id=NULL,match_key=NULL,
            occurred_at=NULL,read_at=NULL WHERE member_id=NEW.id;
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION alerts.process_next() RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE w alerts.watch%ROWTYPE; current_member uuid; expiry timestamptz;
    observation record; signal boolean;
BEGIN
    -- Match the account lock order used by revocation, erasure and watch edits.
    SELECT m.id,m.premium_until INTO current_member,expiry FROM alerts.watch a
        JOIN accounts.member m ON m.id=a.member_id
        WHERE a.next_at<=statement_timestamp() AND membership.entitled(m.premium_until,statement_timestamp())
        ORDER BY a.next_at,a.id LIMIT 1 FOR SHARE OF m SKIP LOCKED;
    IF NOT FOUND THEN RETURN 'idle'; END IF;
    SELECT * INTO w FROM alerts.watch WHERE member_id=current_member AND next_at<=statement_timestamp()
        ORDER BY next_at,id LIMIT 1 FOR UPDATE SKIP LOCKED;
    IF NOT FOUND THEN RETURN 'idle'; END IF;
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    SELECT * INTO observation FROM alerts.observe(w);
    IF NOT membership.entitled(expiry,clock_timestamp()) THEN RETURN 'idle'; END IF;
    signal:=observation.hit IS TRUE AND CASE
        WHEN w.topic='restock' THEN w.active IS FALSE
        WHEN w.topic IN ('price','alternative') THEN
            w.active IS DISTINCT FROM true OR w.match_key IS DISTINCT FROM observation.evidence
        ELSE w.latest_start IS NULL OR
            (observation.starts_at,observation.notice_id)>(w.latest_start,w.latest_notice) END;
    UPDATE alerts.watch SET next_at=CASE WHEN observation.pause THEN 'infinity'::timestamptz
            ELSE clock_timestamp()+interval '1 minute' END,
        active=CASE WHEN w.topic='restock' THEN observation.hit ELSE coalesce(observation.hit,w.active) END,
        latest_start=CASE WHEN signal THEN observation.starts_at ELSE w.latest_start END,
        latest_notice=CASE WHEN signal THEN observation.notice_id ELSE w.latest_notice END,
        event_id=CASE WHEN signal THEN gen_random_uuid() WHEN observation.hit IS FALSE THEN NULL ELSE w.event_id END,
        occurred_at=CASE WHEN signal THEN clock_timestamp() ELSE w.occurred_at END,
        match_key=CASE WHEN signal THEN observation.evidence ELSE w.match_key END,
        read_at=CASE WHEN signal THEN NULL ELSE w.read_at END
    WHERE id=w.id;
    RETURN CASE WHEN signal THEN 'notified' ELSE 'evaluated' END;
END $$;

CREATE OR REPLACE FUNCTION research.claim(route text)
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
        IF NOT membership.entitled(expiry,clock_timestamp()) THEN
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

CREATE OR REPLACE FUNCTION research.context(task uuid,attempt bigint) RETURNS jsonb
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH job AS MATERIALIZED (
        SELECT research.shortlist(j.intent,j.provider) AS data,j.provider,r.ceiling,j.operation,j.intent
        FROM research.job j JOIN accounts.member m ON m.id=j.member_id
        JOIN billing.reservation r ON r.job_id=j.id
        WHERE j.id=task AND j.state='Running' AND j.generation=attempt AND j.lease_end>clock_timestamp()
            AND membership.entitled(m.premium_until,clock_timestamp())
    )
    SELECT jsonb_build_object('rights',p.rights,'version',p.publication+p.refresh_version,
        'route',provider,'ceiling',ceiling,'operation',operation,'intent',intent,
        'proof',research.proof(data),'variants',data->'variants','missing',data->'missing')
    FROM projection.checkpoint p CROSS JOIN job
$$;

CREATE OR REPLACE FUNCTION research.mark_dispatch(task uuid,attempt bigint,rights bigint,publication bigint) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE expiry timestamptz; item research.job%ROWTYPE;
BEGIN
    SELECT m.premium_until INTO expiry FROM accounts.member m JOIN research.job j ON j.member_id=m.id
        WHERE j.id=task FOR SHARE OF m;
    SELECT * INTO item FROM research.job WHERE id=task FOR UPDATE;
    IF NOT FOUND OR item.state<>'Running' OR item.generation IS DISTINCT FROM attempt
        OR item.lease_end<=clock_timestamp() THEN RETURN false; END IF;
    IF NOT membership.entitled(expiry,clock_timestamp()) THEN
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

CREATE OR REPLACE FUNCTION research.dispatch(task uuid,attempt bigint,rights bigint,publication bigint,expected text)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE latest jsonb;
BEGIN
    IF NOT research.mark_dispatch(task,attempt,rights,publication) THEN RETURN false; END IF;
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    latest:=research.context(task,attempt);
    IF NOT EXISTS (SELECT FROM research.job j JOIN accounts.member m ON j.member_id=m.id
        WHERE j.id=task AND j.lease_end>clock_timestamp() AND membership.entitled(m.premium_until,clock_timestamp())) THEN
        UPDATE billing.reservation SET dispatched_at=NULL WHERE job_id=task;
        PERFORM research.stop(task,'Cancelled');
        RETURN false;
    END IF;
    IF expected IS NULL OR latest->>'proof' IS DISTINCT FROM expected OR latest->>'missing'='true'
        OR (latest->>'rights')::bigint IS DISTINCT FROM rights
        OR (latest->>'version')::bigint IS DISTINCT FROM publication THEN
        UPDATE billing.reservation SET dispatched_at=NULL WHERE job_id=task;
        PERFORM research.stop(task,'Failed');
        RETURN false;
    END IF;
    UPDATE research.job SET evidence_key=expected WHERE id=task;
    RETURN true;
END $$;

CREATE OR REPLACE FUNCTION research.lookup(task uuid,attempt bigint) RETURNS jsonb
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT projection.search_scope(j.intent#>>'{variantIds,0}',j.intent#>>'{topics,0}')
    FROM research.job j JOIN accounts.member m ON j.member_id=m.id
    WHERE j.id=task AND j.operation='research' AND j.provider='openrouter' AND j.generation=attempt
        AND j.state='Running' AND j.lease_end>clock_timestamp() AND membership.entitled(m.premium_until,clock_timestamp())
        AND j.intent->'deep'='true' AND NOT j.intent ? 'preferences'
        AND jsonb_array_length(j.intent->'variantIds')=1 AND jsonb_array_length(j.intent->'topics')=1
$$;

CREATE OR REPLACE FUNCTION research.dispatch_lookup(task uuid,attempt bigint,rights bigint,publication bigint,
    proof text,expected text) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE scope jsonb;
BEGIN
    IF NOT research.dispatch(task,attempt,rights,publication,proof) THEN RETURN false; END IF;
    -- The dispatch locks now protect the job, reservation and publication checkpoint.
    scope:=research.lookup(task,attempt);
    IF expected IS NULL OR scope->>'key' IS DISTINCT FROM expected
        OR NOT EXISTS (SELECT FROM research.job j JOIN accounts.member m ON j.member_id=m.id
            WHERE j.id=task AND j.lease_end>clock_timestamp()+interval '65 seconds'
                AND membership.entitled(m.premium_until,clock_timestamp()+interval '60 seconds'))
        OR (scope->>'expiresAt')::timestamptz<=clock_timestamp()+interval '60 seconds' THEN
        PERFORM research.finish(task,attempt,'Failed',0,NULL);
        RETURN false;
    END IF;
    UPDATE research.job SET search_key=expected WHERE id=task;
    UPDATE billing.reservation SET search_attempt=attempt WHERE job_id=task;
    RETURN true;
END $$;

CREATE OR REPLACE FUNCTION research.settle_result(task uuid,attempt bigint,outcome text,actual bigint,answer jsonb)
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

COMMIT;
