BEGIN;
SET LOCAL ROLE catalog_migration;

-- A display preference is optional. Do not retain the browser header or infer a device identity.
ALTER TABLE accounts.session ADD COLUMN mobile_hint boolean;

-- Sign-in starts and sign-outs use one database order, independent of application clocks.
CREATE SEQUENCE accounts.login_order CACHE 1;
ALTER TABLE accounts.member ADD COLUMN last_signout bigint NOT NULL DEFAULT 0;
CREATE FUNCTION accounts.login_position() RETURNS bigint
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT nextval('accounts.login_order')
$$;

CREATE FUNCTION accounts.start_session(g bytea, local_id uuid, t bytea, keep boolean, mobile boolean, started bigint)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE result text;
BEGIN
    IF started IS NULL OR started<=0 THEN RETURN 'invalid'; END IF;
    result:=accounts.begin_login(g,local_id,t,keep);
    -- begin_login holds the member lock. Roll back its session or challenge if sign-out won.
    IF EXISTS (SELECT FROM accounts.member WHERE (id=local_id OR google_key=g) AND last_signout>=started) THEN
        RAISE EXCEPTION USING ERRCODE='P0401';
    END IF;
    IF result='signed' AND mobile IS NOT NULL THEN
        UPDATE accounts.session SET mobile_hint=mobile WHERE digest=t;
    END IF;
    RETURN result;
EXCEPTION WHEN SQLSTATE 'P0401' THEN RETURN 'invalid';
END $$;

CREATE FUNCTION accounts.finish_session(t bytea, step_no bigint, rescue bytea, session_token bytea, mobile boolean)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE keep boolean;
BEGIN
    keep:=accounts.complete_factor(t,step_no,rescue,session_token);
    IF keep IS NOT NULL AND mobile IS NOT NULL THEN
        UPDATE accounts.session SET mobile_hint=mobile WHERE digest=session_token;
    END IF;
    RETURN keep;
END $$;

CREATE FUNCTION accounts.active_sessions(t bytea, page integer) RETURNS TABLE(code integer, document jsonb)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
DECLARE uid uuid:=nullif(current_setting('app.account_id',true),'')::uuid;
    cutoff timestamptz; expires timestamptz; issued timestamptz; items jsonb; page_size constant integer:=25;
BEGIN
    IF page IS NULL OR page<1 THEN RETURN QUERY SELECT 422,NULL::jsonb; RETURN; END IF;
    SELECT expires_at,issued_at INTO expires,issued FROM accounts.session WHERE digest=t AND account_id=uid FOR SHARE;
    cutoff:=clock_timestamp();
    IF NOT FOUND OR expires<=cutoff THEN RETURN QUERY SELECT 401,NULL::jsonb; RETURN; END IF;
    IF NOT membership.api_timestamp(expires) OR issued>cutoff OR NOT membership.api_timestamp(issued) THEN
        RETURN QUERY SELECT 503,NULL::jsonb; RETURN;
    END IF;
    SELECT jsonb_agg(CASE WHEN membership.api_timestamp(expires_at)
            AND (issued_at IS NULL OR (membership.api_timestamp(issued_at) AND issued_at<=cutoff))
        THEN jsonb_build_object('current',digest=t,'issuedAt',issued_at,
            'expiresAt',expires_at,'mobile',mobile_hint) END
        ORDER BY issued_at DESC NULLS LAST,digest) INTO items
    FROM (
        SELECT digest,issued_at,expires_at,mobile_hint FROM accounts.session
        WHERE account_id=uid AND expires_at>cutoff
        ORDER BY issued_at DESC NULLS LAST,digest
        LIMIT page_size+1 OFFSET (page::bigint-1)*page_size
    ) active;
    IF expires<=clock_timestamp() THEN RETURN QUERY SELECT 401,NULL::jsonb; RETURN; END IF;
    items:=coalesce(items,'[]');
    IF items @> '[null]' THEN RETURN QUERY SELECT 503,NULL::jsonb; RETURN; END IF;
    RETURN QUERY SELECT 200,jsonb_build_object('items',items-page_size,'hasMore',jsonb_array_length(items)>page_size);
END $$;

CREATE FUNCTION accounts.end_sessions(t bytea) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE uid uuid:=nullif(current_setting('app.account_id',true),'')::uuid; deadline timestamptz;
BEGIN
    PERFORM 1 FROM accounts.member WHERE id=uid FOR UPDATE;
    SELECT least(expires_at,issued_at+interval '5 minutes') INTO deadline FROM accounts.session
        WHERE digest=t AND account_id=uid AND issued_at IS NOT NULL AND issued_at<=clock_timestamp() FOR UPDATE;
    IF NOT FOUND OR deadline<=clock_timestamp() THEN RETURN 403; END IF;
    DELETE FROM accounts.challenge WHERE member_id=uid;
    DELETE FROM accounts.session WHERE account_id=uid;
    UPDATE accounts.member SET last_signout=accounts.login_position() WHERE id=uid;
    IF deadline<=clock_timestamp() THEN RAISE EXCEPTION USING ERRCODE='P0403'; END IF;
    RETURN 204;
EXCEPTION WHEN SQLSTATE 'P0403' THEN RETURN 403;
END $$;

REVOKE EXECUTE ON FUNCTION accounts.begin_login,accounts.complete_factor FROM catalog_account;
GRANT EXECUTE ON FUNCTION accounts.login_position,accounts.start_session,accounts.finish_session,
    accounts.active_sessions,accounts.end_sessions TO catalog_account;
COMMIT;
