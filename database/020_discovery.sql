BEGIN;
SET LOCAL ROLE catalog_migration;

-- A search can suggest documents for review. It cannot supply a product fact.
ALTER TABLE research.job ADD COLUMN search_key text;
-- The reservation survives account deletion. Keep only the dispatch generation for late receipts.
ALTER TABLE billing.reservation ADD COLUMN search_attempt bigint;
CREATE TABLE projection.search_lead (
    id text NOT NULL, topic text NOT NULL, source text NOT NULL, second_source text NOT NULL,
    scope_key text NOT NULL, urls text[] NOT NULL,
    expires_at timestamptz NOT NULL, ticket uuid UNIQUE DEFAULT gen_random_uuid(),
    reviewed text[] NOT NULL DEFAULT '{}',
    CHECK ((ticket IS NULL)=(cardinality(urls)=0)),
    CHECK (cardinality(reviewed)+cardinality(urls)<=64),
    PRIMARY KEY (id,topic)
);
CREATE INDEX lead_expiry ON projection.search_lead(expires_at);
CREATE INDEX lead_first ON projection.search_lead(source,topic);
CREATE INDEX lead_second ON projection.search_lead(second_source,topic);

-- Both identity and field grants must allow search, summaries and transfer.
CREATE FUNCTION projection.search_scope(code text, subject text) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
    WITH inputs AS MATERIALIZED (
        SELECT h.version,h.revision,h.variant,c.source,c.manufacturer,c.root_key,c.origin,c.digest,
            a.source_version,a.version AS field_version,f.published,
            least(a.expires_at,f.checked_at+interval '2 days') AS expiry
        FROM projection.hardware h JOIN projection.verified v USING(id,variant)
        JOIN projection.live_claim c USING(id,variant,mpn)
        JOIN rights.active_field a ON a.source=c.source AND a.field=subject
        JOIN ingestion.authorized f ON f.source=c.source
        WHERE h.id=code AND subject IN ('weight','driver','enclosure','impedance','sensitivity')
            AND a.root_key=c.root_key AND a.host=c.origin AND (a.allowed & c.allowed & 1509)=1509
    )
    SELECT jsonb_build_object('id',code,'topic',subject,'revision',m.revision,
        'maker',m.origin,'other',s.origin,'firstSource',m.source,'secondSource',s.source,
        'expiresAt',least(m.expiry,s.expiry),'key',research.proof(jsonb_build_array(code,subject,
            m.version,m.variant,m.source,m.source_version,m.field_version,m.published,m.digest,
            s.source,s.source_version,s.field_version,s.published,s.digest)))
    FROM inputs m JOIN inputs s ON m.manufacturer AND m.root_key<>s.root_key
        AND m.origin<>s.origin AND m.digest<>s.digest
    WHERE NOT EXISTS (SELECT FROM projection.verified_fields(ARRAY[code],485) fact
        WHERE fact#>>'{Value,Kind}'=subject)
    ORDER BY m.source,s.source LIMIT 1
$$;

CREATE FUNCTION research.lookup(task uuid,attempt bigint) RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT projection.search_scope(j.intent#>>'{variantIds,0}',j.intent#>>'{topics,0}')
    FROM research.job j JOIN accounts.member m ON j.member_id=m.id
    WHERE j.id=task AND j.operation='research' AND j.provider='openrouter' AND j.generation=attempt
        AND j.state='Running' AND j.lease_end>clock_timestamp() AND m.premium_until>clock_timestamp()
        AND j.intent->'deep'='true' AND NOT j.intent ? 'preferences'
        AND jsonb_array_length(j.intent->'variantIds')=1 AND jsonb_array_length(j.intent->'topics')=1
$$;

CREATE FUNCTION research.dispatch_lookup(task uuid,attempt bigint,rights bigint,publication bigint,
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
                AND m.premium_until>clock_timestamp()+interval '60 seconds')
        OR (scope->>'expiresAt')::timestamptz<=clock_timestamp()+interval '60 seconds' THEN
        PERFORM research.finish(task,attempt,'Failed',0,NULL);
        RETURN false;
    END IF;
    UPDATE research.job SET search_key=expected WHERE id=task;
    UPDATE billing.reservation SET search_attempt=attempt WHERE job_id=task;
    RETURN true;
END $$;

CREATE FUNCTION projection.valid_documents(scope jsonb,links text[]) RETURNS boolean
LANGUAGE plpgsql IMMUTABLE STRICT SET search_path=pg_catalog,pg_temp AS $$
DECLARE link text; host text;
BEGIN
    IF cardinality(links) NOT BETWEEN 1 AND 2 OR array_ndims(links)<>1 OR array_lower(links,1)<>1
        OR links[1]=links[2] THEN RETURN false; END IF;
    FOREACH link IN ARRAY links LOOP
        host:=split_part(link,'/',3);
        IF link IS NULL OR length(link)>320 OR link !~ '^https://[a-z0-9.-]+/(manuals|support)/[1-9][0-9]{0,9}$'
            OR host NOT IN (scope->>'maker',scope->>'other') THEN RETURN false; END IF;
    END LOOP;
    RETURN true;
END $$;

-- Keep the full queue in arrival order. Only the first pending URL per host is reviewable.
CREATE FUNCTION projection.visible_documents(links text[]) RETURNS text[]
LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog,pg_temp AS $$
    SELECT ARRAY(SELECT DISTINCT ON (split_part(url,'/',3)) url
        FROM unnest(links) WITH ORDINALITY AS docs(url,n)
        ORDER BY split_part(url,'/',3),n)
$$;

CREATE FUNCTION research.finish_lookup(task uuid,attempt bigint,outcome text,actual bigint,answer jsonb,links text[])
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item research.job%ROWTYPE; scope jsonb; inserted uuid; finished boolean; queued boolean:=false;
    prior projection.search_lead%ROWTYPE; pending text[];
BEGIN
    IF outcome IS NULL OR outcome NOT IN ('Completed','Interrupted','Failed') OR actual<0 THEN RETURN false; END IF;
    -- Match dispatch order, including when a member is being erased.
    PERFORM 1 FROM accounts.member m JOIN research.job j ON j.member_id=m.id WHERE j.id=task FOR SHARE OF m;
    SELECT * INTO item FROM research.job WHERE id=task FOR UPDATE;
    PERFORM 1 FROM billing.reservation WHERE job_id=task AND dispatched_at IS NOT NULL
        AND search_attempt=attempt FOR UPDATE;
    IF NOT FOUND THEN RETURN false; END IF;
    IF item.state='Running' AND item.generation=attempt AND item.lease_end>clock_timestamp() AND outcome='Completed' THEN
        PERFORM 1 FROM projection.checkpoint FOR SHARE;
        scope:=research.lookup(task,attempt);
        IF scope->>'key' IS DISTINCT FROM item.search_key THEN
            outcome:='Failed';
            scope:=NULL;
        ELSIF projection.valid_documents(scope,links) THEN
            queued:=true;
            -- Lock an existing ticket or wait for a competing first insert before settlement.
            INSERT INTO projection.search_lead (id,topic,source,second_source,scope_key,urls,expires_at)
                VALUES(scope->>'id',scope->>'topic',scope->>'firstSource',scope->>'secondSource',
                    item.search_key,links,(scope->>'expiresAt')::timestamptz)
            ON CONFLICT(id,topic) DO UPDATE SET urls=excluded.urls WHERE false
            RETURNING ticket INTO inserted;
        END IF;
        IF (scope->>'expiresAt')::timestamptz<=clock_timestamp() THEN outcome:='Failed'; END IF;
    END IF;
    finished:=research.finish(task,attempt,outcome,actual,answer);
    IF NOT finished THEN
        IF item.state='Running' AND item.generation=attempt AND item.lease_end<=clock_timestamp() THEN
            PERFORM research.stop(task,'Interrupted');
        END IF;
        UPDATE billing.reservation SET observed=actual WHERE job_id=task
            AND status='ReconciliationRequired' AND observed IS NULL AND actual>=0;
    END IF;
    IF NOT queued THEN RETURN finished; END IF;
    IF NOT finished OR NOT EXISTS (SELECT FROM research.job WHERE id=task AND state='Completed')
        OR (scope->>'expiresAt')::timestamptz<=clock_timestamp() THEN
        DELETE FROM projection.search_lead WHERE ticket=inserted;
        RETURN finished;
    END IF;
    IF inserted IS NOT NULL THEN RETURN true; END IF;
    SELECT * INTO STRICT prior FROM projection.search_lead WHERE id=scope->>'id' AND topic=scope->>'topic';
    IF prior.scope_key<>item.search_key OR prior.expires_at<=clock_timestamp() THEN
        UPDATE projection.search_lead SET source=scope->>'firstSource',second_source=scope->>'secondSource',
            scope_key=item.search_key,expires_at=(scope->>'expiresAt')::timestamptz,ticket=gen_random_uuid(),
            urls=links,reviewed='{}' WHERE id=prior.id AND topic=prior.topic;
        RETURN true;
    END IF;
    pending:=prior.urls||ARRAY(
        SELECT url FROM unnest(links) WITH ORDINALITY AS docs(url,n)
        WHERE NOT url=ANY(prior.urls) AND NOT research.proof(to_jsonb(url))=ANY(prior.reviewed)
        ORDER BY n LIMIT 64-cardinality(prior.reviewed)-cardinality(prior.urls));
    IF cardinality(pending)>cardinality(prior.urls) THEN
        UPDATE projection.search_lead SET urls=pending,
            ticket=CASE WHEN projection.visible_documents(pending)=projection.visible_documents(prior.urls)
                THEN prior.ticket ELSE gen_random_uuid() END
            WHERE id=prior.id AND topic=prior.topic;
    END IF;
    RETURN true;
END $$;
GRANT EXECUTE ON FUNCTION research.lookup,research.dispatch_lookup,research.finish_lookup TO catalog_intelligence;

CREATE FUNCTION projection.search_inbox() RETURNS TABLE(ticket uuid,id text,topic text,urls text[],expires_at timestamptz)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT s.ticket,s.id,s.topic,projection.visible_documents(s.urls),s.expires_at FROM projection.search_lead s
    WHERE s.ticket IS NOT NULL AND s.expires_at>statement_timestamp()
        AND projection.search_scope(s.id,s.topic)->>'key'=s.scope_key
    ORDER BY s.expires_at,s.id,s.topic LIMIT 100
$$;
GRANT EXECUTE ON FUNCTION projection.search_inbox TO catalog_checks;

-- A newer set of links requires a new decision. Closing a ticket never publishes anything.
CREATE FUNCTION projection.close_search(review_ticket uuid) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item projection.search_lead%ROWTYPE; shown text[]; remaining text[];
BEGIN
    SELECT * INTO item FROM projection.search_lead WHERE ticket=review_ticket FOR UPDATE;
    IF NOT FOUND OR item.expires_at<=clock_timestamp()
        OR projection.search_scope(item.id,item.topic)->>'key' IS DISTINCT FROM item.scope_key THEN
        RETURN false;
    END IF;
    shown:=projection.visible_documents(item.urls);
    remaining:=ARRAY(SELECT url FROM unnest(item.urls) WITH ORDINALITY AS docs(url,n)
        WHERE NOT url=ANY(shown) ORDER BY n);
    UPDATE projection.search_lead SET urls=remaining,
        ticket=CASE WHEN cardinality(remaining)>0 THEN gen_random_uuid() END,
        reviewed=reviewed||ARRAY(SELECT research.proof(to_jsonb(url)) FROM unnest(shown) url)
    WHERE ticket=review_ticket;
    RETURN FOUND;
END $$;
GRANT EXECUTE ON FUNCTION projection.close_search TO catalog_checks;

CREATE FUNCTION projection.remove_leads() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_TABLE_NAME='source' THEN
        DELETE FROM projection.search_lead WHERE source=OLD.source OR second_source=OLD.source;
    ELSE
        DELETE FROM projection.search_lead WHERE (source=OLD.source OR second_source=OLD.source) AND topic=OLD.field;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER remove_source_leads AFTER UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.remove_leads();
CREATE TRIGGER remove_field_leads AFTER UPDATE OF version ON rights.field_grant
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.remove_leads();

ALTER FUNCTION projection.expire_fields() RENAME TO expire_devices;
REVOKE EXECUTE ON FUNCTION projection.expire_devices FROM catalog_projection;
CREATE FUNCTION projection.expire_fields() RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE removed bigint; leads bigint;
BEGIN
    removed:=projection.expire_devices();
    WITH stale AS (
        SELECT id,topic FROM projection.search_lead WHERE expires_at<=statement_timestamp()
        ORDER BY expires_at,id,topic LIMIT 256-removed FOR UPDATE SKIP LOCKED
    )
    DELETE FROM projection.search_lead s USING stale x WHERE (s.id,s.topic)=(x.id,x.topic);
    GET DIAGNOSTICS leads=ROW_COUNT;
    RETURN removed+leads;
END $$;
GRANT EXECUTE ON FUNCTION projection.expire_fields TO catalog_projection;
COMMIT;
