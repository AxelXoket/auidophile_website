BEGIN;
SET LOCAL ROLE catalog_migration;

-- A private ranking would disclose preferences even if the request contained only slot numbers.
ALTER FUNCTION research.submit(bytea,text,bytea,bytea,jsonb) RENAME TO reserve;
REVOKE EXECUTE ON FUNCTION research.reserve FROM catalog_account;
CREATE FUNCTION research.submit(token bytea, action text, k bytea, body_hash bytea, request jsonb)
RETURNS TABLE(code integer, task uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid;
BEGIN
    IF request ? 'preferences' THEN
        uid:=accounts.premium_member(token,true);
        IF uid IS NULL THEN RETURN QUERY SELECT 403,NULL::uuid; RETURN; END IF;
        IF NOT EXISTS (SELECT FROM research.job WHERE member_id=uid AND operation=action AND request_key=k)
            AND NOT EXISTS (SELECT FROM billing.policy WHERE provider='local' FOR SHARE) THEN
            RETURN QUERY SELECT 503,NULL::uuid;
            RETURN;
        END IF;
    END IF;
    RETURN QUERY SELECT * FROM research.reserve(token,action,k,body_hash,request || '{"identityProof":1}'::jsonb);
END $$;
GRANT EXECUTE ON FUNCTION research.submit TO catalog_account;
ALTER TABLE research.job ADD CONSTRAINT private_ranking CHECK (
    NOT (intent ? 'preferences') OR (provider='local' AND jsonb_typeof(intent->'preferences')='array'
        AND jsonb_array_length(intent->'preferences') BETWEEN 1 AND 12));

-- Report what the sources say in this exact setting. A favorable review is not an acoustic measurement.
CREATE FUNCTION research.opinion_match(views jsonb, subject text, context text) RETURNS text
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
    SELECT CASE
        WHEN (views->>'truncated')::boolean THEN 'incomplete'
        WHEN count(*)=0 THEN 'unknown'
        WHEN sum((g->>'mixed')::int)>0 OR
            (sum((g->>'positive')::int)>0 AND sum((g->>'negative')::int)>0) THEN 'mixed'
        WHEN sum((g->>'positive')::int)>0 THEN 'match'
        ELSE 'different' END
    FROM jsonb_array_elements(views->'groups') g
    WHERE g->>'topic'=subject AND g->>'setting'=context
$$;

CREATE FUNCTION research.fit(rules jsonb, form text, facts jsonb, views jsonb) RETURNS jsonb
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
    WITH checks AS (
        SELECT field, importance, CASE
            WHEN field='form' THEN CASE WHEN form=value THEN 'match' ELSE 'different' END
            WHEN field IN ('weight','driver','enclosure') THEN CASE
                WHEN NOT (facts ? field) THEN 'unknown'
                WHEN field='weight' AND (facts#>>ARRAY[field,'Number'])::numeric<="maximumGrams" THEN 'match'
                WHEN field<>'weight' AND facts#>>ARRAY[field,'Label']=value THEN 'match'
                ELSE 'different' END
            ELSE research.opinion_match(views,field,value) END AS outcome
        FROM jsonb_to_recordset(rules) r(field text,importance text,value text,"maximumGrams" numeric)
    )
    SELECT jsonb_build_object('eligible',bool_and(importance='prefer' OR outcome='match'),
        'matches',count(*) FILTER(WHERE importance='prefer' AND outcome='match'),
        'results',jsonb_object_agg(field,outcome)) FROM checks
$$;

CREATE OR REPLACE FUNCTION research.catalog_shortlist(request jsonb, route text) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
    WITH parameters AS (
        SELECT CASE WHEN jsonb_typeof(request->'destination')='object' THEN
                jsonb_build_object('Market',request#>>'{destination,market}',
                    'ShipTo',request#>>'{destination,shipTo}','Currency',request#>>'{destination,currency}') END AS dest,
            (request->>'maximum')::numeric AS cap,
            CASE WHEN jsonb_array_length(request->'variantIds')>0 THEN
                ARRAY(SELECT jsonb_array_elements_text(request->'variantIds')) END AS selected,
            (request->'topics') ? 'wireless' AS wireless,
            (SELECT r->>'value' FROM jsonb_array_elements(request->'preferences') r
                WHERE r->>'field'='form' AND r->>'importance'='must') AS required_form,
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
    ), pool AS MATERIALIZED (
        SELECT v.id,v.variant,b.total,b.offer
        FROM identities v CROSS JOIN parameters p LEFT JOIN best b ON b.id=v.id
        WHERE route IN ('local','openrouter') AND (p.selected IS NULL OR v.id=ANY(p.selected))
            AND (NOT p.wireless OR v.variant->>'Form'='wireless-in-ear')
            -- Named products still need an explanation and evidence for each exclusion.
            AND (p.selected IS NOT NULL OR p.required_form IS NULL OR v.variant->>'Form'=p.required_form)
            AND (p.cap IS NULL OR b.total<=p.cap)
        ORDER BY b.total,v.id LIMIT CASE WHEN request ? 'preferences' THEN NULL ELSE 40 END
    ), needs AS (
        SELECT array_agg(r->>'field') AS fields,
            bool_or(r->>'field' NOT IN ('form','weight','driver','enclosure')) AS subjective
        FROM jsonb_array_elements(request->'preferences') r
    ), batches AS (
        -- Keep the verification window small without splitting the proofs for a product.
        SELECT array_agg(id) AS ids FROM (
            SELECT a.id,(row_number() OVER (ORDER BY a.id)-1)/64 AS batch
            FROM pool a CROSS JOIN needs n
            WHERE n.fields && ARRAY['weight','driver','enclosure'] AND EXISTS (
                SELECT FROM projection.evidence_head e WHERE e.id=a.id AND e.field=ANY(n.fields))
        ) w GROUP BY batch
    ), physical AS (
        SELECT doc#>>'{Variant,Id}' AS id,jsonb_object_agg(doc#>>'{Value,Kind}',doc->'Value') AS values
        FROM parameters p CROSS JOIN needs n CROSS JOIN batches b
        CROSS JOIN LATERAL projection.verified_fields(b.ids,p.mask) doc
        WHERE doc#>>'{Value,Kind}'=ANY(n.fields)
        GROUP BY doc#>>'{Variant,Id}'
    ), reviewed AS (
        SELECT DISTINCT o.id FROM projection.current_opinion o CROSS JOIN parameters p CROSS JOIN needs n
        WHERE n.subjective AND o.topic=ANY(n.fields) AND (p.selected IS NULL OR o.id=ANY(p.selected))
            AND o.reviewed_at IS NOT NULL AND (o.allowed & p.mask)=p.mask
    ), defaults AS MATERIALIZED (
        -- With no relevant evidence, products of the same form have identical outcomes.
        SELECT form,research.fit(request->'preferences',form,'{}',NULL) AS fit
        FROM (SELECT DISTINCT variant->>'Form' AS form FROM pool WHERE request ? 'preferences') forms
    ), evaluated AS MATERIALIZED (
        SELECT a.*,CASE WHEN f.id IS NULL AND r.id IS NULL THEN d.fit
            ELSE research.fit(request->'preferences',a.variant->>'Form',coalesce(f.values,'{}'),
                CASE WHEN r.id IS NOT NULL THEN research.opinions(a.id,route) END) END AS fit
        FROM pool a LEFT JOIN physical f USING(id) LEFT JOIN reviewed r USING(id)
            LEFT JOIN defaults d ON d.form=a.variant->>'Form'
    ), eligible AS MATERIALIZED (
        SELECT *, (fit->>'matches')::integer AS score FROM evaluated
        WHERE fit IS NULL OR (fit->>'eligible')::boolean
        ORDER BY score DESC,total,id LIMIT 40
    ), rejected AS (
        -- Only named exclusions appear in the report. Bind them to the evidence even if the verdict survives a withdrawal.
        SELECT e.id, e.fit->'results' AS results, research.proof(jsonb_build_object(
            'identity',e.variant,
            'fields',CASE WHEN n.fields && ARRAY['weight','driver','enclosure'] THEN (
                SELECT jsonb_agg(doc ORDER BY doc#>>'{Value,Kind}')
                FROM projection.verified_fields(ARRAY[e.id],p.mask) doc WHERE doc#>>'{Value,Kind}'=ANY(n.fields)) END,
            'reviews',CASE WHEN n.subjective THEN research.opinions(e.id,route) END)) AS proof
        FROM evaluated e CROSS JOIN needs n CROSS JOIN parameters p
        WHERE (request->'variantIds') ? e.id AND NOT (e.fit->>'eligible')::boolean
    ), claims AS (
        -- Only permitted documents for the requested or shortlisted identities affect a new report.
        SELECT research.proof(jsonb_agg(jsonb_build_array(c.id,c.mpn,c.source,c.grant_version,
            c.root_key,c.origin,c.manufacturer,c.digest) ORDER BY c.id,c.source)) AS proof
        FROM projection.live_claim c CROSS JOIN parameters p
        WHERE (c.allowed & p.mask)=p.mask
            AND (c.id=ANY(ARRAY(SELECT id FROM eligible)) OR c.id=ANY(p.selected))
            AND NOT EXISTS (SELECT FROM projection.variant v WHERE v.id=c.id)
            AND EXISTS (SELECT FROM projection.live_claim b WHERE b.id=c.id AND b.variant=c.variant
                AND b.mpn=c.mpn AND (c.manufacturer OR b.manufacturer) AND (b.allowed & p.mask)=p.mask
                AND b.root_key<>c.root_key AND b.origin<>c.origin AND b.digest<>c.digest)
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
            AND ((request->'topics') ? (doc#>>'{Value,Kind}') OR
                doc#>>'{Value,Kind}'=ANY(SELECT r->>'field' FROM jsonb_array_elements(request->'preferences') r))
        GROUP BY doc#>>'{Variant,Id}'
    )
    SELECT jsonb_build_object(
        'missing',EXISTS(SELECT FROM jsonb_array_elements_text(request->'variantIds') wanted(id)
            WHERE NOT EXISTS(SELECT FROM read_model.variant_ids v WHERE v.id=wanted.id)),
        'variants',coalesce(jsonb_agg(jsonb_build_object('id',e.id,'brand',e.variant->>'Brand',
            'model',e.variant->>'Model','form',e.variant->>'Form') ORDER BY e.score DESC,e.total,e.id),'[]'),
        'support',coalesce(jsonb_object_agg(e.id,jsonb_build_object('offer',e.offer,
            'facts',coalesce(f.items,'[]')) ||
            CASE WHEN e.fit IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('fit',e.fit->'results') END ||
            CASE WHEN request->'deep' IS DISTINCT FROM 'true'::jsonb AND (SELECT subjective FROM needs)
                THEN jsonb_build_object('opinions',research.opinions(e.id,route)) ELSE '{}'::jsonb END),'{}'))
        || CASE WHEN request ? 'preferences' THEN jsonb_build_object('rejected',coalesce((
            SELECT jsonb_object_agg(id,jsonb_build_object('results',results,'proof',proof)) FROM rejected),'{}'))
            ELSE '{}'::jsonb END
        || CASE WHEN request->>'identityProof'='1' THEN jsonb_build_object('identityProof',(SELECT proof FROM claims))
            ELSE '{}'::jsonb END
    FROM eligible e LEFT JOIN facts f USING(id)
$$;

-- Keep source selection, price exclusions and account scoping in the existing report builder.
ALTER FUNCTION research.brief(jsonb,jsonb,jsonb,uuid) RENAME TO base_brief;
CREATE FUNCTION research.brief(request jsonb, data jsonb, choices jsonb, member uuid) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,pg_temp AS $$
DECLARE result jsonb;
BEGIN
    result:=research.base_brief(request,data,choices,member);
    IF NOT (request ? 'preferences') THEN RETURN result; END IF;
    RETURN result || jsonb_build_object('preferences',request->'preferences',
        'candidates',coalesce((SELECT jsonb_agg(v || jsonb_build_object('fit',
            data#>ARRAY['support',v->>'id','fit'],'saved',b.variant_id IS NOT NULL) ORDER BY n)
            FROM jsonb_array_elements(result->'candidates') WITH ORDINALITY t(v,n)
            LEFT JOIN accounts.collection b ON b.account_id=member AND b.variant_id=v->>'id'),'[]'),
        'excluded',coalesce((SELECT jsonb_agg(CASE WHEN data->'rejected' ? (v->>'variantId')
            THEN v || jsonb_build_object('reason','required-preference','fit',data#>ARRAY['rejected',v->>'variantId','results'])
            ELSE v END ORDER BY n)
            FROM jsonb_array_elements(result->'excluded') WITH ORDINALITY t(v,n)),'[]'));
END $$;

-- A saved alternative can meet every preference even when it is outside the first five.
ALTER FUNCTION research.render_report(jsonb,uuid) RENAME TO base_report;
CREATE FUNCTION research.render_report(result jsonb, task uuid) RETURNS jsonb
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE existing text; details jsonb;
BEGIN
    result:=research.base_report(result,task);
    details:=result->'report';
    IF details->'brief' ? 'preferences' THEN
        SELECT v->>'id' INTO existing
        FROM jsonb_array_elements(details#>'{brief,candidates}') WITH ORDINALITY t(v,n)
        WHERE (v->>'saved')::boolean AND NOT EXISTS (
            SELECT FROM jsonb_each_text(v->'fit') WHERE value<>'match')
            AND NOT EXISTS (SELECT FROM jsonb_array_elements_text(details#>'{brief,topics}') s
                WHERE s NOT IN ('compare','price','wireless'))
        ORDER BY n LIMIT 1;
        result:=result#-'{report,existingMatch}';
        IF existing IS NOT NULL THEN result:=jsonb_set(result,'{report,existingMatch}',to_jsonb(existing)); END IF;
    ELSIF details ? 'existingMatch' AND EXISTS (
        SELECT FROM jsonb_array_elements(details->'choices') c CROSS JOIN LATERAL jsonb_each_text(c->'fit') f
        WHERE c->>'variantId'=details->>'existingMatch' AND f.value<>'match') THEN
        result:=result#-'{report,existingMatch}';
    END IF;
    RETURN result;
END $$;

ALTER FUNCTION research.supported(jsonb,jsonb,jsonb) RENAME TO supported_choices;
CREATE FUNCTION research.supported(answer jsonb, intent jsonb, evidence jsonb) RETURNS boolean
LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $$
BEGIN
    IF research.supported_choices(answer,intent,evidence) IS NOT TRUE THEN RETURN false; END IF;
    IF NOT (intent ? 'preferences') THEN RETURN true; END IF;
    RETURN ARRAY(SELECT c->>'variantId' FROM jsonb_array_elements(answer->'choices') WITH ORDINALITY t(c,n) ORDER BY n)
        =ARRAY(SELECT v->>'id' FROM jsonb_array_elements(evidence->'variants') WITH ORDINALITY t(v,n) ORDER BY n LIMIT 5);
END $$;

COMMIT;
