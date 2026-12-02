# #853 credit-allocation cutover checks

This note is derived from the two #853 migration sources:

- `apps/api/Persistence/Migrations/20261129155309_AddCreditLedgerSplitAllocations.cs`
- `apps/api/Persistence/Migrations/20261130063500_EnforceCreditAllocationIntegrity.cs`

It is a release-planning note only. No production database was queried or changed as part of this work. #853 remains forward-only for production; rollback/reapply qualification described elsewhere was performed only on disposable PostgreSQL databases.

## The one data aggregate in the migration source

`20261129155309_AddCreditLedgerSplitAllocations` creates a new `CreditLedgerAllocations` table with a nonzero-amount check, restrictive foreign keys, and its two indexes. It does not copy or backfill rows from historical ledger entries. In an ordinary first-time deployment, that new table is empty, so there is no pre-existing allocation population that requires a production data aggregate before that migration.

`20261130063500_EnforceCreditAllocationIntegrity` installs its guard tables, functions, and deferred constraint triggers, then runs a preflight over movements that already have split-allocation rows. It rejects a movement if it has a direct `CreditEntitlementId`, if the split sum differs from the movement amount, or if any split entitlement belongs to a different workspace or has a sign inconsistent with the movement. If a staged/partial deployment means the allocation table may already contain rows before this second migration, the following read-only aggregate is the only data preflight evidenced by that migration source:

```sql
WITH invalid_allocated_movements AS (
    SELECT m."Id"
    FROM "CreditLedgerAllocations" AS a
    JOIN "CreditLedgerEntries" AS m
      ON m."Id" = a."CreditLedgerEntryId"
    JOIN "CreditEntitlements" AS e
      ON e."Id" = a."CreditEntitlementId"
    GROUP BY m."Id"
    HAVING m."CreditEntitlementId" IS NOT NULL
        OR SUM(a."Amount") <> m."Amount"
        OR NOT BOOL_AND(
            e."WorkspaceId" = m."WorkspaceId"
            AND (a."Amount" > 0) = (m."Amount" > 0)
        )
)
SELECT COUNT(*) AS invalid_allocated_movements
FROM invalid_allocated_movements;
```

If applicable, the required result is `0`. A nonzero result blocks cutover; do not infer or rewrite historical attribution to force the check to pass. The migration itself repeats its own predicate after installing the triggers and while holding the relevant DDL locks; a separate read-only count is an early diagnostic, not a replacement for that migration validation. If the table has not yet been created by the first migration, this query is not applicable. After any staged deployment that created the table, run it immediately before applying the integrity migration, not against a stale earlier snapshot.

## Checks not required by these migrations

The migration source does not require an aggregate over all historical debits, a backfill of legacy direct-entitlement attribution into split rows, a reconciliation of customer usage money, or a comparison of current balances, expired lots, refunds, prices, or provider-cost snapshots. Historical rows with no split-allocation row remain unallocated; their existing ledger attribution and adjustment records are not rewritten by these migrations. The `#312` Movie upscale unique index is already part of deployed `main` and is not changed by either #853 migration.

The new integrity migration's database checks are about *recorded split allocations*: same workspace, sign compatibility, and sum equal to the corresponding ledger movement, plus its movement/entitlement concurrency guards. They do not calculate whether a lot is presently unexpired or whether an allocation should be inferred from a refund/expiry event. The service and ledger tests, not an extra production aggregate, cover allocation, refund, expiry, restart, and concurrent-write behavior.

## Safe operational boundary

Use only read-only SQL for the optional aggregate above. Do not run the destructive `Down` path in production. The allocation migration's `Down` drops `CreditLedgerAllocations`; the integrity migration's `Down` drops its guard tables, functions, and triggers. Their rollback/reapply sequence is for disposable qualification only. This document does not authorize a production migration, rollback, data repair, billing change, or cutover approval.
