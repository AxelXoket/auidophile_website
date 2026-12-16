BEGIN;
SET LOCAL ROLE catalog_migration;
ALTER TABLE accounts.member ALTER COLUMN google_key DROP NOT NULL;
ALTER TABLE accounts.member ADD COLUMN login_key bytea UNIQUE, ADD COLUMN mail_key bytea UNIQUE,
    ADD COLUMN password_hash text, ADD COLUMN factor bytea, ADD COLUMN last_step bigint,
    ADD COLUMN recovery bytea[] NOT NULL DEFAULT '{}',
    ADD CONSTRAINT credential_kind CHECK (
        (google_key IS NOT NULL AND login_key IS NULL AND mail_key IS NULL AND password_hash IS NULL)
        OR (google_key IS NULL AND login_key IS NOT NULL AND mail_key IS NOT NULL AND password_hash IS NOT NULL));
ALTER TABLE accounts.session ADD COLUMN issued_at timestamptz;
-- Legacy sessions cannot authorize enrollment until a fresh sign-in.
REVOKE EXECUTE ON FUNCTION accounts.sign_in FROM catalog_account;

CREATE TABLE accounts.registration (
    ticket bytea PRIMARY KEY, login_key bytea NOT NULL, mail_key bytea UNIQUE NOT NULL,
    password_hash text NOT NULL, code_hash bytea NOT NULL, attempts integer NOT NULL DEFAULT 0,
    expires_at timestamptz NOT NULL
);
CREATE INDEX registration_expiry ON accounts.registration(expires_at);
CREATE TABLE accounts.challenge (
    ticket bytea PRIMARY KEY, member_id uuid NOT NULL REFERENCES accounts.member ON DELETE CASCADE,
    remember boolean NOT NULL, attempts integer NOT NULL DEFAULT 0, expires_at timestamptz NOT NULL
);
CREATE INDEX challenge_expiry ON accounts.challenge(expires_at);
CREATE INDEX challenge_member ON accounts.challenge(member_id);
CREATE TABLE accounts.throttle (
    bucket bytea PRIMARY KEY, hits integer NOT NULL, expires_at timestamptz NOT NULL
);
CREATE INDEX throttle_expiry ON accounts.throttle(expires_at);

CREATE FUNCTION accounts.hit(k bytea) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE n integer;
BEGIN
    INSERT INTO accounts.throttle AS t VALUES (k, 1, clock_timestamp() + interval '10 minutes')
    ON CONFLICT (bucket) DO UPDATE SET
      hits = CASE WHEN t.expires_at <= statement_timestamp() THEN 1 ELSE least(1000, t.hits+1) END,
      expires_at = CASE WHEN t.expires_at <= statement_timestamp()
        THEN statement_timestamp() + interval '10 minutes' ELSE t.expires_at END
    RETURNING hits INTO n;
    IF n = 1 THEN
        DELETE FROM accounts.throttle WHERE bucket IN
          (SELECT bucket FROM accounts.throttle WHERE expires_at <= statement_timestamp() LIMIT 32 FOR UPDATE SKIP LOCKED);
        DELETE FROM accounts.registration WHERE ticket IN
          (SELECT ticket FROM accounts.registration WHERE expires_at <= statement_timestamp() LIMIT 16 FOR UPDATE SKIP LOCKED);
        DELETE FROM accounts.challenge WHERE ticket IN
          (SELECT ticket FROM accounts.challenge WHERE expires_at <= statement_timestamp() LIMIT 16 FOR UPDATE SKIP LOCKED);
    END IF;
    RETURN n;
END $$;

CREATE FUNCTION accounts.reserve_registration(t bytea, u bytea, e bytea, p text, c bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
    IF EXISTS (SELECT FROM accounts.member WHERE login_key=u OR mail_key=e) THEN RETURN false; END IF;
    INSERT INTO accounts.registration AS r (ticket,login_key,mail_key,password_hash,code_hash,expires_at)
    VALUES (t,u,e,p,c,clock_timestamp()+interval '10 minutes')
    ON CONFLICT(mail_key) DO UPDATE SET ticket=t,login_key=u,password_hash=p,code_hash=c,
        attempts=0,expires_at=excluded.expires_at
    WHERE r.expires_at <= statement_timestamp()+interval '9 minutes';
    RETURN FOUND;
END $$;
CREATE FUNCTION accounts.verify_registration(t bytea, c bytea) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE r accounts.registration%ROWTYPE;
BEGIN
    SELECT * INTO r FROM accounts.registration WHERE ticket=t FOR UPDATE;
    IF NOT FOUND OR r.expires_at <= clock_timestamp() OR r.attempts >= 5 THEN RETURN false; END IF;
    IF c IS NULL OR r.code_hash <> c THEN
        IF c IS NULL THEN DELETE FROM accounts.registration WHERE ticket=t;
        ELSE UPDATE accounts.registration SET attempts=attempts+1 WHERE ticket=t; END IF;
        RETURN false;
    END IF;
    DELETE FROM accounts.registration WHERE ticket=t;
    INSERT INTO accounts.member(login_key,mail_key,password_hash) VALUES(r.login_key,r.mail_key,r.password_hash)
    ON CONFLICT DO NOTHING;
    RETURN FOUND;
END $$;
CREATE FUNCTION accounts.lookup(k bytea) RETURNS TABLE(id uuid, password_hash text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
    SELECT id,password_hash FROM accounts.member WHERE login_key=k OR mail_key=k
$$;

CREATE FUNCTION accounts.begin_login(g bytea, local_id uuid, t bytea, keep boolean)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE uid uuid; needs_factor boolean;
BEGIN
    IF g IS NOT NULL AND local_id IS NULL THEN
        INSERT INTO accounts.member(google_key) VALUES(g)
        ON CONFLICT (google_key) DO UPDATE SET google_key=excluded.google_key
        RETURNING id, factor IS NOT NULL INTO uid,needs_factor;
    ELSIF g IS NULL THEN
        SELECT id,factor IS NOT NULL INTO uid,needs_factor FROM accounts.member
            WHERE id=local_id AND google_key IS NULL FOR UPDATE;
    END IF;
    IF uid IS NULL THEN RETURN 'invalid'; END IF;
    DELETE FROM accounts.session WHERE account_id=uid AND expires_at <= clock_timestamp();
    IF needs_factor THEN
        INSERT INTO accounts.challenge(ticket,member_id,remember,expires_at)
            VALUES(t,uid,keep,clock_timestamp()+interval '5 minutes');
        RETURN 'factor';
    END IF;
    INSERT INTO accounts.session VALUES(t,uid,clock_timestamp()+
        CASE WHEN keep THEN interval '720 hours' ELSE interval '8 hours' END,clock_timestamp());
    RETURN 'signed';
END $$;

CREATE FUNCTION accounts.enroll(t bytea, secret bytea, step_no bigint, codes bytea[])
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE uid uuid;
BEGIN
    SELECT account_id INTO uid FROM accounts.session WHERE digest=t AND expires_at>clock_timestamp()
        AND issued_at>clock_timestamp()-interval '5 minutes';
    IF uid IS NULL OR secret IS NULL OR step_no IS NULL OR cardinality(codes) IS DISTINCT FROM 8 THEN
        RETURN false;
    END IF;
    UPDATE accounts.member SET factor=secret,last_step=step_no,recovery=codes WHERE id=uid AND factor IS NULL;
    IF NOT FOUND THEN RETURN false; END IF;
    DELETE FROM accounts.session WHERE account_id=uid AND digest<>t;
    RETURN true;
END $$;

CREATE FUNCTION accounts.factor_secret(t bytea) RETURNS bytea
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
    SELECT factor FROM accounts.challenge c JOIN accounts.member m ON m.id=c.member_id
    WHERE c.ticket=t AND c.expires_at>statement_timestamp() AND c.attempts<5
$$;
CREATE FUNCTION accounts.complete_factor(t bytea, step_no bigint, rescue bytea, session_token bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE uid uuid; m accounts.member%ROWTYPE; c accounts.challenge%ROWTYPE;
BEGIN
    SELECT member_id INTO uid FROM accounts.challenge WHERE ticket=t;
    IF NOT FOUND THEN RETURN NULL; END IF;
    SELECT * INTO m FROM accounts.member WHERE id=uid FOR UPDATE;
    SELECT * INTO c FROM accounts.challenge WHERE ticket=t FOR UPDATE;
    IF NOT FOUND OR c.expires_at <= clock_timestamp() OR c.attempts>=5 THEN RETURN NULL; END IF;
    IF step_no IS NOT NULL AND step_no > m.last_step THEN
        UPDATE accounts.member SET last_step=step_no WHERE id=uid;
    ELSIF rescue IS NOT NULL AND rescue=ANY(m.recovery) THEN
        UPDATE accounts.member SET recovery=array_remove(recovery,rescue) WHERE id=uid;
    ELSE
        UPDATE accounts.challenge SET attempts=attempts+1 WHERE ticket=t;
        RETURN NULL;
    END IF;
    DELETE FROM accounts.challenge WHERE ticket=t;
    INSERT INTO accounts.session VALUES(session_token,uid,clock_timestamp()+
        CASE WHEN c.remember THEN interval '720 hours' ELSE interval '8 hours' END,clock_timestamp());
    RETURN c.remember;
END $$;

GRANT EXECUTE ON FUNCTION accounts.hit, accounts.reserve_registration, accounts.verify_registration,
    accounts.lookup, accounts.begin_login, accounts.enroll, accounts.factor_secret, accounts.complete_factor
    TO catalog_account;
COMMIT;
