BEGIN;
SET LOCAL ROLE catalog_migration;

-- Only new assistant requests use this setting. Older rows and research reports keep their lifetime.
ALTER TABLE accounts.member ADD COLUMN save_chats boolean NOT NULL DEFAULT false;
ALTER TABLE research.job ADD COLUMN temporary_until timestamptz
    CHECK (temporary_until IS NULL OR (operation='assistant' AND isfinite(temporary_until)));
CREATE INDEX temporary_chat_deadline ON research.job(temporary_until,id) WHERE temporary_until IS NOT NULL;

CREATE FUNCTION accounts.chat_history(token bytea, keep boolean) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid:=nullif(current_setting('app.account_id',true),'')::uuid; saved boolean;
BEGIN
    SELECT save_chats INTO saved FROM accounts.member WHERE id=uid FOR NO KEY UPDATE;
    IF NOT FOUND OR NOT EXISTS (SELECT FROM accounts.session WHERE digest=token AND account_id=uid
        AND expires_at>clock_timestamp()) THEN RETURN NULL; END IF;
    IF keep IS NOT NULL AND keep<>saved THEN
        UPDATE accounts.member SET save_chats=keep WHERE id=uid RETURNING save_chats INTO saved;
    END IF;
    RETURN jsonb_build_object('save',saved);
END $$;
GRANT EXECUTE ON FUNCTION accounts.chat_history TO catalog_account;

CREATE OR REPLACE FUNCTION research.submit(token bytea, action text, k bytea, body_hash bytea, request jsonb)
RETURNS TABLE(code integer, task uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid;
BEGIN
    IF request ? 'preferences' THEN
        uid:=accounts.premium_member(token,true);
        IF uid IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
        IF EXISTS (SELECT FROM research.removed WHERE member_id=uid AND key_hash=research.removal_key(action,k)) THEN
            RETURN QUERY SELECT 409,NULL::uuid; RETURN;
        END IF;
        IF NOT EXISTS (SELECT FROM research.job WHERE member_id=uid AND operation=action AND request_key=k)
            AND NOT EXISTS (SELECT FROM billing.policy WHERE provider='local' FOR SHARE) THEN
            RETURN QUERY SELECT 503,NULL::uuid;
            RETURN;
        END IF;
    END IF;
    SELECT s.code,s.task INTO code,task
        FROM research.reserve(token,action,k,body_hash,request || '{"identityProof":1}'::jsonb) s;
    IF action='assistant' AND code=202 THEN
        UPDATE research.job j SET temporary_until=j.created_at+interval '24 hours'
            FROM accounts.member m WHERE j.id=task AND j.member_id=m.id AND NOT m.save_chats;
    ELSIF action='assistant' AND code=200 AND EXISTS (
        SELECT FROM research.job WHERE id=task AND temporary_until<=clock_timestamp()
    ) THEN
        code:=409;
        task:=NULL;
    END IF;
    RETURN NEXT;
END $$;

CREATE OR REPLACE FUNCTION research.job_status(token bytea,task uuid,after_seq bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid; item research.job%ROWTYPE; charge billing.reservation%ROWTYPE;
BEGIN
    uid:=accounts.premium_member(token,false);
    IF uid IS NULL THEN RETURN jsonb_build_object('code',403); END IF;
    SELECT * INTO item FROM research.job WHERE id=task AND member_id=uid FOR SHARE;
    IF NOT FOUND OR item.temporary_until<=clock_timestamp() THEN RETURN jsonb_build_object('code',404); END IF;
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

CREATE OR REPLACE FUNCTION research.cancel(token bytea,task uuid) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid; deadline timestamptz;
BEGIN
    uid:=accounts.premium_member(token,true);
    IF uid IS NULL THEN RETURN 403; END IF;
    SELECT temporary_until INTO deadline FROM research.job WHERE id=task AND member_id=uid FOR UPDATE;
    IF NOT FOUND OR deadline<=clock_timestamp() THEN RETURN 404; END IF;
    IF accounts.premium_member(token,false) IS NULL THEN RETURN 403; END IF;
    PERFORM research.stop(task,'Cancelled');
    RETURN 204;
END $$;

CREATE OR REPLACE FUNCTION research.next_job(route text)
RETURNS TABLE(task uuid,attempt bigint,operation text,intent jsonb,ceiling bigint)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item research.job%ROWTYPE; expiry timestamptz; started timestamptz;
BEGIN
    FOR item IN SELECT j.* FROM research.job j
        WHERE j.provider=route AND (j.temporary_until IS NULL OR j.temporary_until>statement_timestamp())
            AND (j.state='Queued' OR (j.state='Running' AND j.lease_end<=clock_timestamp()))
        ORDER BY j.created_at,j.id LIMIT 32
    LOOP
        SELECT premium_until INTO expiry FROM accounts.member WHERE id=item.member_id FOR SHARE SKIP LOCKED;
        IF NOT FOUND THEN CONTINUE; END IF;
        SELECT j.* INTO item FROM research.job j WHERE j.id=item.id AND
            (j.state='Queued' OR (j.state='Running' AND j.lease_end<=clock_timestamp())) FOR UPDATE SKIP LOCKED;
        IF NOT FOUND THEN CONTINUE; END IF;
        SELECT r.dispatched_at,r.ceiling INTO started,ceiling FROM billing.reservation r WHERE r.job_id=item.id;
        IF NOT membership.entitled(expiry,clock_timestamp()) OR item.temporary_until<=clock_timestamp() THEN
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
            AND (j.temporary_until IS NULL OR j.temporary_until>clock_timestamp())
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
    IF NOT membership.entitled(expiry,clock_timestamp()) OR item.temporary_until<=clock_timestamp() THEN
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
        WHERE j.id=task AND j.lease_end>clock_timestamp()
            AND (j.temporary_until IS NULL OR j.temporary_until>clock_timestamp())
            AND membership.entitled(m.premium_until,clock_timestamp())) THEN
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
    IF item.generation IS DISTINCT FROM attempt THEN RETURN false; END IF;
    IF outcome IS NULL OR outcome NOT IN ('Completed','Interrupted','Failed') OR actual<0 THEN RETURN false; END IF;
    IF item.state<>'Running' OR item.lease_end<=clock_timestamp() THEN
        -- An expired lease cannot publish. Keep the first known cost even if cleanup has not run yet.
        IF item.temporary_until<=clock_timestamp() AND actual IS NOT NULL THEN
            PERFORM research.stop(task,'Interrupted');
            UPDATE billing.reservation SET observed=actual
                WHERE job_id=task AND status='ReconciliationRequired' AND observed IS NULL
                    AND dispatched_at IS NOT NULL AND search_attempt IS NULL;
        END IF;
        RETURN false;
    END IF;
    SELECT dispatched_at IS NOT NULL INTO sent FROM billing.reservation WHERE job_id=task;
    IF NOT sent AND (outcome<>'Failed' OR actual>0) THEN RETURN false; END IF;
    IF NOT membership.entitled(expiry,clock_timestamp()) OR item.temporary_until<=clock_timestamp() THEN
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

CREATE OR REPLACE FUNCTION research.read_job(token bytea,task uuid,after_seq bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE result jsonb;
BEGIN
    result:=research.job_status(token,task,after_seq);
    IF result ? 'code' THEN RETURN result; END IF;
    IF jsonb_typeof(result->'report')='object' THEN
        result:=research.render_report(result,task);
    END IF;
    IF accounts.premium_member(token,false) IS NULL THEN
        RETURN jsonb_build_object('code',403);
    END IF;
    IF EXISTS (SELECT FROM research.job WHERE id=task AND temporary_until<=clock_timestamp()) THEN
        RETURN jsonb_build_object('code',404);
    END IF;
    RETURN result;
END $$;

CREATE OR REPLACE FUNCTION accounts.export_page(token bytea, section text, cursor_key text)
RETURNS TABLE(code integer, document jsonb)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
DECLARE
    uid uuid:=nullif(current_setting('app.account_id',true),'')::uuid;
    valid_until timestamptz;
    anchor uuid;
    created timestamptz;
    items jsonb;
    anchor_end timestamptz;
    earliest_end timestamptz;
    page_size constant integer:=25;
BEGIN
    PERFORM 1 FROM accounts.member WHERE id=uid FOR SHARE;
    SELECT least(expires_at,issued_at+interval '5 minutes') INTO valid_until
        FROM accounts.session WHERE digest=token AND account_id=uid AND issued_at IS NOT NULL
            AND issued_at<=clock_timestamp() FOR SHARE;
    IF valid_until IS NULL OR valid_until<=clock_timestamp() THEN
        RETURN QUERY SELECT 403,NULL::jsonb; RETURN;
    END IF;
    IF section IS NULL OR section NOT IN ('profile','collection','watches','requests')
        OR cursor_key='' OR length(cursor_key)>128 OR (section='profile' AND cursor_key IS NOT NULL) THEN
        RETURN QUERY SELECT 422,NULL::jsonb; RETURN;
    END IF;
    IF section IN ('watches','requests') AND cursor_key IS NOT NULL THEN
        IF NOT pg_input_is_valid(cursor_key,'uuid') THEN RETURN QUERY SELECT 422,NULL::jsonb; RETURN; END IF;
        anchor:=cursor_key::uuid;
        IF anchor::text<>cursor_key THEN RETURN QUERY SELECT 422,NULL::jsonb; RETURN; END IF;
    END IF;

    IF section='profile' THEN
        SELECT jsonb_build_array(jsonb_build_object(
            'signIn',CASE WHEN google_key IS NULL THEN 'password' ELSE 'google' END,
            'authenticator',factor IS NOT NULL,'membership',membership.status_for(token)))
        INTO items FROM accounts.member WHERE id=uid;
    ELSIF section='collection' THEN
        IF cursor_key IS NOT NULL AND NOT EXISTS (
            SELECT FROM accounts.collection WHERE account_id=uid AND variant_id=cursor_key
        ) THEN RETURN QUERY SELECT 409,NULL::jsonb; RETURN; END IF;
        SELECT jsonb_agg(CASE WHEN accounts.exportable_product(variant_id)
            THEN jsonb_build_object('id',variant_id) END ORDER BY variant_id) INTO items
        FROM (SELECT variant_id FROM accounts.collection WHERE account_id=uid
            AND (cursor_key IS NULL OR variant_id>cursor_key)
            ORDER BY variant_id LIMIT page_size+1) saved;
    ELSIF section='watches' THEN
        IF anchor IS NOT NULL AND NOT EXISTS (
            SELECT FROM alerts.watch WHERE member_id=uid AND id=anchor
        ) THEN RETURN QUERY SELECT 409,NULL::jsonb; RETURN; END IF;
        SELECT jsonb_agg(CASE WHEN destination->>'Market' ~ '^[A-Z]{2}$'
            AND destination->>'ShipTo' ~ '^[A-Z]{2}$' AND destination->>'Currency' ~ '^[A-Z]{3}$'
            AND accounts.exportable_product(variant_id)
            AND (alternative IS NULL OR accounts.exportable_product(alternative))
            AND (seller IS NULL OR seller COLLATE "C" ~ '^[a-zA-Z0-9_.-]{1,128}$')
            THEN jsonb_build_object('id',id,'variantId',variant_id,'topic',topic,
            'destination',alerts.destination_json(destination),'seller',seller,
            'alternative',alternative,'maximum',maximum) END ORDER BY id) INTO items
        FROM (SELECT id,variant_id,topic,destination,seller,alternative,maximum FROM alerts.watch
            WHERE member_id=uid AND (anchor IS NULL OR id>anchor) ORDER BY id LIMIT page_size+1) saved;
    ELSE
        IF anchor IS NOT NULL THEN
            SELECT created_at,temporary_until INTO created,anchor_end FROM research.job
                WHERE member_id=uid AND id=anchor AND (temporary_until IS NULL OR temporary_until>clock_timestamp());
            IF NOT FOUND THEN RETURN QUERY SELECT 409,NULL::jsonb; RETURN; END IF;
        END IF;
        -- List only structured listening inputs. Never serialize a whole job, report or evidence document.
        SELECT jsonb_agg(CASE WHEN membership.api_timestamp(created_at) AND accounts.exportable_intent(intent) THEN
            jsonb_build_object('id',id,'createdAt',created_at,'operation',operation,
            'variantIds',intent->'variantIds','lang',intent->>'lang','topics',intent->'topics',
            'maximum',intent->'maximum','destination',CASE WHEN jsonb_typeof(intent->'destination')='object' THEN
                jsonb_build_object('market',intent#>>'{destination,market}','shipTo',intent#>>'{destination,shipTo}',
                    'currency',intent#>>'{destination,currency}') END,
            'preferences',coalesce((SELECT jsonb_agg(jsonb_strip_nulls(jsonb_build_object(
                'field',p->>'field','importance',p->>'importance','value',p->>'value',
                'maximumGrams',p->'maximumGrams')) ORDER BY n)
                FROM jsonb_array_elements(intent->'preferences') WITH ORDINALITY AS preferences(p,n)),'[]'))
            END ORDER BY created_at,id), min(temporary_until) INTO items,earliest_end
        FROM (SELECT id,created_at,operation,intent,temporary_until FROM research.job WHERE member_id=uid
            AND (temporary_until IS NULL OR temporary_until>clock_timestamp())
            AND (anchor IS NULL OR (created_at,id)>(created,anchor))
            ORDER BY created_at,id LIMIT page_size+1) saved;
    END IF;

    IF valid_until<=clock_timestamp() THEN RETURN QUERY SELECT 403,NULL::jsonb; RETURN; END IF;
    IF least(anchor_end,earliest_end)<=clock_timestamp() THEN RETURN QUERY SELECT 409,NULL::jsonb; RETURN; END IF;
    items:=coalesce(items,'[]');
    IF items @> '[null]' THEN RETURN QUERY SELECT 503,NULL::jsonb; RETURN; END IF;
    RETURN QUERY SELECT 200,jsonb_build_object('version',1,'section',section,'items',items-page_size,
        'next',CASE WHEN jsonb_array_length(items)>page_size THEN items->(page_size-1)->>'id' END);
END $$;

CREATE OR REPLACE FUNCTION research.claim(route text)
RETURNS TABLE(task uuid,attempt bigint,operation text,intent jsonb,ceiling bigint)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE candidate record;
BEGIN
    -- Charge accounting uses the original creation date even if the worker has been offline.
    FOR candidate IN
        SELECT j.id,j.member_id FROM accounts.member m JOIN research.job j ON j.member_id=m.id
        WHERE j.temporary_until<=statement_timestamp()
        ORDER BY j.temporary_until,j.id LIMIT 32
        FOR NO KEY UPDATE OF m SKIP LOCKED FOR UPDATE OF j SKIP LOCKED
    LOOP
        PERFORM research.discard(candidate.member_id,candidate.id);
    END LOOP;
    WITH expired AS (
        SELECT member_id,key_hash FROM research.removed
        WHERE charge_id IS NOT NULL AND charged_at<date_trunc('month',statement_timestamp(),'UTC')
        ORDER BY charged_at,member_id LIMIT 100 FOR UPDATE SKIP LOCKED
    )
    UPDATE research.removed r SET charge_id=NULL,charged_at=NULL
        FROM expired e WHERE (r.member_id,r.key_hash)=(e.member_id,e.key_hash);
    RETURN QUERY SELECT * FROM research.next_job(route);
END $$;

COMMIT;
