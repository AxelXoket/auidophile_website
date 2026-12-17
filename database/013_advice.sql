BEGIN;
SET LOCAL ROLE catalog_migration;

-- Store a commitment to the evidence. Recompute source details with current rights at read time.
ALTER TABLE research.job ADD COLUMN evidence_key text;

CREATE FUNCTION research.shortlist(request jsonb, route text) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
    WITH parameters AS (
        SELECT CASE WHEN jsonb_typeof(request->'destination')='object' THEN
                jsonb_build_object('Market',request#>>'{destination,market}',
                    'ShipTo',request#>>'{destination,shipTo}','Currency',request#>>'{destination,currency}') END AS dest,
            (request->>'maximum')::numeric AS cap,
            CASE WHEN jsonb_array_length(request->'variantIds')>0 THEN
                ARRAY(SELECT jsonb_array_elements_text(request->'variantIds')) END AS selected,
            (request->'topics') ? 'wireless' AS wireless,
            -- Read, store, commercial use, display, search and summarization.
            CASE WHEN route='local' THEN 485 ELSE 1509 END AS mask
    ), identities AS (
        SELECT id,body AS variant FROM projection.variant WHERE route='local'
        UNION ALL
        SELECT v.id,v.variant FROM projection.verified v CROSS JOIN parameters p
        WHERE EXISTS (
            SELECT FROM projection.live_claim m JOIN projection.live_claim b USING(id,variant,mpn)
            WHERE m.id=v.id AND m.manufacturer AND m.root_key<>b.root_key AND m.origin<>b.origin
                AND m.digest<>b.digest AND (m.allowed & p.mask)=p.mask AND (b.allowed & p.mask)=p.mask)
    ), best AS (
        SELECT DISTINCT ON (q.id) q.id,q.total,jsonb_build_object(
            'source',q.source,'total',q.total,'destination',request->'destination','observedAt',q.seen,
            'validUntil',least(q.expires,q.seen+interval '30 minutes')) AS offer
        FROM parameters p CROSS JOIN LATERAL projection.current_prices(p.dest,p.mask,p.selected) q
        WHERE p.dest IS NOT NULL AND q.stock>0 AND q.total IS NOT NULL AND q.seen<=statement_timestamp()
        ORDER BY q.id,q.total,q.source,q.seen DESC
    ), eligible AS MATERIALIZED (
        SELECT v.id,v.variant,b.total,b.offer
        FROM identities v CROSS JOIN parameters p LEFT JOIN best b ON b.id=v.id
        WHERE route IN ('local','openrouter') AND (p.selected IS NULL OR v.id=ANY(p.selected))
            AND (NOT p.wireless OR v.variant->>'Form'='wireless-in-ear')
            AND (p.cap IS NULL OR b.total<=p.cap)
        ORDER BY b.total,v.id LIMIT 40
    ), facts AS (
        SELECT doc#>>'{Variant,Id}' AS id, jsonb_agg(jsonb_build_object(
            'kind',doc#>>'{Value,Kind}','unit',doc#>>'{Value,Unit}','number',doc#>'{Value,Number}',
            'label',doc#>'{Value,Label}','revision',doc#>>'{Value,Revision}',
            'proofs',(SELECT jsonb_agg(jsonb_build_object('source',e->>'Source','url',e->>'Url',
                'observedAt',e->>'ObservedAt','expiresAt',e->>'ExpiresAt','digest',e->>'Digest')
                ORDER BY e->>'Source') FROM jsonb_array_elements(doc->'Proofs') e))
            ORDER BY doc#>>'{Value,Kind}') AS items
        FROM parameters p CROSS JOIN LATERAL projection.verified_fields(ARRAY(SELECT id FROM eligible),p.mask) doc
        WHERE doc#>>'{Value,Kind}' IN ('weight','driver','enclosure','sensitivity','impedance')
            AND (request->'topics') ? (doc#>>'{Value,Kind}')
        GROUP BY doc#>>'{Variant,Id}'
    )
    SELECT jsonb_build_object(
        'missing',EXISTS(SELECT FROM jsonb_array_elements_text(request->'variantIds') wanted(id)
            WHERE NOT EXISTS(SELECT FROM read_model.variant_ids v WHERE v.id=wanted.id)),
        'variants',coalesce(jsonb_agg(jsonb_build_object('id',e.id,'brand',e.variant->>'Brand',
            'model',e.variant->>'Model','form',e.variant->>'Form') ORDER BY e.total,e.id),'[]'),
        'support',coalesce(jsonb_object_agg(e.id,jsonb_build_object('offer',e.offer,
            'facts',coalesce(f.items,'[]'))),'{}'))
    FROM eligible e LEFT JOIN facts f USING(id)
$$;

CREATE FUNCTION research.proof(data jsonb) RETURNS text
LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog AS $$
    SELECT encode(sha256(convert_to(data::text,'UTF8')),'hex')
$$;

CREATE OR REPLACE FUNCTION research.context(task uuid,attempt bigint) RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH job AS MATERIALIZED (
        SELECT research.shortlist(j.intent,j.provider) AS data,j.provider,r.ceiling,j.operation,j.intent
        FROM research.job j JOIN accounts.member m ON m.id=j.member_id
        JOIN billing.reservation r ON r.job_id=j.id
        WHERE j.id=task AND j.state='Running' AND j.generation=attempt AND j.lease_end>statement_timestamp()
            AND m.premium_until>statement_timestamp()
    )
    SELECT jsonb_build_object('rights',p.rights,'version',p.publication+p.refresh_version,
        'route',provider,'ceiling',ceiling,'operation',operation,'intent',intent,
        'proof',research.proof(data),'variants',data->'variants','missing',data->'missing')
    FROM projection.checkpoint p CROSS JOIN job
$$;

-- Recheck after the worker's selection, under the same locks as dispatch.
ALTER FUNCTION research.dispatch(uuid,bigint,bigint,bigint) RENAME TO mark_dispatch;
REVOKE EXECUTE ON FUNCTION research.mark_dispatch FROM catalog_intelligence;
CREATE FUNCTION research.dispatch(task uuid,attempt bigint,rights bigint,publication bigint,expected text)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE latest jsonb;
BEGIN
    IF NOT research.mark_dispatch(task,attempt,rights,publication) THEN RETURN false; END IF;
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    latest:=research.context(task,attempt);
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
GRANT EXECUTE ON FUNCTION research.dispatch TO catalog_intelligence;

-- A worker may select a product and a supported reason. It cannot write source data.
CREATE FUNCTION research.supported(answer jsonb, intent jsonb, evidence jsonb) RETURNS boolean
LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
DECLARE choice jsonb; selected text[]:='{}'; code text; limited boolean:=intent->>'maximum' IS NOT NULL;
BEGIN
    IF jsonb_typeof(answer) IS DISTINCT FROM 'object' OR answer-ARRAY['lang','choices','gaps']<>'{}'
        OR answer->'lang' IS DISTINCT FROM intent->'lang'
        OR jsonb_typeof(answer->'choices') IS DISTINCT FROM 'array'
        OR jsonb_typeof(answer->'gaps') IS DISTINCT FROM 'array' THEN RETURN false; END IF;
    IF jsonb_array_length(answer->'choices')>5 OR jsonb_array_length(answer->'gaps')>12
        OR jsonb_array_length(answer->'gaps')<>(SELECT count(DISTINCT g) FROM jsonb_array_elements_text(answer->'gaps') g)
        OR (answer->'choices'='[]' AND (answer->'gaps'='[]' OR limited AND NOT (answer->'gaps' ? 'price')))
        OR EXISTS (SELECT FROM jsonb_array_elements_text(answer->'gaps') g WHERE g IS NULL
            OR g NOT IN ('price','measurement','evidence','availability','preferences')) THEN RETURN false; END IF;
    FOR choice IN SELECT * FROM jsonb_array_elements(answer->'choices') LOOP
        IF jsonb_typeof(choice) IS DISTINCT FROM 'object' THEN RETURN false; END IF;
        code:=choice->>'variantId';
        IF jsonb_typeof(choice->'variantId') IS DISTINCT FROM 'string'
            OR choice-ARRAY['variantId','reason']<>'{}' OR code=ANY(selected)
            OR NOT (evidence->'support' ? code)
            OR (CASE choice->>'reason'
                WHEN 'within-budget' THEN NOT limited OR evidence#>>ARRAY['support',code,'offer','total'] IS NULL
                WHEN 'wireless' THEN limited OR NOT EXISTS (SELECT FROM jsonb_array_elements(evidence->'variants') v
                    WHERE v->>'id'=code AND v->>'form'='wireless-in-ear')
                WHEN 'reference' THEN limited OR NOT (intent->'variantIds' ? code)
                WHEN 'catalog' THEN limited
                ELSE true END) THEN RETURN false; END IF;
        selected:=array_append(selected,code);
    END LOOP;
    RETURN true;
END $$;

ALTER FUNCTION research.finish(uuid,bigint,text,bigint,jsonb) RENAME TO settle_result;
REVOKE EXECUTE ON FUNCTION research.settle_result FROM catalog_intelligence;
CREATE FUNCTION research.finish(task uuid,attempt bigint,outcome text,actual bigint,answer jsonb)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item research.job%ROWTYPE; evidence jsonb;
BEGIN
    -- Preserve the observed amount for reconciliation. Only an in-range charge can publish.
    IF outcome='Completed' AND NOT EXISTS (
        SELECT FROM billing.reservation r WHERE r.job_id=task AND r.status='Reserved'
            AND r.dispatched_at IS NOT NULL AND actual BETWEEN 0 AND r.ceiling
    ) THEN outcome:='Failed'; END IF;
    IF outcome='Completed' THEN
        SELECT * INTO item FROM research.job WHERE id=task;
        evidence:=research.shortlist(item.intent,item.provider);
        IF item.evidence_key IS DISTINCT FROM research.proof(evidence)
            OR research.supported(answer,item.intent,evidence) IS NOT TRUE THEN
            outcome:='Failed';
        END IF;
    END IF;
    RETURN research.settle_result(task,attempt,outcome,actual,answer);
END $$;
GRANT EXECUTE ON FUNCTION research.finish TO catalog_intelligence;

-- Only the authenticated account can ask about its own collection. Inference never sees it.
ALTER FUNCTION research.read_job(bytea,uuid,bigint) RENAME TO job_status;
REVOKE EXECUTE ON FUNCTION research.job_status FROM catalog_account;
CREATE FUNCTION research.read_job(token bytea,task uuid,after_seq bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE result jsonb; item research.job%ROWTYPE; data jsonb; choices jsonb; existing text;
BEGIN
    result:=research.job_status(token,task,after_seq);
    IF jsonb_typeof(result->'report') IS DISTINCT FROM 'object' THEN RETURN result; END IF;
    IF result#>>'{cost,state}' IS DISTINCT FROM 'Settled'
        OR ((result#>>'{cost,spentMicros}')::bigint BETWEEN 0 AND (result#>>'{cost,ceilingMicros}')::bigint) IS NOT TRUE
        THEN RETURN jsonb_set(result,'{report}','null'); END IF;
    SELECT * INTO item FROM research.job WHERE id=task;
    data:=research.shortlist(item.intent,item.provider);
    IF item.evidence_key IS DISTINCT FROM research.proof(data) THEN
        RETURN jsonb_set(result,'{report}','null');
    END IF;
    SELECT jsonb_agg(c || (data->'support'->(c->>'variantId')) ORDER BY n)
        INTO choices FROM jsonb_array_elements(result#>'{report,choices}') WITH ORDINALITY x(c,n);
    result:=jsonb_set(result,'{report,choices}',coalesce(choices,'[]'));
    IF item.intent->'topics' ? 'price' AND NOT ((result#>'{report,gaps}') ? 'price')
        AND (choices IS NULL OR EXISTS (SELECT FROM jsonb_array_elements(choices) c WHERE c->'offer'='null')) THEN
        result:=jsonb_set(result,'{report,gaps}',(result#>'{report,gaps}') || '"price"'::jsonb);
    END IF;
    IF EXISTS (
        SELECT FROM jsonb_array_elements(choices) c CROSS JOIN jsonb_array_elements_text(item.intent->'topics') t
        WHERE t IN ('weight','driver','enclosure','impedance','sensitivity')
        AND NOT EXISTS (SELECT FROM jsonb_array_elements(c->'facts') f WHERE f->>'kind'=t))
        AND NOT ((result#>'{report,gaps}') ? 'evidence') THEN
        result:=jsonb_set(result,'{report,gaps}',(result#>'{report,gaps}') || '"evidence"'::jsonb);
    END IF;
    IF item.intent->'topics' ? 'wireless' AND NOT EXISTS (
        SELECT FROM jsonb_array_elements_text(item.intent->'topics') t
        WHERE t NOT IN ('compare','price','wireless')) THEN
        SELECT b.variant_id INTO existing
        FROM jsonb_array_elements(choices) WITH ORDINALITY x(c,n)
        JOIN accounts.collection b ON b.variant_id=c->>'variantId' AND b.account_id=item.member_id
        ORDER BY n LIMIT 1;
        IF FOUND THEN result:=jsonb_set(result,'{report,existingMatch}',to_jsonb(existing)); END IF;
    END IF;
    IF accounts.premium_member(token,false) IS DISTINCT FROM item.member_id THEN
        RETURN jsonb_build_object('code',403);
    END IF;
    RETURN result;
END $$;
GRANT EXECUTE ON FUNCTION research.read_job TO catalog_account;
COMMIT;
