BEGIN;
CREATE ROLE catalog_ingestion NOLOGIN;
CREATE SCHEMA ingestion AUTHORIZATION catalog_migration;
SET LOCAL ROLE catalog_migration;

-- An operator associates one reviewed endpoint with one immutable grant version.
CREATE TABLE ingestion.feed (
    source text PRIMARY KEY REFERENCES rights.source ON DELETE CASCADE,
    grant_version bigint NOT NULL CHECK (grant_version > 0),
    endpoint text NOT NULL UNIQUE CHECK (endpoint ~ '^https://[a-z0-9.-]+/[A-Za-z0-9._/-]*$'),
    root_key text NOT NULL CHECK (root_key ~ '^[a-z0-9.-]{1,100}$'),
    evidence_ref text NOT NULL CHECK (length(trim(evidence_ref)) BETWEEN 1 AND 256),
    manufacturer boolean NOT NULL,
    brand text NOT NULL CHECK (length(trim(brand)) BETWEEN 1 AND 128),
    market text NOT NULL CHECK (market ~ '^[A-Z]{2}$'),
    ship_to text NOT NULL CHECK (ship_to ~ '^[A-Z]{2}$'),
    currency text NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    interval_seconds integer NOT NULL DEFAULT 600 CHECK (interval_seconds BETWEEN 60 AND 86400),
    next_at timestamptz NOT NULL DEFAULT now(),
    lease uuid, lease_end timestamptz,
    failures integer NOT NULL DEFAULT 0, status text NOT NULL DEFAULT 'ready',
    etag text CHECK (length(etag) <= 256), modified timestamptz, digest text, content_key bytea,
    checked_at timestamptz, published bigint NOT NULL DEFAULT 0
);
CREATE INDEX feed_due ON ingestion.feed(next_at);
CREATE TABLE ingestion.outbox (
    source text PRIMARY KEY REFERENCES ingestion.feed ON DELETE CASCADE,
    event_id uuid NOT NULL UNIQUE DEFAULT gen_random_uuid(),
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    schema_version integer NOT NULL DEFAULT 1,
    revision bigint NOT NULL, grant_version bigint NOT NULL, etag text,
    document jsonb NOT NULL
);
CREATE TABLE projection.claim (
    source text REFERENCES ingestion.feed ON DELETE CASCADE,
    id text NOT NULL CHECK (id ~ '^gtin-[0-9]{14}$'),
    variant jsonb NOT NULL, mpn text NOT NULL, quote jsonb,
    PRIMARY KEY (source, id)
);
CREATE INDEX claim_variant ON projection.claim(id);
-- A removed offer must not reset ordering, even without a price history license.
CREATE TABLE projection.last_quote (
    source text REFERENCES ingestion.feed ON DELETE CASCADE,
    id text NOT NULL, observed_at timestamptz NOT NULL, digest bytea NOT NULL,
    PRIMARY KEY (source, id)
);
CREATE TABLE projection.price_sample (
    source text REFERENCES ingestion.feed ON DELETE CASCADE,
    id text NOT NULL, variant jsonb NOT NULL, mpn text NOT NULL,
    observed_at timestamptz NOT NULL, quote jsonb NOT NULL,
    PRIMARY KEY (source, id, observed_at)
);
ALTER TABLE projection.checkpoint ADD COLUMN refresh_version bigint NOT NULL DEFAULT 0;

-- The public catalog is searchable. This profile requires read, store, display,
-- commercial and search permission. History and notifications remain separate.
CREATE VIEW ingestion.authorized AS
SELECT f.*, r.allowed, r.expires_at
FROM ingestion.feed f JOIN rights.source r USING (source)
WHERE f.grant_version = r.version AND (r.allowed & 229) = 229 AND r.expires_at > statement_timestamp();

CREATE FUNCTION ingestion.withdraw() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER
SET search_path = pg_catalog AS $$
BEGIN
    DELETE FROM ingestion.feed WHERE source = OLD.source AND grant_version = OLD.version;
    RETURN NEW;
END $$;
CREATE TRIGGER withdraw_feed AFTER UPDATE OF version ON rights.source
    FOR EACH ROW WHEN (OLD.version <> NEW.version) EXECUTE FUNCTION ingestion.withdraw();

CREATE FUNCTION ingestion.acquire()
RETURNS TABLE (source_id text, token uuid, endpoint text, brand text, market text, ship_to text,
               currency text, etag text, version bigint)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
    DELETE FROM ingestion.feed f USING rights.source r
    WHERE r.source = f.source AND (r.expires_at <= statement_timestamp() OR r.version <> f.grant_version);
    RETURN QUERY
    WITH candidate AS (
        SELECT f.source FROM ingestion.feed f JOIN ingestion.authorized a USING (source)
        WHERE f.next_at <= statement_timestamp()
          AND (f.lease_end IS NULL OR f.lease_end <= statement_timestamp())
          AND NOT EXISTS (SELECT FROM ingestion.outbox e WHERE e.source = f.source)
        ORDER BY f.next_at, f.source LIMIT 1 FOR UPDATE OF f SKIP LOCKED
    )
    UPDATE ingestion.feed f SET lease = gen_random_uuid(), lease_end = clock_timestamp() + interval '45 seconds'
    FROM candidate c WHERE f.source = c.source
    RETURNING f.source, f.lease, f.endpoint, f.brand, f.market, f.ship_to, f.currency, f.etag, f.grant_version;
END $$;

CREATE FUNCTION ingestion.complete(origin text, token uuid, revision bigint, outcome text,
    wait_seconds integer, tag text, doc jsonb)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE job ingestion.feed%ROWTYPE; modified_at timestamptz; next_delay integer;
BEGIN
    SELECT f.* INTO job FROM ingestion.feed f JOIN ingestion.authorized a USING (source)
    WHERE f.source = origin AND f.lease = token AND f.grant_version = revision FOR UPDATE OF f;
    IF NOT FOUND OR job.lease_end <= clock_timestamp() THEN RETURN 'stale'; END IF;
    IF outcome = 'withdrawn' THEN
        DELETE FROM ingestion.feed WHERE source = origin;
        RETURN 'withdrawn';
    ELSIF outcome = 'received' THEN
        modified_at := (doc->>'Modified')::timestamptz;
        IF modified_at IS NULL OR modified_at > clock_timestamp()
           OR (doc->>'Digest') IS NULL OR doc->>'Digest' !~ '^[0-9a-f]{64}$'
           OR jsonb_typeof(doc->'Items') IS DISTINCT FROM 'array'
           OR jsonb_array_length(doc->'Items') NOT BETWEEN 1 AND 2000 THEN
            outcome := 'invalid';
        ELSIF job.modified > modified_at THEN outcome := 'older';
        ELSIF job.digest = doc->>'Digest' THEN outcome := 'unchanged';
        ELSIF job.modified = modified_at THEN outcome := 'conflict';
        ELSE
            INSERT INTO ingestion.outbox(source, revision, grant_version, etag, document)
                VALUES (origin, job.published + 1, revision, tag, doc);
            outcome := 'queued';
        END IF;
    ELSIF outcome = 'unchanged' AND job.digest IS NULL THEN
        outcome := 'invalid';
    ELSIF outcome NOT IN ('unchanged','invalid','busy','http_error','timeout','network_error') THEN
        RAISE EXCEPTION 'Invalid feed status';
    END IF;

    next_delay := CASE WHEN outcome IN ('queued','unchanged') THEN job.interval_seconds
        ELSE greatest(job.interval_seconds, wait_seconds, least(21600, 60 << least(job.failures, 9))) END;
    UPDATE ingestion.feed SET lease = NULL, lease_end = NULL, status = outcome,
        checked_at = CASE WHEN outcome = 'unchanged' THEN clock_timestamp() ELSE checked_at END,
        failures = CASE WHEN outcome IN ('queued','unchanged') THEN 0 ELSE failures + 1 END,
        next_at = clock_timestamp() + make_interval(secs => next_delay)
    WHERE source = origin;
    RETURN outcome;
END $$;

GRANT USAGE ON SCHEMA ingestion TO catalog_ingestion;
GRANT EXECUTE ON FUNCTION ingestion.acquire, ingestion.complete TO catalog_ingestion;
COMMIT;
