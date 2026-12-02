# #699 public-Free reservation qualification

This isolated qualification branch starts from #699, reconciles current `main`, and reuses the PostgreSQL candidate. It does not change #699, production settings, migrations, customer balances, or any real provider integration. Public Free remains off by default.

## Implemented boundary

`PublicFreeTierRuntimeAdmissionFilter` is registered for MVC actions that can enqueue or dispatch provider work. It uses the authenticated principal, server-read account/workspace/membership/active-plan facts, server-classified route capability, and server-owned pricing inputs. Known non-Free active subscriptions continue through the existing action unchanged. A Free or unknown-plan action cannot reach its controller body unless the durable ledger admits a fresh reservation.

The filter intentionally does not authorize a Free provider call. Current adapters do not expose an authoritative final USD receipt correlated to a persisted one-shot dispatch. A Free request that could otherwise reserve is released only as provably undispatched and rejected with a 503. In addition, chat lacks a complete server-side prompt token quote and non-chat capabilities are not enabled by the policy; those paths fail closed. The global policy default is `Enabled = false`; no default or production configuration was turned on.

`NpgsqlPublicFreeTierSpendLedger` binds user identity to `ClaimTypes.NameIdentifier`, ignores forged eligibility and plan fields, re-reads account/workspace/membership/active-subscription rows in PostgreSQL, and serializes admission, outcome and release exposure changes with deterministic global/user/workspace budget locks. Reservation history and outcome history are durable and idempotent. Only a fresh `Reserved -> Dispatched` transition permits a provider invocation; an unknown post-dispatch outcome retains the full estimated hold and blocks new admissions until reconciled.

The final-receipt contract requires an internal server receipt that is final, USD-denominated (including explicit zero), nonnegative, tied to the exact reservation and dispatch key, and has a bounded receipt ID. The PostgreSQL ledger additionally verifies the dispatch key persisted by the one-shot authorization. Matching duplicate receipts replay idempotently; reusing a receipt ID with different evidence conflicts. Foreign, wrong-dispatch, non-final or otherwise unverified evidence cannot settle or release the hold and leaves the reservation in reconciliation. The generic PostgreSQL outcome API rejects known-cost settlement without the receipt-aware path. No receipt is accepted from a client request.

`ConfiguredProviderCostGuard` replaces the runtime allow-all cost guard while preserving the existing configured paid-provider behavior and defaults; public-Free exposure admission is a separate boundary.

## Qualification tests

The API tests include fake-adapter runtime coverage for Image, Document, Presentation and Movie dispatch rejection before fake provider calls, runtime DI verification that the allow-all cost guard is absent, and a gate test proving a reported amount without matching final receipt remains unknown and blocks replay.

The PostgreSQL candidate tests use unique schemas in the disposable `taslim_tests` database, apply only the qualification DDL, and drop their schemas on disposal. Added settlement cases prove:

- `$0.60` reserved followed by a matching final `$0.40` receipt settles at `$0.40`; the same receipt replays idempotently; after recording a synthetic customer refund, a new `$0.40` reservation still fits under an `$0.80` cap while the next `$0.001` attempt is rejected. This demonstrates the `$0.20` headroom release and that a refund does not erase known provider spend.
- A foreign reservation receipt or wrong dispatch key leaves the hold unreconciled and blocks new admission; only a matching final receipt proving `$0.00` clears it, and a `$0.60` admission then fits under a `$0.60` cap.
- Existing tests continue to exercise principal isolation, direct-settlement rejection, outcome idempotency/conflict, cross-instance caps, unknown-cost blocking, undispatched-only release, and serialized settlement/admission.

No test calls a real provider. `DisposablePostgresFact` requires `CI=true`, a `ConnectionStrings__Postgres` connection string, and database name exactly `taslim_tests`:

```bash
CI=true ConnectionStrings__Postgres='Host=/var/run/postgresql;Database=taslim_tests;Username=ubuntu' \
  /home/ubuntu/.dotnet/dotnet test apps/api.Tests/Taslim.Api.Tests.csproj \
  --filter FullyQualifiedName~PublicFreeTierDurableReservationPostgresTests
```

Use only a disposable test database; each test creates and removes its own uniquely named schema.

## Remaining gates before any Free dispatch or enablement

1. **Schema ownership and retention:** the billing/usage owner must approve ownership of the reservation/outcome/lock tables, a production migration and snapshot, index maintenance, and outcome-history / budget-lock retention or cleanup. The candidate DDL is not a migration and no persistent schema-retention or destructive cleanup policy was invented here.
2. **Real receipt source:** each supported provider adapter and retry/fallback path must produce a trusted, final, per-attempt USD receipt correlated to the reservation ID and persisted dispatch key. No current real adapter is wired to that receipt source. Until then Free requests cannot dispatch.
3. **Complete server-owned quote:** Chat prompt construction does not yet expose a trustworthy complete-input token count; its filter path is held. Media/background capabilities remain denied unless their bounds and pricing are explicitly approved and configured.
4. **Spend-ledger bridge:** coordinate with the existing usage-ledger owner (#877) on authority and reconciliation with existing provider-cost rows. This candidate accounts only for reservations/outcomes it owns and never converts customer credits or refunds into provider spend.
5. **Enablement:** keep `PublicFreeTierPolicyOptions.Enabled` false in default and real environments until all preceding gates are reviewed and resolved. No production data, setting changes, provider calls or charges were used for this qualification.
