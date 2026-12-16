-- Low-cardinality operational signals only. Run with a read-only monitoring role.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '15s';
SET LOCAL lock_timeout = '2s';
SET LOCAL search_path = pg_catalog, public;
SELECT
    (SELECT count(*) FROM "SignupChallenges" WHERE "CreatedAt" > now() - interval '24 hours') AS attempts_24h,
    (SELECT count(*) FROM "SignupChallenges" WHERE NOT "Delivered"
        AND "CreatedAt" BETWEEN now() - interval '15 minutes' AND now() - interval '1 minute') AS unconfirmed_sends_15m,
    (SELECT count(*) FROM "SignupChallenges" WHERE "Attempts" >= 5
        AND "CreatedAt" > now() - interval '15 minutes') AS exhausted_challenges_15m,
    (SELECT count(*) FROM "Subscriptions" s JOIN "Plans" p ON p."Id" = s."PlanId"
        WHERE p."Code" = 'free' AND s."Status" = 'Active' AND NOT s."CancelAtPeriodEnd"
        AND s."CurrentPeriodEnd" < now() - interval '15 minutes') AS overdue_free_periods,
    (SELECT count(*) FROM public_free_tier_reservations WHERE state = 3) AS unknown_free_costs,
    (SELECT count(*) FROM public_free_tier_reservations WHERE state IN (1, 2)
        AND updated_at_utc < now() - interval '15 minutes') AS aging_holds,
    (SELECT count(*) FROM "PaymentReconciliationRecords" WHERE "Provider" = 'wayl'
        AND ("Status" = 'Mismatch' OR ("Status" = 'Pending' AND "UpdatedAt" < now() - interval '15 minutes')))
        AS wayl_needs_review;
ROLLBACK;
