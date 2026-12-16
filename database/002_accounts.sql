BEGIN;
SET LOCAL ROLE catalog_migration;

CREATE TABLE accounts.member (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    google_key bytea UNIQUE NOT NULL CHECK (octet_length(google_key) = 32),
    premium_until timestamptz
);
CREATE TABLE accounts.session (
    digest bytea PRIMARY KEY CHECK (octet_length(digest) = 32),
    account_id uuid NOT NULL REFERENCES accounts.member ON DELETE CASCADE,
    expires_at timestamptz NOT NULL
);
CREATE INDEX session_by_member ON accounts.session (account_id, expires_at);

-- Fail the migration if an old test row has no verified account.
ALTER TABLE accounts.collection ADD CONSTRAINT collection_member
    FOREIGN KEY (account_id) REFERENCES accounts.member ON DELETE CASCADE;
ALTER TABLE accounts.collection ALTER COLUMN account_id
    SET DEFAULT nullif(current_setting('app.account_id', true), '')::uuid;

-- Only public variant identifiers cross the publication boundary.
CREATE VIEW read_model.variant_ids WITH (security_barrier = true) AS SELECT id FROM projection.variant;
GRANT USAGE ON SCHEMA read_model TO catalog_account;
GRANT SELECT ON read_model.variant_ids TO catalog_account;

CREATE FUNCTION accounts.sign_in(subject_key bytea, token_hash bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE member_id uuid;
BEGIN
    INSERT INTO accounts.member(google_key) VALUES (subject_key)
    ON CONFLICT (google_key) DO UPDATE SET google_key = EXCLUDED.google_key
    RETURNING id INTO member_id;
    DELETE FROM accounts.session WHERE account_id = member_id AND expires_at <= statement_timestamp();
    INSERT INTO accounts.session VALUES (token_hash, member_id, statement_timestamp() + interval '8 hours');
    RETURN true;
END $$;

CREATE FUNCTION accounts.enter_session(token_hash bytea, closing boolean DEFAULT false)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE member_id uuid; premium boolean;
BEGIN
    SELECT account_id INTO member_id FROM accounts.session WHERE digest = token_hash;
    IF NOT FOUND THEN RETURN NULL; END IF;
    -- Close requests serialize on the member before taking any session lock.
    IF closing THEN
        PERFORM 1 FROM accounts.member WHERE id = member_id FOR UPDATE;
    END IF;
    SELECT coalesce(premium_until > clock_timestamp(), false) INTO premium
    FROM accounts.member WHERE id = member_id FOR KEY SHARE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    PERFORM 1 FROM accounts.session
    WHERE digest = token_hash AND account_id = member_id AND expires_at > clock_timestamp()
    FOR KEY SHARE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    PERFORM set_config('app.account_id', member_id::text, true);
    RETURN premium;
END $$;

CREATE FUNCTION accounts.sign_out(token_hash bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
    DELETE FROM accounts.session WHERE digest = token_hash AND expires_at > clock_timestamp();
    RETURN FOUND;
END
$$;
CREATE FUNCTION accounts.erase_member(token_hash bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
    DELETE FROM accounts.member WHERE id = (
        SELECT account_id FROM accounts.session
        WHERE digest = token_hash AND expires_at > clock_timestamp()
    );
    RETURN FOUND;
END
$$;

GRANT EXECUTE ON FUNCTION accounts.sign_in, accounts.enter_session,
    accounts.sign_out, accounts.erase_member TO catalog_account;
COMMIT;
