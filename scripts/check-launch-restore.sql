-- Run on an isolated restore with psql -X -v ON_ERROR_STOP=1 -f scripts/check-launch-restore.sql
-- Stop at the first failed invariant. Output contains aggregate counts only.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL lock_timeout = '3s';
SET LOCAL search_path = pg_catalog, public;

DO $check$
BEGIN
    IF (SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" IN
            ('20261215194638_AddPhoneRegistration', '20261215200000_AddFreeSpendReservations')) <> 2 THEN
        RAISE EXCEPTION 'Registration or Free reservation migration missing';
    END IF;
    IF EXISTS (
        SELECT 1
        FROM (VALUES ('"PK_SignupPhoneClaims"'), ('"IX_SignupPhoneClaims_UserId"'),
                     ('uq_public_free_tier_reservation_idempotency'), ('uq_public_free_tier_outcome_idempotency')) AS required(name)
        LEFT JOIN pg_index i ON i.indexrelid = to_regclass(required.name)
        WHERE NOT coalesce(i.indisvalid AND i.indisready AND i.indisunique, false)
    ) THEN
        RAISE EXCEPTION 'Required phone or spending uniqueness protection unavailable';
    END IF;
    IF (SELECT count(DISTINCT "KeyId") FROM "SignupPhoneClaims") > 1 THEN
        RAISE EXCEPTION 'Multiple phone hash key identifiers require review';
    END IF;
    IF EXISTS (
        SELECT 1 FROM "CreditEntitlements" WHERE "Type" = 'IncludedMonthly' AND "BillingPeriodId" IS NOT NULL
        GROUP BY "BillingPeriodId" HAVING count(*) > 1
    ) OR EXISTS (
        SELECT 1 FROM "BillingPeriods" WHERE "Status" = 'Open'
        GROUP BY "SubscriptionId" HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'Duplicate monthly grant or multiple open periods';
    END IF;
    IF EXISTS (
        SELECT 1 FROM public_free_tier_reservations r
        WHERE r.state = 4 AND (NOT r.actual_cost_known OR r.actual_provider_cost_usd IS NULL
            OR NOT EXISTS (SELECT 1 FROM public_free_tier_reservation_outcomes o
                WHERE o.reservation_id = r.reservation_id AND o.outcome_kind = 1
                    AND o.actual_cost_known AND o.actual_provider_cost_usd = r.actual_provider_cost_usd))
    ) THEN
        RAISE EXCEPTION 'Settled Free charge without matching cost record';
    END IF;
END
$check$;

SELECT (SELECT count(*) FROM "__EFMigrationsHistory") AS migrations,
       (SELECT count(*) FROM "SignupPhoneClaims") AS phone_claims,
       (SELECT count(*) FROM "CreditLedgerEntries") AS credit_entries,
       (SELECT count(*) FROM "PaymentAttempts") AS payment_attempts,
       (SELECT count(*) FROM public_free_tier_reservations) AS reservations,
       (SELECT count(*) FROM public_free_tier_reservation_outcomes) AS outcomes;
ROLLBACK;
