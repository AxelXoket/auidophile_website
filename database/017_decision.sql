BEGIN;
SET LOCAL ROLE catalog_migration;

-- Keep old fingerprints readable. Only newly reserved deep jobs use this evidence format.
CREATE FUNCTION research.stamp_brief() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    NEW.intent:=NEW.intent || '{"brief":1}'::jsonb;
    RETURN NEW;
END $$;
CREATE TRIGGER research_brief BEFORE INSERT ON research.job
    FOR EACH ROW WHEN (NEW.operation='research' AND NEW.intent->'deep'='true'::jsonb)
    EXECUTE FUNCTION research.stamp_brief();

-- A compact sample never interpolates a missing frequency or mixes different test setups.
CREATE FUNCTION research.measurements(products text[], route text) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
    WITH reviewed AS (
        SELECT doc#>>'{Variant,Id}' AS id,doc->'Value' AS v,doc#>'{Value,Curve}' AS curve,
            doc->'Proofs' AS proofs,
            row_number() OVER (PARTITION BY doc#>>'{Variant,Id}',doc#>>'{Value,Kind}'
                ORDER BY doc#>>'{Proofs,0,Source}',doc#>>'{Proofs,0,Digest}') AS ordinal
        FROM projection.verified_fields(products,CASE route WHEN 'local' THEN 485 WHEN 'openrouter' THEN 1509 END) doc
        WHERE doc#>>'{Value,Kind}' IN ('frequency-response','isolation','distortion')
    ), per_product AS (
        SELECT id,jsonb_build_object('truncated',bool_or(ordinal>3),
            'series',jsonb_agg(jsonb_build_object('kind',v->'Kind','unit',v->'Unit','revision',v->'Revision',
                'setup',jsonb_build_object('method',curve->'Method','methodVersion',curve->'MethodVersion',
                    'rig',curve->'Rig','calibration',curve->'Calibration','software',curve->'Software',
                    'fit',curve->'Fit','channel',curve->'Channel','baseline',curve->'Baseline'),
                'uncertainty',curve->'Uncertainty',
                'pointCount',jsonb_array_length(curve->'Points'),
                'samples',(SELECT coalesce(jsonb_agg(jsonb_build_object('hz',p->'Hz','value',p->'Value') ORDER BY n),'[]')
                    FROM jsonb_array_elements(curve->'Points') WITH ORDINALITY AS samples(p,n)
                    WHERE (p->>'Hz')::numeric IN (60,100,1000,3000,6000,10000)),
                'proofs',(SELECT jsonb_agg(jsonb_build_object('source',p->'Source','url',p->'Url','digest',p->'Digest',
                    'license',p->'License','sourceVersion',p->'SourceVersion','fieldVersion',p->'FieldVersion',
                    'observedAt',p->'ObservedAt','expiresAt',p->'ExpiresAt') ORDER BY p->>'Source')
                    FROM jsonb_array_elements(proofs) p))
                ORDER BY v->>'Kind',ordinal) FILTER (WHERE ordinal<=3)) AS summary
        FROM reviewed GROUP BY id
    )
    SELECT coalesce(jsonb_object_agg(id,summary),'{}') FROM per_product
$$;

-- Re-evaluate only excluded, explicitly requested products without the price and form filters.
CREATE FUNCTION research.exclusions(request jsonb, route text, offered jsonb) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,pg_temp AS $$
DECLARE missing jsonb; unrestricted jsonb;
BEGIN
    SELECT jsonb_agg(id ORDER BY n) INTO missing
    FROM jsonb_array_elements_text(request->'variantIds') WITH ORDINALITY w(id,n)
    WHERE NOT (offered ? id);
    IF missing IS NULL THEN RETURN '[]'; END IF;
    unrestricted:=research.catalog_shortlist(jsonb_build_object('variantIds',missing,'topics','[]'::jsonb,
        'destination',request->'destination'),route);
    RETURN (SELECT jsonb_agg(jsonb_build_object('variantId',id,'reason',reason,
        'offer',CASE WHEN reason='over-budget' THEN price END) ORDER BY n)
        FROM (
            SELECT id,n,price,CASE
                WHEN form IS NULL THEN 'no-evidence'
                WHEN request->'topics' ? 'wireless' AND form<>'wireless-in-ear' THEN 'requires-wireless'
                WHEN (price->>'total')::numeric>(request->>'maximum')::numeric THEN 'over-budget'
                WHEN request->>'maximum' IS NOT NULL AND price->>'total' IS NULL THEN 'unverified-total'
                ELSE 'no-evidence' END AS reason
            FROM jsonb_array_elements_text(missing) WITH ORDINALITY w(id,n)
            LEFT JOIN LATERAL (SELECT v->>'form' AS form,
                unrestricted#>ARRAY['support',id,'offer'] AS price
                FROM jsonb_array_elements(unrestricted->'variants') v WHERE v->>'id'=id) x ON true
        ) evaluated);
END $$;

ALTER FUNCTION research.shortlist(jsonb,text) RENAME TO review_shortlist;
CREATE FUNCTION research.shortlist(request jsonb,route text) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,pg_temp AS $$
DECLARE data jsonb; curves jsonb; products text[]; details jsonb;
BEGIN
    IF request->'deep' IS DISTINCT FROM 'true'::jsonb OR request->'brief' IS DISTINCT FROM '1'::jsonb THEN
        RETURN research.review_shortlist(request,route);
    END IF;
    data:=research.review_shortlist(jsonb_set(request,'{topics}',request->'topics' ||
        '["weight","driver","enclosure","sensitivity","impedance"]'::jsonb),route);
    products:=ARRAY(SELECT jsonb_object_keys(data->'support'));
    curves:=research.measurements(products,route);
    SELECT jsonb_object_agg(s.key,s.value || jsonb_build_object(
        'measurements',coalesce(curves->s.key,'{"truncated":false,"series":[]}')))
        INTO details FROM jsonb_each(data->'support') s;
    RETURN data || jsonb_build_object('support',coalesce(details,'{}'),
        'excluded',research.exclusions(request,route,data->'support'));
END $$;

-- Keep personal matches out of the model input and the persisted selection.
CREATE FUNCTION research.brief(request jsonb, data jsonb, choices jsonb, member uuid) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH selected AS (
        SELECT c->>'variantId' AS id,c,n FROM jsonb_array_elements(choices) WITH ORDINALITY AS x(c,n)
    ), evaluated AS (
        SELECT v || jsonb_build_object('rank',s.n,'offer',data#>ARRAY['support',v->>'id','offer']) AS product,ordinal
        FROM jsonb_array_elements(data->'variants') WITH ORDINALITY x(v,ordinal)
        LEFT JOIN selected s ON s.id=v->>'id'
    )
    SELECT jsonb_build_object('version',1,'topics',request->'topics','requested',request->'variantIds',
        'destination',request->'destination','maximum',request->'maximum','excluded',data->'excluded',
        'candidates',coalesce((SELECT jsonb_agg(product ORDER BY ordinal) FROM evaluated),'[]'),
        'inCollection',coalesce((SELECT jsonb_agg(s.id ORDER BY s.n) FROM selected s
            JOIN accounts.collection b ON b.account_id=member AND b.variant_id=s.id),'[]'))
$$;

CREATE FUNCTION research.compare_evidence(choices jsonb) RETURNS jsonb
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH selected AS (
        SELECT c->>'variantId' AS id,c,n FROM jsonb_array_elements(choices) WITH ORDINALITY AS x(c,n)
    )
    SELECT coalesce(jsonb_agg(s.c || jsonb_build_object(
        'issueGroups',coalesce((SELECT jsonb_agg(i-1 ORDER BY i)
            FROM jsonb_array_elements(s.c#>'{opinions,groups}') WITH ORDINALITY AS opinion(g,i)
            WHERE g->>'topic'='issue'),'[]'),
        'measurements',jsonb_set(s.c->'measurements','{series}',coalesce((
            SELECT jsonb_agg(curve || jsonb_build_object('incompatibleWith',coalesce((
                SELECT jsonb_agg(other.id ORDER BY other.n) FROM selected other
                WHERE other.id<>s.id AND NOT EXISTS (
                    SELECT FROM jsonb_array_elements(other.c#>'{measurements,series}') candidate
                    WHERE candidate->'kind'=curve->'kind' AND candidate->'unit'=curve->'unit'
                        AND candidate->'setup'=curve->'setup'
                        AND EXISTS (SELECT FROM jsonb_array_elements(curve->'samples') a
                            JOIN jsonb_array_elements(candidate->'samples') b ON b->'hz'=a->'hz'))),'[]')) ORDER BY ordinal)
            FROM jsonb_array_elements(s.c#>'{measurements,series}') WITH ORDINALITY AS x(curve,ordinal)
        ),'[]'))) ORDER BY s.n),'[]') FROM selected s
$$;

CREATE FUNCTION research.render_report(result jsonb, task uuid) RETURNS jsonb
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
DECLARE item research.job%ROWTYPE; data jsonb; choices jsonb; existing text;
BEGIN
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
    IF item.operation='research' AND data ? 'excluded' THEN
        choices:=research.compare_evidence(coalesce(choices,'[]'));
        result:=jsonb_set(result,'{report,brief}',research.brief(item.intent,data,choices,item.member_id));
    END IF;
    result:=jsonb_set(result,'{report,choices}',coalesce(choices,'[]'));
    IF item.intent->'topics' ? 'price' AND NOT ((result#>'{report,gaps}') ? 'price')
        AND (coalesce(jsonb_array_length(choices),0)=0 OR EXISTS (SELECT FROM jsonb_array_elements(choices) c WHERE c->'offer'='null')) THEN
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
        IF result->'report' ? 'brief' THEN
            existing:=result#>>'{report,brief,inCollection,0}';
        ELSE
            SELECT b.variant_id INTO existing
            FROM jsonb_array_elements(choices) WITH ORDINALITY x(c,n)
            JOIN accounts.collection b ON b.variant_id=c->>'variantId' AND b.account_id=item.member_id
            ORDER BY n LIMIT 1;
        END IF;
        IF existing IS NOT NULL THEN result:=jsonb_set(result,'{report,existingMatch}',to_jsonb(existing)); END IF;
    END IF;
    RETURN result;
END $$;

-- Check the session after every successful read, including events and suppressed reports.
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
    RETURN result;
END $$;
GRANT EXECUTE ON FUNCTION research.read_job TO catalog_account;
COMMIT;
