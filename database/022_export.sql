BEGIN;
SET LOCAL ROLE catalog_migration;

CREATE INDEX export_job_page ON research.job(member_id,created_at,id);
CREATE INDEX export_watch_page ON alerts.watch(member_id,id);

-- Historical inputs must follow the same vocabulary as new listening requests.
CREATE FUNCTION accounts.exportable_preference(p jsonb) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT p->>'importance' IN ('prefer','must','ignore') AND
        CASE WHEN p->>'field'='weight' THEN
            coalesce(jsonb_typeof(p->'value'),'null')='null' AND
            CASE WHEN p->>'importance'='ignore' THEN coalesce(jsonb_typeof(p->'maximumGrams'),'null')='null'
                WHEN jsonb_typeof(p->'maximumGrams')='number' THEN
                    (p->>'maximumGrams')::numeric>0 AND (p->>'maximumGrams')::numeric<=5000
                ELSE false END
        ELSE coalesce(jsonb_typeof(p->'maximumGrams'),'null')='null'
            AND (p->>'importance'<>'ignore' OR coalesce(jsonb_typeof(p->'value'),'null')='null')
            AND CASE p->>'field'
                WHEN 'form' THEN p->>'importance'='ignore' OR p->>'value' IN ('over-ear','on-ear','in-ear','wireless-in-ear')
                WHEN 'driver' THEN p->>'importance'='ignore' OR p->>'value' IN ('planar','dynamic','armature','electrostatic','hybrid')
                WHEN 'enclosure' THEN p->>'importance'='ignore' OR p->>'value' IN ('open','closed','semi-open')
                ELSE p->>'field' IN ('bass','vocals','treble','soundstage','comfort','isolation','leakage','fit')
                    AND (p->>'importance'='ignore' OR p->>'value' IN ('unspecified','commute','studio','office','home',
                        'exercise','glasses','foam-tips','silicone-tips','stock-pads','replacement-pads','long-term'))
            END
        END
$$;

CREATE FUNCTION accounts.exportable_intent(j jsonb) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE WHEN jsonb_typeof(j->'variantIds')='array' AND jsonb_typeof(j->'topics')='array'
        AND (NOT (j ? 'preferences') OR jsonb_typeof(j->'preferences')='array')
    THEN j->>'lang' IN ('tr','en')
        AND jsonb_array_length(j->'variantIds')<=5
        AND NOT EXISTS (SELECT FROM jsonb_array_elements(j->'variantIds') v
            WHERE jsonb_typeof(v)<>'string' OR v#>>'{}' !~ '^[A-Za-z0-9_-]{1,128}$')
        AND jsonb_array_length(j->'variantIds')=(SELECT count(DISTINCT v) FROM jsonb_array_elements(j->'variantIds') v)
        AND jsonb_array_length(j->'topics')=(SELECT count(DISTINCT t) FROM jsonb_array_elements_text(j->'topics') t
            WHERE t IN ('bass','vocals','treble','comfort','isolation','wireless','weight','driver',
                'enclosure','impedance','sensitivity','price','measurement','compare'))
        AND CASE coalesce(jsonb_typeof(j->'maximum'),'null')
            WHEN 'null' THEN true
            WHEN 'number' THEN (j->>'maximum')::numeric>0 AND (j->>'maximum')::numeric<=100000000
                AND jsonb_typeof(j->'destination')='object'
            ELSE false END
        AND (coalesce(jsonb_typeof(j->'destination'),'null')='null' OR (
            jsonb_typeof(j->'destination')='object'
            AND j#>>'{destination,market}' ~ '^[A-Z]{2}$'
            AND j#>>'{destination,shipTo}' ~ '^[A-Z]{2}$'
            AND j#>>'{destination,currency}' ~ '^[A-Z]{3}$'))
        AND coalesce(jsonb_array_length(j->'preferences'),0)=(
            SELECT count(DISTINCT p->>'field') FROM jsonb_array_elements(j->'preferences') p
            WHERE accounts.exportable_preference(p))
    ELSE false END
$$;

CREATE FUNCTION accounts.exportable_product(key text) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog,pg_temp AS $$
    SELECT length(key) BETWEEN 1 AND 128 AND key COLLATE "C" !~ U&'[\0001-\001F\007F-\009F]'
$$;

CREATE FUNCTION accounts.export_page(token bytea, section text, cursor_key text)
RETURNS TABLE(code integer, document jsonb)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
DECLARE
    uid uuid:=nullif(current_setting('app.account_id',true),'')::uuid;
    valid_until timestamptz;
    anchor uuid;
    created timestamptz;
    items jsonb;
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
            SELECT created_at INTO created FROM research.job WHERE member_id=uid AND id=anchor;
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
            END ORDER BY created_at,id) INTO items
        FROM (SELECT id,created_at,operation,intent FROM research.job WHERE member_id=uid
            AND (anchor IS NULL OR (created_at,id)>(created,anchor))
            ORDER BY created_at,id LIMIT page_size+1) saved;
    END IF;

    IF valid_until<=clock_timestamp() THEN RETURN QUERY SELECT 403,NULL::jsonb; RETURN; END IF;
    items:=coalesce(items,'[]');
    IF items @> '[null]' THEN RETURN QUERY SELECT 503,NULL::jsonb; RETURN; END IF;
    RETURN QUERY SELECT 200,jsonb_build_object('version',1,'section',section,'items',items-page_size,
        'next',CASE WHEN jsonb_array_length(items)>page_size THEN items->(page_size-1)->>'id' END);
END $$;
GRANT EXECUTE ON FUNCTION accounts.export_page TO catalog_account;
COMMIT;
