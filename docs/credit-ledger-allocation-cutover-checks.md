# #853 credit-allocation cutover checks

This note is derived from the #853 migration sources:

- `apps/api/Persistence/Migrations/20261129155309_AddCreditLedgerSplitAllocations.cs`
- `apps/api/Persistence/Migrations/20261130063500_EnforceCreditAllocationIntegrity.cs`
- `apps/api/Persistence/Migrations/20261203022300_EnforceDirectCreditEntitlementWorkspaceIntegrity.cs`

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

## Direct entitlement-to-movement workspace integrity

The EF foreign key for a directly attributed `CreditLedgerEntry` references only the entitlement ID; the split-allocation triggers do not cover a direct movement-to-entitlement workspace mismatch. The additive migration `20261203022300_EnforceDirectCreditEntitlementWorkspaceIntegrity` closes that gap with a fail-closed preflight and deferred checks on direct ledger-entry inserts/ownership changes and entitlement workspace moves. It reuses the existing per-entitlement guard so concurrent attachment and move operations cannot pass the validation independently. It does not change, infer, or backfill historical attribution. If the preflight finds a cross-workspace direct reference, the migration fails with `CK_CreditLedgerEntries_EntitlementWorkspace`; investigate that exact recorded relationship before any separate repair or retry.

The minimum read-only diagnostic for a staged deployment is:

```sql
SELECT COUNT(*) AS mismatched_direct_entitlement_attributions
FROM "CreditLedgerEntries" AS movement
JOIN "CreditEntitlements" AS entitlement
  ON entitlement."Id" = movement."CreditEntitlementId"
WHERE movement."CreditEntitlementId" IS NOT NULL
  AND entitlement."WorkspaceId" <> movement."WorkspaceId";
```

The required result is `0`; the migration repeats the check at installation and does not silently repair a nonzero result.

## Checks not required by these migrations

The migration source does not require an aggregate over all historical debits, a backfill of legacy direct-entitlement attribution into split rows, a reconciliation of customer usage money, or a comparison of current balances, expired lots, refunds, prices, or provider-cost snapshots. Historical rows with no split-allocation row remain unallocated; their existing ledger attribution and adjustment records are not rewritten by these migrations. The `#312` Movie upscale unique index is already part of deployed `main` and is not changed by the #853 migrations.

The split-allocation integrity migration's database checks are about *recorded split allocations*: same workspace, sign compatibility, and sum equal to the corresponding ledger movement, plus its movement/entitlement concurrency guards. They do not calculate whether a lot is presently unexpired or whether an allocation should be inferred from a refund/expiry event. The service and ledger tests, not an extra production aggregate, cover allocation, refund, expiry, restart, and concurrent-write behavior.

## Authorization call-graph review

On this PR head, `RecordUsageDebitAsync`, `ReverseAsync`, and `RefundUndeliveredUsageAsync` have no production call sites in `apps/api`; their uses are tests. The only production call to `ICreditLedgerService.RefundAsync` is nested in `PaymentLifecycleService.RecordRefundAsync`, which currently has no production caller. `PaymentWebhookService` verifies provider signatures before its lifecycle transitions but does not invoke the refund method. There is no direct user-facing route for these credit-ledger mutations to authorize at this time. The account-read route remains protected by its existing authenticated owner/admin membership check, and `AdminUsageController` retains `[Authorize(Policy = AdminPolicies.Usage)]`. No broader caller rewrite or new authorization policy is implied; any future route/caller must establish authorization at its own boundary before invoking these internal services.

## Safe operational boundary

Use only read-only SQL for the optional aggregates above. Do not run the destructive `Down` path in production. The allocation migration's `Down` drops `CreditLedgerAllocations`; the integrity migration's `Down` drops its guard tables, functions, and triggers; the direct-attribution migration's `Down` removes its direct workspace checks. Their rollback/reapply sequence is for disposable qualification only. This document does not authorize a production migration, rollback, data repair, billing change, or cutover approval.
