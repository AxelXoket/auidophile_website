BEGIN;
SET LOCAL ROLE catalog_migration;

ALTER TABLE research.job ADD CONSTRAINT deep_operation
    CHECK (NOT (intent ? 'deep') OR (operation='research' AND intent->'deep'='true'::jsonb));

ALTER TABLE rights.field_grant DROP CONSTRAINT field_grant_field_check,
    ADD CONSTRAINT field_grant_field_check CHECK (field IN ('weight','impedance','sensitivity','driver','enclosure',
        'frequency-response','isolation','distortion','community','expert'));

-- A reviewer assigns opaque contributor and original-document groups. Neither is a login or a public handle.
CREATE TABLE projection.opinion (
    key uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    id text NOT NULL, hardware_version bigint NOT NULL,
    source text NOT NULL, field text NOT NULL CHECK (field IN ('expert','community')),
    field_version bigint NOT NULL, digest text NOT NULL CHECK (digest ~ '^[a-f0-9]{64}$'),
    url text NOT NULL CHECK (url ~ '^https://[a-z0-9.-]+/(reviews|posts|threads)/[1-9][0-9]{0,18}$'),
    topic text NOT NULL CHECK (topic IN ('bass','vocals','treble','soundstage','comfort','isolation',
        'leakage','durability','firmware','fit','issue')),
    setting text NOT NULL CHECK (setting IN ('unspecified','commute','studio','office','home',
        'exercise','glasses','foam-tips','silicone-tips','stock-pads','replacement-pads','long-term')),
    position text NOT NULL CHECK (position IN ('positive','negative','mixed')),
    observed_at timestamptz NOT NULL,
    contributor uuid, original uuid, reviewed_at timestamptz,
    FOREIGN KEY(source,field) REFERENCES rights.field_grant,
    CHECK ((contributor IS NULL)=(original IS NULL) AND (original IS NULL)=(reviewed_at IS NULL)),
    UNIQUE (id,hardware_version,source,field,digest,topic,setting)
);
CREATE INDEX opinion_recent ON projection.opinion(id,hardware_version,observed_at DESC,key)
    WHERE reviewed_at IS NOT NULL;
CREATE INDEX opinion_rights ON projection.opinion(source,field);
CREATE INDEX opinion_retention ON projection.opinion(observed_at);

CREATE FUNCTION projection.submit_opinion(product jsonb, revision_id bigint, origin text, category text,
    parent bigint, grant_revision bigint, hash text, link text, subject text, context text, stance text, seen timestamptz)
RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item uuid;
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR SHARE;
    INSERT INTO projection.opinion(id,hardware_version,source,field,field_version,digest,url,topic,setting,position,observed_at)
        SELECT h.id,h.version,a.source,a.field,a.version,hash,link,subject,context,stance,seen
        FROM projection.hardware h JOIN projection.identity_record v USING(id,variant)
        CROSS JOIN rights.active_field a
        WHERE h.id=product->>'Id' AND h.variant=product AND h.version=revision_id
            AND a.source=origin AND a.field=category AND a.version=grant_revision AND a.source_version=parent
            AND split_part(link,'/',3)=a.host AND a.expires_at>clock_timestamp() AND (a.allowed & 224)=224
            AND seen>clock_timestamp()-interval '8760 hours' AND seen<=clock_timestamp()
        ON CONFLICT DO NOTHING RETURNING key INTO item;
    RETURN item;
EXCEPTION WHEN data_exception OR integrity_constraint_violation THEN RETURN NULL;
END $$;
GRANT EXECUTE ON FUNCTION projection.submit_opinion TO catalog_projection;

CREATE VIEW projection.current_opinion AS
    SELECT o.*,a.source_version,least(a.expires_at,o.observed_at+interval '8760 hours') AS expires_at,
        a.allowed,a.license,a.root_key,h.revision
    FROM projection.opinion o JOIN rights.active_field a USING(source,field)
    JOIN projection.hardware h USING(id) JOIN projection.identity_record v ON (h.id,h.variant)=(v.id,v.variant)
    WHERE o.hardware_version=h.version AND o.field_version=a.version AND (a.allowed & 224)=224
        AND o.observed_at>statement_timestamp()-interval '8760 hours';
CREATE VIEW rights.pending_opinion WITH (security_barrier=true) AS
    SELECT key,id,hardware_version,source,field,digest,url,topic,setting,position,observed_at
    FROM projection.current_opinion WHERE reviewed_at IS NULL;
GRANT SELECT ON rights.pending_opinion TO catalog_rights;

CREATE FUNCTION rights.review_opinion(item uuid, hash text, person_group uuid, document_group uuid)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    IF person_group IS NULL OR document_group IS NULL THEN RETURN false; END IF;
    UPDATE projection.opinion SET contributor=person_group,original=document_group,reviewed_at=clock_timestamp()
        WHERE key=item AND digest=hash AND reviewed_at IS NULL AND EXISTS(
            SELECT FROM projection.current_opinion WHERE key=item AND expires_at>clock_timestamp());
    IF NOT FOUND THEN RETURN false; END IF;
    UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    RETURN true;
END $$;
CREATE FUNCTION rights.remove_opinion(item uuid, hash text) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    DELETE FROM projection.opinion WHERE key=item AND digest=hash;
    IF NOT FOUND THEN RETURN false; END IF;
    UPDATE projection.checkpoint SET refresh_version=refresh_version+1;
    RETURN true;
END $$;
GRANT EXECUTE ON FUNCTION rights.review_opinion,rights.remove_opinion TO catalog_rights;

CREATE FUNCTION projection.withdraw_opinions() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_TABLE_NAME='source' THEN
        DELETE FROM projection.opinion WHERE source=OLD.source;
    ELSE
        DELETE FROM projection.opinion WHERE source=OLD.source AND field=OLD.field;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER withdraw_opinions AFTER UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_opinions();
CREATE TRIGGER withdraw_opinion_field AFTER UPDATE OF version ON rights.field_grant
    FOR EACH ROW WHEN (OLD.version<>NEW.version) EXECUTE FUNCTION projection.withdraw_opinions();

ALTER FUNCTION projection.expire_fields() RENAME TO expire_evidence;
REVOKE EXECUTE ON FUNCTION projection.expire_evidence FROM catalog_projection;
CREATE FUNCTION projection.expire_fields() RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE removed bigint; opinions bigint;
BEGIN
    removed:=projection.expire_evidence();
    IF removed>=256 OR NOT EXISTS (
        SELECT FROM projection.opinion WHERE observed_at<=statement_timestamp()-interval '8760 hours'
        UNION ALL
        SELECT FROM rights.field_grant f JOIN rights.source s USING(source)
        WHERE least(s.expires_at,f.expires_at)<=statement_timestamp()
            AND EXISTS (SELECT FROM projection.opinion o WHERE (o.source,o.field)=(f.source,f.field))
    ) THEN RETURN removed; END IF;
    PERFORM 1 FROM projection.checkpoint FOR UPDATE;
    WITH stale AS (
        SELECT o.key FROM projection.opinion o
        LEFT JOIN rights.active_field a USING(source,field)
        WHERE a.version IS DISTINCT FROM o.field_version OR o.observed_at<=statement_timestamp()-interval '8760 hours'
        ORDER BY o.observed_at LIMIT 256-removed
    )
    DELETE FROM projection.opinion o USING stale s WHERE o.key=s.key;
    GET DIAGNOSTICS opinions=ROW_COUNT;
    IF opinions>0 THEN UPDATE projection.checkpoint SET refresh_version=refresh_version+1; END IF;
    RETURN removed+opinions;
END $$;
GRANT EXECUTE ON FUNCTION projection.expire_fields TO catalog_projection;

-- Link to reviewed documents without exposing the private interpretation or contributor groups.
ALTER FUNCTION read_model.detail(text[],jsonb) RENAME TO technical_detail;
REVOKE EXECUTE ON FUNCTION read_model.technical_detail FROM catalog_reader;
CREATE FUNCTION read_model.detail(ids text[], target jsonb) RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT read_model.technical_detail(ids,target) || jsonb_build_object('Reviews',coalesce((
        SELECT jsonb_agg(jsonb_build_object('VariantId',id,'Revision',revision,'Category',field,
            'Source',source,'Url',url,'ObservedAt',observed_at,'ExpiresAt',expires_at,'License',license)
            ORDER BY id,observed_at DESC,url)
        FROM (SELECT DISTINCT unnest(ids) AS code) selected CROSS JOIN LATERAL (
            SELECT DISTINCT ON (url) id,revision,field,source,url,observed_at,expires_at,license
            FROM (
                SELECT * FROM projection.current_opinion
                WHERE id=code AND reviewed_at IS NOT NULL AND (allowed & 225)=225
                ORDER BY observed_at DESC,key LIMIT 120
            ) recent ORDER BY url,observed_at DESC,key
        ) documents
    ),'[]')) WHERE cardinality(ids) BETWEEN 1 AND 5
$$;
GRANT EXECUTE ON FUNCTION read_model.detail TO catalog_reader;

-- Count a review once per topic and listening condition. Do not treat syndicated copies as votes.
CREATE FUNCTION research.opinions(product text, route text) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
DECLARE
    item projection.current_opinion;
    picked projection.current_opinion[]:='{}';
    seen text[]:='{}'; signatures text[]; scope text;
    examined integer:=0;
    required integer:=CASE route WHEN 'local' THEN 485 WHEN 'openrouter' THEN 1509 END;
BEGIN
    IF required IS NULL THEN RETURN NULL; END IF;
    FOR item IN
        SELECT * FROM projection.current_opinion
        WHERE id=product AND reviewed_at IS NOT NULL AND (allowed & required)=required
        ORDER BY observed_at DESC,key LIMIT 121
    LOOP
        examined:=examined+1;
        EXIT WHEN examined>120;
        scope:=item.topic||'/'||item.setting||'/';
        signatures:=ARRAY[scope||'source/'||item.root_key,scope||'person/'||item.contributor,
            scope||'document/'||item.original,scope||'digest/'||item.digest];
        -- A rejected copy cannot suppress an independent, older observation.
        CONTINUE WHEN seen && signatures;
        seen:=seen||signatures;
        picked:=array_append(picked,item);
    END LOOP;
    RETURN (WITH grouped AS (
        SELECT field,topic,setting,revision,min(observed_at) AS earliest,max(observed_at) AS latest,
            count(*) AS observations,
            count(*) FILTER(WHERE position='positive') AS positive,
            count(*) FILTER(WHERE position='negative') AS negative,
            count(*) FILTER(WHERE position='mixed') AS mixed,
            jsonb_agg(jsonb_build_object('source',source,'url',url,'digest',digest,'position',position,
                'observedAt',observed_at,'expiresAt',expires_at,'grantVersion',source_version,
                'fieldVersion',field_version,'license',license) ORDER BY observed_at DESC,key) AS references
        FROM unnest(picked)
        GROUP BY field,topic,setting,revision
    )
    SELECT jsonb_build_object('truncated',examined>120,
        'groups',coalesce(jsonb_agg(to_jsonb(g) ORDER BY field,topic,setting),'[]')) FROM grouped g);
END $$;

ALTER FUNCTION research.shortlist(jsonb,text) RENAME TO catalog_shortlist;
CREATE FUNCTION research.shortlist(request jsonb, route text) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,pg_temp AS $$
DECLARE data jsonb; supplements jsonb;
BEGIN
    data:=research.catalog_shortlist(request,route);
    IF request->'deep' IS DISTINCT FROM 'true'::jsonb THEN RETURN data; END IF;
    SELECT jsonb_object_agg(s.key,s.value || jsonb_build_object('opinions',
        research.opinions(s.key,route)))
        INTO supplements FROM jsonb_each(data->'support') s;
    RETURN jsonb_set(data,'{support}',coalesce(supplements,'{}'));
END $$;
COMMIT;
