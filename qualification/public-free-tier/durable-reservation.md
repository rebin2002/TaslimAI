# #699 durable reservation qualification candidate

This is an additive, provider-free qualification candidate for the durable reservation component missing from PR #699. It deliberately leaves the original PR head, six-file policy/UI/docs refresh, and strict RED tests unchanged. It is not registered in `Program.cs`, connected to an HTTP route or worker, enabled by default, deployed, or applied as an EF migration.

## What is implemented

`apps/api/Usage/NpgsqlPublicFreeTierSpendLedger.cs` binds the ledger contract to the authenticated `ClaimTypes.NameIdentifier` principal. The ledger ignores caller-supplied user, active-account, email, membership, workspace-state, and plan facts. Within a PostgreSQL transaction it locks and re-reads `AspNetUsers`, `Workspaces`, `WorkspaceMembers`, and the current active subscription/plan; then acquires deterministic global, user, and workspace budget locks; checks the unique idempotency key; aggregates day/week/month exposure; evaluates the existing #699 policy; and inserts a reservation before commit. This makes admission shared across independent API replicas using the same PostgreSQL database.

The reservation lifecycle is persisted before provider I/O. Only a one-shot `Reserved -> Dispatched` transition authorizes one call. Dispatch, settlement/reconciliation, and release are all scoped to the authenticated owner; another principal receives no authority over an existing reservation. Exposure-changing settlement and release acquire the same deterministically ordered global/user/workspace locks as admissions before locking a reservation row. Admission chooses its UTC day/week/month window after acquiring those locks, so lock waits across a UTC boundary cannot write stale window keys. Provider outcomes and releases have a separate append-only idempotency-history table, so a previously unknown completion key remains replayable after a later reconciliation key settles the reservation. Unknown post-dispatch cost retains the estimated exposure and blocks new admissions until known-cost reconciliation. Release applies only before dispatch. Reservation and outcome history remain durable after those transitions.

`qualification/public-free-tier/durable-reservation-schema.sql` is qualification-only DDL, not a migration. It has explicit non-NULL provider-outcome checks for settled/reconciliation states and outcome rows. The tests create a random schema in the disposable `taslim_tests` database, run EF `EnsureCreated` there, apply only this candidate DDL, and drop the schema in `finally`/async disposal. Concurrency cases use separate `TaslimDbContext` and ledger instances and synthetic provider callbacks; they cover independent concurrent admission, principal isolation, and settlement queued ahead of admission under a held budget lock. No provider is configured or called.

## Run locally

The tests use the repository's `DisposablePostgresFact` guard. It requires `CI=true`, a PostgreSQL connection string in `ConnectionStrings__Postgres`, and database name exactly `taslim_tests`.

```bash
CI=true ConnectionStrings__Postgres='Host=localhost;Database=taslim_tests;Username=<test-user>;Password=<test-password>' \
  dotnet test apps/api.Tests/Taslim.Api.Tests.csproj \
  --filter FullyQualifiedName~PublicFreeTierDurableReservationPostgresTests
```

The tests create uniquely named schemas and remove them afterward; use only a disposable test database.

## Explicit integration gates / unresolved decisions

1. **Schema and migration ownership:** decide which billing/usage owner owns the durable reservation and outcome tables, EF entity/model configuration, migration, migration snapshot, index maintenance, and eventual outcome-history and budget-lock-row retention/cleanup policy. None of those production migrations or cleanup processes are included here.
2. **Route, DI, and quote integration:** the API owner must identify the approved route/worker boundary and build `PublicFreeTierServerAdmissionIntent` from server-side route classification and a trusted price quote, including the authoritative capability, input/output limits, amount, currency, and pricing version. Client-supplied values are not trusted. No route calls this candidate today.
3. **Spend-ledger bridge:** decide with #877 how to combine this reservation/outcome history with existing provider spend already recorded in the usage ledger, including which component is authoritative and how duplicate or late usage records reconcile. This candidate counts only reservations/outcomes it owns; it does not query integer credit balances, convert credits to USD, or assume the existing usage ledger is a complete public-Free spend source.
4. **Known-cost accounting rule:** the candidate follows the existing #699 in-memory ledger fixture: once actual provider cost is known, it replaces the estimate for subsequent exposure sums; unknown cost keeps the estimate held and blocks admission. The production accounting owner must explicitly approve or change that known-cost rule before integration, including authority for estimates and reconciliation corrections. No unknown cost is stored or aggregated as zero.
5. **Enablement:** public Free must remain disabled (`PublicFreeTierPolicyOptions.Enabled` defaults to `false`) until the preceding integration and accounting decisions have been resolved and reviewed. No provider, production database, customer credit balance, or real user/workspace data was used by this candidate.
