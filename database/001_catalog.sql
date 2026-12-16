BEGIN;

CREATE ROLE catalog_migration NOLOGIN;
CREATE ROLE catalog_reader NOLOGIN;
CREATE ROLE catalog_projection NOLOGIN;
CREATE ROLE catalog_rights NOLOGIN;
CREATE ROLE catalog_account NOLOGIN;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;

CREATE SCHEMA rights AUTHORIZATION catalog_migration;
CREATE SCHEMA projection AUTHORIZATION catalog_migration;
CREATE SCHEMA read_model AUTHORIZATION catalog_migration;
CREATE SCHEMA accounts AUTHORIZATION catalog_migration;
SET LOCAL ROLE catalog_migration;
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

CREATE TABLE projection.checkpoint (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    publication bigint NOT NULL DEFAULT 0,
    rights bigint NOT NULL DEFAULT 0,
    published_rights bigint NOT NULL DEFAULT 0,
    fingerprint bytea
);
INSERT INTO projection.checkpoint DEFAULT VALUES;

CREATE TABLE rights.source (
    source text PRIMARY KEY CHECK (length(source) BETWEEN 1 AND 128),
    version bigint NOT NULL CHECK (version > 0),
    allowed integer NOT NULL CHECK (allowed BETWEEN 0 AND 255),
    expires_at timestamptz NOT NULL
);

CREATE TABLE projection.variant (
    id text PRIMARY KEY,
    body jsonb NOT NULL CHECK (body ?& ARRAY['Id','Brand','Model','Form'])
);
CREATE TABLE projection.listing (
    source text NOT NULL REFERENCES rights.source,
    grant_version bigint NOT NULL,
    variant_id text NOT NULL REFERENCES projection.variant,
    destination jsonb NOT NULL,
    observed_at timestamptz NOT NULL,
    history boolean NOT NULL,
    body jsonb NOT NULL,
    PRIMARY KEY (source, variant_id, destination, history, observed_at)
);
CREATE UNIQUE INDEX one_current_price ON projection.listing (source, variant_id, destination)
    WHERE NOT history;

-- Serialize rights changes and projection replacements on the same row.
CREATE FUNCTION rights.change_grant(origin text, revision bigint, flags integer, expiry timestamptz)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE result bigint;
BEGIN
    UPDATE projection.checkpoint SET rights = rights + 1 RETURNING rights INTO result;
    INSERT INTO rights.source AS old VALUES (origin, revision, flags, expiry)
    ON CONFLICT (source) DO UPDATE SET version = revision, allowed = flags, expires_at = expiry
    WHERE old.version < revision;
    IF NOT FOUND THEN RAISE EXCEPTION 'Stale grant' USING ERRCODE = 'P1001'; END IF;
    RETURN result;
END $$;

CREATE FUNCTION projection.publish(batch jsonb)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
    state projection.checkpoint%ROWTYPE;
    revision bigint := (batch->>'PublicationVersion')::bigint;
    policy bigint := (batch->>'RightsVersion')::bigint;
    digest bytea := sha256(convert_to(batch::text, 'UTF8'));
BEGIN
    SELECT * INTO STRICT state FROM projection.checkpoint FOR UPDATE;
    IF policy IS DISTINCT FROM state.rights OR revision IS NULL OR revision < state.publication THEN
        RAISE EXCEPTION 'Stale snapshot' USING ERRCODE = 'P1002';
    END IF;
    IF revision = state.publication AND policy = state.published_rights AND state.fingerprint IS NOT NULL THEN
        IF digest = state.fingerprint THEN RETURN false; END IF;
        RAISE EXCEPTION 'Conflicting snapshot' USING ERRCODE = 'P1003';
    END IF;
    IF jsonb_typeof(batch->'Variants') IS DISTINCT FROM 'array'
       OR jsonb_typeof(batch->'Listings') IS DISTINCT FROM 'array'
       OR jsonb_typeof(batch->'History') IS DISTINCT FROM 'array'
       OR jsonb_array_length(batch->'Variants') = 0 THEN
        RAISE EXCEPTION 'Incomplete snapshot' USING ERRCODE = 'P1004';
    END IF;
    IF EXISTS (
        SELECT FROM jsonb_array_elements(batch->'Variants') AS v
        WHERE jsonb_typeof(v) <> 'object' OR NOT (v ?& ARRAY['Id','Brand','Model','Form'])
           OR v - ARRAY['Id','Brand','Model','Form'] <> '{}'
           OR EXISTS (SELECT FROM jsonb_each(v) WHERE jsonb_typeof(value) <> 'string'
                      OR length(trim(value #>> '{}')) NOT BETWEEN 1 AND 128)
    ) THEN RAISE EXCEPTION 'Invalid variant' USING ERRCODE = 'P1004'; END IF;

    IF EXISTS (
        SELECT FROM jsonb_array_elements((batch->'Listings') || (batch->'History')) AS item
        CROSS JOIN LATERAL (SELECT item->'Quote' AS q, item#>'{Quote,Destination}' AS d) fields
        WHERE item - ARRAY['Source','GrantVersion','Quote'] <> '{}'
           OR jsonb_typeof(item->'Source') IS DISTINCT FROM 'string'
           OR jsonb_typeof(item->'GrantVersion') IS DISTINCT FROM 'number'
           OR jsonb_typeof(q) IS DISTINCT FROM 'object'
           OR q - ARRAY['VariantId','Destination','Price','Shipping','Tax','Stock','DeliveryConfirmed','ObservedAt'] <> '{}'
           OR jsonb_typeof(q->'VariantId') IS DISTINCT FROM 'string'
           OR jsonb_typeof(q->'DeliveryConfirmed') IS DISTINCT FROM 'boolean'
           OR jsonb_typeof(q->'Price') IS DISTINCT FROM 'number'
           OR (q->>'Price')::numeric <= 0
           OR EXISTS (SELECT FROM jsonb_each(q) WHERE key IN ('Price','Shipping','Tax','Stock')
                      AND (jsonb_typeof(value) NOT IN ('null','number')
                           OR (value #>> '{}')::numeric NOT BETWEEN 0 AND 1000000000)
                      AND value <> 'null'::jsonb)
           OR (q->>'Stock') !~ '^[0-9]+$'
           OR (q->>'ObservedAt') !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}T.*(Z|[+]00:00)$'
           OR jsonb_typeof(d) IS DISTINCT FROM 'object'
           OR NOT (d ?& ARRAY['Market','ShipTo','Currency'])
           OR d - ARRAY['Market','ShipTo','Currency'] <> '{}'
           OR NOT coalesce((d->>'Market') ~ '^[A-Z]{2}$' AND (d->>'ShipTo') ~ '^[A-Z]{2}$'
                       AND (d->>'Currency') ~ '^[A-Z]{3}$', false)
    ) THEN RAISE EXCEPTION 'Invalid listing' USING ERRCODE = 'P1004'; END IF;

    DELETE FROM projection.listing;
    DELETE FROM projection.variant;
    INSERT INTO projection.variant SELECT v->>'Id', v FROM jsonb_array_elements(batch->'Variants') v;
    INSERT INTO projection.listing
    SELECT item->>'Source', (item->>'GrantVersion')::bigint, item#>>'{Quote,VariantId}',
           item#>'{Quote,Destination}', (item#>>'{Quote,ObservedAt}')::timestamptz, history, item
    FROM (
        SELECT false AS history, jsonb_array_elements(batch->'Listings') AS item
        UNION ALL
        SELECT true, jsonb_array_elements(batch->'History')
    ) rows;

    IF EXISTS (
        SELECT FROM projection.listing l JOIN rights.source s USING (source)
        WHERE l.grant_version <> s.version OR s.expires_at <= clock_timestamp()
           OR (s.allowed & 1) = 0 OR (l.history AND (s.allowed & 2) = 0)
    ) THEN RAISE EXCEPTION 'Invalid grant' USING ERRCODE = 'P1005'; END IF;
    UPDATE projection.checkpoint SET publication = revision, published_rights = policy, fingerprint = digest;
    RETURN true;
END $$;

-- The reader never sees raw projection rows, even while cleanup is delayed.
CREATE VIEW read_model.catalog WITH (security_barrier = true) AS
WITH active AS (
    SELECT * FROM rights.source WHERE (allowed & 1) = 1 AND expires_at > statement_timestamp()
), visible AS (
    SELECT l.* FROM projection.listing l JOIN active a USING (source)
    WHERE a.version = l.grant_version AND (NOT l.history OR (a.allowed & 2) = 2)
)
SELECT jsonb_build_object(
    'PublicationVersion', c.publication, 'RightsVersion', c.rights,
    'Variants', coalesce((SELECT jsonb_agg(body ORDER BY id) FROM projection.variant), '[]'),
    'Grants', coalesce((SELECT jsonb_object_agg(source, jsonb_build_object(
        'Version', version, 'Allowed', allowed, 'ExpiresAt', expires_at)) FROM active), '{}'),
    'Listings', coalesce((SELECT jsonb_agg(body ORDER BY source, variant_id) FROM visible WHERE NOT history), '[]'),
    'History', coalesce((SELECT jsonb_agg(body ORDER BY observed_at) FROM visible WHERE history), '[]')
) AS payload FROM projection.checkpoint c WHERE c.fingerprint IS NOT NULL;

GRANT USAGE ON SCHEMA read_model TO catalog_reader;
GRANT SELECT ON read_model.catalog TO catalog_reader;
GRANT USAGE ON SCHEMA rights TO catalog_rights;
GRANT EXECUTE ON FUNCTION rights.change_grant TO catalog_rights;
GRANT USAGE ON SCHEMA projection TO catalog_projection;
GRANT EXECUTE ON FUNCTION projection.publish TO catalog_projection;

CREATE TABLE accounts.collection (
    account_id uuid NOT NULL,
    variant_id text NOT NULL,
    PRIMARY KEY (account_id, variant_id)
);
ALTER TABLE accounts.collection ENABLE ROW LEVEL SECURITY;
ALTER TABLE accounts.collection FORCE ROW LEVEL SECURITY;
CREATE POLICY account_isolation ON accounts.collection
    USING (account_id = nullif(current_setting('app.account_id', true), '')::uuid)
    WITH CHECK (account_id = nullif(current_setting('app.account_id', true), '')::uuid);
GRANT USAGE ON SCHEMA accounts TO catalog_account;
GRANT SELECT, INSERT, DELETE ON accounts.collection TO catalog_account;
COMMIT;
