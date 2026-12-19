BEGIN;
CREATE ROLE catalog_payments NOLOGIN NOBYPASSRLS;
CREATE ROLE catalog_settlement NOLOGIN NOBYPASSRLS;
CREATE SCHEMA payments AUTHORIZATION catalog_migration;
SET LOCAL ROLE catalog_migration;

-- No market, provider, price or selling permission is seeded.
CREATE TABLE payments.plan (
    id uuid PRIMARY KEY,
    cadence text NOT NULL UNIQUE CHECK (cadence IN ('monthly','yearly'))
);
CREATE TABLE payments.price (
    id uuid PRIMARY KEY,
    plan_id uuid NOT NULL REFERENCES payments.plan,
    provider uuid NOT NULL,
    market text NOT NULL CHECK (market ~ '^[A-Z]{2}$'),
    currency text NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    minor bigint NOT NULL CHECK (minor>0),
    version integer NOT NULL CHECK (version>0),
    UNIQUE(plan_id,provider,market,version),
    UNIQUE(id,provider)
);
CREATE FUNCTION payments.fixed_version() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    RAISE EXCEPTION 'Create a new price version.' USING ERRCODE='23514';
END $$;
CREATE TRIGGER fixed_plan BEFORE UPDATE OR DELETE ON payments.plan
    FOR EACH ROW EXECUTE FUNCTION payments.fixed_version();
CREATE TRIGGER fixed_price BEFORE UPDATE OR DELETE ON payments.price
    FOR EACH ROW EXECUTE FUNCTION payments.fixed_version();

-- Only the trusted enrollment path can attach provider-scoped opaque references.
CREATE TABLE payments.binding (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    reference uuid UNIQUE REFERENCES membership.subscription(reference) ON DELETE SET NULL,
    provider uuid NOT NULL,
    customer uuid NOT NULL,
    subscription uuid NOT NULL,
    generation bigint NOT NULL DEFAULT 0 CHECK (generation>=0),
    UNIQUE (provider,customer),
    UNIQUE (provider,subscription),
    UNIQUE (id,provider)
);
-- A cancellation also fences unpaid or delayed purchases made before it, including
-- cancellations delivered through the original signed subscription endpoint.
CREATE FUNCTION payments.advance_generation() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    UPDATE payments.binding SET generation=generation+1 WHERE reference=NEW.reference;
    RETURN NEW;
END $$;
CREATE TRIGGER end_previous_orders AFTER UPDATE OF revision ON membership.subscription
    FOR EACH ROW WHEN (NEW.state='revoked' AND NEW.revision>OLD.revision)
    EXECUTE FUNCTION payments.advance_generation();

CREATE TABLE payments.sale (
    price_id uuid PRIMARY KEY REFERENCES payments.price
);
CREATE TABLE payments.purchase (
    id uuid PRIMARY KEY,
    binding_id uuid NOT NULL,
    generation bigint NOT NULL CHECK (generation>=0),
    provider uuid NOT NULL,
    price_id uuid NOT NULL,
    transaction_id uuid,
    state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','failed','captured')),
    refunded bigint NOT NULL DEFAULT 0 CHECK (refunded>=0),
    granted_revision bigint CHECK (granted_revision>0),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    FOREIGN KEY (binding_id,provider) REFERENCES payments.binding(id,provider),
    FOREIGN KEY (price_id,provider) REFERENCES payments.price(id,provider),
    UNIQUE (provider,transaction_id),
    UNIQUE (id,provider)
);
CREATE TABLE payments.refund (
    provider uuid NOT NULL,
    refund_id uuid NOT NULL,
    purchase_id uuid NOT NULL,
    minor bigint NOT NULL CHECK (minor>0),
    PRIMARY KEY (provider,refund_id),
    FOREIGN KEY (purchase_id,provider) REFERENCES payments.purchase(id,provider)
);
CREATE TABLE payments.delivery (
    provider uuid NOT NULL,
    event_id uuid NOT NULL,
    purchase_id uuid NOT NULL,
    kind text NOT NULL CHECK (kind IN ('failed','captured','refund','dispute')),
    digest bytea NOT NULL CHECK (octet_length(digest)=32),
    received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (provider,event_id),
    FOREIGN KEY (purchase_id,provider) REFERENCES payments.purchase(id,provider)
);

-- Match a server-issued operation to the enrolled account. Closing sales does not undo it.
CREATE FUNCTION payments.reserve(account uuid, ref uuid, source_id uuid, customer_id uuid,
    subscription_id uuid, operation_id uuid, version_id uuid, country text) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE link uuid; original payments.purchase%ROWTYPE;
BEGIN
    IF operation_id IS NULL OR version_id IS NULL OR country IS NULL THEN RETURN 422; END IF;
    SELECT b.id INTO link FROM accounts.member m
        JOIN membership.subscription s ON s.member_id=m.id JOIN payments.binding b ON b.reference=s.reference
        WHERE m.id=account AND s.reference=ref AND b.provider=source_id AND b.customer=customer_id
            AND b.subscription=subscription_id FOR UPDATE OF m;
    IF NOT FOUND THEN RETURN 404; END IF;
    PERFORM 1 FROM payments.price p WHERE p.id=version_id AND p.provider=source_id AND p.market=country;
    IF NOT FOUND THEN RETURN 422; END IF;
    SELECT * INTO original FROM payments.purchase WHERE id=operation_id;
    IF FOUND THEN
        IF original.binding_id=link AND original.price_id=version_id THEN RETURN 200; END IF;
        RETURN 409;
    END IF;
    PERFORM 1 FROM payments.sale WHERE price_id=version_id FOR SHARE;
    IF NOT FOUND THEN RETURN 403; END IF;
    INSERT INTO payments.purchase(id,binding_id,provider,price_id,generation)
        SELECT operation_id,link,source_id,version_id,generation FROM payments.binding WHERE id=link AND reference=ref
        ON CONFLICT DO NOTHING;
    IF NOT FOUND THEN RETURN 409; END IF;
    RETURN 201;
END $$;

-- A unique-key wait can outlast a signature even after the order lock is held.
CREATE FUNCTION payments.require_fresh(signed_at timestamptz) RETURNS void
LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF signed_at IS NULL OR NOT isfinite(signed_at)
        OR abs(extract(epoch FROM date_trunc('second',clock_timestamp())-signed_at))>300 THEN
        RAISE SQLSTATE 'P0371';
    END IF;
END $$;

-- The adapter has authenticated and normalized the delivery. This records money only.
CREATE FUNCTION payments.record_event(source_id uuid, event_key uuid, operation_id uuid,
    customer_id uuid, subscription_id uuid, transaction_key uuid, amount bigint, unit text,
    signed_at timestamptz, action text, refund_key uuid DEFAULT NULL) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item payments.purchase%ROWTYPE; price payments.price%ROWTYPE;
    body_hash bytea; prior payments.refund%ROWTYPE;
BEGIN
    IF event_key IS NULL OR transaction_key IS NULL OR action IS NULL
        OR action NOT IN ('failed','captured','refund') OR (action='refund')<>(refund_key IS NOT NULL)
        OR amount IS NULL OR amount<=0 OR unit IS NULL THEN RETURN 422; END IF;
    SELECT p.* INTO item FROM payments.purchase p JOIN payments.binding b ON b.id=p.binding_id
        WHERE p.provider=source_id AND p.id=operation_id AND b.customer=customer_id
        AND b.subscription=subscription_id FOR UPDATE OF p;
    IF NOT FOUND THEN RETURN 404; END IF;
    PERFORM payments.require_fresh(signed_at);
    body_hash:=sha256(convert_to(jsonb_build_array(operation_id,customer_id,subscription_id,
        transaction_key,action,amount,unit,refund_key)::text,'UTF8'));
    IF EXISTS (SELECT FROM payments.delivery WHERE provider=source_id AND event_id=event_key) THEN
        IF EXISTS (SELECT FROM payments.delivery WHERE provider=source_id AND event_id=event_key
            AND digest=body_hash) THEN RETURN 204; END IF;
        RETURN 409;
    END IF;
    SELECT * INTO STRICT price FROM payments.price WHERE id=item.price_id;
    IF price.currency<>unit OR (action<>'refund' AND price.minor<>amount) THEN RETURN 422; END IF;
    IF item.transaction_id IS NOT NULL AND item.transaction_id<>transaction_key THEN RETURN 409; END IF;
    IF action='refund' THEN
        IF item.state<>'captured' THEN RETURN 409; END IF;
        SELECT * INTO prior FROM payments.refund WHERE provider=source_id AND refund_id=refund_key;
        IF FOUND THEN
            IF prior.purchase_id<>operation_id OR prior.minor<>amount THEN RETURN 409; END IF;
        ELSE
            IF amount>price.minor-item.refunded THEN RETURN 422; END IF;
            INSERT INTO payments.refund VALUES(source_id,refund_key,operation_id,amount);
            UPDATE payments.purchase SET refunded=refunded+amount WHERE id=operation_id;
        END IF;
    ELSIF item.state<>'captured' THEN
        UPDATE payments.purchase SET transaction_id=transaction_key,state=action WHERE id=operation_id;
    END IF;
    INSERT INTO payments.delivery(provider,event_id,purchase_id,kind,digest)
        VALUES(source_id,event_key,operation_id,action,body_hash);
    PERFORM payments.require_fresh(signed_at);
    RETURN 204;
EXCEPTION WHEN unique_violation THEN RETURN 409;
    WHEN SQLSTATE 'P0371' THEN RETURN 401;
END $$;

-- The same key cannot decide both a financial difference and an access change.
CREATE TABLE payments.reconciliation (
    snapshot_id uuid PRIMARY KEY,
    purchase_id uuid NOT NULL,
    provider uuid NOT NULL,
    digest bytea NOT NULL CHECK (octet_length(digest)=32),
    expected_minor bigint NOT NULL,
    observed_minor bigint NOT NULL,
    expected_currency text NOT NULL,
    observed_currency text NOT NULL,
    reason text GENERATED ALWAYS AS (
        CASE WHEN expected_currency<>observed_currency THEN 'currency'
            WHEN expected_minor<>observed_minor THEN 'amount' END) STORED,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    FOREIGN KEY (purchase_id,provider) REFERENCES payments.purchase(id,provider)
);
CREATE VIEW payments.discrepancy AS
    SELECT snapshot_id,purchase_id,expected_minor,observed_minor,expected_currency,observed_currency,
        reason,recorded_at FROM payments.reconciliation WHERE reason IS NOT NULL;

-- Only a separate verified subscription snapshot can change access through migration 021.
CREATE FUNCTION payments.reconcile(source_id uuid, snapshot_id uuid, operation_id uuid,
    customer_id uuid, subscription_id uuid, transaction_key uuid, amount bigint, unit text,
    signed_at timestamptz, ref uuid, version_number bigint, new_state text, signed_period text,
    paid_through timestamptz) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET timezone='UTC' AS $$
DECLARE item payments.purchase%ROWTYPE; old_revision bigint; plan_period text; result integer; body_hash bytea;
    expected payments.price%ROWTYPE; decision payments.reconciliation%ROWTYPE;
    access_end timestamptz; period_end timestamptz;
BEGIN
    IF snapshot_id IS NULL OR amount IS NULL OR amount<=0 OR unit IS NULL OR transaction_key IS NULL
        OR version_number IS NULL OR version_number<=0 OR signed_at IS NULL OR NOT isfinite(signed_at)
        THEN RETURN 422; END IF;
    SELECT m.premium_until INTO access_end FROM accounts.member m
        JOIN membership.subscription s ON s.member_id=m.id WHERE s.reference=ref FOR UPDATE OF m;
    IF NOT FOUND THEN RETURN 404; END IF;
    SELECT revision,paid_until INTO old_revision,period_end
        FROM membership.subscription WHERE reference=ref FOR UPDATE;
    SELECT p.* INTO item FROM payments.purchase p JOIN payments.binding b ON b.id=p.binding_id
        WHERE b.reference=ref AND p.id=operation_id AND b.provider=source_id
            AND b.customer=customer_id AND b.subscription=subscription_id FOR UPDATE OF p;
    IF NOT FOUND THEN RETURN 404; END IF;
    PERFORM payments.require_fresh(signed_at);
    IF item.transaction_id IS NOT NULL AND transaction_key<>item.transaction_id THEN RETURN 409; END IF;
    SELECT * INTO STRICT expected FROM payments.price WHERE id=item.price_id;
    IF item.state='pending' AND expected.minor=amount AND expected.currency=unit THEN RETURN 409; END IF;
    SELECT cadence INTO STRICT plan_period FROM payments.plan WHERE id=expected.plan_id;
    IF (new_state='revoked' AND signed_period IS NOT NULL)
        OR (new_state<>'revoked' AND signed_period IS DISTINCT FROM plan_period) THEN RETURN 409; END IF;
    IF new_state IS NULL OR new_state NOT IN ('paid','ending','past_due','revoked')
        OR (new_state='revoked')<>(paid_through IS NULL)
        OR unit !~ '^[A-Z]{3}$' THEN RETURN 422; END IF;
    body_hash:=sha256(convert_to(jsonb_build_array(source_id,customer_id,subscription_id,ref,operation_id,
        version_number,new_state,signed_period,extract(epoch FROM paid_through),transaction_key,amount,unit)::text,'UTF8'));

    INSERT INTO payments.reconciliation(snapshot_id,purchase_id,provider,digest,
        expected_minor,observed_minor,expected_currency,observed_currency)
        VALUES(snapshot_id,operation_id,source_id,body_hash,expected.minor,amount,expected.currency,unit)
        ON CONFLICT DO NOTHING RETURNING * INTO decision;
    IF NOT FOUND THEN
        SELECT * INTO STRICT decision FROM payments.reconciliation r WHERE r.snapshot_id=reconcile.snapshot_id;
        IF decision.digest<>body_hash OR decision.reason IS NOT NULL THEN RETURN 409; END IF;
        RETURN 204;
    END IF;
    IF decision.reason IS NOT NULL THEN
        -- Only a verified difference can identify a pending transaction before a capture.
        IF item.transaction_id IS NULL THEN
            BEGIN
                UPDATE payments.purchase SET transaction_id=transaction_key WHERE id=operation_id;
            EXCEPTION WHEN unique_violation THEN
                result:=409; RAISE SQLSTATE 'P0370';
            END;
        END IF;
        PERFORM payments.require_fresh(signed_at);
        RETURN 409;
    END IF;
    IF version_number>old_revision AND NOT EXISTS (
        SELECT FROM payments.binding WHERE id=item.binding_id AND generation=item.generation)
        THEN result:=409; RAISE SQLSTATE 'P0370'; END IF;
    IF new_state='paid' AND version_number>old_revision
        AND (item.state<>'captured' OR item.refunded<>0 OR item.granted_revision IS NOT NULL
            OR (membership.api_timestamp(period_end) AND paid_through<=period_end)
            OR (membership.api_timestamp(access_end) AND paid_through<=access_end))
        THEN result:=409; RAISE SQLSTATE 'P0370'; END IF;
    result:=membership.apply_event(gen_random_uuid(),body_hash,ref,version_number,new_state,
        CASE WHEN new_state<>'revoked' THEN plan_period END,paid_through,signed_at);
    IF result<>204 THEN RAISE SQLSTATE 'P0370'; END IF;
    IF new_state='paid' AND version_number>old_revision THEN
        UPDATE payments.purchase SET granted_revision=version_number WHERE id=operation_id;
    END IF;
    PERFORM payments.require_fresh(signed_at);
    RETURN 204;
EXCEPTION WHEN SQLSTATE 'P0370' THEN
    -- Roll back the provisional decision as well as any access writes.
    RETURN result;
    WHEN SQLSTATE 'P0371' THEN RETURN 401;
END $$;

-- A dispute describes a provider decision, never a refund or a membership change.
CREATE TABLE payments.dispute (
    provider uuid NOT NULL,
    case_id uuid NOT NULL,
    purchase_id uuid NOT NULL,
    PRIMARY KEY (provider,case_id),
    FOREIGN KEY (purchase_id,provider) REFERENCES payments.purchase(id,provider)
);
CREATE TABLE payments.dispute_revision (
    provider uuid NOT NULL,
    case_id uuid NOT NULL,
    revision bigint NOT NULL CHECK (revision>0),
    stage text NOT NULL CHECK (stage IN ('warning','open','won','lost','withdrawn','reversed')),
    minor bigint NOT NULL CHECK (minor>0),
    currency text NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    PRIMARY KEY (provider,case_id,revision),
    FOREIGN KEY (provider,case_id) REFERENCES payments.dispute(provider,case_id)
);
CREATE VIEW payments.current_dispute AS
    SELECT DISTINCT ON (r.provider,r.case_id) r.*,d.purchase_id
    FROM payments.dispute_revision r JOIN payments.dispute d USING (provider,case_id)
    ORDER BY r.provider,r.case_id,r.revision DESC;

CREATE FUNCTION payments.record_dispute(source_id uuid, event_key uuid, operation_id uuid,
    customer_id uuid, subscription_id uuid, transaction_key uuid, amount bigint, unit text,
    signed_at timestamptz, case_key uuid, version_number bigint, phase text) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE item payments.purchase%ROWTYPE; body_hash bytea; previous bytea;
BEGIN
    IF event_key IS NULL OR transaction_key IS NULL OR case_key IS NULL
        OR version_number IS NULL OR version_number<=0 OR amount IS NULL OR amount<=0
        OR unit IS NULL OR unit !~ '^[A-Z]{3}$' OR phase IS NULL
        OR phase NOT IN ('warning','open','won','lost','withdrawn','reversed')
        OR signed_at IS NULL OR NOT isfinite(signed_at) THEN RETURN 422; END IF;
    SELECT p.* INTO item FROM payments.purchase p JOIN payments.binding b ON b.id=p.binding_id
        WHERE p.id=operation_id AND p.provider=source_id AND b.customer=customer_id
            AND b.subscription=subscription_id FOR UPDATE OF p;
    IF NOT FOUND THEN RETURN 404; END IF;
    IF item.state<>'captured' OR item.transaction_id IS DISTINCT FROM transaction_key THEN RETURN 409; END IF;
    PERFORM payments.require_fresh(signed_at);
    body_hash:=sha256(convert_to(jsonb_build_array(operation_id,customer_id,subscription_id,transaction_key,
        'dispute',case_key,version_number,phase,amount,unit)::text,'UTF8'));
    SELECT digest INTO previous FROM payments.delivery WHERE provider=source_id AND event_id=event_key;
    IF FOUND THEN RETURN CASE WHEN previous=body_hash THEN 204 ELSE 409 END; END IF;

    INSERT INTO payments.dispute VALUES(source_id,case_key,operation_id) ON CONFLICT DO NOTHING;
    IF NOT FOUND AND NOT EXISTS (SELECT FROM payments.dispute WHERE provider=source_id
        AND case_id=case_key AND purchase_id=operation_id) THEN RETURN 409; END IF;
    INSERT INTO payments.dispute_revision VALUES(source_id,case_key,version_number,phase,amount,unit)
        ON CONFLICT DO NOTHING;
    IF NOT FOUND AND NOT EXISTS (SELECT FROM payments.dispute_revision WHERE provider=source_id
        AND case_id=case_key AND revision=version_number AND stage=phase
        AND minor=amount AND currency=unit) THEN RETURN 409; END IF;
    INSERT INTO payments.delivery(provider,event_id,purchase_id,kind,digest)
        VALUES(source_id,event_key,operation_id,'dispute',body_hash);
    PERFORM payments.require_fresh(signed_at);
    RETURN 204;
EXCEPTION WHEN unique_violation THEN RETURN 409;
    WHEN SQLSTATE 'P0371' THEN RETURN 401;
END $$;

GRANT USAGE ON SCHEMA payments TO catalog_payments,catalog_settlement;
GRANT EXECUTE ON FUNCTION payments.reserve,payments.record_event,payments.record_dispute TO catalog_payments;
GRANT EXECUTE ON FUNCTION payments.reconcile TO catalog_settlement;
COMMIT;
