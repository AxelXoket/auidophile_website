BEGIN;
SET LOCAL ROLE catalog_migration;

ALTER TABLE rights.field_grant DROP CONSTRAINT field_grant_field_check,
    ADD CONSTRAINT field_grant_field_check CHECK (field IN ('weight','impedance','sensitivity','driver','enclosure',
        'frequency-response','isolation','distortion','community','expert',
        'compat-audio-sharing','compat-anc','compat-transparency','compat-head-tracking','compat-spatial-audio','compat-multipoint',
        'compat-aac','compat-ldac','compat-aptx','compat-equalizer','compat-microphone',
        'description','keywords','review-excerpt'));

-- Keep word boundaries. PostgreSQL also needs explicit Turkish casing in a C locale.
CREATE FUNCTION projection.words(lang text, phrase text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE SET search_path=pg_catalog AS $$
    SELECT lower((CASE WHEN lang='tr' THEN translate(normalize(phrase),'Iİ','ıi')
        ELSE normalize(phrase) END) COLLATE pg_unicode_fast)
$$;
CREATE FUNCTION projection.dictionary(lang text) RETURNS regconfig
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE SET search_path=pg_catalog AS $$
    SELECT CASE lang WHEN 'tr' THEN 'pg_catalog.turkish'::regconfig
        WHEN 'en' THEN 'pg_catalog.english'::regconfig END
$$;

CREATE TABLE projection.editorial (
    id text NOT NULL REFERENCES projection.hardware, hardware_version bigint NOT NULL,
    lang text NOT NULL CHECK (lang IN ('en','tr')),
    field text NOT NULL CHECK (field IN ('description','keywords','review-excerpt')),
    source text NOT NULL, field_version bigint NOT NULL,
    url text NOT NULL CHECK (length(url)<=512 AND url ~ '^https://[a-z0-9.-]+/[a-zA-Z0-9_~./-]+$'),
    body text NOT NULL CHECK (length(body) BETWEEN 1 AND CASE WHEN field='description' THEN 1400 ELSE 256 END
        AND body IS NFC NORMALIZED AND body ~ '[^[:space:]]' AND body !~ '[[:cntrl:]<>]'),
    digest text NOT NULL CHECK (digest=encode(sha256(convert_to(body,'UTF8')),'hex')),
    ticket uuid NOT NULL DEFAULT gen_random_uuid(), reviewed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    searchable boolean NOT NULL,
    terms tsvector GENERATED ALWAYS AS (CASE WHEN searchable THEN
        to_tsvector(projection.dictionary(lang),projection.words(lang,body)) END) STORED,
    PRIMARY KEY(id,lang,field), FOREIGN KEY(source,field) REFERENCES rights.field_grant
);
CREATE INDEX editorial_search ON projection.editorial USING gin(terms);
CREATE INDEX editorial_origin ON projection.editorial(source,field);

CREATE VIEW projection.current_text AS
    SELECT e.*,a.allowed,a.expires_at,a.license,h.revision FROM projection.editorial e
    JOIN rights.active_field a USING(source,field) JOIN projection.hardware h USING(id)
    JOIN projection.identity_record v ON v.id=h.id AND v.variant=h.variant
    WHERE e.field_version=a.version AND e.hardware_version=h.version AND (a.allowed & 225)=225;

-- An empty slot keeps only its opaque revision so delayed first writes cannot undo a removal.
CREATE TABLE rights.text_revision (
    id text NOT NULL, lang text NOT NULL, field text NOT NULL, ticket uuid NOT NULL,
    prior uuid, withdrawn boolean NOT NULL, PRIMARY KEY(id,lang,field)
);
GRANT SELECT ON rights.text_revision TO catalog_rights;
CREATE FUNCTION projection.track_text() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='DELETE' THEN
        UPDATE rights.text_revision SET prior=OLD.ticket,ticket=gen_random_uuid(),withdrawn=true
        WHERE id=OLD.id AND lang=OLD.lang AND field=OLD.field;
    ELSE
        INSERT INTO rights.text_revision AS current(id,lang,field,ticket,withdrawn)
        VALUES(NEW.id,NEW.lang,NEW.field,NEW.ticket,false)
        ON CONFLICT (id,lang,field) DO UPDATE SET prior=current.ticket,ticket=excluded.ticket,withdrawn=false;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER track_text AFTER INSERT OR UPDATE OR DELETE ON projection.editorial
    FOR EACH ROW EXECUTE FUNCTION projection.track_text();

-- Only the rights desk can attest to the exact reviewed bytes. Compare the previous ticket under lock.
CREATE FUNCTION rights.publish_text(product text, hw bigint, locale text, kind text, origin text,
    parent bigint, grant_revision bigint, citation text, content text, hash text, previous uuid) RETURNS uuid
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE result uuid;
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    IF previous IS DISTINCT FROM (SELECT ticket FROM rights.text_revision
        WHERE id=product AND lang=locale AND field=kind)
        THEN RAISE EXCEPTION 'Stale editorial review' USING ERRCODE='P1001'; END IF;
    INSERT INTO projection.editorial(id,hardware_version,lang,field,source,field_version,url,body,digest,searchable)
        SELECT product,hw,locale,kind,origin,grant_revision,citation,content,hash,(a.allowed & 4)=4
        FROM rights.active_field a CROSS JOIN projection.hardware h
        WHERE a.source=origin AND a.field=kind AND a.version=grant_revision AND a.source_version=parent
            AND a.host=split_part(citation,'/',3) AND (a.allowed & 225)=225
            AND a.expires_at>clock_timestamp() AND a.expires_at<'10000-01-01 00:00:00Z'::timestamptz
            AND h.id=product AND h.version=hw
            AND EXISTS (SELECT FROM projection.identity_record v WHERE v.id=h.id AND v.variant=h.variant)
    ON CONFLICT (id,lang,field) DO UPDATE SET hardware_version=excluded.hardware_version,
        source=excluded.source,field_version=excluded.field_version,url=excluded.url,
        body=excluded.body,digest=excluded.digest,ticket=excluded.ticket,
        reviewed_at=excluded.reviewed_at,searchable=excluded.searchable
    RETURNING ticket INTO result;
    IF result IS NULL THEN RAISE EXCEPTION 'Unapproved catalog text' USING ERRCODE='P1004'; END IF;
    UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    RETURN result;
END $$;
CREATE FUNCTION rights.remove_text(product text, locale text, kind text, previous uuid) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    DELETE FROM projection.editorial WHERE id=product AND lang=locale AND field=kind AND ticket=previous;
    IF NOT FOUND THEN RETURN false; END IF;
    UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    RETURN true;
END $$;
GRANT EXECUTE ON FUNCTION rights.publish_text,rights.remove_text TO catalog_rights;

CREATE FUNCTION projection.withdraw_text() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_TABLE_NAME='source' THEN
        DELETE FROM projection.editorial WHERE source=OLD.source;
    ELSIF TG_TABLE_NAME='hardware' THEN
        DELETE FROM projection.editorial WHERE id=OLD.id;
    ELSE
        DELETE FROM projection.editorial WHERE source=OLD.source AND field=OLD.field;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER withdraw_source_text AFTER UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_text();
CREATE TRIGGER withdraw_field_text AFTER UPDATE OF version ON rights.field_grant
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_text();
CREATE TRIGGER withdraw_hardware_text AFTER UPDATE OF version ON projection.hardware
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_text();

ALTER FUNCTION projection.expire_fields() RENAME TO expire_rates;
REVOKE EXECUTE ON FUNCTION projection.expire_rates FROM catalog_projection;
CREATE FUNCTION projection.expire_fields() RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE removed bigint; expired bigint;
BEGIN
    removed:=projection.expire_rates();
    IF removed>=256 OR NOT EXISTS (SELECT FROM rights.field_grant f JOIN rights.source s USING(source)
        WHERE field IN ('description','keywords','review-excerpt')
        AND least(f.expires_at,s.expires_at)<=statement_timestamp()) THEN RETURN removed; END IF;
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    WITH stale AS (
        SELECT e.ctid FROM projection.editorial e JOIN rights.field_grant f USING(source,field)
        JOIN rights.source s USING(source)
        WHERE least(f.expires_at,s.expires_at)<=statement_timestamp() LIMIT 256-removed
    )
    DELETE FROM projection.editorial e USING stale x WHERE e.ctid=x.ctid;
    GET DIAGNOSTICS expired=ROW_COUNT;
    IF expired>0 THEN UPDATE projection.checkpoint SET refresh_version=refresh_version+1; END IF;
    RETURN removed+expired;
END $$;
GRANT EXECUTE ON FUNCTION projection.expire_fields TO catalog_projection;

ALTER FUNCTION read_model.detail(text[],jsonb) RENAME TO device_detail;
REVOKE EXECUTE ON FUNCTION read_model.device_detail FROM catalog_reader;
CREATE FUNCTION read_model.detail(ids text[], target jsonb) RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT read_model.device_detail(ids,target) || jsonb_build_object('Editorial',coalesce((
        SELECT jsonb_agg(jsonb_build_object('VariantId',id,'Revision',revision,'Lang',lang,'Kind',field,
            'Body',body,'Url',url,'Source',source,'License',license,'Digest',digest,
            'ReviewedAt',reviewed_at,'ExpiresAt',expires_at) ORDER BY id,lang,field)
        FROM projection.current_text WHERE id=ANY(ids)), '[]'::jsonb))
    WHERE cardinality(ids) BETWEEN 1 AND 5
$$;
GRANT EXECUTE ON FUNCTION read_model.detail TO catalog_reader;

CREATE OR REPLACE FUNCTION read_model.browse(req jsonb,target jsonb) RETURNS jsonb
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp
SET plan_cache_mode=force_custom_plan SET pg_trgm.similarity_threshold=0.1 AS $$
DECLARE
    term text:=req->>'Term';
    digits text:=regexp_replace(term,'[^0-9]','','g');
    model_digits text:=regexp_replace(term COLLATE pg_unicode_fast,'[^[:digit:]]','','g');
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
          AND (model_digits='' OR id_key=term OR (numbers=digits AND
              regexp_replace(model_key COLLATE pg_unicode_fast,'[^[:digit:]]','','g')=model_digits))
    ), exact AS MATERIALIZED (
        SELECT * FROM candidates WHERE term='' OR name LIKE '%'||term||'%' OR id_key=term
            OR form_key=term OR form_key=form_alias
    ), names AS MATERIALIZED (
        SELECT * FROM exact
        UNION ALL
        SELECT * FROM candidates WHERE length(term)>=5 AND NOT EXISTS(SELECT FROM exact)
            AND (brand_key OPERATOR(catalog_text.%) term OR model_key OPERATOR(catalog_text.%) term
                OR name OPERATOR(catalog_text.%) term)
            AND (projection.near_term(term,brand_key) OR projection.near_term(term,model_key) OR projection.near_term(term,name))
    ), matching_text AS MATERIALIZED (
        -- Match a document before joining permissions. One source can cover thousands of products.
        SELECT id,lang,field FROM projection.editorial
        WHERE term<>'' AND digits='' AND ((req->>'Text') COLLATE pg_unicode_fast) !~ '[[:digit:]]'
            AND (need_price OR use_fields OR NOT EXISTS (SELECT FROM names))
            AND lang=req->>'Lang' AND searchable
            AND terms @@ plainto_tsquery(projection.dictionary(req->>'Lang'),
                projection.words(req->>'Lang',req->>'Text'))
    ), documents AS MATERIALIZED (
        SELECT id,expires_at FROM matching_text JOIN projection.current_text USING(id,lang,field)
        WHERE (allowed & 229)=229
    ), found AS MATERIALIZED (
        SELECT *,false AS from_text FROM names
        UNION ALL
        SELECT *,true AS from_text FROM candidates WHERE id IN (SELECT id FROM documents)
            AND id NOT IN (SELECT id FROM names)
    ), traits AS MATERIALIZED (
        SELECT value#>>'{Variant,Id}' AS id,value->'Value' AS v
        FROM projection.verified_fields(ARRAY(SELECT id FROM found),37) value WHERE use_fields
    ), prices AS MATERIALIZED (
        SELECT * FROM projection.current_prices(target,required) WHERE need_price
    ), best AS (
        SELECT id,min(total) AS amount FROM prices WHERE seen<=cutoff AND stock>0 GROUP BY id
    ), filtered AS MATERIALIZED (
        SELECT f.from_text,f.id,f.brand,f.form,f.model COLLATE "C" AS model,
            CASE WHEN price_order THEN coalesce(b.amount,'Infinity'::numeric) ELSE 0 END AS amount,
            CASE WHEN term<>'' AND f.model_key=term THEN 0 ELSE 1 END AS priority
        FROM found f LEFT JOIN best b ON f.id=b.id
        WHERE (NOT stock_only OR b.id IS NOT NULL) AND (budget IS NULL OR b.amount<=budget)
          AND (mass IS NULL OR f.id IN (SELECT id FROM traits WHERE v->>'Kind'='weight' AND (v->>'Number')::numeric<=mass))
          AND (req->'Drivers'='[]' OR f.id IN
            (SELECT id FROM traits WHERE v->>'Kind'='driver' AND req->'Drivers' ? (v->>'Label')))
          AND (req->'Enclosures'='[]' OR f.id IN
            (SELECT id FROM traits WHERE v->>'Kind'='enclosure' AND req->'Enclosures' ? (v->>'Label')))
    ), eligible AS MATERIALIZED (
        SELECT * FROM filtered WHERE NOT from_text OR NOT EXISTS (SELECT FROM filtered WHERE NOT from_text)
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
            (SELECT min(expires_at) FROM documents),
            (SELECT min(least(expires,CASE WHEN seen>cutoff THEN seen ELSE seen+interval '30 minutes' END)) FROM prices),
            (SELECT min(least(expires_at,checked_at+interval '2 days')) FROM ingestion.authorized
                WHERE checked_at>cutoff-interval '2 days'),
            (SELECT min(expires_at) FROM rights.active_field WHERE use_fields))
    INTO page_ids,page_brands,page_forms,missing,valid_until;
    snapshot:=read_model.slice(page_ids[1:size],target,false);
    RETURN snapshot || jsonb_build_object('Window',jsonb_build_object('Ids',page_ids[1:size],
        'More',cardinality(page_ids)>size,'Until',valid_until,'Missing',missing,'Brands',page_brands,'Forms',page_forms));
END $$;
COMMIT;
