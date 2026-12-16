BEGIN;

-- Use the trigram operators bundled with PostgreSQL in a non-writable schema.
CREATE SCHEMA catalog_text;
CREATE EXTENSION pg_trgm WITH SCHEMA catalog_text;
GRANT USAGE ON SCHEMA catalog_text TO catalog_migration;
SET LOCAL ROLE catalog_migration;

CREATE FUNCTION projection.fold(value text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE SET search_path=pg_catalog AS $$
    SELECT regexp_replace(lower(translate(normalize(value),'İı','ii') COLLATE pg_unicode_fast),
        '[^[:alnum:]]','','g')
$$;

-- A single insertion, substitution or adjacent swap must leave the numeric model code intact.
CREATE FUNCTION projection.near_term(a text,b text) RETURNS boolean
LANGUAGE plpgsql IMMUTABLE STRICT PARALLEL SAFE SET search_path=pg_catalog AS $$
DECLARE i integer:=1; shorter text:=a; longer text:=b;
BEGIN
    IF abs(length(a)-length(b))>1 OR a=b THEN RETURN false; END IF;
    IF length(a)>length(b) THEN shorter:=b; longer:=a; END IF;
    WHILE i<=length(shorter) AND substr(shorter,i,1)=substr(longer,i,1) LOOP i:=i+1; END LOOP;
    IF substr(longer,i,1) COLLATE pg_unicode_fast !~ '^[[:alpha:]]$' THEN RETURN false; END IF;
    IF length(a)<>length(b) THEN RETURN substr(shorter,i)=substr(longer,i+1); END IF;
    RETURN substr(shorter,i,1) COLLATE pg_unicode_fast ~ '^[[:alpha:]]$' AND
        (substr(a,i+1)=substr(b,i+1) OR (substr(a,i,2)=reverse(substr(b,i,2)) AND substr(a,i+2)=substr(b,i+2)));
END $$;

-- Calculate search keys once per publication. Live identities still require current independent proof.
ALTER TABLE projection.variant
    ADD COLUMN brand_key text GENERATED ALWAYS AS (projection.fold(body->>'Brand')) STORED,
    ADD COLUMN model_key text GENERATED ALWAYS AS (projection.fold(body->>'Model')) STORED,
    ADD COLUMN form_key text GENERATED ALWAYS AS (projection.fold(body->>'Form')) STORED,
    ADD COLUMN id_key text GENERATED ALWAYS AS (projection.fold(id)) STORED,
    ADD COLUMN digits text GENERATED ALWAYS AS (regexp_replace(body->>'Model','[^0-9]','','g')) STORED;
CREATE INDEX product_search ON projection.variant USING gin ((brand_key||model_key) catalog_text.gin_trgm_ops);
CREATE INDEX brand_search ON projection.variant USING gin (brand_key catalog_text.gin_trgm_ops);
CREATE INDEX model_search ON projection.variant USING gin (model_key catalog_text.gin_trgm_ops);
CREATE INDEX identifier_search ON projection.variant(id_key);
CREATE INDEX form_search ON projection.variant(form_key);
CREATE VIEW projection.search_terms AS
    SELECT id,body AS variant,brand_key,model_key,form_key,id_key,digits AS numbers FROM projection.variant
    UNION ALL
    SELECT id,variant,projection.fold(variant->>'Brand'),projection.fold(variant->>'Model'),
        projection.fold(variant->>'Form'),projection.fold(id),regexp_replace(variant->>'Model','[^0-9]','','g')
    FROM projection.verified;
CREATE INDEX active_prices ON projection.listing(destination,observed_at) WHERE NOT history;
CREATE INDEX delivery_claims ON projection.claim((quote->'Destination')) WHERE quote IS NOT NULL;

-- Share the same destination, freshness and grant checks across price filters and sorting.
CREATE FUNCTION projection.current_prices(target jsonb, mask integer, ids text[] DEFAULT NULL)
RETURNS TABLE(id text,source text,seen timestamptz,expires timestamptz,stock integer,total numeric)
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH rows AS (
        SELECT l.variant_id AS id,l.source,l.observed_at AS seen,a.expires_at AS expires,l.body->'Quote' AS q
        FROM projection.listing l JOIN rights.source a USING(source)
        WHERE NOT history AND l.destination=target AND l.grant_version=a.version
            AND (ids IS NULL OR l.variant_id=ANY(ids))
            AND (a.allowed & mask)=mask AND a.expires_at>statement_timestamp()
            AND l.observed_at>statement_timestamp()-interval '30 minutes'
        UNION ALL
        SELECT c.id,c.source,(c.quote->>'ObservedAt')::timestamptz,a.expires_at,c.quote
        FROM projection.claim c JOIN projection.verified v USING(id,variant,mpn)
        JOIN ingestion.authorized a USING(source)
        WHERE c.quote->'Destination'=target AND (a.allowed & mask)=mask
            AND (ids IS NULL OR c.id=ANY(ids))
            AND a.checked_at>statement_timestamp()-interval '2 days'
            AND (c.quote->>'ObservedAt')::timestamptz>statement_timestamp()-interval '30 minutes'
    )
    SELECT id,source,seen,expires,(q->>'Stock')::integer,
        CASE WHEN (q->>'DeliveryConfirmed')::boolean THEN
            (q->>'Price')::numeric+(q->>'Shipping')::numeric+(q->>'Tax')::numeric END
    FROM rows
$$;

CREATE FUNCTION read_model.browse(req jsonb,target jsonb) RETURNS jsonb
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp
SET plan_cache_mode=force_custom_plan SET pg_trgm.similarity_threshold=0.1 AS $$
DECLARE
    term text:=req->>'Term';
    digits text:=regexp_replace(term,'[^0-9]','','g');
    form_alias text:=CASE WHEN term IN ('wireless','kablosuz','kablosuzkulakiçi') THEN 'wirelessinear'
        WHEN term='kulakiçi' THEN 'inear' WHEN term='kulakçevreleyen' THEN 'overear' END;
    anchor text:=req#>>'{After,Id}';
    size integer:=(req->>'Limit')::integer;
    facets boolean:=(req->>'Facets')::boolean;
    price_order boolean:=(req->>'ByPrice')::boolean;
    stock_only boolean:=(req->>'InStock')::boolean;
    budget numeric:=(req->>'MaxTotal')::numeric;
    mass numeric:=(req->>'MaxWeight')::numeric;
    use_fields boolean:=mass IS NOT NULL OR req->'Drivers'<>'[]' OR req->'Enclosures'<>'[]';
    need_price boolean:=price_order OR stock_only OR budget IS NOT NULL;
    required integer:=CASE WHEN term='' THEN 1 ELSE 5 END;
    cutoff timestamptz:=statement_timestamp();
    page_ids text[]; page_brands text[]; page_forms text[];
    valid_until timestamptz; missing boolean; snapshot jsonb;
BEGIN
    IF size NOT BETWEEN 1 AND 50 OR size IS NULL OR term IS NULL OR length(term)>128 OR target IS NULL
        THEN RAISE EXCEPTION 'Invalid page' USING ERRCODE='P1004'; END IF;
    WITH candidates AS NOT MATERIALIZED (
        SELECT id, variant->>'Brand' AS brand, variant->>'Form' AS form, variant->>'Model' AS model,
            brand_key,model_key,form_key,id_key,brand_key||model_key AS name
        FROM projection.search_terms
        WHERE (req->'Brands'='[]' OR req->'Brands' ? lower((variant->>'Brand') COLLATE pg_unicode_fast))
          AND (req->'Forms'='[]' OR req->'Forms' ? lower((variant->>'Form') COLLATE pg_unicode_fast))
          AND (digits='' OR numbers=digits OR id_key=term)
    ), exact AS MATERIALIZED (
        SELECT * FROM candidates WHERE term='' OR name LIKE '%'||term||'%' OR id_key=term
            OR form_key=term OR form_key=form_alias
    ), found AS MATERIALIZED (
        SELECT * FROM exact
        UNION ALL
        SELECT * FROM candidates WHERE length(term)>=5 AND NOT EXISTS(SELECT FROM exact)
            AND (brand_key OPERATOR(catalog_text.%) term OR model_key OPERATOR(catalog_text.%) term
                OR name OPERATOR(catalog_text.%) term)
            AND (projection.near_term(term,brand_key) OR projection.near_term(term,model_key) OR projection.near_term(term,name))
    ), traits AS MATERIALIZED (
        SELECT value#>>'{Variant,Id}' AS id,value->'Value' AS v
        FROM projection.verified_fields(ARRAY(SELECT id FROM found),37) value WHERE use_fields
    ), prices AS MATERIALIZED (
        SELECT * FROM projection.current_prices(target,required) WHERE need_price
    ), best AS (
        SELECT id,min(total) AS amount FROM prices WHERE seen<=cutoff AND stock>0 GROUP BY id
    ), eligible AS MATERIALIZED (
        SELECT f.id,f.brand,f.form,f.model COLLATE "C" AS model,
            CASE WHEN price_order THEN coalesce(b.amount,'Infinity'::numeric) ELSE 0 END AS amount,
            CASE WHEN term<>'' AND f.model_key=term THEN 0 ELSE 1 END AS priority
        FROM found f LEFT JOIN best b ON f.id=b.id
        WHERE (NOT stock_only OR b.id IS NOT NULL) AND (budget IS NULL OR b.amount<=budget)
          AND (mass IS NULL OR f.id IN (SELECT id FROM traits WHERE v->>'Kind'='weight' AND (v->>'Number')::numeric<=mass))
          AND (req->'Drivers'='[]' OR f.id IN
            (SELECT id FROM traits WHERE v->>'Kind'='driver' AND req->'Drivers' ? (v->>'Label')))
          AND (req->'Enclosures'='[]' OR f.id IN
            (SELECT id FROM traits WHERE v->>'Kind'='enclosure' AND req->'Enclosures' ? (v->>'Label')))
    ), prior AS (
        SELECT * FROM eligible WHERE id=anchor
    ), window_rows AS (
        SELECT e.* FROM eligible e LEFT JOIN prior p ON true
        WHERE NOT facets AND (anchor IS NULL OR (e.amount,e.priority,e.model,e.id COLLATE "C") >
            (p.amount,p.priority,p.model,p.id COLLATE "C"))
        ORDER BY e.amount,e.priority,e.model,e.id COLLATE "C" LIMIT size+1
    )
    SELECT ARRAY(SELECT id FROM window_rows ORDER BY amount,priority,model,id COLLATE "C"),
        ARRAY(SELECT DISTINCT brand COLLATE "C" FROM eligible WHERE facets ORDER BY 1),
        ARRAY(SELECT DISTINCT form COLLATE "C" FROM eligible WHERE facets ORDER BY 1),
        anchor IS NOT NULL AND NOT EXISTS(SELECT FROM prior),
        least(cutoff+interval '5 minutes',
            (SELECT min(least(expires,CASE WHEN seen>cutoff THEN seen ELSE seen+interval '30 minutes' END)) FROM prices),
            (SELECT min(least(expires_at,checked_at+interval '2 days')) FROM ingestion.authorized
                WHERE checked_at>cutoff-interval '2 days'),
            (SELECT min(expires_at) FROM rights.active_field WHERE use_fields))
    INTO page_ids,page_brands,page_forms,missing,valid_until;
    snapshot:=read_model.slice(page_ids[1:size],target,false);
    RETURN snapshot || jsonb_build_object('Window',jsonb_build_object('Ids',page_ids[1:size],
        'More',cardinality(page_ids)>size,'Until',valid_until,'Missing',missing,'Brands',page_brands,'Forms',page_forms));
END $$;
GRANT EXECUTE ON FUNCTION read_model.browse TO catalog_reader;
COMMIT;
