BEGIN;
SET LOCAL ROLE catalog_migration;

-- A changed evidence set can support fresh facts, never the old model's ranking or reasons.
CREATE FUNCTION research.reassess(item research.job) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,pg_temp AS $$
DECLARE data jsonb; entries jsonb;
BEGIN
    IF item.operation<>'research' OR item.temporary_until IS NOT NULL
        OR item.provider NOT IN ('local','openrouter')
        OR (item.evidence_key ~ '^[0-9a-f]{64}$') IS NOT TRUE
        OR NOT item.intent @> '{"deep":true,"brief":1,"identityProof":1}'
        OR accounts.exportable_intent(item.intent) IS NOT TRUE
        OR (CASE WHEN jsonb_typeof(item.intent->'destination')='object' THEN
            (item.intent->'destination')-ARRAY['market','shipTo','currency']<>'{}' ELSE false END)
        OR item.report->'lang' IS DISTINCT FROM item.intent->'lang'
        OR jsonb_typeof(item.report->'choices') IS DISTINCT FROM 'array'
        OR jsonb_typeof(item.report->'gaps') IS DISTINCT FROM 'array'
        OR item.report-ARRAY['lang','choices','gaps']<>'{}'
        THEN RETURN NULL; END IF;
    data:=research.shortlist(item.intent,item.provider);
    IF research.proof(data) IS NOT DISTINCT FROM item.evidence_key THEN RETURN NULL; END IF;

    WITH candidates AS (
        SELECT v->>'id' AS id,n,data#>ARRAY['support',v->>'id'] AS proof
        FROM jsonb_array_elements(data->'variants') WITH ORDINALITY t(v,n)
    ), available AS (
        SELECT * FROM candidates
        WHERE jsonb_typeof(proof->'offer')='object' OR jsonb_array_length(proof->'facts')>0
            OR jsonb_array_length(proof#>'{opinions,groups}')>0
            OR jsonb_array_length(proof#>'{measurements,series}')>0
        ORDER BY n LIMIT 5
    )
    SELECT jsonb_agg(jsonb_build_object('variantId',id,'offer',proof->'offer','facts',proof->'facts',
        'opinions',proof->'opinions','measurements',proof->'measurements') ||
        CASE WHEN proof ? 'fit' THEN jsonb_build_object('fit',proof->'fit') ELSE '{}' END ORDER BY n)
    INTO entries FROM available;
    IF entries IS NULL THEN RETURN NULL; END IF;
    RETURN jsonb_build_object('basis','current-evidence','items',research.compare_evidence(entries));
END $$;

-- A statement can outlive a license or a feed recheck deadline while waiting on a lock.
CREATE FUNCTION research.evidence_deadline(document jsonb) RETURNS timestamptz
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH products AS MATERIALIZED (
        SELECT v#>>'{}' AS id FROM jsonb_path_query(document,'$.**.variantId') v
        UNION SELECT c->>'id' FROM jsonb_array_elements(document#>'{brief,candidates}') c
    ), preferences AS (
        SELECT r->>'field' AS field FROM jsonb_array_elements(document#>'{brief,preferences}') r
    ), deadlines AS (
        SELECT (d#>>'{}')::timestamptz AS deadline FROM jsonb_path_query(document,'$.**.expiresAt') d
        UNION ALL SELECT (d#>>'{}')::timestamptz FROM jsonb_path_query(document,'$.**.validUntil') d
        UNION ALL SELECT least(a.expires_at,a.checked_at+interval '2 days')
            FROM products p JOIN projection.claim c USING(id) JOIN ingestion.authorized a USING(source)
            WHERE a.checked_at>statement_timestamp()-interval '2 days'
        -- The brief includes preference matches even for products outside the five choices.
        UNION ALL SELECT e.expires_at FROM products p JOIN projection.current_field e USING(id)
            JOIN preferences r USING(field) WHERE e.accepted IS DISTINCT FROM false AND (e.allowed & 485)=485
        UNION ALL SELECT o.expires_at FROM products p JOIN projection.current_opinion o USING(id)
            JOIN preferences r ON r.field=o.topic WHERE o.reviewed_at IS NOT NULL AND (o.allowed & 485)=485
    )
    SELECT min(deadline) FROM deadlines
$$;

CREATE OR REPLACE FUNCTION research.read_job(token bytea,task uuid,after_seq bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    result jsonb; item research.job%ROWTYPE; summary jsonb;
    policy bigint; catalog_version bigint; valid_until timestamptz;
BEGIN
    result:=research.job_status(token,task,after_seq);
    IF result ? 'code' THEN RETURN result; END IF;
    IF after_seq IS NULL AND result->>'state'='Completed' THEN
        SELECT * INTO STRICT item FROM research.job WHERE id=task;
        SELECT rights,p.publication+refresh_version INTO STRICT policy,catalog_version FROM projection.checkpoint p;
        PERFORM 1 FROM billing.reservation b WHERE job_id=task AND status='Settled'
            AND spent BETWEEN 0 AND ceiling AND result#>>'{cost,state}'=status
            AND (result#>>'{cost,spentMicros}')::bigint=spent
            AND (result#>>'{cost,ceilingMicros}')::bigint=ceiling FOR SHARE;
        IF NOT FOUND THEN
            result:=jsonb_set(result,'{report}','null');
        ELSE
            IF jsonb_typeof(result->'report')='object' AND item.rights_version=policy
                AND item.publication_version=catalog_version THEN
                result:=research.render_report(result,task);
            ELSE
                result:=jsonb_set(result,'{report}','null');
            END IF;
            IF result->'report'='null' THEN
                summary:=research.reassess(item);
                IF summary IS NOT NULL THEN
                    result:=result || jsonb_build_object('reassessment',summary);
                END IF;
            END IF;
            IF summary IS NOT NULL OR jsonb_typeof(result->'report')='object' THEN
                valid_until:=research.evidence_deadline(coalesce(summary,result->'report'));
                PERFORM 1 FROM projection.checkpoint p
                    WHERE p.rights=policy AND p.publication+p.refresh_version=catalog_version FOR SHARE;
                IF NOT FOUND THEN result:=jsonb_set(result-'reassessment','{report}','null'); END IF;
            END IF;
        END IF;
    END IF;
    IF accounts.premium_member(token,false) IS NULL THEN RETURN jsonb_build_object('code',403); END IF;
    IF EXISTS (SELECT FROM research.job WHERE id=task AND temporary_until<=clock_timestamp()) THEN
        RETURN jsonb_build_object('code',404);
    END IF;
    IF valid_until<=clock_timestamp() THEN RETURN jsonb_set(result-'reassessment','{report}','null'); END IF;
    RETURN result;
END $$;
COMMIT;
