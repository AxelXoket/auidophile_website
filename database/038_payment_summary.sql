BEGIN;
SET LOCAL ROLE catalog_migration;

-- Keep counts independent of the number of refunds and disputes on each purchase.
CREATE FUNCTION operations.payments() RETURNS jsonb
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH refunds AS (
        SELECT purchase_id,sum(minor) AS total FROM payments.refund GROUP BY purchase_id
    ), orders AS (
        SELECT p.state,p.refunded<>coalesce(r.total,0) AS mismatch,
            CASE WHEN p.state='pending' AND isfinite(p.created_at) AND p.created_at<=statement_timestamp()
                THEN statement_timestamp()-p.created_at END AS age
        FROM payments.purchase p LEFT JOIN refunds r ON r.purchase_id=p.id
    ), totals AS (
        SELECT count(*) FILTER (WHERE state='pending') AS pending,
            count(*) FILTER (WHERE state='failed') AS failed,
            count(*) FILTER (WHERE state='captured') AS captured,
            floor(extract(epoch FROM max(age)))::bigint AS oldest,
            count(*) FILTER (WHERE state='pending' AND age IS NULL) AS invalid,
            count(*) FILTER (WHERE mismatch) AS mismatches
        FROM orders
    ), differences AS (
        SELECT count(*) FILTER (WHERE reason='amount') AS amount,
            count(*) FILTER (WHERE reason='currency') AS currency
        FROM payments.discrepancy
    ), disputes AS (
        SELECT count(*) FILTER (WHERE stage='warning') AS warnings,
            count(*) FILTER (WHERE stage='open') AS opened,
            count(*) FILTER (WHERE stage='won') AS won,
            count(*) FILTER (WHERE stage='lost') AS lost,
            count(*) FILTER (WHERE stage='withdrawn') AS withdrawn,
            count(*) FILTER (WHERE stage='reversed') AS reversed
        FROM payments.current_dispute
    )
    SELECT jsonb_build_object(
        'pending',pending,'failed',failed,'captured',captured,
        'oldestPendingSeconds',oldest,'invalidPendingTimes',invalid,
        'amountDifferences',amount,'currencyDifferences',currency,'refundMismatches',mismatches,
        'warnings',warnings,'open',opened,'won',won,'lost',lost,'withdrawn',withdrawn,'reversed',reversed)
    FROM totals CROSS JOIN differences CROSS JOIN disputes
$$;

REVOKE ALL ON FUNCTION operations.payments() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION operations.payments() TO catalog_observer;
COMMIT;
